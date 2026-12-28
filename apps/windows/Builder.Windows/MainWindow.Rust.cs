using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Builder.Core;
using Builder.Extensions.Lsp;
using Builder.Extensions.Rust;
using Builder.Windows.Extensions;

namespace Builder.Windows;

public partial class MainWindow
{
    private const string WorkspaceRustTrustHint = "Rust runs rust-analyzer on source in approved folders. Builder does not run Cargo or build scripts for analysis. This is not a filesystem sandbox. Only enable Rust in folders you trust.";
    private const int RustAnalysisLimit = RustLanguageServer.MaxSourceLength;
    private readonly DispatcherTimer rustPolicyMonitor = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
    private readonly Dictionary<string, RustSession> standaloneRust = new(StringComparer.Ordinal);
    private RustSession? rustWorkspace;
    private RustProblem? rustWorkspaceProblem;
    private CancellationTokenSource? rustDefinition;
    private string rustSettings = "";
    private bool rustSetupOpen;

    private sealed record RustScope(string Root, MsBuildLocalFile.Identity Identity, ExtensionMode Mode, string? File = null);
    private sealed record RustProblem(string Message, bool Setup = false, bool OfferStandalone = false);
    private sealed class RustSession(RustScope scope, string scratch, string? evidence)
    {
        public RustScope Scope { get; } = scope;
        public string Scratch { get; } = scratch;
        public string? Evidence { get; } = evidence;
        public bool Revoked; // Read and written under goLaunchPolicyLock.
        public RustLanguageServer? Server;
        public Task Ready = Task.CompletedTask;
        public RustProblem? Problem;
        public CancellationTokenSource Lifetime { get; } = new();
        // UI-thread only. Bind the editor spelling to its wire path for the lifetime
        // of the overlay, including close after the file has moved or disappeared.
        public Dictionary<string, string> OverlayPaths { get; } = new(StringComparer.Ordinal);
    }

    internal Func<bool>? ConfirmAlwaysEnabledRust { get; set; }
    internal Func<bool>? ConfirmStandaloneRust { get; set; }
    internal Action? AfterRustWorkspaceLaunch { get; set; }

    private static bool IsRust(string path) => RustLanguageServer.Supports(path);
    private static bool IsCargoManifest(string path) => Path.GetFileName(path).Equals("Cargo.toml", StringComparison.Ordinal);
    private static bool MatchesRustWorkspace(string path) => IsRust(path) || IsCargoManifest(path);

    private void InitializeRust(string settingsDirectory)
    {
        rustSettings = settingsDirectory;
        rustPolicyMonitor.Tick += (_, _) => ReconcileRustPolicy();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.F12 || e.KeyboardDevice.Modifiers != ModifierKeys.None || !GoToRustDefinitionItem.IsEnabled) return;
            e.Handled = true;
            if (!e.IsRepeat) _ = JumpToRustDefinitionAsync();
        };
    }

    private RustScope? RustWorkspaceScope() => appliedWorkspaceExtensionFolder is not null &&
        appliedWorkspaceExtensionFolder == workspaceFolder && appliedWorkspaceExtensionRoot is { } root &&
        appliedWorkspaceExtensionIdentity is { } id ? new(root, id, ModeFor(WorkspaceLanguage.Rust)) : null;

    private bool DurableRustAllowed(RustScope scope) => scope.Mode != ExtensionMode.Disabled &&
        DurableExtensionMode(WorkspaceLanguage.Rust) == scope.Mode && MsBuildLocalFile.DirectoryIdentity(scope.Root) == scope.Identity &&
        (scope.File is not null || scope.Mode == ExtensionMode.AlwaysEnabled ||
         HasWorkspaceExtensionApproval(scope.Root, WorkspaceExtensionApprovalPath(scope.Identity, WorkspaceLanguage.Rust)));

    private bool ActiveRustWorkspaceContains(string path) => appliedWorkspaceExtensionFolder is not null &&
        appliedWorkspaceExtensionRoot is { } root && IsInExtensionFolder(root, path);

    private RustSession? RustSessionFor(string path) => standaloneRust.GetValueOrDefault(path) ??
        (ActiveRustWorkspaceContains(path) ? rustWorkspace : null);

    private bool CanStartStandaloneRust(string path) => !ActiveRustWorkspaceContains(path) ||
        rustWorkspace?.Problem?.OfferStandalone == true;

    internal RustLanguageServer? RustServerFor(string path) => IsRust(path) && RustSessionFor(path) is { Problem: null, Server: { } server } session &&
        session.Scope.Mode == ModeFor(WorkspaceLanguage.Rust) && DurableRustAllowed(session.Scope) &&
        IsLocalExtensionDirectory(Path.GetDirectoryName(path)!) &&
        !server.Completion.IsCompleted ? server : null;

    private static bool RustEvidenceIsCurrent(RustScope scope, string path) => MatchesRustWorkspace(path) &&
        IsInExtensionFolder(scope.Root, path) && IsRegularExtensionFile(path) && IsLocalExtensionDirectory(Path.GetDirectoryName(path)!);

    private void RestoreRustFolder(string? firstMatch = null)
    {
        if (rustWorkspace is not null || RustWorkspaceScope() is not { } scope || !DurableRustAllowed(scope)) return;
        string? evidence = null;
        if (scope.Mode == ExtensionMode.AlwaysEnabled)
        {
            evidence = firstMatch is not null && RustEvidenceIsCurrent(scope, firstMatch) ? firstMatch :
                appliedWorkspaceExtensionFolder?.Children.Select(node => node.Entry).FirstOrDefault(entry =>
                entry is { IsFolder: false } && MatchesRustWorkspace(entry.Path) && RustEvidenceIsCurrent(scope, entry.Path))?.Path;
            if (evidence is null && workspaceExtensionRevision == appliedWorkspaceExtensionFolder?.InventoryRevision)
                evidence = workspaceExtensionMatches.GetValueOrDefault(WorkspaceLanguage.Rust)?.FirstPath;
            if (evidence is null || !RustEvidenceIsCurrent(scope, evidence)) return;
        }
        rustWorkspaceProblem = null;
        var session = rustWorkspace = CreateRustSession(scope, evidence);
        session.Ready = RunRustSessionAsync(session);
        rustPolicyMonitor.Start();
    }

    private bool OwnsRustSession(RustSession session) => session.Scope.File is { } path
        ? standaloneRust.GetValueOrDefault(path) == session : rustWorkspace == session;

    private RustSession CreateRustSession(RustScope scope, string? evidence = null) =>
        new(scope, Path.Combine(rustSettings, "rust-sessions", Guid.NewGuid().ToString("N")), evidence);

    private async Task RunRustSessionAsync(RustSession session)
    {
        var token = session.Lifetime.Token;
        var scope = session.Scope;
        IDisposable? rootPins = null;
        IDisposable? scratchPins = null;
        RustToolchain.VerifiedPayload? payload = null;
        JsonElement? project = null;
        var serverRoot = scope.File ?? scope.Root;
        try
        {
            // Prepare off the dispatcher and outside the final launch transaction. Retain the
            // verified payload and pinned directories until Windows has finished with the process.
            var workspace = scope.File is null;
            var scratch = session.Scratch;
            var standalonePath = workspace ? null : Path.Combine(scratch, "buffer.rs");
            var start = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                rootPins = MsBuildLocalFile.PinDirectoryPath(scope.Root, scope.Identity);
                if (workspace)
                {
                    var graph = RustWorkspaceGraphBuilder.Build(scope.Root, scope.Identity, token);
                    project = graph.ToJson();
                    serverRoot = graph.RootDirectory;
                }
                if (!RustToolchain.IsSupported) return null;
                try { payload = RustToolchain.OpenVerified(rustSettings, token); }
                catch (Exception error) when (IsFileError(error)) { return null; }
                if (workspace && IsInExtensionFolder(scope.Root, scratch))
                    throw new IOException("Open a project folder that does not contain Builder’s settings.");
                var parent = Path.GetDirectoryName(scratch)!;
                Directory.CreateDirectory(parent);
                if (MsBuildLocalFile.DirectoryIdentity(parent) is not { } parentIdentity)
                    throw new IOException("The Rust session directory could not be verified.");
                using var parentPins = MsBuildLocalFile.PinDirectoryPath(parent, parentIdentity);
                using var account = WindowsIdentity.GetCurrent();
                var user = account.User ?? throw new IOException("The Windows user is unavailable.");
                var acl = new DirectorySecurity();
                acl.SetOwner(user);
                acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                acl.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                new DirectoryInfo(scratch).Create(acl);
                if (MsBuildLocalFile.DirectoryIdentity(scratch) is not { } id)
                    throw new IOException("The Rust session directory could not be verified.");
                scratchPins = MsBuildLocalFile.PinDirectoryPath(scratch, id);
                if (standalonePath is not null)
                {
                    using var synthetic = new FileStream(standalonePath, FileMode.CreateNew);
                }
                return payload.CreateStartInfo(scratch);
            }, token);
            if (token.IsCancellationRequested || !OwnsRustSession(session) || !DurableRustAllowed(scope)) return;
            if (start is null)
            {
                SetRustProblem(session, new("Set up the verified rust-analyzer download to use Rust editing features.", Setup: true));
                return;
            }
            var server = session.Server = new RustLanguageServer(serverRoot, workspace,
                (notification, request) => LaunchRust(session, start, notification, request, token),
                standaloneServerPath: standalonePath, workspaceProject: project);
            await server.WarmupAsync(token);
            if (!token.IsCancellationRequested && OwnsRustSession(session) && DurableRustAllowed(scope))
                _ = ObserveRustExitAsync(session, server);
            else server.Stop();
        }
        catch (RustWorkspaceGraphBuilder.Rejected error)
        {
            session.Server?.Stop();
            if (!token.IsCancellationRequested && OwnsRustSession(session) && DurableRustAllowed(scope))
                SetRustProblem(session, new(error.Message, OfferStandalone: true));
        }
        catch (Exception error) when (GoError(error))
        {
            session.Server?.Stop();
            if (!token.IsCancellationRequested && OwnsRustSession(session) && DurableRustAllowed(scope))
                SetRustProblem(session, new("The Rust language server could not start. Retry Rust or check its setup."));
        }
        finally
        {
            // A task owns these handles once launch begins; Ready must not wait for process exit.
            _ = ReleaseRustProcessAsync(session.Server?.Completion, payload, rootPins, scratchPins, session.Scratch);
        }
    }

    private ILspClientTransport LaunchRust(RustSession session, ProcessStartInfo start,
        Action<string, JsonElement> notification, Func<string, JsonElement, (bool Supported, object? Result)> request,
        CancellationToken token)
    {
        WindowsLspTransport transport;
        lock (goLaunchPolicyLock)
        {
            using var transaction = LockExtensionModeStore();
            token.ThrowIfCancellationRequested();
            if (session.Revoked || !DurableRustAllowed(session.Scope) ||
                session.Scope.File is null && (rustWorkspace != session || appliedWorkspaceExtensionFolder is null ||
                    appliedWorkspaceExtensionFolder != workspaceFolder) ||
                session.Evidence is { } evidence && !RustEvidenceIsCurrent(session.Scope, evidence))
                throw new OperationCanceledException("Rust permission or its matching file changed before startup.");
            transport = new WindowsLspTransport(start, notification, request, singleProcess: true);
        }
        try
        {
            if (session.Scope.File is null) AfterRustWorkspaceLaunch?.Invoke();
            return transport;
        }
        catch { transport.Stop(); transport.Completion.GetAwaiter().GetResult(); throw; }
    }

    private static async Task ReleaseRustProcessAsync(Task? completion, IDisposable? payload, IDisposable? root,
        IDisposable? scratchPins, string? scratch)
    {
        try { if (completion is not null) await completion.ConfigureAwait(false); }
        finally
        {
            payload?.Dispose();
            root?.Dispose();
            // Never recurse into a directory the server may have modified.
            if (scratchPins is not null && scratch is not null)
            {
                try { File.Delete(Path.Combine(scratch, "buffer.rs")); }
                catch (Exception error) when (IsFileError(error)) { }
                finally { scratchPins.Dispose(); }
                try { Directory.Delete(scratch); }
                catch (Exception error) when (IsFileError(error)) { }
            }
        }
    }

    private async Task ObserveRustExitAsync(RustSession session, RustLanguageServer server)
    {
        try { await server.Completion; }
        catch (Exception error) when (GoError(error)) { }
        if (OwnsRustSession(session) && DurableRustAllowed(session.Scope))
            SetRustProblem(session, new("The Rust language server stopped. Retry Rust to start it again."));
    }

    private void SetRustProblem(RustSession session, RustProblem problem)
    {
        if (session.Problem is not null) return;
        session.Problem = problem;
        if (session == rustWorkspace)
        {
            rustWorkspaceProblem = problem;
            RenderWorkspaceExtensionError();
        }
        foreach (var (path, tab) in fileTabs.ToArray())
        {
            if (!IsRust(path) || RustSessionFor(path) != session || tab.Content is not FileDocumentView { AnalysisDocument: not null } view) continue;
            CancelAnalysis(tab);
            ShowRustProblem(view, problem);
        }
        RefreshRustCommands();
    }

    private void ReconcileRustPolicy()
    {
        if (DurableExtensionMode(WorkspaceLanguage.Rust) is { } durable && durable != ModeFor(WorkspaceLanguage.Rust))
            RefreshExternalExtensionModes();
        if (rustWorkspace is { } session && (RustWorkspaceScope() != session.Scope || !DurableRustAllowed(session.Scope)))
        {
            ResetRustWorkspace();
            if (RustWorkspaceScope() is { } scope && workspaceExtensionStates.TryGetValue(scope.Root, out var states))
                states[WorkspaceLanguage.Rust] = MsBuildLocalFile.DirectoryIdentity(scope.Root) == scope.Identity &&
                    HasWorkspaceExtensionApproval(scope.Root, WorkspaceLanguage.Rust);
            RefreshRustDocuments();
            RenderWorkspaceExtensions();
        }
        foreach (var (path, active) in standaloneRust.ToArray())
        {
            if (DurableRustAllowed(active.Scope)) continue;
            standaloneRust.Remove(path);
            StopRustSession(active);
            if (fileTabs.GetValueOrDefault(path)?.Content is FileDocumentView view) ClearRustView(view);
        }
        RefreshRustCommands();
        if (rustWorkspace is null && standaloneRust.Count == 0) rustPolicyMonitor.Stop();
    }

    private void ResetRustWorkspace()
    {
        StopRequest(ref rustDefinition);
        RustSession? previous;
        lock (goLaunchPolicyLock)
        {
            previous = rustWorkspace;
            if (previous is not null) previous.Revoked = true;
            rustWorkspace = null;
        }
        rustWorkspaceProblem = null;
        if (previous is not null) StopRustSession(previous);
    }

    private void StopRustSessions()
    {
        ResetRustWorkspace();
        var previous = standaloneRust.Values.ToArray();
        standaloneRust.Clear();
        foreach (var session in previous) StopRustSession(session);
        rustPolicyMonitor.Stop();
    }

    private void StopRustSession(RustSession session)
    {
        lock (goLaunchPolicyLock) session.Revoked = true;
        session.Lifetime.Cancel();
        session.Server?.Stop();
        _ = DisposeRustLifetimeAsync(session);
    }

    private static async Task DisposeRustLifetimeAsync(RustSession session)
    {
        try { await session.Ready.ConfigureAwait(false); }
        finally { session.Lifetime.Dispose(); }
    }

    private async void CloseRustFile(string path, bool closing)
    {
        if (!IsRust(path)) return;
        if (closing && standaloneRust.Remove(path, out var standalone))
        {
            StopRustSession(standalone);
            return;
        }
        if (RustSessionFor(path) is not { Server: { } server } session) return;
        if (session.Scope.File is null)
        {
            if (!session.OverlayPaths.Remove(path, out var wirePath)) return;
            path = wirePath;
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await server.CloseDocumentAsync(path, timeout.Token); }
        catch (Exception error) when (GoError(error)) { }
    }

    private void RefreshRustDocuments() => RefreshWorkspaceExtensionDocuments(workspaceLanguages.Single(entry => entry.Language == WorkspaceLanguage.Rust));

    private void ClearRustDocuments()
    {
        foreach (var (path, tab) in fileTabs.ToArray())
        {
            if (!IsRust(path) || tab.Content is not FileDocumentView view) continue;
            CancelAnalysis(tab);
            CancelEditAnalysis(tab);
            ClearRustView(view);
        }
        RefreshRustCommands();
    }

    private static void ClearRustView(FileDocumentView view)
    {
        view.SetRustAction(null);
        view.Viewport.SetHoverProvider(null);
        view.ShowSourceAnalysis(null);
    }

    private static void ShowRustProblem(FileDocumentView view, RustProblem problem)
    {
        view.SetRustAction(problem.Setup ? "Set up Rust…" : problem.OfferStandalone ? "Enable Rust for this file…" : "Retry Rust");
        view.Viewport.SetHoverProvider(null);
        view.ShowSourceAnalysis(null, problem.Message);
    }

    private static async Task<string?> BindRustOverlayPathAsync(RustSession session, string editorPath,
        TextDocument document, Func<bool> current, CancellationToken cancellation)
    {
        if (session.Scope.File is not null) return editorPath;
        if (session.OverlayPaths.TryGetValue(editorPath, out var existing)) return existing;
        var path = await Task.Run(() => RustSourcePath.ResolveOverlay(editorPath, document, cancellation), cancellation);
        if (!current() || path is null || !IsInExtensionFolder(session.Scope.Root, path)) return null;
        if (session.OverlayPaths.TryGetValue(editorPath, out existing)) return existing == path ? existing : null;
        // Two explicitly opened tabs can have separate edits to the same Windows file.
        // Only the owner may update or close its LSP overlay.
        if (session.OverlayPaths.ContainsValue(path)) return null;
        session.OverlayPaths.Add(editorPath, path);
        return path;
    }

    private async void AnalyzeRust(string path, TabItem tab, FileDocumentView view)
    {
        if (!IsRust(path) || !ExtensionEnabled(WorkspaceLanguage.Rust) || view.AnalysisDocument is not { } document || pendingAnalysis.ContainsKey(tab)) return;
        if (document.Text.Length > RustAnalysisLimit)
        {
            ClearRustView(view);
            view.ShowSourceAnalysis(null, "This file exceeds the Rust analysis limit.");
            return;
        }
        if (ActiveRustWorkspaceContains(path)) RestoreRustFolder(path);
        var session = RustSessionFor(path);
        if (session is null)
        {
            if (CanStartStandaloneRust(path)) view.SetRustAction("Enable Rust for this file…");
            return;
        }
        using var request = new CancellationTokenSource();
        pendingAnalysis.Add(tab, request);
        var token = request.Token;
        bool Current() => !token.IsCancellationRequested && ReferenceEquals(view.AnalysisDocument, document) &&
            fileTabs.GetValueOrDefault(path) == tab && RustSessionFor(path) == session && DurableRustAllowed(session.Scope);
        try
        {
            await session.Ready.WaitAsync(token);
            if (!Current()) return;
            if (session.Problem is { } problem) { ShowRustProblem(view, problem); return; }
            if (RustServerFor(path) is not { } server ||
                await BindRustOverlayPathAsync(session, path, document, Current, token) is not { } wirePath) return;
            var snapshot = new ExtensionDocumentSnapshot(wirePath, document.Text);
            view.SetRustAction(null);
            var result = await server.AnalyzeAsync(snapshot, token);
            if (!Current() || RustServerFor(path) != server) return;
            view.ShowSourceAnalysis(result);
            view.Viewport.SetHoverProvider(async (offset, cancellation) =>
            {
                if (!Current() || RustServerFor(path) != server) return null;
                try
                {
                    var hover = await server.HoverAsync(snapshot, offset, cancellation);
                    return Current() && RustServerFor(path) == server && !string.IsNullOrWhiteSpace(hover)
                        ? new DocumentationSpan(offset, 1, new("Rust", hover, null)) : null;
                }
                catch (Exception error) when (GoError(error)) { return null; }
            });
            RefreshRustCommands();
        }
        catch (Exception error) when (GoError(error))
        {
            if (Current()) view.ShowSourceAnalysis(null, "Rust analysis is unavailable for this snapshot.");
        }
        finally
        {
            if (pendingAnalysis.GetValueOrDefault(tab) == request) pendingAnalysis.Remove(tab);
        }
    }

    private void ActivateRustForFile(TabItem tab)
    {
        if (tab is not { Tag: string path, Content: FileDocumentView { AnalysisDocument: { } document } view } ||
            !IsRust(path) || !ExtensionEnabled(WorkspaceLanguage.Rust) || document.Text.Length > RustAnalysisLimit) return;
        if (RustSessionFor(path)?.Problem?.Setup == true)
        {
            ShowRustSetup(this, new RoutedEventArgs());
            return;
        }
        if (!standaloneRust.ContainsKey(path) && !CanStartStandaloneRust(path))
        {
            RetryRustWorkspace();
            return;
        }
        if (Path.GetDirectoryName(path) is not { } parent || MsBuildLocalFile.DirectoryIdentity(parent) is not { } identity) return;
        var scope = new RustScope(parent, identity, ModeFor(WorkspaceLanguage.Rust), path);
        if (!DurableRustAllowed(scope)) return;
        if (standaloneRust.GetValueOrDefault(path) is not { } previous)
        {
            var consent = ConfirmStandaloneRust?.Invoke() ?? MessageBox.Show(this,
                $"Enable rust-analyzer for this open file?\n\n{path}\n\nBuilder sends its text to rust-analyzer from a private session directory, without loading its Cargo project. This is not a sandbox.",
                "Enable Rust for this file", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
            if (!consent || !DurableRustAllowed(scope) || !CanStartStandaloneRust(path) || fileTabs.GetValueOrDefault(path) != tab ||
                !ReferenceEquals(view.AnalysisDocument, document) || standaloneRust.ContainsKey(path)) return;
        }
        else
        {
            if (previous.Problem is null || previous.Scope != scope) return;
            standaloneRust.Remove(path);
            StopRustSession(previous);
        }
        var session = CreateRustSession(scope);
        standaloneRust.Add(path, session);
        session.Ready = RunRustSessionAsync(session);
        rustPolicyMonitor.Start();
        view.SetRustAction(null);
        CancelAnalysis(tab);
        ClearRustView(view);
        AnalyzeRust(path, tab, view);
    }

    private void RetryRustWorkspace()
    {
        var evidence = rustWorkspace?.Evidence;
        ResetRustWorkspace();
        RestoreRustFolder(evidence);
        RefreshRustDocuments();
        RenderWorkspaceExtensionError();
    }

    private void RetryWorkspaceRustClick(object sender, RoutedEventArgs e)
    {
        if (!WorkspaceExtensionFlyoutOpen || RustWorkspaceScope() is not { } scope || !DurableRustAllowed(scope)) return;
        if (RetryWorkspaceRust.IsKeyboardFocused) WorkspaceExtensionClose.Focus();
        if (rustWorkspaceProblem?.Setup == true) ShowRustSetup(sender, e);
        else if (rustWorkspaceProblem is not null) RetryRustWorkspace();
    }

    private void ShowRustSetup(object sender, RoutedEventArgs e)
    {
        if (rustSetupOpen) return;
        rustSetupOpen = true;
        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        var body = new StackPanel { Margin = new Thickness(24) };
        var status = new TextBlock { Text = "Checking Builder’s Rust tools…", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 16) };
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var install = new Button { Content = "Download and install", IsEnabled = false, Margin = new Thickness(0, 0, 8, 0) };
        var close = new Button { Content = "Close", IsCancel = true };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(install);
        buttons.Children.Add(close);
        body.Children.Add(new TextBlock
        {
            Text = $"Builder downloads a pinned rust-analyzer release into its own settings directory and verifies it before use. Setup does not grant folder or file approval.\n\n{RustToolchain.ToolchainGuidance}",
            TextWrapping = TextWrapping.Wrap,
        });
        body.Children.Add(status);
        body.Children.Add(buttons);
        var dialog = new Window
        {
            Title = "Set up Rust", Content = body, Width = 468, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        if (IsLoaded) dialog.Owner = this;
        dialog.Closed += (_, _) => cancellation.Cancel();
        close.Click += (_, _) => dialog.Close();
        dialog.Loaded += async (_, _) =>
        {
            var installed = false;
            if (!RustToolchain.IsSupported)
            {
                status.Text = "Builder’s Rust tools currently require x64 Windows.";
                AnnounceWorkspaceExtensionUpdate(status);
                return;
            }
            try { installed = await Task.Run(() => RustToolchain.Discover(rustSettings) is not null, token); }
            catch (Exception error) when (GoError(error)) { }
            if (cancellation.IsCancellationRequested) return;
            status.Text = installed ? "Rust tools are ready." : "Rust tools are not installed or could not be verified.";
            install.IsEnabled = !installed;
            if (installed) ResumeRustAfterSetup();
            AnnounceWorkspaceExtensionUpdate(status);
        };
        install.Click += async (_, _) =>
        {
            install.IsEnabled = false;
            close.Content = "Cancel";
            status.Text = "Downloading and verifying rust-analyzer…";
            AnnounceWorkspaceExtensionUpdate(status);
            try
            {
                await Task.Run(() => RustToolchain.InstallAsync(rustSettings, token), token);
                if (cancellation.IsCancellationRequested) return;
                status.Text = "Rust tools are ready.";
                ResumeRustAfterSetup();
            }
            catch (Exception error) when (GoError(error))
            {
                if (cancellation.IsCancellationRequested) return;
                status.Text = "Builder couldn’t install the verified Rust tools. Check your connection and retry.";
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
        finally { rustSetupOpen = false; }
    }

    private void ResumeRustAfterSetup()
    {
        if (rustWorkspaceProblem?.Setup == true) RetryRustWorkspace();
        foreach (var (path, session) in standaloneRust.ToArray())
        {
            if (session.Problem?.Setup != true || fileTabs.GetValueOrDefault(path) is not { } tab) continue;
            session.Problem = new("Rust tools are ready. Retry Rust to start analysis.");
            ActivateRustForFile(tab);
        }
    }

    private TabItem? SelectedRustTab() => DocumentTabs.SelectedItem is TabItem { Tag: string path,
        Content: FileDocumentView { AnalysisDocument: { } document } } tab && IsRust(path) &&
        document.Text.Length <= RustAnalysisLimit ? tab : null;

    private void RefreshRustCommands() => GoToRustDefinitionItem.IsEnabled = SelectedRustTab()?.Tag is string path && RustServerFor(path) is not null;

    private async void GoToRustDefinition(object sender, RoutedEventArgs e) => await JumpToRustDefinitionAsync();

    private async Task JumpToRustDefinitionAsync()
    {
        if (SelectedRustTab() is not { Tag: string path, Content: FileDocumentView { AnalysisDocument: { } document } view } tab ||
            RustSessionFor(path) is not { } session || RustServerFor(path) is not { } server) return;
        var offset = view.Viewport.CaretOffset;
        var token = ReplaceRequest(ref rustDefinition);
        bool Current() => !token.IsCancellationRequested && SelectedRustTab() == tab && ReferenceEquals(view.AnalysisDocument, document) &&
            view.Viewport.CaretOffset == offset && RustServerFor(path) == server;
        try
        {
            await session.Ready.WaitAsync(token);
            if (!Current() || await BindRustOverlayPathAsync(session, path, document, Current, token) is not { } wirePath) return;
            var source = new ExtensionDocumentSnapshot(wirePath, document.Text);
            if (await server.DefinitionAsync(source, offset, token) is not { } target || !Current()) return;
            var (targetPath, line, column) = target;
            if (line < 0 || column < 0 || !IsRust(targetPath)) return;
            if (targetPath == wirePath)
            {
                JumpWithinSource();
                return;
            }
            var scope = session.Scope;
            if (scope.File is not null || !RustEvidenceIsCurrent(scope, targetPath)) return;
            // Read the jump target through the same bounded, non-redirected source reader as other definition commands.
            var (canonicalTarget, verified) = await Task.Run(() => RustSourcePath.Read(targetPath, token), token);
            if (!Current() || !RustEvidenceIsCurrent(scope, targetPath)) return;
            var targetTab = FindTargetTab();
            var before = (targetTab?.Content as FileDocumentView)?.Document;
            if (before is not null && !verified.HasSameFileIdentity(before)) return;
            var targetDocument = before ?? verified;
            if (targetDocument.HasLongLines || targetDocument.Text.Length > RustAnalysisLimit) return;
            if (targetTab is null ? session.OverlayPaths.ContainsValue(canonicalTarget) :
                targetTab.Tag is not string editorPath || session.OverlayPaths.GetValueOrDefault(editorPath) != canonicalTarget) return;

            if (await server.DefinitionInSnapshotAsync(source, offset, new ExtensionDocumentSnapshot(canonicalTarget, targetDocument.Text),
                allowTemporaryOverlay: targetTab is null, token) is not { } location || !DestinationCurrent()) return;
            // The file may have changed during the re-query. For a closed file, the bytes
            // handed to the tab loader must also still match the temporary overlay.
            var (latestPath, latest) = await Task.Run(() => RustSourcePath.Read(targetPath, token), token);
            if (!DestinationCurrent() || latestPath != canonicalTarget || !latest.HasSameFileIdentity(verified) ||
                before is null && latest.Text != targetDocument.Text) return;
            (line, column) = location;
            if (line >= targetDocument.LineCount || column > targetDocument.GetLine(line).Length) return;
            var destination = targetTab?.Tag as string ?? canonicalTarget;
            if (destination == path) { JumpWithinSource(); return; }
            await OpenFileAsync(destination, sourceLine: line + 1, sourceColumn: column + 1, verifiedSearchDocument: latest);

            bool DestinationCurrent() => Current() && RustEvidenceIsCurrent(scope, targetPath) && FindTargetTab() == targetTab &&
                ReferenceEquals(before, (targetTab?.Content as FileDocumentView)?.Document);

            TabItem? FindTargetTab()
            {
                // Prefer the actual overlay owner if both spellings are open. An exact-path
                // duplicate is a different editor snapshot, not the source of these coordinates.
                foreach (var (openPath, overlayPath) in session.OverlayPaths)
                    if (overlayPath == canonicalTarget && fileTabs.GetValueOrDefault(openPath) is { } owner) return owner;
                if (fileTabs.GetValueOrDefault(targetPath) is { } exact) return exact;
                // LSP file URIs can vary in casing. Only reuse an open tab after confirming file identity.
                foreach (var (openPath, openTab) in fileTabs)
                {
                    if (openPath.Equals(targetPath, StringComparison.OrdinalIgnoreCase) &&
                        openTab.Content is FileDocumentView { Document: { } open } && verified.HasSameFileIdentity(open)) return openTab;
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
        catch (Exception error) when (GoError(error)) { }
        finally { if (!token.IsCancellationRequested) StopRequest(ref rustDefinition); }
    }
}
