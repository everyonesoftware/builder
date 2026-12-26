using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Builder.Extensions.PowerShell;
using Builder.Windows.Extensions;

namespace Builder.Windows;

public partial class MainWindow
{
    private const string WorkspacePowerShellTrustHint = "PowerShell Editor Services can load modules while analyzing scripts. Only enable it in folders you trust.";
    private readonly Dictionary<PowerShellScope, PowerShellLanguageServer> powerShellServers = [];
    private readonly HashSet<PowerShellScope> powerShellStandaloneGrants = [];
    private readonly HashSet<PowerShellScope> powerShellFailed = [];
    private readonly DispatcherTimer powerShellPolicyMonitor = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
    private string powerShellSettings = "";
    private Task<PowerShellTools?>? powerShellDiscovery;
    private Task<PowerShellTools?> DiscoverPowerShellAsync() => powerShellDiscovery is { IsCompleted: false } running ? running :
        powerShellDiscovery = Task.Run(() =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            return PowerShellToolchain.Discover(powerShellSettings, timeout.Token);
        });
    internal Func<string, bool>? ConfirmStandalonePowerShell { get; set; }
    internal Func<bool>? ConfirmAlwaysEnabledPowerShell { get; set; }
    private sealed record PowerShellScope(string Root, MsBuildLocalFile.Identity Identity, string? Standalone);

    private void InitializePowerShell(string settingsDirectory)
    {
        powerShellSettings = settingsDirectory;
        powerShellPolicyMonitor.Tick += (_, _) => MonitorPowerShellPolicy();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.F12 || Keyboard.Modifiers != ModifierKeys.None || !GoToPowerShellDefinitionItem.IsEnabled) return;
            e.Handled = true;
            if (!e.IsRepeat) JumpToPowerShellDefinition();
        };
    }

    private void OpenPowerShellTools(object sender, RoutedEventArgs e)
    {
        var menu = PowerShellToolsButton.ContextMenu;
        menu.PlacementTarget = PowerShellToolsButton;
        menu.IsOpen = true;
    }

    private void ShowPowerShellSetup(object sender, RoutedEventArgs e)
    {
        var setup = CreatePowerShellSetupDialog();
        if (IsLoaded) setup.Owner = this;
        setup.ShowDialog();
    }

    internal CSharpSetupDialog CreatePowerShellSetupDialog() => new(powerShellSettings,
        _ => { powerShellFailed.Clear(); RefreshPowerShellDocuments(); },
        token => InstallPowerShellAsync(token, repair: false), token => InstallPowerShellAsync(token, repair: true),
        () => { StopPowerShellServers(); ClearPowerShellDocuments(); }, powershell: true);

    private Task<string> InstallPowerShellAsync(CancellationToken token, bool repair) => Task.Run(async () =>
        (await PowerShellToolchain.InstallAsync(powerShellSettings, token, repair).ConfigureAwait(false)).Runtime, token);

    private void ClearPowerShellDocuments()
    {
        foreach (var (path, tab) in fileTabs.ToArray())
        {
            if (!PowerShellLanguageServer.Supports(path) || tab.Content is not FileDocumentView view) continue;
            CancelAnalysis(tab);
            CancelEditAnalysis(tab);
            ClearPowerShellView(view);
        }
    }

    private static void ClearPowerShellView(FileDocumentView view)
    {
        view.SetPowerShellAction(null);
        view.ShowSourceAnalysis(null);
    }

    private void RefreshPowerShellDocuments() => RefreshWorkspaceExtensionDocuments(workspaceLanguages.Single(entry => entry.Language == WorkspaceLanguage.PowerShell));

    private TabItem? SelectedPowerShellTab() =>
        DocumentTabs.SelectedItem is TabItem { Tag: string path, Content: FileDocumentView { AnalysisDocument: not null } } tab &&
        PowerShellLanguageServer.Supports(path) && WorkspaceAllows(WorkspaceLanguage.PowerShell, path) ? tab : null;

    private void RefreshPowerShellCommands() => GoToPowerShellDefinitionItem.IsEnabled =
        SelectedPowerShellTab() is { Tag: string path, Content: FileDocumentView { Document: { } document } } &&
        document.Text.Length <= PowerShellLanguageServer.MaxSourceLength && PowerShellServerFor(path) is not null;

    private void GoToPowerShellDefinition(object sender, RoutedEventArgs e) => JumpToPowerShellDefinition();

    private async void JumpToPowerShellDefinition()
    {
        if (SelectedPowerShellTab() is not { Tag: string path, Content: FileDocumentView { Document: { } document } view } tab) return;
        if (document.Text.Length > PowerShellLanguageServer.MaxSourceLength || PowerShellServerFor(path) is not { } server) return;
        var offset = view.Viewport.CaretOffset;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        int? target;
        try { target = await server.DefinitionAsync(new ExtensionDocumentSnapshot(path, document.Text), offset, timeout.Token); }
        catch (Exception error) when (GoError(error)) { return; }
        if (target is not { } destination || !ReferenceEquals(SelectedPowerShellTab(), tab) || !ReferenceEquals(view.Document, document) ||
            view.Viewport.CaretOffset != offset || !ReferenceEquals(PowerShellServerFor(path), server) || destination == offset) return;
        RememberNavigationOrigin();
        view.Viewport.PlaceCaret(destination);
        view.Viewport.Focus();
    }

    private PowerShellScope? PowerShellScopeFor(string path)
    {
        var parent = Path.GetDirectoryName(path);
        if (parent is null || MsBuildLocalFile.DirectoryIdentity(parent) is not { } parentId) return null;
        if (appliedWorkspaceExtensionFolder is not null && appliedWorkspaceExtensionRoot is { } root && IsInExtensionFolder(root, path))
            return appliedWorkspaceExtensionIdentity is { } id ? new(root, id, null) : null;
        return new(parent, parentId, path);
    }

    private bool DurablePowerShellAllowed(PowerShellScope scope)
    {
        var mode = DurableExtensionMode(WorkspaceLanguage.PowerShell);
        if (mode is null or ExtensionMode.Disabled || MsBuildLocalFile.DirectoryIdentity(scope.Root) != scope.Identity) return false;
        return scope.Standalone is not null || mode == ExtensionMode.AlwaysEnabled ||
            HasWorkspaceExtensionApproval(scope.Root, WorkspaceExtensionApprovalPath(scope.Identity, WorkspaceLanguage.PowerShell));
    }

    private bool PowerShellScopeAllowed(PowerShellScope scope) => DurablePowerShellAllowed(scope) &&
        (scope.Standalone is null || powerShellStandaloneGrants.Contains(scope));

    internal bool PowerShellAnalysisSettled(TabItem tab) => !pendingAnalysis.ContainsKey(tab) && !pendingEditAnalysis.ContainsKey(tab);

    internal PowerShellLanguageServer? PowerShellServerFor(string path) => PowerShellScopeFor(path) is { } scope && PowerShellScopeAllowed(scope) &&
        powerShellServers.TryGetValue(scope, out var server) && !server.IsStopped ? server : null;

    private PowerShellLanguageServer GetPowerShellServer(PowerShellScope scope, PowerShellTools tools)
    {
        if (powerShellServers.TryGetValue(scope, out var current)) return current;
        // Standalone consent is captured by session creation and is revoked by Stop()
        // under the same launch lock. Durable settings and workspace grant are reread at launch.
        var server = PowerShellWorker.Create(tools, powerShellSettings, scope.Root, scope.Identity, scope.Standalone is null,
            goLaunchPolicyLock, LockExtensionModeStore, () => DurablePowerShellAllowed(scope));
        powerShellServers.Add(scope, server);
        powerShellPolicyMonitor.Start();
        _ = ObservePowerShellServerAsync(scope, server);
        return server;
    }

    private async Task ObservePowerShellServerAsync(PowerShellScope scope, PowerShellLanguageServer server)
    {
        await server.Completion;
        if (powerShellServers.GetValueOrDefault(scope) != server) return;
        powerShellServers.Remove(scope);
        powerShellFailed.Add(scope);
        RefreshPowerShellDocuments();
    }

    private void MonitorPowerShellPolicy()
    {
        foreach (var (scope, server) in powerShellServers.ToArray())
        {
            if (PowerShellScopeAllowed(scope)) continue;
            powerShellServers.Remove(scope);
            server.Stop();
            if (scope.Standalone is null && scope.Root == appliedWorkspaceExtensionRoot && workspaceExtensionStates.TryGetValue(scope.Root, out var states))
                states[WorkspaceLanguage.PowerShell] = HasWorkspaceExtensionApproval(scope.Root, WorkspaceLanguage.PowerShell);
            RefreshExternalExtensionModes(onlyCSharp: false);
            RefreshPowerShellDocuments();
            RenderWorkspaceExtensions();
        }
        if (powerShellServers.Count == 0) powerShellPolicyMonitor.Stop();
    }

    private void StopPowerShellWorkspace(string root)
    {
        foreach (var (scope, server) in powerShellServers.ToArray())
        {
            if (scope.Standalone is not null || scope.Root != root) continue;
            powerShellServers.Remove(scope);
            server.Stop();
        }
        powerShellFailed.RemoveWhere(scope => scope.Standalone is null && scope.Root == root);
    }

    private void StopPowerShellServers(bool resetConsent = false)
    {
        var servers = powerShellServers.Values.ToArray();
        powerShellServers.Clear();
        foreach (var server in servers) server.Stop();
        powerShellPolicyMonitor.Stop();
        if (resetConsent)
        {
            powerShellStandaloneGrants.Clear();
            powerShellFailed.Clear();
        }
    }

    private async void ClosePowerShellFile(string path)
    {
        if (!PowerShellLanguageServer.Supports(path)) return;
        foreach (var (scope, server) in powerShellServers.ToArray())
        {
            if (scope.Standalone is { } standalone ? standalone != path : !IsInExtensionFolder(scope.Root, path)) continue;
            if (scope.Standalone is not null || !fileTabs.Any(pair => PowerShellLanguageServer.Supports(pair.Key) &&
                IsInExtensionFolder(scope.Root, pair.Key) && pair.Value.Content is FileDocumentView { AnalysisDocument: { } document } &&
                document.Text.Length <= PowerShellLanguageServer.MaxSourceLength))
            {
                powerShellServers.Remove(scope);
                server.Stop();
            }
            else
            {
                try
                {
                    if (await server.CloseDocumentAsync(path) && powerShellServers.GetValueOrDefault(scope) == server)
                        foreach (var (other, tab) in fileTabs.ToArray())
                            if (PowerShellLanguageServer.UriCollides(other, path) && tab.Content is FileDocumentView view)
                            {
                                CancelAnalysis(tab);
                                AnalyzePowerShell(other, tab, view);
                            }
                }
                catch (Exception error) when (GoError(error)) { }
            }
        }
        if (!fileTabs.ContainsKey(path))
        {
            powerShellStandaloneGrants.RemoveWhere(grant => grant.Standalone == path);
            powerShellFailed.RemoveWhere(grant => grant.Standalone == path);
        }
    }

    private void AuthorizeOrRetryPowerShell(object sender, RoutedEventArgs e)
    {
        if (SelectedPowerShellTab() is { } tab) ActivatePowerShellForFile(tab);
        else { powerShellFailed.Clear(); RefreshPowerShellDocuments(); }
    }

    private async void ActivatePowerShellForFile(TabItem tab)
    {
        if (tab is not { Tag: string path, Content: FileDocumentView { AnalysisDocument: not null } view } ||
            !WorkspaceAllows(WorkspaceLanguage.PowerShell, path)) return;
        PowerShellTools? installed;
        try { installed = await DiscoverPowerShellAsync(); }
        catch (OperationCanceledException) { return; }
        if (!fileTabs.TryGetValue(path, out var currentTab) || currentTab != tab || !WorkspaceAllows(WorkspaceLanguage.PowerShell, path)) return;
        if (installed is null)
        {
            ShowPowerShellSetup(this, new RoutedEventArgs());
            return;
        }
        if (PowerShellScopeFor(path) is not { } scope || !DurablePowerShellAllowed(scope)) return;
        if (scope.Standalone is not null && !powerShellStandaloneGrants.Contains(scope))
        {
            bool granted = ConfirmStandalonePowerShell?.Invoke(path) ?? MessageBox.Show(this,
                $"Enable PowerShell Editor Services for this open file?\n\n{path}\n\n{WorkspacePowerShellTrustHint}",
                "Enable PowerShell for this file", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
            if (!granted || !fileTabs.TryGetValue(path, out var current) || current != tab || PowerShellScopeFor(path) != scope || !DurablePowerShellAllowed(scope)) return;
            powerShellStandaloneGrants.Add(scope);
        }
        powerShellFailed.Remove(scope);
        CancelAnalysis(tab);
        AnalyzePowerShell(path, tab, view, installed);
    }

    private void AnalyzePowerShell(string path, TabItem tab, FileDocumentView view) => AnalyzePowerShell(path, tab, view, null);

    private async void AnalyzePowerShell(string path, TabItem tab, FileDocumentView view, PowerShellTools? checkedTools)
    {
        if (!PowerShellLanguageServer.Supports(path) || !WorkspaceAllows(WorkspaceLanguage.PowerShell, path) || view.AnalysisDocument is not { } document || pendingAnalysis.ContainsKey(tab)) return;
        if (document.Text.Length > PowerShellLanguageServer.MaxSourceLength)
        {
            ClosePowerShellFile(path);
            view.SetPowerShellAction(null);
            view.ShowSourceAnalysis(null, "This file exceeds the PowerShell analysis limit.");
            return;
        }
        var scope = PowerShellScopeFor(path);
        var server = PowerShellServerFor(path);
        var request = new CancellationTokenSource();
        pendingAnalysis.Add(tab, request);
        var cancellation = request.Token;
        try
        {
            if (server is null)
            {
                var installed = checkedTools ?? await DiscoverPowerShellAsync().WaitAsync(cancellation);
                cancellation.ThrowIfCancellationRequested();
                if (PowerShellScopeFor(path) != scope || !WorkspaceAllows(WorkspaceLanguage.PowerShell, path)) return;
                if (installed is not null && scope is not null && PowerShellScopeAllowed(scope) && !powerShellFailed.Contains(scope))
                    server = GetPowerShellServer(scope, installed);
                view.SetPowerShellAction(server is not null ? null : installed is null ? "Set up PowerShell…" :
                    scope is null || !DurablePowerShellAllowed(scope) ? null : powerShellFailed.Contains(scope) ? "Retry PowerShell" : "Enable PowerShell for this file…");
                if (server is null)
                {
                    view.ShowSourceAnalysis(null);
                    return;
                }
            }
            view.SetPowerShellAction(null);
            RefreshPowerShellCommands();
            var result = await server.AnalyzeAsync(new ExtensionDocumentSnapshot(path, document.Text), cancellation);
            if (!cancellation.IsCancellationRequested && ReferenceEquals(PowerShellServerFor(path), server))
                view.ShowSourceAnalysis(result, result is null ? "PowerShell cannot analyze this file while an open path differs only by case." : null, usePowerShellPalette: true);
        }
        catch (Exception error) when (GoError(error) || error is KeyNotFoundException)
        {
            if (!cancellation.IsCancellationRequested)
            {
                if (server is not null && scope is not null)
                {
                    powerShellFailed.Add(scope);
                    view.SetPowerShellAction("Retry PowerShell");
                    server.Stop();
                }
                view.ShowSourceAnalysis(null, "PowerShell analysis unavailable.");
            }
        }
        finally
        {
            if (pendingAnalysis.TryGetValue(tab, out var current) && ReferenceEquals(current, request))
            {
                pendingAnalysis.Remove(tab);
                request.Dispose();
            }
        }
    }
}
