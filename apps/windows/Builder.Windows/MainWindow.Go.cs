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
    private readonly object goLaunchPolicyLock = new();
    private readonly Dictionary<string, GoSnapshot> goSnapshots = new(StringComparer.Ordinal);
    private string goExecutableFile = "";
    private string? configuredGoExecutable;
    private GoWorkspaceProblem? workspaceGoError;
    private sealed record GoWorkspaceProblem(string Message, GoWorkspaceAction Action = GoWorkspaceAction.None);
    private enum GoWorkspaceAction { None, SetUp, Retry }
    private readonly DispatcherTimer workspaceGoApprovalMonitor = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer workspaceGoIdle = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
    private bool goEnabled => ExtensionEnabled(WorkspaceLanguage.Go);
    private int goVersion;
    private sealed record GoSnapshot(GoLanguageServer Server, TextDocument Document, int Version);
    private sealed record GoApproval(string Root, MsBuildLocalFile.Identity Identity, bool Always, GoWarmupEvidence? Warmup = null);
    private sealed class GoWarmupEvidence(ExplorerFolder folder, string path, long scanRevision)
    {
        public volatile bool Rejected;

        public bool Check()
        {
            // A changed inventory can still support warmup, but only if the
            // original source is independently confirmed in a stable revision.
            var revision = folder.InventoryRevision;
            return revision >= scanRevision && IsRegularExtensionFile(path) && IsLocalExtensionDirectory(Path.GetDirectoryName(path)!) &&
                revision == folder.InventoryRevision;
        }
    }
    internal Func<string?, (string? Go, string? Gopls)> DiscoverGoTools { get; set; } = GoToolchain.Discover;

    private static bool IsGo(string path) => Path.GetExtension(path).Equals(".go", StringComparison.OrdinalIgnoreCase);

    private void InitializeGo(string settingsDirectory)
    {
        goExecutableFile = Path.Combine(settingsDirectory, "go-executable.txt");
        try
        {
            if (File.Exists(goExecutableFile)) configuredGoExecutable = File.ReadAllText(goExecutableFile).Trim();
        }
        catch (Exception error) when (IsFileError(error)) { }
        workspaceGoApprovalMonitor.Tick += (_, _) => ReconcileWorkspaceGoApproval();
        workspaceGoIdle.Tick += (_, _) =>
        {
            workspaceGoIdle.Stop();
            if (IdleGoWorkspace() is not { } root) return;
            // Retire this session, not the user's saved permission. Only a demand
            // for analysis or an explicit mode/folder action can start it again.
            workspaceGoApproval = null;
            StopGoWorkspace(root);
        };
    }

    private string? IdleGoWorkspace() => workspaceGoApproval is { } approval &&
        appliedWorkspaceExtensionFolder is { } folder && workspaceFolder == folder &&
        workspaceGoAbsenceVerified && workspaceExtensionRevision == folder.InventoryRevision &&
        folder.WatchersReady && !workspaceHasGo && goServers.ContainsKey(approval.Root) &&
        !fileTabs.Any(entry => IsGo(entry.Key) && IsInExtensionFolder(approval.Root, entry.Key) &&
            (entry.Value.Content is FileDocumentView { AnalysisDocument: not null } || pendingFiles.ContainsKey(entry.Value)))
            ? approval.Root : null;

    private void UpdateWorkspaceGoIdle()
    {
        if (IdleGoWorkspace() is not null) workspaceGoIdle.Start();
        else workspaceGoIdle.Stop();
        EnsureWorkspaceGoPresence();
    }

    private void ApplyGoMode()
    {
        if (!goEnabled) StopGo();
        else if (appliedWorkspaceExtensionRoot is { } root)
        {
            workspaceGoApproval = null;
            workspaceGoError = null;
            StopGoWorkspace(root);
            LoadWorkspaceExtensionApprovals(root);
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

    private void OpenGoExtensionActions(object sender, RoutedEventArgs e)
    {
        var menu = GoExtensionActions.ContextMenu;
        menu.PlacementTarget = GoExtensionActions;
        menu.IsOpen = true;
    }

    private void ShowGoSetup(object sender, RoutedEventArgs e)
    {
        var setup = CreateGoSetupDialog();
        setup.Owner = this;
        if (sender == GoExistingMenuItem)
            setup.Loaded += (_, _) => setup.Dispatcher.InvokeAsync(setup.ChooseExistingGo, DispatcherPriority.Input);
        try { setup.ShowDialog(); }
        finally { GoExtensionActions.Focus(); }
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
                ExtensionSettingsError.Text = "Couldn’t save the Go executable location.";
                AnnounceWorkspaceExtensionUpdate(ExtensionSettingsError);
                return;
            }
            // Retire processes using the old SDK without revoking the folder's approval.
            StopGoSessions();
        }
        string? startedWorkspace = null;
        if (goEnabled && workspaceGoApproval is { } approval && !goServers.ContainsKey(approval.Root))
        {
            StartApprovedWorkspaceGo(approval, go, gopls);
            if (goServers.ContainsKey(approval.Root)) startedWorkspace = approval.Root;
        }
        if (sdkChanged || startedWorkspace is not null) RefreshGoDocuments(sdkChanged ? null : startedWorkspace);
    }

    private void RequestGoForFile(string file)
    {
        if (!goEnabled) return;
        if (ExtensionFolderFor(file) is { } folder)
        {
            if (workspaceGoApproval?.Root != folder) return;
            if (workspaceGoError?.Action == GoWorkspaceAction.Retry) RetryWorkspaceGoSession();
            else if (workspaceGoError?.Action == GoWorkspaceAction.SetUp) OpenToolTab(ExtensionsTab);
            return;
        }
        if (DiscoverGoTools(configuredGoExecutable) is not ({ } go, { } gopls))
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

    private void RetryWorkspaceGoSession()
    {
        if (workspaceGoError?.Action != GoWorkspaceAction.Retry || workspaceGoApproval is not { } approval ||
            goServers.ContainsKey(approval.Root) || !VerifyWorkspaceGoApproval(approval)) return;
        DiscoverAndStartWorkspaceGo(approval);
        RefreshGoDocuments(approval.Root);
    }

    private void StartApprovedWorkspaceGo(GoApproval approval, string go, string gopls, bool automaticWarmup = false)
    {
        if (!VerifyWorkspaceGoApproval(approval)) return;
        try
        {
            var grant = WorkspaceExtensionApprovalPath(approval.Identity, WorkspaceLanguage.Go);
            var server = RegisterGoWorkspace(approval.Root, go, gopls, approval.Identity, () =>
            {
                if (!ReferenceEquals(workspaceGoApproval, approval) || !(approval.Always
                    ? ModeFor(WorkspaceLanguage.Go) == ExtensionMode.AlwaysEnabled
                    : ModeFor(WorkspaceLanguage.Go) == ExtensionMode.FolderApproval && HasWorkspaceExtensionApproval(approval.Root, grant))) return false;
                if (!automaticWarmup || approval.Warmup is not { } evidence || evidence.Check()) return true;
                evidence.Rejected = true;
                return false;
            });
            SetWorkspaceGoError(null);
            _ = WatchApprovedWorkspaceGoAsync(approval.Root, server);
            UpdateWorkspaceGoIdle();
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
        var authorized = approval.Always ? ModeFor(WorkspaceLanguage.Go) == ExtensionMode.AlwaysEnabled
            : ModeFor(WorkspaceLanguage.Go) == ExtensionMode.FolderApproval && saved;
        if (authorized && MsBuildLocalFile.DirectoryIdentity(approval.Root) == approval.Identity) return true;
        workspaceGoApproval = null;
        StopGoWorkspace(approval.Root);
        if (!authorized)
        {
            workspaceGoError = null;
            UpdateWorkspaceGoApproval(approval.Root, saved);
        }
        else SetWorkspaceGoError(new("This folder changed. Reopen it before starting Go."));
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
        RenderWorkspaceExtensions();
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
        if (workspaceGoApproval is { } approval && approval.Root == workspace)
        {
            if (approval.Warmup?.Rejected == true)
            {
                workspaceGoApproval = null;
                SetWorkspaceGoError(null);
            }
            else SetWorkspaceGoError(new("The Go language server stopped. Retry to start it again.", GoWorkspaceAction.Retry));
        }
        RefreshGoDocuments(workspace);
    }

    private void RestoreWorkspaceGo(GoWarmupEvidence? warmup = null, bool documentDemand = false)
    {
        if (!goEnabled || workspaceGoApproval is not null || appliedWorkspaceExtensionRoot is not { } root ||
            appliedWorkspaceExtensionFolder is null || workspaceFolder != appliedWorkspaceExtensionFolder ||
            appliedWorkspaceExtensionIdentity is not { } identity) return;
        var always = ModeFor(WorkspaceLanguage.Go) == ExtensionMode.AlwaysEnabled;
        if (always ? !workspaceHasGo && !documentDemand
            : !workspaceExtensionStates[root].GetValueOrDefault(WorkspaceLanguage.Go)) return;
        if (MsBuildLocalFile.DirectoryIdentity(root) != identity) return;
        var approval = new GoApproval(root, identity, always, always ? warmup : null);
        workspaceGoApproval = approval;
        DiscoverAndStartWorkspaceGo(approval, automaticWarmup: approval.Warmup is not null);
    }

    private void DiscoverAndStartWorkspaceGo(GoApproval approval, bool automaticWarmup = false)
    {
        try
        {
            if (DiscoverGoTools(configuredGoExecutable) is ({ } go, { } gopls))
                StartApprovedWorkspaceGo(approval, go, gopls, automaticWarmup);
            else if (automaticWarmup && approval.Warmup is { } evidence && !evidence.Check()) workspaceGoApproval = null;
            else SetWorkspaceGoError(new("Open the Go row’s menu in View → Extensions to set up the missing tools.", GoWorkspaceAction.SetUp));
        }
        catch (Exception error) when (GoError(error))
        {
            GoWorkspaceExited(approval.Root);
        }
    }

    private void SetWorkspaceGoError(GoWorkspaceProblem? error)
    {
        workspaceGoError = error;
        if (WorkspaceExtensionFlyoutOpen) RenderWorkspaceExtensionError();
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
            approvedIdentity: approvedIdentity, isApproved: isApproved ?? (() => goEnabled), approvalLock: goLaunchPolicyLock);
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
        if (!IsGo(path) || !goEnabled || view.AnalysisDocument is not { } document || pendingAnalysis.ContainsKey(tab)) return;
        var folder = ExtensionFolderFor(path);
        if (folder is not null)
        {
            if (folder != appliedWorkspaceExtensionRoot || appliedWorkspaceExtensionFolder is null || workspaceFolder != appliedWorkspaceExtensionFolder ||
                !WorkspaceAllows(WorkspaceLanguage.Go, path) ||
                !IsLocalExtensionDirectory(Path.GetDirectoryName(path)!)) return;
            if (workspaceGoApproval is null) RestoreWorkspaceGo(documentDemand: true);
            workspaceGoIdle.Stop();
            if (workspaceGoApproval?.Root != folder)
            {
                if (workspaceGoError is { Action: GoWorkspaceAction.None } problem) view.ShowSyntax(null, problem.Message);
                return;
            }
        }
        var oversized = document.Text.Length > TreeSitterSyntax.MaxSourceLength;
        if (oversized) CloseGoFile(path);
        if (!goServers.TryGetValue(GoWorkspaceFor(path), out var server))
        {
            if (folder is null) view.SetGoSetup("Go · Enable or set up…");
            else if (workspaceGoError is { } problem)
            {
                view.ShowSyntax(null, problem.Message);
                view.SetGoSetup(problem.Action switch
                {
                    GoWorkspaceAction.Retry => "Go · Retry",
                    GoWorkspaceAction.SetUp => "Go · Set up…",
                    _ => null
                });
            }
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
        if (workspace == appliedWorkspaceExtensionRoot) workspaceGoIdle.Stop();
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
