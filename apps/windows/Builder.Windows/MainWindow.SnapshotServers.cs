using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Builder.Core;
using Builder.Extensions.Api;
using Builder.Extensions.Files;
using Builder.Extensions.Lsp;
using Builder.Windows.Extensions;

namespace Builder.Windows;

// Runs every extension whose language server analyzes unsaved snapshots. Nothing here knows a language:
// each extension says what it serves, what its tool is and what the user should know.
public partial class MainWindow
{
    private readonly SnapshotLanguage[] snapshotLanguages =
        [.. BuiltInExtensions.SnapshotServers.Select(extension => new SnapshotLanguage(extension))];
    private readonly DispatcherTimer snapshotPolicyMonitor = new(DispatcherPriority.Background)
        { Interval = TimeSpan.FromSeconds(1) };
    private CancellationTokenSource? snapshotDefinition;
    private string snapshotSettings = "";
    private readonly object launchPolicyLock = new();
    // Gives a folder a moment to gain another matching file before its unused server stops.
    private readonly DispatcherTimer snapshotIdle = new(DispatcherPriority.Background)
        { Interval = TimeSpan.FromSeconds(2) };
    private long snapshotPresenceRevision = -1;

    // One extension's sessions and the controls made for it.
    private sealed class SnapshotLanguage(ISnapshotLanguageExtension extension)
    {
        public ISnapshotLanguageExtension Extension { get; } = extension;
        public string Id => Extension.Id;
        public string Name => Extension.Name;
        public Dictionary<string, SnapshotSession> Standalone { get; } = new(StringComparer.Ordinal);
        public SnapshotSession? Workspace;
        public SnapshotProblem? WorkspaceProblem;
        public bool SetupOpen;
        public bool Repairing;
        // A scan that stopped early can't say a folder lacks a match, so this records a full search.
        public bool AbsenceVerified;
        // Sessions' processes and held files that may not have been released yet.
        public List<Task> Releases { get; } = [];
        public MenuItem? DefinitionItem;
        public Button Retry = null!;
    }

    private sealed record SnapshotScope(string Root, LocalFile.Identity Identity, ExtensionMode Mode,
        string? File = null);
    private sealed record SnapshotProblem(string Message, bool Setup = false, bool OfferStandalone = false);
    private sealed class SnapshotSession(SnapshotLanguage language, SnapshotScope scope, string scratch,
        string? evidence)
    {
        public SnapshotLanguage Language { get; } = language;
        public SnapshotScope Scope { get; } = scope;
        public string Scratch { get; } = scratch;
        public string? Evidence { get; } = evidence;
        public bool Revoked; // Read and written under launchPolicyLock.
        public ISnapshotLanguageServer? Server;
        public Task Ready = Task.CompletedTask;
        public SnapshotProblem? Problem;
        public CancellationTokenSource Lifetime { get; } = new();
        // UI-thread only. Bind the editor spelling to its wire path for the lifetime
        // of the overlay, including close after the file has moved or disappeared.
        public Dictionary<string, string> OverlayPaths { get; } = new(StringComparer.Ordinal);
        // The snapshot last sent for each wire path, and where it came from.
        public Dictionary<string, (IExtensionDocument Snapshot, TextDocument Document, TabItem Tab,
            string Path)> Shown { get; } = new(StringComparer.Ordinal);
        // What the server has said on its own, which can arrive before the answer it revises is shown.
        public Dictionary<IExtensionDocument, SourceAnalysis> Revised { get; } = [];
    }

    internal Func<bool>? ConfirmAlwaysEnabledSnapshotServer { get; set; }
    internal Func<bool>? ConfirmStandaloneFile { get; set; }
    internal Action? AfterSnapshotWorkspaceLaunch { get; set; }

    private SnapshotLanguage? SnapshotLanguageNamed(string id) =>
        snapshotLanguages.FirstOrDefault(language => language.Id == id);

    private SnapshotLanguage? SnapshotLanguageFor(string path) =>
        snapshotLanguages.FirstOrDefault(language => language.Extension.Supports(path));

    private void InitializeSnapshotServers(string settingsDirectory)
    {
        snapshotSettings = settingsDirectory;
        snapshotPolicyMonitor.Tick += (_, _) => ReconcileSnapshotPolicy();
        projectFolderMonitor.Tick += (_, _) => ReconcileSnapshotApprovals();
        snapshotIdle.Tick += (_, _) =>
        {
            snapshotIdle.Stop();
            // Retire the session, not the user's saved permission. A matching file starts it again.
            foreach (var language in snapshotLanguages)
                if (IsSnapshotFolderUnused(language)) ResetSnapshotWorkspace(language);
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.F12 || e.KeyboardDevice.Modifiers != ModifierKeys.None ||
                !snapshotLanguages.Any(language => language.DefinitionItem is { IsEnabled: true })) return;
            e.Handled = true;
            if (!e.IsRepeat) _ = JumpToSnapshotDefinitionAsync();
        };
    }

    // The Code menu item and the folder menu's retry button. Returns the icon the latter menu shares.
    private FrameworkElement AddSnapshotLanguageControls(SnapshotLanguage language)
    {
        if (language.Extension.ProvidesDefinitions)
        {
            var definition = language.DefinitionItem = new MenuItem
            {
                Header = $"Go to {language.Name} Definition", InputGestureText = "F12", IsEnabled = false,
            };
            AutomationProperties.SetAutomationId(definition, $"GoTo{language.Id}DefinitionItem");
            definition.Click += async (_, _) => await JumpToSnapshotDefinitionAsync();
            ((ItemsControl)ShowProjectDiagnosticsItem.Parent).Items.Add(definition);
            RegisterName($"GoTo{language.Id}DefinitionItem", definition);
        }

        var retry = language.Retry = new Button
            { Margin = new Thickness(3, 0, 3, 6), Visibility = Visibility.Collapsed };
        DockPanel.SetDock(retry, Dock.Bottom);
        AutomationProperties.SetAutomationId(retry, $"RetryWorkspace{language.Id}");
        retry.Click += (_, _) => RetryWorkspaceSnapshotClick(language);
        // Docked above the error text, in the order the extensions are listed.
        var panel = (Panel)WorkspaceExtensionError.Parent;
        panel.Children.Insert(panel.Children.IndexOf(WorkspaceExtensionError), retry);
        RegisterName($"RetryWorkspace{language.Id}", retry);

        return AddSnapshotPageRow(language);
    }

    private SnapshotScope? SnapshotWorkspaceScope(SnapshotLanguage language) =>
        appliedWorkspaceExtensionFolder is not null && appliedWorkspaceExtensionFolder == workspaceFolder &&
        appliedWorkspaceExtensionRoot is { } root && appliedWorkspaceExtensionIdentity is { } id
            ? new(root, id, ModeFor(language.Id)) : null;

    private bool DurableSnapshotAllowed(SnapshotLanguage language, SnapshotScope scope) =>
        scope.Mode != ExtensionMode.Disabled && DurableExtensionMode(language.Id) == scope.Mode &&
        LocalFile.DirectoryIdentity(scope.Root) == scope.Identity &&
        (scope.File is not null || scope.Mode == ExtensionMode.AlwaysEnabled ||
         HasApprovalFile(scope.Root, WorkspaceExtensionApprovalPath(scope.Identity, language.Id)));

    private bool DurableSnapshotAllowed(SnapshotSession session) =>
        DurableSnapshotAllowed(session.Language, session.Scope);

    private bool ActiveSnapshotWorkspaceContains(string path) => appliedWorkspaceExtensionFolder is not null &&
        appliedWorkspaceExtensionRoot is { } root && IsInExtensionFolder(root, path);

    // Standalone sessions are filed under their file, or the folder they serve.
    private static string StandaloneKey(SnapshotLanguage language, string path) =>
        language.Extension.StandaloneRoot(path) ?? path;

    private SnapshotSession? SnapshotSessionFor(SnapshotLanguage language, string path) =>
        language.Standalone.GetValueOrDefault(StandaloneKey(language, path)) ??
        (ActiveSnapshotWorkspaceContains(path) ? language.Workspace : null);

    private bool CanStartStandalone(SnapshotLanguage language, string path) =>
        !ActiveSnapshotWorkspaceContains(path) || language.Workspace?.Problem?.OfferStandalone == true;

    internal ISnapshotLanguageServer? SnapshotServerFor(string path) =>
        SnapshotLanguageFor(path) is { } language &&
        SnapshotSessionFor(language, path) is { Problem: null, Server: { } server } session &&
        session.Scope.Mode == ModeFor(language.Id) && DurableSnapshotAllowed(session) &&
        IsLocalExtensionDirectory(Path.GetDirectoryName(path)!) &&
        !server.Completion.IsCompleted ? server : null;

    private static bool SnapshotEvidenceIsCurrent(SnapshotLanguage language, SnapshotScope scope, string path) =>
        language.Extension.MatchesFolder(path) && IsInExtensionFolder(scope.Root, path) &&
        IsRegularExtensionFile(path) && IsLocalExtensionDirectory(Path.GetDirectoryName(path)!);

    private void RestoreSnapshotFolders()
    {
        foreach (var language in snapshotLanguages) RestoreSnapshotFolder(language);
    }

    private void RestoreSnapshotFolder(SnapshotLanguage language, string? firstMatch = null)
    {
        if (language.Repairing || language.Workspace is not null ||
            SnapshotWorkspaceScope(language) is not { } scope ||
            !DurableSnapshotAllowed(language, scope)) return;
        string? evidence = null;
        if (scope.Mode == ExtensionMode.AlwaysEnabled)
        {
            bool Current(string path) => SnapshotEvidenceIsCurrent(language, scope, path);
            evidence = firstMatch is not null && Current(firstMatch) ? firstMatch :
                appliedWorkspaceExtensionFolder?.Children.Select(node => node.Entry).FirstOrDefault(entry =>
                    entry is { IsFolder: false } && Current(entry.Path))?.Path;
            if (evidence is null && workspaceExtensionRevision == appliedWorkspaceExtensionFolder?.InventoryRevision)
                evidence = workspaceExtensionMatches.GetValueOrDefault(language.Id)?.FirstPath;
            if (evidence is null || !Current(evidence)) return;
        }
        language.WorkspaceProblem = null;
        var session = language.Workspace = CreateSnapshotSession(language, scope, evidence);
        session.Ready = RunSnapshotSessionAsync(session);
        snapshotPolicyMonitor.Start();
    }

    private static bool OwnsSnapshotSession(SnapshotSession session) => session.Scope.File is { } path
        ? session.Language.Standalone.GetValueOrDefault(StandaloneKey(session.Language, path)) == session
        : session.Language.Workspace == session;

    private SnapshotSession CreateSnapshotSession(SnapshotLanguage language, SnapshotScope scope,
        string? evidence = null) => new(language, scope, Path.Combine(snapshotSettings,
            $"{language.Extension.ModeKey}-sessions", Guid.NewGuid().ToString("N")), evidence);

    private async Task RunSnapshotSessionAsync(SnapshotSession session)
    {
        var token = session.Lifetime.Token;
        var scope = session.Scope;
        var language = session.Language;
        var extension = language.Extension;
        // A file analyzed by itself gets a stand-in; a folder, approved or standalone, is read in place.
        var alone = scope.File is { } opened && extension.StandaloneRoot(opened) is null;
        var staged = alone ? Path.Combine(session.Scratch, extension.StagedFileName) : null;
        IDisposable? rootPins = null;
        IDisposable? scratchPins = null;
        IVerifiedServerTool? tool = null;
        ISnapshotServerPlan? plan = null;
        try
        {
            // Prepare off the dispatcher and outside the final launch transaction. Retain the
            // verified tool and pinned directories until Windows has finished with the process.
            var scratch = session.Scratch;
            var start = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                rootPins = LocalFile.PinDirectoryPath(scope.Root, scope.Identity);
                plan = alone
                    ? extension.PlanFile(scope.File!, staged!) : extension.PlanFolder(scope.Root, token);
                if (!extension.Tool.IsSupported) return null;
                try { tool = extension.Tool.Open(snapshotSettings, token); }
                catch (Exception error) when (IsFileError(error)) { return null; }
                if (!alone && IsInExtensionFolder(scope.Root, scratch))
                    throw new IOException("Open a project folder that does not contain Builder’s settings.");
                var parent = Path.GetDirectoryName(scratch)!;
                var unverified = $"The {language.Name} session directory could not be verified.";
                Directory.CreateDirectory(parent);
                if (LocalFile.DirectoryIdentity(parent) is not { } parentIdentity) throw new IOException(unverified);
                using var parentPins = LocalFile.PinDirectoryPath(parent, parentIdentity);
                using var account = WindowsIdentity.GetCurrent();
                var user = account.User ?? throw new IOException("The Windows user is unavailable.");
                var acl = new DirectorySecurity();
                acl.SetOwner(user);
                acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                acl.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None,
                    AccessControlType.Allow));
                new DirectoryInfo(scratch).Create(acl);
                if (LocalFile.DirectoryIdentity(scratch) is not { } id) throw new IOException(unverified);
                scratchPins = LocalFile.PinDirectoryPath(scratch, id);
                if (staged is not null)
                {
                    using var synthetic = new FileStream(staged, FileMode.CreateNew);
                }
                var info = tool.CreateStartInfo(scratch);
                plan.Configure(info);
                return info;
            }, token);
            if (token.IsCancellationRequested || !OwnsSnapshotSession(session) || !DurableSnapshotAllowed(session))
                return;
            if (start is null)
            {
                var wanted = extension.Tool is IGuidedServerTool
                    ? $"the {language.Name} tools" : $"the verified {extension.Tool.Name} download";
                SetSnapshotProblem(session, new($"Set up {wanted} to use {language.Name} editing features.",
                    Setup: true));
                return;
            }
            var server = session.Server = plan!.CreateServer((notification, request) =>
                LaunchSnapshotServer(session, start, notification, request, token));
            server.AnalysisChanged += (document, analysis) =>
                _ = Dispatcher.InvokeAsync(() => ReviseSnapshot(session, document, analysis));
            await server.WarmupAsync(token);
            if (!token.IsCancellationRequested && OwnsSnapshotSession(session) && DurableSnapshotAllowed(session))
            {
                _ = ObserveSnapshotExitAsync(session, server);
                UpdateSnapshotIdle();
            }
            else server.Stop();
        }
        catch (ExtensionRejectedException error)
        {
            session.Server?.Stop();
            if (!token.IsCancellationRequested && OwnsSnapshotSession(session) && DurableSnapshotAllowed(session))
                SetSnapshotProblem(session, new(error.Message, OfferStandalone: true));
        }
        catch (Exception error) when (ServerError(error))
        {
            session.Server?.Stop();
            // The match that started this folder went away first, so there is nothing to report.
            if (session.Evidence is { } evidence && OwnsSnapshotSession(session) &&
                !SnapshotEvidenceIsCurrent(language, scope, evidence))
                ResetSnapshotWorkspace(language);
            else if (!token.IsCancellationRequested && OwnsSnapshotSession(session) && DurableSnapshotAllowed(session))
                SetSnapshotProblem(session, new($"The {language.Name} language server could not start. " +
                    $"Retry {language.Name} or check its setup."));
        }
        finally
        {
            // A task owns these handles once launch begins; Ready must not wait for process exit.
            string[] files = [.. plan?.SessionFiles.Select(name => Path.Combine(session.Scratch, name)) ?? [],
                .. staged is null ? Array.Empty<string>() : [staged]];
            language.Releases.RemoveAll(release => release.IsCompleted);
            language.Releases.Add(ReleaseSnapshotProcessAsync(session.Server?.Completion, tool, rootPins,
                scratchPins, files, session.Scratch));
        }
    }

    private ILspClientTransport LaunchSnapshotServer(SnapshotSession session, ProcessStartInfo start,
        Action<string, JsonElement> notification,
        Func<string, JsonElement, (bool Supported, object? Result)> request, CancellationToken token)
    {
        WindowsLspTransport transport;
        lock (launchPolicyLock)
        {
            using var transaction = LockExtensionModeStore();
            token.ThrowIfCancellationRequested();
            if (session.Revoked || !DurableSnapshotAllowed(session) ||
                session.Scope.File is null && (session.Language.Workspace != session ||
                    appliedWorkspaceExtensionFolder is null || appliedWorkspaceExtensionFolder != workspaceFolder) ||
                session.Evidence is { } evidence &&
                    !SnapshotEvidenceIsCurrent(session.Language, session.Scope, evidence))
                throw new OperationCanceledException(
                    $"{session.Language.Name} permission or its matching file changed before startup.");
            transport = new WindowsLspTransport(start, notification, request,
                singleProcess: !session.Language.Extension.AllowsChildProcesses);
        }
        try
        {
            if (session.Scope.File is null) AfterSnapshotWorkspaceLaunch?.Invoke();
            return transport;
        }
        catch { transport.Stop(); transport.Completion.GetAwaiter().GetResult(); throw; }
    }

    private static async Task ReleaseSnapshotProcessAsync(Task? completion, IDisposable? tool, IDisposable? root,
        IDisposable? scratchPins, string[] files, string scratch)
    {
        try { if (completion is not null) await completion.ConfigureAwait(false); }
        finally
        {
            // The folder first: releasing a large verified tool takes a moment.
            root?.Dispose();
            tool?.Dispose();
            // Never recurse into a directory the server may have modified.
            if (scratchPins is not null)
            {
                foreach (var file in files)
                {
                    try { File.Delete(file); }
                    catch (Exception error) when (IsFileError(error)) { }
                }
                scratchPins.Dispose();
                try { Directory.Delete(scratch); }
                catch (Exception error) when (IsFileError(error)) { }
            }
        }
    }

    private async Task ObserveSnapshotExitAsync(SnapshotSession session, ISnapshotLanguageServer server)
    {
        try { await server.Completion; }
        catch (Exception error) when (ServerError(error)) { }
        var name = session.Language.Name;
        if (OwnsSnapshotSession(session) && DurableSnapshotAllowed(session))
            SetSnapshotProblem(session, new($"The {name} language server stopped. Retry {name} to start it again."));
    }

    private void SetSnapshotProblem(SnapshotSession session, SnapshotProblem problem)
    {
        if (session.Problem is not null) return;
        session.Problem = problem;
        var language = session.Language;
        if (session == language.Workspace)
        {
            language.WorkspaceProblem = problem;
            RenderWorkspaceExtensionError();
        }
        foreach (var (path, tab) in fileTabs.ToArray())
        {
            if (!language.Extension.Supports(path) || SnapshotSessionFor(language, path) != session ||
                tab.Content is not FileDocumentView { AnalysisDocument: not null } view) continue;
            CancelAnalysis(tab);
            ShowSnapshotProblem(language, view, problem);
        }
        RefreshSnapshotCommands();
    }

    private void ReconcileSnapshotPolicy()
    {
        foreach (var language in snapshotLanguages)
        {
            if (DurableExtensionMode(language.Id) is { } durable && durable != ModeFor(language.Id))
                RefreshExternalExtensionModes();
            if (language.Workspace is { } session &&
                (SnapshotWorkspaceScope(language) != session.Scope || !DurableSnapshotAllowed(session)))
            {
                ResetSnapshotWorkspace(language);
                if (SnapshotWorkspaceScope(language) is { } scope &&
                    workspaceExtensionStates.TryGetValue(scope.Root, out var states))
                    states[language.Id] = LocalFile.DirectoryIdentity(scope.Root) == scope.Identity &&
                        HasWorkspaceExtensionApproval(scope.Root, language.Id);
                RefreshWorkspaceExtensionDocuments(workspaceLanguages.Single(entry => entry.Language == language.Id));
                RenderWorkspaceExtensions();
            }
            foreach (var (path, active) in language.Standalone.ToArray())
            {
                if (DurableSnapshotAllowed(active)) continue;
                language.Standalone.Remove(path);
                StopSnapshotSession(active);
                foreach (var (open, tab) in fileTabs)
                    if (language.Extension.Supports(open) && StandaloneKey(language, open) == path &&
                        tab.Content is FileDocumentView view) ClearSnapshotView(view);
            }
        }
        RefreshSnapshotCommands();
        StopIdleSnapshotMonitor();
    }

    // Another window can grant or revoke a folder while this one has no session to watch for it.
    private void ReconcileSnapshotApprovals()
    {
        if (appliedWorkspaceExtensionRoot is not { } root) return;
        var changed = false;
        foreach (var language in snapshotLanguages)
        {
            if (language.Workspace is not null) continue;
            var saved = HasWorkspaceExtensionApproval(root, language.Id);
            if (saved == WorkspaceExtensionApproved(language.Id)) continue;
            workspaceExtensionStates[root][language.Id] = saved;
            changed = true;
        }
        if (changed) RenderWorkspaceExtensions();
    }

    private void StopIdleSnapshotMonitor()
    {
        if (snapshotLanguages.All(language => language.Workspace is null && language.Standalone.Count == 0))
            snapshotPolicyMonitor.Stop();
    }

    private void ResetSnapshotWorkspace(SnapshotLanguage language)
    {
        StopRequest(ref snapshotDefinition);
        SnapshotSession? previous;
        lock (launchPolicyLock)
        {
            previous = language.Workspace;
            if (previous is not null) previous.Revoked = true;
            language.Workspace = null;
        }
        language.WorkspaceProblem = null;
        if (previous is not null) StopSnapshotSession(previous);
    }

    private bool IsSnapshotFolderUnused(SnapshotLanguage language) =>
        language.Extension.StopsWhenUnused && language.Workspace is { Server: not null, Problem: null } &&
        appliedWorkspaceExtensionFolder is { } folder && workspaceFolder == folder && folder.WatchersReady &&
        workspaceExtensionRevision == folder.InventoryRevision && language.AbsenceVerified &&
        !workspaceExtensionMatches.ContainsKey(language.Id) &&
        !fileTabs.Any(entry => language.Extension.Supports(entry.Key) &&
            ActiveSnapshotWorkspaceContains(entry.Key) &&
            (entry.Value.Content is FileDocumentView { AnalysisDocument: not null } ||
             pendingFiles.ContainsKey(entry.Value)));

    private void UpdateSnapshotIdle()
    {
        if (snapshotLanguages.Any(IsSnapshotFolderUnused)) snapshotIdle.Start();
        else snapshotIdle.Stop();
        VerifySnapshotAbsence();
    }

    // The scan's limit bounds what the folder's menu counts, not what it takes to stop a server.
    private void VerifySnapshotAbsence()
    {
        if (workspaceExtensionScanStatus != ExtensionScanStatus.Capped ||
            appliedWorkspaceExtensionFolder is not { } folder || workspaceFolder != folder ||
            appliedWorkspaceExtensionRoot is not { } root ||
            appliedWorkspaceExtensionIdentity is not { } identity ||
            workspaceExtensionDiscovery is not { } request) return;
        var revision = workspaceExtensionRevision;
        if (revision < 0 || revision == snapshotPresenceRevision || revision != folder.InventoryRevision)
            return;
        foreach (var language in snapshotLanguages)
        {
            if (!language.Extension.StopsWhenUnused || language.Workspace is not { Server: not null } ||
                language.AbsenceVerified || workspaceExtensionMatches.ContainsKey(language.Id)) continue;
            snapshotPresenceRevision = revision;
            _ = VerifyAsync(language, request.Token);
        }

        // Never infer absence from a read failure or a folder that has changed meanwhile.
        async Task VerifyAsync(SnapshotLanguage language, CancellationToken token)
        {
            var id = language.Id;
            try
            {
                var presence = await Task.Run(() =>
                    ScanWorkspaceExtensionNames(root, token, maxEntries: null, foundMatch: null, only: id), token);
                if (token.IsCancellationRequested || workspaceFolder != folder ||
                    LocalFile.DirectoryIdentity(root) != identity || revision != folder.InventoryRevision) return;
                language.AbsenceVerified = presence.Status == ExtensionScanStatus.Complete &&
                    !presence.Matches.ContainsKey(id);
                UpdateSnapshotIdle();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }

    private void StopSnapshotSessions(SnapshotLanguage language)
    {
        ResetSnapshotWorkspace(language);
        var previous = language.Standalone.Values.ToArray();
        language.Standalone.Clear();
        foreach (var session in previous) StopSnapshotSession(session);
        StopIdleSnapshotMonitor();
    }

    private void StopSnapshotServers()
    {
        foreach (var language in snapshotLanguages) StopSnapshotSessions(language);
    }

    private void StopSnapshotSession(SnapshotSession session)
    {
        lock (launchPolicyLock) session.Revoked = true;
        session.Lifetime.Cancel();
        session.Server?.Stop();
        _ = DisposeSnapshotLifetimeAsync(session);
    }

    private static async Task DisposeSnapshotLifetimeAsync(SnapshotSession session)
    {
        try { await session.Ready.ConfigureAwait(false); }
        finally { session.Lifetime.Dispose(); }
    }

    private async void CloseSnapshotFile(string path, bool closing)
    {
        if (SnapshotLanguageFor(path) is not { } language) return;
        // A folder's session outlasts any one of its files.
        if (closing && StandaloneKey(language, path) == path &&
            language.Standalone.Remove(path, out var standalone))
        {
            StopSnapshotSession(standalone);
            return;
        }
        if (SnapshotSessionFor(language, path) is not { Server: { } server } session) return;
        if (session.Scope.File is null)
        {
            if (!session.OverlayPaths.Remove(path, out var wirePath)) return;
            path = wirePath;
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await server.CloseDocumentAsync(path, timeout.Token); }
        catch (Exception error) when (ServerError(error)) { return; }
        // A server may not analyze two open paths that differ only by case. Try the other one again.
        foreach (var (other, tab) in fileTabs.ToArray())
        {
            if (other == path || !other.Equals(path, StringComparison.OrdinalIgnoreCase) ||
                tab.Content is not FileDocumentView view) continue;
            CancelAnalysis(tab);
            AnalyzeSnapshot(other, tab, view);
        }
    }

    private void ClearSnapshotDocuments()
    {
        foreach (var (path, tab) in fileTabs.ToArray())
        {
            if (SnapshotLanguageFor(path) is null || tab.Content is not FileDocumentView view) continue;
            CancelAnalysis(tab);
            CancelEditAnalysis(tab);
            ClearSnapshotView(view);
        }
        RefreshSnapshotCommands();
    }

    private static void ClearSnapshotView(FileDocumentView view)
    {
        view.SetExtensionAction(null);
        view.Viewport.SetHoverProvider(null);
        view.ShowSourceAnalysis(null);
    }

    private static void ShowSnapshotProblem(SnapshotLanguage language, FileDocumentView view,
        SnapshotProblem problem)
    {
        view.SetExtensionAction(problem.Setup ? $"Set up {language.Name}…" :
            problem.OfferStandalone ? $"Enable {language.Name} for this file…" : $"Retry {language.Name}");
        view.Viewport.SetHoverProvider(null);
        view.ShowSourceAnalysis(null, problem.Message);
    }

    private static async Task<string?> BindOverlayPathAsync(SnapshotSession session, string editorPath,
        TextDocument document, Func<bool> current, CancellationToken cancellation)
    {
        if (session.Scope.File is not null) return editorPath;
        if (session.OverlayPaths.TryGetValue(editorPath, out var existing)) return existing;
        var path = await Task.Run(() => VerifiedSourcePath.ResolveOverlay(editorPath, document, cancellation),
            cancellation);
        if (!current() || path is null || !IsInExtensionFolder(session.Scope.Root, path)) return null;
        if (session.OverlayPaths.TryGetValue(editorPath, out existing)) return existing == path ? existing : null;
        // Two explicitly opened tabs can have separate edits to the same Windows file.
        // Only the owner may update or close its LSP overlay.
        if (session.OverlayPaths.ContainsValue(path)) return null;
        session.OverlayPaths.Add(editorPath, path);
        return path;
    }

    // Paints what a server said about a snapshot after it had answered.
    private void ReviseSnapshot(SnapshotSession session, IExtensionDocument document,
        SourceAnalysis analysis)
    {
        if (!session.Shown.TryGetValue(document.FilePath, out var shown) ||
            !ReferenceEquals(shown.Snapshot, document)) return;
        session.Revised[document] = analysis;
        if (!OwnsSnapshotSession(session) ||
            !DurableSnapshotAllowed(session) || fileTabs.GetValueOrDefault(shown.Path) != shown.Tab ||
            shown.Tab.Content is not FileDocumentView view ||
            !ReferenceEquals(view.AnalysisDocument, shown.Document)) return;
        view.ShowSourceAnalysis(analysis, useScriptColors: session.Language.Extension.UsesScriptColors);
    }

    private async void AnalyzeSnapshot(string path, TabItem tab, FileDocumentView view)
    {
        if (SnapshotLanguageFor(path) is not { } language || !ExtensionEnabled(language.Id) ||
            view.AnalysisDocument is not { } document || pendingAnalysis.ContainsKey(tab)) return;
        if (document.Text.Length > language.Extension.MaxSourceLength)
        {
            CloseSnapshotFile(path, closing: false);
            ClearSnapshotView(view);
            view.ShowSourceAnalysis(null, $"This file exceeds the {language.Name} analysis limit.");
            return;
        }
        if (ActiveSnapshotWorkspaceContains(path)) RestoreSnapshotFolder(language, path);
        var session = SnapshotSessionFor(language, path);
        if (session is null)
        {
            if (CanStartStandalone(language, path))
            {
                var scope = language.Extension.StandaloneRoot(path) is null ? "file" : "folder";
                view.SetExtensionAction($"Enable {language.Name} for this {scope}…");
            }
            return;
        }
        using var request = new CancellationTokenSource();
        pendingAnalysis.Add(tab, request);
        var token = request.Token;
        bool Current() => !token.IsCancellationRequested && ReferenceEquals(view.AnalysisDocument, document) &&
            fileTabs.GetValueOrDefault(path) == tab && SnapshotSessionFor(language, path) == session &&
            DurableSnapshotAllowed(session);
        try
        {
            await session.Ready.WaitAsync(token);
            if (!Current()) return;
            if (session.Problem is { } problem) { ShowSnapshotProblem(language, view, problem); return; }
            if (SnapshotServerFor(path) is not { } server ||
                await BindOverlayPathAsync(session, path, document, Current, token) is not { } wirePath) return;
            var snapshot = new ExtensionDocumentSnapshot(wirePath, document.Text);
            if (session.Shown.TryGetValue(wirePath, out var replaced))
                session.Revised.Remove(replaced.Snapshot);
            session.Shown[wirePath] = (snapshot, document, tab, path);
            view.SetExtensionAction(null);
            var result = await server.AnalyzeAsync(snapshot, token);
            if (!Current() || SnapshotServerFor(path) != server) return;
            // Errors pushed while this answer was on its way are newer than the ones in it.
            if (result is not null && session.Revised.GetValueOrDefault(snapshot) is { } revised)
                result = result with { Diagnostics = revised.Diagnostics };
            view.ShowSourceAnalysis(result, result is null ? language.Extension.NoResultNotice : null,
                language.Extension.UsesScriptColors);
            view.Viewport.SetHoverProvider(async (offset, cancellation) =>
            {
                if (!Current() || SnapshotServerFor(path) != server) return null;
                try
                {
                    if (server.ProvidesSymbolHover)
                    {
                        var symbol = await server.SymbolHoverAsync(snapshot, offset, cancellation);
                        return Current() && SnapshotServerFor(path) == server ? symbol.ToViewport() : null;
                    }
                    var hover = await server.HoverAsync(snapshot, offset, cancellation);
                    return Current() && SnapshotServerFor(path) == server && !string.IsNullOrWhiteSpace(hover)
                        ? new DocumentationSpan(offset, 1, new(language.Name, hover, null)) : null;
                }
                catch (Exception error) when (ServerError(error)) { return null; }
            });
            RefreshSnapshotCommands();
        }
        catch (Exception error) when (ServerError(error))
        {
            if (Current())
                view.ShowSourceAnalysis(null, $"{language.Name} analysis is unavailable for this snapshot.");
        }
        finally
        {
            if (pendingAnalysis.GetValueOrDefault(tab) == request) pendingAnalysis.Remove(tab);
        }
    }

    // The button an extension puts beside one of its files: set up, retry, or approve just this file.
    private void ActivateSnapshotForFile(TabItem tab)
    {
        if (tab is not { Tag: string path, Content: FileDocumentView { AnalysisDocument: { } document } view } ||
            SnapshotLanguageFor(path) is not { } language || !ExtensionEnabled(language.Id) ||
            language.Repairing ||
            document.Text.Length > language.Extension.MaxSourceLength) return;
        if (SnapshotSessionFor(language, path)?.Problem?.Setup == true)
        {
            ShowSnapshotSetup(language);
            return;
        }
        var key = StandaloneKey(language, path);
        if (!language.Standalone.ContainsKey(key) && !CanStartStandalone(language, path))
        {
            RetrySnapshotWorkspace(language);
            return;
        }
        var served = language.Extension.StandaloneRoot(path);
        if ((served ?? Path.GetDirectoryName(path)) is not { } parent || !IsLocalExtensionDirectory(parent) ||
            LocalFile.DirectoryIdentity(parent) is not { } identity) return;
        var scope = new SnapshotScope(parent, identity, ModeFor(language.Id), path);
        if (!DurableSnapshotAllowed(language, scope)) return;
        if (language.Standalone.GetValueOrDefault(key) is not { } previous)
        {
            var consent = ConfirmStandaloneFile?.Invoke() ?? MessageBox.Show(this,
                $"Enable {language.Extension.Tool.Name} for this {(served is null ? "open file" : "folder")}?" +
                $"\n\n{served ?? path}\n\n{language.Extension.FileConsentDetail}",
                $"Enable {language.Name} for this {(served is null ? "file" : "folder")}",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
            if (!consent || !DurableSnapshotAllowed(language, scope) || !CanStartStandalone(language, path) ||
                fileTabs.GetValueOrDefault(path) != tab || !ReferenceEquals(view.AnalysisDocument, document) ||
                language.Standalone.ContainsKey(key)) return;
        }
        else
        {
            if (previous.Problem is null || previous.Scope with { File = path } != scope) return;
            language.Standalone.Remove(key);
            StopSnapshotSession(previous);
        }
        var session = CreateSnapshotSession(language, scope);
        language.Standalone.Add(key, session);
        session.Ready = RunSnapshotSessionAsync(session);
        snapshotPolicyMonitor.Start();
        foreach (var (other, otherTab) in fileTabs.ToArray())
        {
            if (other != path && (served is null || language.Extension.Supports(other) != true ||
                StandaloneKey(language, other) != key) || otherTab.Content is not FileDocumentView shown)
                continue;
            shown.SetExtensionAction(null);
            CancelAnalysis(otherTab);
            ClearSnapshotView(shown);
            AnalyzeSnapshot(other, otherTab, shown);
        }
    }

    private void RetrySnapshotWorkspace(SnapshotLanguage language)
    {
        var evidence = language.Workspace?.Evidence;
        ResetSnapshotWorkspace(language);
        RestoreSnapshotFolder(language, evidence);
        RefreshWorkspaceExtensionDocuments(workspaceLanguages.Single(entry => entry.Language == language.Id));
        RenderWorkspaceExtensionError();
    }

    private void RetryWorkspaceSnapshotClick(SnapshotLanguage language)
    {
        if (!WorkspaceExtensionFlyoutOpen || SnapshotWorkspaceScope(language) is not { } scope ||
            !DurableSnapshotAllowed(language, scope)) return;
        if (language.Retry.IsKeyboardFocused) WorkspaceExtensionClose.Focus();
        if (language.WorkspaceProblem?.Setup == true) ShowSnapshotSetup(language);
        else if (language.WorkspaceProblem is not null) RetrySnapshotWorkspace(language);
    }

    private void ShowSnapshotSetup(SnapshotLanguage language, bool chooseExisting = false)
    {
        if (language.SetupOpen) return;
        language.SetupOpen = true;
        var tool = language.Extension.Tool;
        if (tool is IGuidedServerTool guided)
        {
            var setup = CreateGuidedSetupDialog(language, guided);
            if (IsLoaded) setup.Owner = this;
            if (chooseExisting)
                setup.Loaded += (_, _) =>
                    setup.Dispatcher.InvokeAsync(setup.ChooseExisting, DispatcherPriority.Input);
            try { setup.ShowDialog(); }
            finally { language.SetupOpen = false; }
            return;
        }
        if (tool is IRepairableServerTool repairable)
        {
            var setup = CreateRepairableSetupDialog(language, repairable);
            if (IsLoaded) setup.Owner = this;
            try { setup.ShowDialog(); }
            finally { language.SetupOpen = false; }
            return;
        }
        var ready = $"{language.Name} tools are ready.";
        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        var body = new StackPanel { Margin = new Thickness(24) };
        var status = new TextBlock { Text = $"Checking Builder’s {language.Name} tools…",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 16) };
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var install = new Button { Content = "Download and install", IsEnabled = false,
            Margin = new Thickness(0, 0, 8, 0) };
        var close = new Button { Content = "Close", IsCancel = true };
        var buttons = new StackPanel
            { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(install);
        buttons.Children.Add(close);
        body.Children.Add(new TextBlock
        {
            Text = $"Builder downloads a pinned {tool.Name} release into its own settings directory and " +
                $"verifies it before use. Setup does not grant folder or file approval.\n\n{tool.SetupGuidance}",
            TextWrapping = TextWrapping.Wrap,
        });
        body.Children.Add(status);
        body.Children.Add(buttons);
        var dialog = new Window
        {
            Title = $"Set up {language.Name}", Content = body, Width = 468, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        if (IsLoaded) dialog.Owner = this;
        dialog.Closed += (_, _) => cancellation.Cancel();
        close.Click += (_, _) => dialog.Close();
        dialog.Loaded += async (_, _) =>
        {
            var installed = false;
            if (!tool.IsSupported)
            {
                status.Text = $"Builder’s {language.Name} tools currently require x64 Windows.";
                AnnounceWorkspaceExtensionUpdate(status);
                return;
            }
            try { installed = await Task.Run(() => tool.IsInstalled(snapshotSettings), token); }
            catch (Exception error) when (ServerError(error)) { }
            if (cancellation.IsCancellationRequested) return;
            status.Text = installed ? ready : $"{language.Name} tools are not installed or could not be verified.";
            install.IsEnabled = !installed;
            if (installed) ResumeSnapshotAfterSetup(language);
            AnnounceWorkspaceExtensionUpdate(status);
        };
        install.Click += async (_, _) =>
        {
            install.IsEnabled = false;
            close.Content = "Cancel";
            status.Text = $"Downloading and verifying {tool.Name}…";
            AnnounceWorkspaceExtensionUpdate(status);
            try
            {
                await Task.Run(() => tool.InstallAsync(snapshotSettings, token), token);
                if (cancellation.IsCancellationRequested) return;
                status.Text = ready;
                ResumeSnapshotAfterSetup(language);
            }
            catch (Exception error) when (ServerError(error))
            {
                if (cancellation.IsCancellationRequested) return;
                status.Text = $"Builder couldn’t install the verified {language.Name} tools. " +
                    "Check your connection and retry.";
                install.IsEnabled = true;
            }
            finally
            {
                if (!cancellation.IsCancellationRequested)
                {
                    close.Content = "Close";
                    AnnounceWorkspaceExtensionUpdate(status);
                }
            }
        };
        try { dialog.ShowDialog(); }
        finally { language.SetupOpen = false; }
    }

    private GuidedSetupDialog CreateGuidedSetupDialog(SnapshotLanguage language, IGuidedServerTool tool) =>
        new(language.Name, tool, snapshotSettings, () => ResumeSnapshotAfterSetup(language),
            () => RestartSnapshotSessions(language));

    internal GuidedSetupDialog CreateGuidedSetupDialog(string id)
    {
        var language = SnapshotLanguageNamed(id)!;
        return CreateGuidedSetupDialog(language, (IGuidedServerTool)language.Extension.Tool);
    }

    // The user pointed at another program. Servers using the old one stop; approvals stay.
    private void RestartSnapshotSessions(SnapshotLanguage language)
    {
        var standalone = language.Standalone.ToArray();
        StopSnapshotSessions(language);
        ClearSnapshotDocuments();
        RestoreSnapshotSessions(language, [.. standalone.Select(pair => pair.Value.Scope)]);
    }

    private void RestoreSnapshotSessions(SnapshotLanguage language, SnapshotScope[] standalone)
    {
        foreach (var scope in standalone)
        {
            var key = StandaloneKey(language, scope.File!);
            if (!fileTabs.ContainsKey(scope.File!) || !DurableSnapshotAllowed(language, scope) ||
                language.Standalone.ContainsKey(key)) continue;
            var session = CreateSnapshotSession(language, scope);
            language.Standalone.Add(key, session);
            session.Ready = RunSnapshotSessionAsync(session);
            snapshotPolicyMonitor.Start();
        }
        RestoreSnapshotFolder(language);
        RefreshSnapshotDocuments(language);
    }

    internal ToolSetupDialog CreateSnapshotSetupDialog(string id)
    {
        var language = SnapshotLanguageNamed(id)!;
        return CreateRepairableSetupDialog(language, (IRepairableServerTool)language.Extension.Tool);
    }

    private ToolSetupDialog CreateRepairableSetupDialog(SnapshotLanguage language,
        IRepairableServerTool tool) =>
        new(ToolSetup.For(tool, language.Name, snapshotSettings),
            _ => ResumeSnapshotAfterSetup(language),
            token => Task.Run(() => tool.InstallAsync(snapshotSettings, reinstall: false, token), token),
            token => RepairSnapshotToolAsync(language, tool, token));

    // Stops the tool's servers and waits for their files to be released before replacing them.
    private async Task<string> RepairSnapshotToolAsync(SnapshotLanguage language,
        IRepairableServerTool tool, CancellationToken token)
    {
        if (language.Repairing) throw new IOException($"{language.Name} repair is already in progress.");
        language.Repairing = true;
        var standalone = language.Standalone.Values.Select(session => session.Scope).ToArray();
        try
        {
            var starting = language.Standalone.Values.Append(language.Workspace)
                .OfType<SnapshotSession>().Select(session => session.Ready).ToArray();
            StopSnapshotSessions(language);
            ClearSnapshotDocuments();
            await Task.WhenAll(starting).WaitAsync(token);
            await Task.WhenAll(language.Releases).WaitAsync(token);
            return await Task.Run(() => tool.InstallAsync(snapshotSettings, reinstall: true, token), token);
        }
        finally
        {
            language.Repairing = false;
            // The user's approval of single files outlasts the repair.
            RestoreSnapshotSessions(language, standalone);
        }
    }

    private void RefreshSnapshotDocuments(SnapshotLanguage language) =>
        RefreshWorkspaceExtensionDocuments(
            workspaceLanguages.Single(entry => entry.Language == language.Id));

    private void ResumeSnapshotAfterSetup(SnapshotLanguage language)
    {
        if (language.WorkspaceProblem?.Setup == true) RetrySnapshotWorkspace(language);
        foreach (var session in language.Standalone.Values.ToArray())
        {
            if (session.Problem?.Setup != true ||
                fileTabs.GetValueOrDefault(session.Scope.File!) is not { } tab) continue;
            session.Problem = new($"{language.Name} tools are ready. Retry {language.Name} to start analysis.");
            ActivateSnapshotForFile(tab);
        }
    }

    // The selected document, if a snapshot server's extension handles it.
    private (SnapshotLanguage Language, TabItem Tab)? SelectedSnapshotTab() =>
        DocumentTabs.SelectedItem is TabItem { Tag: string path,
            Content: FileDocumentView { AnalysisDocument: { } document } } tab &&
        SnapshotLanguageFor(path) is { } language &&
        document.Text.Length <= language.Extension.MaxSourceLength ? (language, tab) : null;

    // What a language server, its tool or its files can fail with.
    internal static bool ServerError(Exception error) => error is IOException or
        UnauthorizedAccessException or Win32Exception or JsonException or InvalidDataException or
        InvalidOperationException or ArgumentException or HttpRequestException or
        OperationCanceledException or TimeoutException;

    private void RefreshSnapshotCommands()
    {
        var selected = SelectedSnapshotTab();
        foreach (var language in snapshotLanguages)
            if (language.DefinitionItem is { } item)
                item.IsEnabled = selected is { } current && current.Language == language &&
                    current.Tab.Tag is string path && SnapshotServerFor(path) is not null;
    }

    private async Task JumpToSnapshotDefinitionAsync()
    {
        if (SelectedSnapshotTab() is not { Language: var language, Tab: var tab } ||
            tab is not { Tag: string path, Content: FileDocumentView { AnalysisDocument: { } document } view } ||
            SnapshotSessionFor(language, path) is not { } session ||
            SnapshotServerFor(path) is not { } server) return;
        var offset = view.Viewport.CaretOffset;
        var token = ReplaceRequest(ref snapshotDefinition);
        bool Current() => !token.IsCancellationRequested && SelectedSnapshotTab()?.Tab == tab &&
            ReferenceEquals(view.AnalysisDocument, document) && view.Viewport.CaretOffset == offset &&
            SnapshotServerFor(path) == server;
        try
        {
            await session.Ready.WaitAsync(token);
            if (!Current() ||
                await BindOverlayPathAsync(session, path, document, Current, token) is not { } wirePath) return;
            var source = new ExtensionDocumentSnapshot(wirePath, document.Text);
            if (await server.DefinitionAsync(source, offset, token) is not { } target || !Current()) return;
            var (targetPath, line, column) = target;
            if (line < 0 || column < 0 || !language.Extension.Supports(targetPath)) return;
            if (targetPath == wirePath)
            {
                JumpWithinSource();
                return;
            }
            var scope = session.Scope;
            bool Evidence() => SnapshotEvidenceIsCurrent(language, scope, targetPath);
            if (scope.File is not null || !Evidence()) return;
            // Read the jump target through the same bounded, non-redirected source reader as other
            // definition commands.
            var (canonicalTarget, verified) =
                await Task.Run(() => VerifiedSourcePath.Read(targetPath, token), token);
            if (!Current() || !Evidence()) return;
            var targetTab = FindTargetTab();
            var before = (targetTab?.Content as FileDocumentView)?.Document;
            if (before is not null && !verified.HasSameFileIdentity(before)) return;
            var targetDocument = before ?? verified;
            if (targetDocument.HasLongLines ||
                targetDocument.Text.Length > language.Extension.MaxSourceLength) return;
            if (targetTab is null ? session.OverlayPaths.ContainsValue(canonicalTarget) :
                targetTab.Tag is not string editorPath ||
                session.OverlayPaths.GetValueOrDefault(editorPath) != canonicalTarget) return;

            var destinationSnapshot = new ExtensionDocumentSnapshot(canonicalTarget, targetDocument.Text);
            if (await server.DefinitionInSnapshotAsync(source, offset, destinationSnapshot,
                allowTemporaryOverlay: targetTab is null, token) is not { } location || !DestinationCurrent()) return;
            // The file may have changed during the re-query. For a closed file, the bytes
            // handed to the tab loader must also still match the temporary overlay.
            var (latestPath, latest) = await Task.Run(() => VerifiedSourcePath.Read(targetPath, token), token);
            if (!DestinationCurrent() || latestPath != canonicalTarget || !latest.HasSameFileIdentity(verified) ||
                before is null && latest.Text != targetDocument.Text) return;
            (line, column) = location;
            if (line >= targetDocument.LineCount || column > targetDocument.GetLine(line).Length) return;
            var destination = targetTab?.Tag as string ?? canonicalTarget;
            if (destination == path) { JumpWithinSource(); return; }
            await OpenFileAsync(destination, sourceLine: line + 1, sourceColumn: column + 1,
                verifiedSearchDocument: latest);

            bool DestinationCurrent() => Current() && Evidence() && FindTargetTab() == targetTab &&
                ReferenceEquals(before, (targetTab?.Content as FileDocumentView)?.Document);

            TabItem? FindTargetTab()
            {
                // Prefer the actual overlay owner if both spellings are open. An exact-path
                // duplicate is a different editor snapshot, not the source of these coordinates.
                foreach (var (openPath, overlayPath) in session.OverlayPaths)
                    if (overlayPath == canonicalTarget && fileTabs.GetValueOrDefault(openPath) is { } owner)
                        return owner;
                if (fileTabs.GetValueOrDefault(targetPath) is { } exact) return exact;
                // LSP file URIs can vary in casing. Only reuse an open tab after confirming file identity.
                foreach (var (openPath, openTab) in fileTabs)
                {
                    if (openPath.Equals(targetPath, StringComparison.OrdinalIgnoreCase) &&
                        openTab.Content is FileDocumentView { Document: { } open } &&
                        verified.HasSameFileIdentity(open)) return openTab;
                }
                return null;
            }

            void JumpWithinSource()
            {
                if (line >= document.LineCount || column > document.GetLine(line).Length) return;
                var destinationOffset = document.GetLineStart(line) + column;
                if (destinationOffset == offset) return;
                RememberNavigationOrigin();
                view.Viewport.PlaceCaret(destinationOffset);
                view.Viewport.Focus();
            }
        }
        catch (Exception error) when (ServerError(error)) { }
        finally { if (!token.IsCancellationRequested) StopRequest(ref snapshotDefinition); }
    }
}
