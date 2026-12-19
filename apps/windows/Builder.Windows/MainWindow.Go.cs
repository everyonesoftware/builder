using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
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
    private bool goEnabled;
    private int goVersion;
    private sealed record GoSnapshot(GoLanguageServer Server, TextDocument Document, int Version);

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
        var origin = lastFileTab is { Tag: string path } && IsGo(path) ? lastFileTab : null;
        var setup = new GoSetupDialog(configuredGoExecutable) { Owner = this };
        if (setup.ShowDialog() != true || setup.Tools is not { } tools) return;
        if (setup.ConfiguredGo != configuredGoExecutable)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(goExecutableFile)!);
                File.WriteAllText(goExecutableFile, setup.ConfiguredGo ?? "");
                configuredGoExecutable = setup.ConfiguredGo;
                StopGo();
                RefreshGoDocuments();
            }
            catch (Exception error) when (IsFileError(error))
            {
                GoToolsStatus.Text = "Couldn’t save the Go executable location.";
                return;
            }
        }
        GoToolsStatus.Text = "Go SDK and gopls detected";
        if (origin?.Tag is not string file) return;
        var workspace = GoWorkspaceFor(file);
        var scoped = ExtensionFolderFor(file) is not null;
        var folder = workspaceFolder;
        if (scoped && (!string.Equals(workspace, appliedWorkspaceExtensionRoot, StringComparison.Ordinal) ||
            folder != appliedWorkspaceExtensionFolder || !IsLocalExtensionDirectory(workspace))) return;
        if (!goServers.ContainsKey(workspace) || scoped && workspaceGoApproval != workspace)
        {
            if (MessageBox.Show(this, $"Enable Go language features for this trusted workspace?\n\n{workspace}\n\ngopls reads the workspace and invokes your Go toolchain. Builder does not request dependency downloads. Continue only if you trust the workspace.",
                "Go workspace", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            try
            {
                if (scoped)
                {
                    if (workspaceFolder != folder || !IsLocalExtensionDirectory(workspace)) return;
                    ApproveWorkspaceGo(workspace, tools.Go, tools.Gopls);
                    RefreshGoDocuments(workspace);
                }
                else StartGoWorkspace(workspace, tools.Go, tools.Gopls);
            }
            catch (Exception error) when (GoError(error))
            {
                GoToolsStatus.Text = "Couldn’t start gopls. Check your Go tools and try again.";
                return;
            }
        }
        RenderWorkspaceExtensionButtons();
        ActivateTab(origin);
    }

    private void ApproveWorkspaceGo(string workspace, string go, string gopls)
    {
        StopGoWorkspace(workspace);
        var server = RegisterGoWorkspace(workspace, go, gopls, approvedSessionOnly: true);
        workspaceGoApproval = workspace;
        workspaceExtensionStates[workspace][WorkspaceLanguage.Go] = true;
        _ = WatchApprovedWorkspaceGoAsync(workspace, server);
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
        if (string.Equals(workspaceGoApproval, workspace, StringComparison.Ordinal))
        {
            workspaceGoApproval = null;
            workspaceExtensionStates[workspace][WorkspaceLanguage.Go] = false;
            if (popupLanguage?.Language == WorkspaceLanguage.Go && WorkspaceExtensionFlyoutOpen)
            {
                SetWorkspaceSwitch(false);
                GoFailure("The Go language server stopped. Check your Go tools and turn the switch on to retry.");
            }
            UpdateWorkspaceExtensionButtonNames();
        }
        RefreshGoDocuments(workspace);
    }

    private bool ChangeWorkspaceGo(string workspace, bool enable)
    {
        WorkspaceExtensionError.Visibility = Visibility.Collapsed;
        if (!enable)
        {
            workspaceGoApproval = null;
            StopGoWorkspace(workspace);
            return true;
        }
        if (!IsLocalExtensionDirectory(workspace)) return GoFailure("Go tools can’t be enabled for this folder.");
        try
        {
            if (GoToolchain.Discover(configuredGoExecutable) is not ({ } go, { } gopls))
                return GoFailure("Go SDK and gopls are required. Use Set Up Go in View → Extensions, then try again.");
            ApproveWorkspaceGo(workspace, go, gopls);
            return true;
        }
        catch (Exception error) when (GoError(error)) { return GoFailure("Couldn’t start gopls. Check your Go tools and try again."); }
    }

    private bool GoFailure(string message)
    {
        WorkspaceExtensionError.Text = message;
        WorkspaceExtensionError.Visibility = Visibility.Visible;
        return false;
    }

    private static void ClearGoView(FileDocumentView view)
    {
        view.Viewport.SetHoverProvider(null);
        view.ShowSyntax(null);
        view.SetGoSetup(null);
    }

    internal GoLanguageServer StartGoWorkspace(string workspace, string go, string gopls)
    {
        var server = RegisterGoWorkspace(workspace, go, gopls, approvedSessionOnly: false);
        RefreshGoDocuments(workspace);
        return server;
    }

    private GoLanguageServer RegisterGoWorkspace(string workspace, string go, string gopls, bool approvedSessionOnly)
    {
        var server = new GoLanguageServer(go, gopls, workspace, approvedSessionOnly);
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
            (!string.Equals(workspaceGoApproval, folder, StringComparison.Ordinal) ||
             !WorkspaceAllows(WorkspaceLanguage.Go, path) || !IsLocalExtensionDirectory(Path.GetDirectoryName(path)!))) return;
        var oversized = document.Text.Length > TreeSitterSyntax.MaxSourceLength;
        if (oversized) CloseGoFile(path);
        if (!goServers.TryGetValue(GoWorkspaceFor(path), out var server))
        {
            view.SetGoSetup("Go · Set up…");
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
        if (workspaceGoApproval is { } approved) workspaceExtensionStates[approved][WorkspaceLanguage.Go] = false;
        workspaceGoApproval = null;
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
