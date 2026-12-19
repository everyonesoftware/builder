using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Builder.Core;
using Builder.Windows.Extensions;

namespace Builder.Windows;

public partial class MainWindow
{
    private readonly Dictionary<string, GoLanguageServer> goServers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GoSnapshot> goSnapshots = new(StringComparer.Ordinal);
    private string goDisabledFile = "";
    private string goExecutableFile = "";
    private string? configuredGoExecutable;
    private string? workspaceGoError;
    private readonly DispatcherTimer workspaceGoApprovalMonitor = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool goEnabled;
    private int goVersion;
    private sealed record GoSnapshot(GoLanguageServer Server, TextDocument Document, int Version);
    private sealed record GoApproval(string Root, MsBuildLocalFile.Identity Identity);
    internal Func<string?, (string? Go, string? Gopls)> DiscoverGoTools { get; set; } = GoToolchain.Discover;

    private static bool IsGo(string path) => Path.GetExtension(path).Equals(".go", StringComparison.OrdinalIgnoreCase);

    private void InitializeGo(string settingsDirectory)
    {
        goDisabledFile = Path.Combine(settingsDirectory, "go-extension.disabled");
        goExecutableFile = Path.Combine(settingsDirectory, "go-executable.txt");
        try
        {
            if (File.Exists(goExecutableFile)) configuredGoExecutable = File.ReadAllText(goExecutableFile).Trim();
        }
        catch (Exception error) when (IsFileError(error)) { }
        goEnabled = !File.Exists(goDisabledFile);
        GoExtensionEnabled.IsChecked = goEnabled;
        GoSetupButton.IsEnabled = goEnabled;
        GoExtensionEnabled.Checked += ToggleGo;
        GoExtensionEnabled.Unchecked += ToggleGo;
        workspaceGoApprovalMonitor.Tick += (_, _) => ReconcileWorkspaceGoApproval();
    }

    private void ToggleGo(object sender, RoutedEventArgs e)
    {
        var enabled = GoExtensionEnabled.IsChecked == true;
        if (enabled == goEnabled) return;
        try { StoreExtensionSetting(goDisabledFile, enabled); }
        catch (Exception error) when (IsFileError(error))
        {
            GoExtensionEnabled.IsChecked = goEnabled;
            ExtensionSettingsError.Text = "Couldn’t save the Go extension setting.";
            return;
        }
        goEnabled = enabled;
        GoSetupButton.IsEnabled = enabled;
        ExtensionSettingsError.Text = "";
        if (!enabled) StopGo();
        else if (appliedWorkspaceExtensionRoot is { } root)
        {
            var states = workspaceExtensionStates[root];
            var approved = HasWorkspaceExtensionApproval(root, WorkspaceLanguage.Go);
            if (approved || states.ContainsKey(WorkspaceLanguage.Go)) states[WorkspaceLanguage.Go] = approved;
            RestoreWorkspaceGo();
        }
        RefreshGoDocuments();
    }

    private void RefreshGoDocuments(string? scope = null)
    {
        foreach (var (path, tab) in fileTabs.ToArray())
        {
            if (!IsGo(path) || tab.Content is not FileDocumentView view) continue;
            if (scope is not null && !scope.Equals(GoWorkspaceFor(path), StringComparison.Ordinal)) continue;
            CancelAnalysis(tab);
            ClearGoView(view);
            if (goEnabled) AnalyzeGo(path, tab, view);
        }
    }

    private string GoWorkspaceFor(string path)
    {
        if (ExtensionFolderFor(path) is { } folder) return folder;
        var containing = Path.GetDirectoryName(path)!;
        string? module = null;
        for (var dir = new DirectoryInfo(containing); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "go.work"))) return dir.FullName;
            if (File.Exists(Path.Combine(dir.FullName, "go.mod"))) module ??= dir.FullName;
        }
        return module ?? containing;
    }

    private void ShowGoSetup(object sender, RoutedEventArgs e)
    {
        if (!goEnabled) return;
        var setup = CreateGoSetupDialog();
        setup.Owner = this;
        setup.ShowDialog();
    }

    internal GoSetupDialog CreateGoSetupDialog() => new(configuredGoExecutable, GoToolsReady, DiscoverGoTools);

    private void GoToolsReady(string? configuredGo, string go, string gopls)
    {
        var sdkChanged = configuredGo != configuredGoExecutable;
        if (sdkChanged)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(goExecutableFile)!);
                File.WriteAllText(goExecutableFile, configuredGo ?? "");
                configuredGoExecutable = configuredGo;
            }
            catch (Exception error) when (IsFileError(error))
            {
                GoToolsStatus.Text = "Couldn’t save the Go executable location.";
                return;
            }
            // Retire processes using the old SDK without revoking the folder's approval.
            StopGoSessions();
        }
        GoToolsStatus.Text = "Go SDK and gopls detected";
        string? startedWorkspace = null;
        if (goEnabled && workspaceGoApproval is { } approval && !goServers.ContainsKey(approval.Root))
        {
            StartApprovedWorkspaceGo(approval, go, gopls);
            if (goServers.ContainsKey(approval.Root)) startedWorkspace = approval.Root;
            else GoToolsStatus.Text = workspaceGoError ?? "Couldn’t start gopls.";
        }
        if (sdkChanged || startedWorkspace is not null) RefreshGoDocuments(sdkChanged ? null : startedWorkspace);
    }

    private void RequestGoForFile(string file)
    {
        if (!goEnabled) return;
        if (ExtensionFolderFor(file) is not null || DiscoverGoTools(configuredGoExecutable) is not ({ } go, { } gopls))
        {
            OpenToolTab(ExtensionsTab);
            return;
        }
        var workspace = GoWorkspaceFor(file);
        if (!goServers.ContainsKey(workspace) && IsLocalExtensionDirectory(workspace) &&
            MessageBox.Show(this, $"Enable Go language features for this folder?\n\n{workspace}\n\ngopls reads this folder and invokes your Go toolchain. Enable only if you trust this folder.",
            "Go workspace", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes &&
            goEnabled && ExtensionFolderFor(file) is null && !goServers.ContainsKey(workspace) && IsLocalExtensionDirectory(workspace))
            StartGoWorkspace(workspace, go, gopls);
    }

    private void StartApprovedWorkspaceGo(GoApproval approval, string go, string gopls)
    {
        if (!VerifyWorkspaceGoApproval(approval)) return;
        try
        {
            var grant = WorkspaceExtensionApprovalPath(approval.Identity, WorkspaceLanguage.Go);
            var server = RegisterGoWorkspace(approval.Root, go, gopls, approval.Identity,
                () => HasWorkspaceExtensionApproval(approval.Root, grant));
            SetWorkspaceGoError(null);
            _ = WatchApprovedWorkspaceGoAsync(approval.Root, server);
        }
        catch (Exception error) when (GoError(error))
        {
            GoWorkspaceExited(approval.Root);
        }
    }

    private bool VerifyWorkspaceGoApproval(GoApproval approval)
    {
        if (approval.Root != appliedWorkspaceExtensionRoot || workspaceFolder != appliedWorkspaceExtensionFolder) return false;
        var saved = HasWorkspaceExtensionApproval(approval.Root, WorkspaceLanguage.Go);
        if (saved && MsBuildLocalFile.DirectoryIdentity(approval.Root) == approval.Identity) return true;
        workspaceGoApproval = null;
        StopGoWorkspace(approval.Root);
        if (!saved)
        {
            workspaceGoError = null;
            UpdateWorkspaceGoApproval(approval.Root, false);
        }
        else SetWorkspaceGoError("This folder changed. Reopen it before starting Go.");
        RefreshGoDocuments(approval.Root);
        return false;
    }

    private void ReconcileWorkspaceGoApproval()
    {
        if (workspaceGoApproval is { } approval)
        {
            VerifyWorkspaceGoApproval(approval);
            return;
        }
        if (appliedWorkspaceExtensionRoot is not { } root) return;
        var saved = HasWorkspaceExtensionApproval(root, WorkspaceLanguage.Go);
        if (saved != WorkspaceExtensionApproved(WorkspaceLanguage.Go)) UpdateWorkspaceGoApproval(root, saved);
    }

    private void UpdateWorkspaceGoApproval(string root, bool saved)
    {
        workspaceExtensionStates[root][WorkspaceLanguage.Go] = saved;
        CloseWorkspaceExtensionPopup();
        RenderWorkspaceExtensionButtons();
    }

    private async Task WatchApprovedWorkspaceGoAsync(string workspace, GoLanguageServer server)
    {
        try { await server.RunApprovedSessionAsync(); }
        catch (Exception error) when (GoError(error)) { }
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (goServers.GetValueOrDefault(workspace) == server) GoWorkspaceExited(workspace);
        });
    }

    private void GoWorkspaceExited(string workspace)
    {
        StopGoWorkspace(workspace);
        if (workspaceGoApproval?.Root == workspace)
            SetWorkspaceGoError("The Go language server stopped. Check your Go tools, or turn the switch off and back on to retry.");
        RefreshGoDocuments(workspace);
    }

    private void RestoreWorkspaceGo()
    {
        if (!goEnabled || appliedWorkspaceExtensionRoot is not { } root || workspaceFolder != appliedWorkspaceExtensionFolder ||
            appliedWorkspaceExtensionIdentity is not { } identity || !workspaceExtensionStates[root].GetValueOrDefault(WorkspaceLanguage.Go)) return;
        var approval = new GoApproval(root, identity);
        workspaceGoApproval = approval;
        try
        {
            if (DiscoverGoTools(configuredGoExecutable) is ({ } go, { } gopls))
                StartApprovedWorkspaceGo(approval, go, gopls);
            else SetWorkspaceGoError("Go is enabled for this folder. Use Set Up Go in View → Extensions to install the missing tools. Analysis starts when they’re ready.");
        }
        catch (Exception error) when (GoError(error))
        {
            GoWorkspaceExited(root);
        }
    }

    private void SetWorkspaceGoError(string? message)
    {
        workspaceGoError = message;
        if (popupLanguage?.Language != WorkspaceLanguage.Go || !WorkspaceExtensionFlyoutOpen) return;
        if (message is null) WorkspaceExtensionError.Visibility = Visibility.Collapsed;
        else ShowWorkspaceExtensionError(message);
    }

    private static void ClearGoView(FileDocumentView view)
    {
        view.Viewport.SetHoverProvider(null);
        view.ShowSyntax(null);
        view.SetGoSetup(null);
    }

    internal GoLanguageServer StartGoWorkspace(string workspace, string go, string gopls)
    {
        var server = RegisterGoWorkspace(workspace, go, gopls);
        RefreshGoDocuments(workspace);
        return server;
    }

    private GoLanguageServer RegisterGoWorkspace(string workspace, string go, string gopls,
        MsBuildLocalFile.Identity? approvedIdentity = null, Func<bool>? isApproved = null)
    {
        var server = new GoLanguageServer(go, gopls, workspace, approvedSessionOnly: approvedIdentity is not null,
            approvedIdentity: approvedIdentity, isApproved: isApproved);
        server.Diagnostics += (path, version, issues) => _ = Dispatcher.InvokeAsync(() =>
        {
            if (goSnapshots.TryGetValue(path, out var snapshot) && snapshot.Server == server && snapshot.Version == version &&
                fileTabs.TryGetValue(path, out var tab) && string.Equals(tab.Tag as string, path, StringComparison.Ordinal) &&
                tab.Content is FileDocumentView view && view.Document == snapshot.Document)
                view.Viewport.ShowWarnings(issues);
        });
        goServers.Add(workspace, server);
        return server;
    }

    private async void AnalyzeGo(string path, TabItem tab, FileDocumentView view)
    {
        if (!IsGo(path) || !goEnabled || view.Document is not { } document || pendingAnalysis.ContainsKey(tab)) return;
        if (ExtensionFolderFor(path) is { } folder &&
            (workspaceGoApproval?.Root != folder ||
             !WorkspaceAllows(WorkspaceLanguage.Go, path) || !IsLocalExtensionDirectory(Path.GetDirectoryName(path)!))) return;
        var oversized = document.Text.Length > TreeSitterSyntax.MaxSourceLength;
        if (oversized) CloseGoFile(path);
        if (!goServers.TryGetValue(GoWorkspaceFor(path), out var server))
        {
            view.SetGoSetup(ExtensionFolderFor(path) is null ? "Go · Enable or set up…" : "Go · Set up…");
            return;
        }
        if (oversized)
        {
            view.Viewport.SetHoverProvider(null);
            view.ShowSyntax(null, "This file exceeds the Go analysis limit.");
            return;
        }
        view.SetGoSetup(null);
        var snapshot = new GoSnapshot(server, document, ++goVersion);
        goSnapshots[path] = snapshot;
        using var request = new CancellationTokenSource();
        pendingAnalysis.Add(tab, request);
        var token = request.Token;
        try
        {
            var highlights = await server.AnalyzeAsync(path, document.Text, snapshot.Version, token);
            if (token.IsCancellationRequested || view.Document != document) return;
            view.Viewport.ShowHighlights(highlights);
            view.Viewport.SetHoverProvider(async (offset, cancel) =>
            {
                if (view.Document != document || !goSnapshots.TryGetValue(path, out var current) || current != snapshot) return null;
                try
                {
                    var result = await server.HoverAsync(path, document.Text, offset, cancel);
                    return view.Document == document && goSnapshots.TryGetValue(path, out current) && current == snapshot ? result : null;
                }
                catch (Exception error) when (GoError(error)) { return null; }
            });
        }
        catch (Exception error) when (GoError(error))
        {
            if (!token.IsCancellationRequested && view.Document == document)
            {
                if (goServers.FirstOrDefault(pair => pair.Value == server).Key is { } workspace)
                    GoWorkspaceExited(workspace);
                if (ExtensionFolderFor(path) is null) view.SetGoSetup("Go · Retry setup…");
            }
        }
        finally
        {
            if (pendingAnalysis.TryGetValue(tab, out var pending) && pending == request) pendingAnalysis.Remove(tab);
        }
    }

    private async void CloseGoFile(string path)
    {
        if (!goSnapshots.Remove(path, out var snapshot)) return;
        try { await snapshot.Server.CloseAsync(path); }
        catch (Exception error) when (GoError(error)) { }
    }

    private void StopGo()
    {
        workspaceGoApproval = null;
        workspaceGoError = null;
        StopGoSessions();
    }

    private void StopGoSessions()
    {
        goSnapshots.Clear();
        foreach (var server in goServers.Values) server.Dispose();
        goServers.Clear();
    }

    private void StopGoWorkspace(string workspace)
    {
        if (!goServers.Remove(workspace, out var server)) return;
        foreach (var path in goSnapshots.Where(pair => pair.Value.Server == server).Select(pair => pair.Key).ToArray())
            goSnapshots.Remove(path);
        server.Dispose();
    }

    private void StopStandaloneGoForWorkspace(string workspace)
    {
        var standalone = goServers.Keys.Where(root => root.Equals(workspace, StringComparison.Ordinal) ||
            root.Equals(workspace, StringComparison.OrdinalIgnoreCase) && MsBuildLocalFile.DirectoryIdentity(root) is { } id &&
                MsBuildLocalFile.DirectoryIdentity(workspace) == id ||
            IsInExtensionFolder(root, workspace) || IsInExtensionFolder(workspace, root)).ToArray();
        foreach (var root in standalone) StopGoWorkspace(root);
        foreach (var root in standalone) RefreshGoDocuments(root);
    }

    internal static bool GoError(Exception error) => error is IOException or UnauthorizedAccessException or Win32Exception or
        JsonException or InvalidDataException or InvalidOperationException or ArgumentException or HttpRequestException or
        OperationCanceledException or TimeoutException;
}
