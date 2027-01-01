using System.IO;
using System.Windows.Threading;
using Builder.Extensions.Api;
using Builder.Extensions.Files;
using Builder.Windows.Extensions;

namespace Builder.Windows;

public partial class MainWindow
{
    private ILanguageServer? projectServer;
    private volatile ProjectServerGrant? projectServerGrant;
    // Notices a grant, mode or folder that changed outside this window.
    private readonly DispatcherTimer projectFolderMonitor = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer projectServerIdle = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
    private string? projectServerProblem;
    private bool projectManuallyUnloaded;
    private sealed class ProjectServerGrant
    {
        public volatile bool WarmupRejected;
    }

    private string? ProjectServerFolderFor(string path) => appliedWorkspaceExtensionRoot is { } root &&
        appliedWorkspaceExtensionFolder is { } folder && workspaceFolder == folder &&
        IsInExtensionFolder(root, path) && IsLocalExtensionDirectory(Path.GetDirectoryName(path)!) ? root : null;

    private void InitializeProjectServer()
    {
        projectServerIdle.Tick += (_, _) =>
        {
            projectServerIdle.Stop();
            if (ProjectServerIsIdle()) ReleaseProject();
        };
    }

    private bool ProjectServerIsIdle() => projectServer is not null && appliedWorkspaceExtensionRoot is { } root &&
        appliedWorkspaceExtensionFolder is { WatchersReady: true } folder && workspaceFolder == folder &&
        workspaceExtensionScanStatus == ExtensionScanStatus.Complete && workspaceExtensionRevision == folder.InventoryRevision &&
        !workspaceExtensionMatches.ContainsKey(projectLanguage) &&
        !fileTabs.Any(entry => projectExtension.Supports(entry.Key) && IsInExtensionFolder(root, entry.Key) &&
            (entry.Value.Content is FileDocumentView { AnalysisDocument: not null } || pendingFiles.ContainsKey(entry.Value)));

    private void UpdateProjectServerIdle()
    {
        if (ProjectServerIsIdle()) projectServerIdle.Start();
        else projectServerIdle.Stop();
    }

    private bool ProjectAllowed(string root) => appliedWorkspaceExtensionIdentity is { } id &&
        LocalFile.DirectoryIdentity(root) == id && (ModeFor(projectLanguage) switch
        {
            ExtensionMode.AlwaysEnabled => true,
            ExtensionMode.FolderApproval => HasWorkspaceExtensionApproval(root, projectLanguage),
            _ => false
        });

    private void RestoreProjectFolder(bool useInventory = false, bool documentDemand = false, bool retry = false, bool autoProject = true)
    {
        if (projectServer is not null || projectManuallyUnloaded || !projectServerEnabled ||
            appliedWorkspaceExtensionRoot is not { } root || appliedWorkspaceExtensionFolder is not { } folder ||
            workspaceFolder != folder || appliedWorkspaceExtensionIdentity is not { } identity) return;
        var mode = ModeFor(projectLanguage);
        var approval = WorkspaceExtensionApprovalPath(identity, projectLanguage);
        if (DurableProjectServerMode() != mode || mode == ExtensionMode.FolderApproval && !HasApprovalFile(root, approval)) return;
        var currentInventory = workspaceExtensionRevision == folder.InventoryRevision;
        var evidence = mode == ExtensionMode.AlwaysEnabled && !documentDemand
            ? folder.Children.Select(node => node.Entry).FirstOrDefault(entry => entry is { IsFolder: false } &&
                projectExtension.MatchesFolder(entry.Path) && IsRegularExtensionFile(entry.Path))?.Path : null;
        if (mode == ExtensionMode.AlwaysEnabled && !documentDemand)
        {
            if (useInventory && currentInventory)
                evidence ??= workspaceExtensionMatches.GetValueOrDefault(projectLanguage)?.FirstPath;
            if (evidence is null) return;
        }
        if (LocalFile.DirectoryIdentity(root) != identity) return;
        if (projectServerExecutable is not { } executable || !string.Equals(executable, projectExtension.Tool.Discover(projectServerSettings),
                StringComparison.OrdinalIgnoreCase))
        {
            projectServerProblem = $"{projectExtension.Name}: Open View → Extensions → " +
                $"Set up {projectExtension.Name} to install {projectExtension.Tool.Name}.";
            return;
        }
        if (!retry && projectServerProblem is not null && projectServerFailed) return;
        projectServerFailed = false;
        projectServerProblem = null;
        var grant = new ProjectServerGrant();
        var revision = folder.InventoryRevision;
        bool Authorized() => ReferenceEquals(projectServerGrant, grant) && DurableProjectServerMode() == mode &&
            (mode != ExtensionMode.FolderApproval || HasApprovalFile(root, approval));
        var server = LanguageServerHost.Create(projectExtension, executable, root, identity, () =>
        {
            if (!Authorized()) return false;
            if (mode != ExtensionMode.AlwaysEnabled || documentDemand || evidence is not null &&
                MatchesWarmupEvidence(folder, evidence, revision)) return true;
            grant.WarmupRejected = true;
            return false;
        }, launchPolicyLock, Authorized, LockExtensionModeStore);
        projectServerGrant = grant;
        projectServer = server;
        server.SemanticTokensRefreshRequested += () => _ = Dispatcher.InvokeAsync(() =>
        {
            if (ReferenceEquals(server, projectServer)) RefreshProjectServerDocuments(preserveAnnotations: true);
        }, DispatcherPriority.Background);
        _ = ObserveProjectServerAsync(server, grant);
        RefreshProjectCommands();
        UpdateProjectServerIdle();
        if (autoProject) TryLoadDefaultProject(server);
    }

    private static bool MatchesWarmupEvidence(ExplorerFolder folder, string path, long scanRevision)
    {
        var revision = folder.InventoryRevision;
        return revision >= scanRevision && IsRegularExtensionFile(path) && IsLocalExtensionDirectory(Path.GetDirectoryName(path)!) &&
            revision == folder.InventoryRevision;
    }

    private void TryLoadDefaultProject(ILanguageServer server)
    {
        if (!automaticProjectAttempted && projectLoad is null && projectPath is null &&
            appliedWorkspaceExtensionFolder is { } folder && (selectedProject ?? PickDefaultProject(folder)) is { } entry)
        {
            automaticProjectAttempted = true;
            selectedProject = entry;
            _ = LoadProjectAsync(server, entry, explicitLoad: false);
        }
    }

    private bool automaticProjectAttempted;

    private static string? PickDefaultProject(ExplorerFolder folder)
    {
        var candidates = folder.Children.Select(node => node.Entry).Where(entry => entry is { IsFolder: false })
            .Select(entry => entry!.Path).Where(IsRegularExtensionFile).ToArray();
        return projectExtension.PickDefaultProject(candidates);
    }

    private bool projectServerFailed;

    private async Task ObserveProjectServerAsync(ILanguageServer server, ProjectServerGrant grant)
    {
        try { await server.RunApprovedSessionAsync(); }
        catch (Exception error) when (ServerError(error)) { System.Diagnostics.Debug.WriteLine(error); }
        if (!ReferenceEquals(projectServer, server)) return;
        ReleaseProject(preserveSelection: true);
        if (grant.WarmupRejected)
        {
            projectServerProblem = null;
            RefreshProjectServerDocuments();
            return;
        }
        projectServerFailed = true;
        projectServerProblem = $"{projectExtension.Name}: The {projectExtension.Tool.Name} server stopped. " +
            $"Retry from the {projectExtension.Name} menu in View → Extensions.";
        ShowProjectResult(ProjectTitle, projectServerProblem, []);
        RenderWorkspaceExtensions();
        RefreshProjectServerDocuments();
    }

    private void ReconcileProjectFolder()
    {
        RefreshExternalExtensionModes(onlyProjectServer: true);
        if (appliedWorkspaceExtensionRoot is not { } root || appliedWorkspaceExtensionIdentity is not { } identity ||
            workspaceFolder != appliedWorkspaceExtensionFolder) return;
        var valid = LocalFile.DirectoryIdentity(root) == identity;
        var approved = valid && HasWorkspaceExtensionApproval(root, projectLanguage);
        var states = workspaceExtensionStates[root];
        var changed = states.GetValueOrDefault(projectLanguage) != approved;
        if (changed) states[projectLanguage] = approved;
        var mode = ModeFor(projectLanguage);
        var retired = projectServerGrant is not null && (!valid || DurableProjectServerMode() != mode || mode == ExtensionMode.Disabled ||
            mode == ExtensionMode.FolderApproval && !approved);
        if (retired) ResetProjectFolder();
        if (changed && approved && mode == ExtensionMode.FolderApproval) RestoreProjectFolder();
        if (changed || retired || !valid && projectServerProblem is not null)
        {
            if (!valid || !approved && mode == ExtensionMode.FolderApproval) projectServerProblem = null;
            RefreshProjectServerDocuments();
            RenderWorkspaceExtensions();
        }
    }

    private void RefreshProjectServerDocuments(bool preserveAnnotations = false)
    {
        if (appliedWorkspaceExtensionRoot is { } root)
            RefreshWorkspaceExtensionDocuments(workspaceLanguages.Single(entry => entry.Language == projectLanguage), root,
                preserveProjectAnnotations: preserveAnnotations);
    }

    private void ResetProjectFolder()
    {
        ReleaseProject();
        projectServerProblem = null;
        projectServerFailed = false;
        projectManuallyUnloaded = false;
        automaticProjectAttempted = false;
        ShowProjectResult(ProjectTitle, null, []);
    }

    private async void CloseProjectSource(string path)
    {
        if (projectExtension.Supports(path)) codeStructure?.DocumentChanged(path, null);
        if (projectServer is not { } server || !projectExtension.Supports(path) || ProjectServerFolderFor(path) is null) return;
        try { await server.CloseAsync(path); }
        catch (Exception error) when (ServerError(error)) { System.Diagnostics.Debug.WriteLine(error); }
    }

    private void RetryProjectServer(object sender, System.Windows.RoutedEventArgs e)
    {
        projectManuallyUnloaded = false;
        RestoreProjectFolder(useInventory: true, retry: true);
        RefreshProjectServerDocuments();
        RenderWorkspaceExtensions();
    }
}
