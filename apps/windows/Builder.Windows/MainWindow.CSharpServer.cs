using System.IO;
using System.Windows.Threading;
using Builder.Windows.Extensions;

namespace Builder.Windows;

public partial class MainWindow
{
    private CSharpLanguageServer? csharpServer;
    private volatile CSharpFolderGrant? csharpGrant;
    private readonly DispatcherTimer csharpIdle = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
    private string? csharpServerProblem;
    private bool csharpManuallyUnloaded;
    private sealed class CSharpFolderGrant
    {
        public volatile bool WarmupRejected;
    }

    private static bool MatchesCSharpWorkspace(string path) => IsCSharp(path) ||
        Path.GetExtension(path).ToLowerInvariant() is ".csproj" or ".sln" or ".slnx";

    private string? CSharpFolderFor(string path) => appliedWorkspaceExtensionRoot is { } root &&
        appliedWorkspaceExtensionFolder is { } folder && workspaceFolder == folder &&
        IsInExtensionFolder(root, path) && IsLocalExtensionDirectory(Path.GetDirectoryName(path)!) ? root : null;

    private void InitializeCSharpServer()
    {
        csharpIdle.Tick += (_, _) =>
        {
            csharpIdle.Stop();
            if (CSharpIsIdle()) ReleaseCSharpProject();
        };
    }

    private bool CSharpIsIdle() => csharpServer is not null && appliedWorkspaceExtensionRoot is { } root &&
        appliedWorkspaceExtensionFolder is { WatchersReady: true } folder && workspaceFolder == folder &&
        workspaceExtensionScanStatus == ExtensionScanStatus.Complete && workspaceExtensionRevision == folder.InventoryRevision &&
        !workspaceExtensionMatches.ContainsKey(WorkspaceLanguage.CSharp) &&
        !fileTabs.Any(entry => IsCSharp(entry.Key) && IsInExtensionFolder(root, entry.Key) &&
            (entry.Value.Content is FileDocumentView { AnalysisDocument: not null } || pendingFiles.ContainsKey(entry.Value)));

    private void UpdateCSharpIdle()
    {
        if (CSharpIsIdle()) csharpIdle.Start();
        else csharpIdle.Stop();
    }

    private bool CSharpProjectAllowed(string root) => appliedWorkspaceExtensionIdentity is { } id &&
        MsBuildLocalFile.DirectoryIdentity(root) == id && (ModeFor(WorkspaceLanguage.CSharp) switch
        {
            ExtensionMode.AlwaysEnabled => true,
            ExtensionMode.FolderApproval => HasWorkspaceExtensionApproval(root, WorkspaceLanguage.CSharp),
            _ => false
        });

    private void RestoreCSharpFolder(bool useInventory = false, bool documentDemand = false, bool retry = false, bool autoProject = true)
    {
        if (csharpServer is not null || csharpManuallyUnloaded || !csharpEnabled ||
            appliedWorkspaceExtensionRoot is not { } root || appliedWorkspaceExtensionFolder is not { } folder ||
            workspaceFolder != folder || appliedWorkspaceExtensionIdentity is not { } identity) return;
        var mode = ModeFor(WorkspaceLanguage.CSharp);
        var approval = WorkspaceExtensionApprovalPath(identity, WorkspaceLanguage.CSharp);
        if (DurableCSharpMode() != mode || mode == ExtensionMode.FolderApproval && !HasWorkspaceExtensionApproval(root, approval)) return;
        var currentInventory = workspaceExtensionRevision == folder.InventoryRevision;
        var evidence = mode == ExtensionMode.AlwaysEnabled && !documentDemand
            ? folder.Children.Select(node => node.Entry).FirstOrDefault(entry => entry is { IsFolder: false } &&
                MatchesCSharpWorkspace(entry.Path) && IsRegularExtensionFile(entry.Path))?.Path : null;
        if (mode == ExtensionMode.AlwaysEnabled && !documentDemand)
        {
            if (useInventory && currentInventory)
                evidence ??= workspaceExtensionMatches.GetValueOrDefault(WorkspaceLanguage.CSharp)?.FirstPath;
            if (evidence is null) return;
        }
        if (MsBuildLocalFile.DirectoryIdentity(root) != identity) return;
        if (roslynExecutable is not { } executable || !string.Equals(executable, RoslynToolchain.Discover(csharpSettingsDirectory), StringComparison.OrdinalIgnoreCase))
        {
            csharpServerProblem = "C#/.NET: Open View → Extensions → Set up C#/.NET to install Roslyn.";
            return;
        }
        if (!retry && csharpServerProblem is not null && csharpServerFailed) return;
        csharpServerFailed = false;
        csharpServerProblem = null;
        var grant = new CSharpFolderGrant();
        var revision = folder.InventoryRevision;
        bool Authorized() => ReferenceEquals(csharpGrant, grant) && DurableCSharpMode() == mode &&
            (mode != ExtensionMode.FolderApproval || HasWorkspaceExtensionApproval(root, approval));
        var server = new CSharpLanguageServer(executable, root, identity, () =>
        {
            if (!Authorized()) return false;
            if (mode != ExtensionMode.AlwaysEnabled || documentDemand || evidence is not null &&
                MatchesWarmupEvidence(folder, evidence, revision)) return true;
            grant.WarmupRejected = true;
            return false;
        }, goLaunchPolicyLock, Authorized, LockExtensionModeStore);
        csharpGrant = grant;
        csharpServer = server;
        server.SemanticTokensRefreshRequested += () => _ = Dispatcher.InvokeAsync(() =>
        {
            if (ReferenceEquals(server, csharpServer)) RefreshCSharpServerDocuments(preserveAnnotations: true);
        }, DispatcherPriority.Background);
        _ = ObserveCSharpServerAsync(server, grant);
        RefreshCSharpProjectCommands();
        UpdateCSharpIdle();
        if (autoProject) TryLoadDefaultCSharpProject(server);
    }

    private static bool MatchesWarmupEvidence(ExplorerFolder folder, string path, long scanRevision)
    {
        var revision = folder.InventoryRevision;
        return revision >= scanRevision && IsRegularExtensionFile(path) && IsLocalExtensionDirectory(Path.GetDirectoryName(path)!) &&
            revision == folder.InventoryRevision;
    }

    private void TryLoadDefaultCSharpProject(CSharpLanguageServer server)
    {
        if (!csharpAutomaticProjectAttempted && csharpProjectLoad is null && csharpProjectPath is null &&
            appliedWorkspaceExtensionFolder is { } folder && (csharpSelectedProject ?? PickDefaultCSharpProject(folder)) is { } entry)
        {
            csharpAutomaticProjectAttempted = true;
            csharpSelectedProject = entry;
            _ = LoadRoslynProjectAsync(server, entry, explicitLoad: false);
        }
    }

    private bool csharpAutomaticProjectAttempted;

    private static string? PickDefaultCSharpProject(ExplorerFolder folder)
    {
        var candidates = folder.Children.Select(node => node.Entry).Where(entry => entry is { IsFolder: false })
            .Select(entry => entry!.Path).Where(IsRegularExtensionFile).ToArray();
        var solutions = candidates.Where(path => Path.GetExtension(path).ToLowerInvariant() is ".sln" or ".slnx").Take(2).ToArray();
        if (solutions.Length == 1) return solutions[0];
        if (solutions.Length != 0) return null;
        var projects = candidates.Where(path => Path.GetExtension(path).Equals(".csproj", StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return projects.Length == 1 ? projects[0] : null;
    }

    private bool csharpServerFailed;

    private async Task ObserveCSharpServerAsync(CSharpLanguageServer server, CSharpFolderGrant grant)
    {
        try { await server.RunApprovedSessionAsync(); }
        catch (Exception error) when (GoError(error)) { System.Diagnostics.Debug.WriteLine(error); }
        if (!ReferenceEquals(csharpServer, server)) return;
        ReleaseCSharpProject(preserveSelection: true);
        if (grant.WarmupRejected)
        {
            csharpServerProblem = null;
            RefreshCSharpServerDocuments();
            return;
        }
        csharpServerFailed = true;
        csharpServerProblem = "C#/.NET: The Roslyn server stopped. Retry from the C#/.NET menu in View → Extensions.";
        ShowCSharpResult("C# Project", csharpServerProblem, []);
        RenderWorkspaceExtensions();
        RefreshCSharpServerDocuments();
    }

    private void ReconcileCSharpFolder()
    {
        RefreshExternalExtensionModes(onlyCSharp: true);
        if (appliedWorkspaceExtensionRoot is not { } root || appliedWorkspaceExtensionIdentity is not { } identity ||
            workspaceFolder != appliedWorkspaceExtensionFolder) return;
        var valid = MsBuildLocalFile.DirectoryIdentity(root) == identity;
        var approved = valid && HasWorkspaceExtensionApproval(root, WorkspaceLanguage.CSharp);
        var states = workspaceExtensionStates[root];
        var changed = states.GetValueOrDefault(WorkspaceLanguage.CSharp) != approved;
        if (changed) states[WorkspaceLanguage.CSharp] = approved;
        var mode = ModeFor(WorkspaceLanguage.CSharp);
        var retired = csharpGrant is not null && (!valid || DurableCSharpMode() != mode || mode == ExtensionMode.Disabled ||
            mode == ExtensionMode.FolderApproval && !approved);
        if (retired) ResetCSharpFolder();
        if (changed && approved && mode == ExtensionMode.FolderApproval) RestoreCSharpFolder();
        if (changed || retired || !valid && csharpServerProblem is not null)
        {
            if (!valid || !approved && mode == ExtensionMode.FolderApproval) csharpServerProblem = null;
            RefreshCSharpServerDocuments();
            RenderWorkspaceExtensions();
        }
    }

    private void RefreshCSharpServerDocuments(bool preserveAnnotations = false)
    {
        if (appliedWorkspaceExtensionRoot is { } root)
            RefreshWorkspaceExtensionDocuments(workspaceLanguages.Single(entry => entry.Language == WorkspaceLanguage.CSharp), root,
                preserveCSharpAnnotations: preserveAnnotations);
    }

    private void ResetCSharpFolder()
    {
        ReleaseCSharpProject();
        csharpServerProblem = null;
        csharpServerFailed = false;
        csharpManuallyUnloaded = false;
        csharpAutomaticProjectAttempted = false;
        ShowCSharpResult("C# Project", null, []);
    }

    private async void CloseCSharpFile(string path)
    {
        if (csharpServer is not { } server || !IsCSharp(path) || CSharpFolderFor(path) is null) return;
        try { await server.CloseAsync(path); }
        catch (Exception error) when (GoError(error)) { System.Diagnostics.Debug.WriteLine(error); }
    }

    private void RetryCSharpServer(object sender, System.Windows.RoutedEventArgs e)
    {
        csharpManuallyUnloaded = false;
        RestoreCSharpFolder(useInventory: true, retry: true);
        RefreshCSharpServerDocuments();
        RenderWorkspaceExtensions();
    }
}
