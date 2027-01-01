using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Navigation;
using System.Windows.Threading;
using Builder.Core;
using Builder.Extensions.Files;
using Builder.Windows.Extensions;
using Microsoft.Win32;

namespace Builder.Windows;

public partial class MainWindow : Window
{
    public static RoutedCommand OpenFileCommand { get; } = new();
    public static RoutedCommand OpenFolderCommand { get; } = new();

    private static readonly HttpClient ReleaseClient = new() { Timeout = TimeSpan.FromSeconds(6) };
    // Case-sensitive directories can contain different files whose names differ only by case.
    private readonly Dictionary<string, TabItem> fileTabs = new(StringComparer.Ordinal);
    private sealed class FileOpenRequest(bool restoring)
    {
        public CancellationTokenSource Cancellation { get; } = new();
        public bool Restoring { get; set; } = restoring;
    }

    private readonly Dictionary<TabItem, FileOpenRequest> pendingFiles = [];
    private readonly Func<string, CancellationToken, Task<TextDocument>> readDocumentAsync;
    private ExplorerFolder? workspaceFolder;
    private ExplorerFolder? pendingWorkspaceFolder;
    private CancellationTokenSource? aboutRequest;
    private string? workspacePath;
    private TreeViewItem? selectedContainer;
    private bool updatingExplorer;

    public MainWindow() : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Everyone Software", "Builder")) { }

    internal MainWindow(string settingsDirectory, Func<string, CancellationToken, Task<TextDocument>>? readDocumentAsync = null)
    {
        this.readDocumentAsync = readDocumentAsync ?? ((path, token) => Task.Run(() => TextDocument.Open(path, token), token));
        InitializeComponent();
        PreviewMouseDown += NavigateOnMouseDown;
        PreviewKeyDown += NavigateOnKeyDown;
        OpenFileItem.CommandTarget = OpenFolderItem.CommandTarget = this;
        extensionSettings = settingsDirectory;
        InitializePowerShell(settingsDirectory);
        InitializeSnapshotServers(settingsDirectory);
        InitializeGo(settingsDirectory);
        InitializeProjectSetup(settingsDirectory);
        InitializeProjectServer();
        InitializeWorkspaceExtensions(settingsDirectory);
        InitializeExtensionModes(settingsDirectory);
        InitializeRecentItems(settingsDirectory);
        sessionPath = Path.Combine(settingsDirectory, "workspace.json");
        lastFolderPath = Path.Combine(settingsDirectory, "last-folder.json");
        DocumentTabs.Items.Clear();
        DocumentTabs.SelectionChanged += DocumentSelectionChanged;
        InitializeProjectCommands();
        InitializeEditing();
        InitializeSearch();
        InitializeTerminal();
        AboutVersion.Text = typeof(MainWindow).Assembly.GetName().Version!.ToString(3);
        Explorer.AddHandler(TreeViewItem.SelectedEvent, new RoutedEventHandler((_, e) =>
            selectedContainer = e.OriginalSource as TreeViewItem));
        CommandBindings.Add(new(OpenFileCommand, async (_, _) =>
        {
            var picker = new OpenFileDialog
            {
                Title = "Open File in Builder", Filter = "All files|*.*", InitialDirectory = workspacePath ?? "", Multiselect = true
            };
            if (picker.ShowDialog(this) == true)
                await Task.WhenAll(picker.FileNames.Select(path => OpenFileAsync(path)));
        }));
        CommandBindings.Add(new(OpenFolderCommand, async (_, _) =>
        {
            var picker = new OpenFolderDialog { Title = "Open Folder in Builder", InitialDirectory = workspacePath ?? "" };
            if (picker.ShowDialog(this) == true) await OpenFolderAsync(picker.FolderName);
        }));
    }

    private void ShowAbout(object sender, RoutedEventArgs e) => OpenToolTab(AboutTab);

    private void ShowExtensions(object sender, RoutedEventArgs e) => OpenToolTab(ExtensionsTab);

    private void OpenToolTab(TabItem tab)
    {
        ActivateTab(tab);
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (tab.IsSelected) tab.Focus();
        }, DispatcherPriority.Input);
    }

    private async void CheckForUpdates()
    {
        AboutUpdateStatus.Text = "Checking for updates…";
        ReleaseLink.Visibility = Visibility.Collapsed;

        var token = ReplaceRequest(ref aboutRequest);
        var latest = await BuilderReleases.GetLatestAsync(ReleaseClient, token);
        if (token.IsCancellationRequested) return;
        var installed = Version.Parse(AboutVersion.Text);
        AboutUpdateStatus.Text = latest is null ? "Couldn’t check for updates."
            : latest > installed ? $"Version {latest} is available." : "You’re up to date.";
        ReleaseLink.Visibility = latest is null || latest > installed ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool selectingTabProgrammatically;

    private void ActivateTab(TabItem tab)
    {
        EmptyDocuments.Visibility = Visibility.Collapsed;
        var previous = selectingTabProgrammatically;
        selectingTabProgrammatically = true;
        try
        {
            if (!DocumentTabs.Items.Contains(tab)) DocumentTabs.Items.Add(tab);
            DocumentTabs.SelectedItem = tab;
        }
        finally { selectingTabProgrammatically = previous; }
    }

    private void DocumentSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source != DocumentTabs) return;
        var tab = DocumentTabs.SelectedItem as TabItem;
        if (!selectingTabProgrammatically && tab?.Content is FileDocumentView or ProjectWhiteboardView &&
            e.RemovedItems.Count == 1 && e.RemovedItems[0] is TabItem { Content: FileDocumentView or ProjectWhiteboardView } origin &&
            DocumentTabs.Items.Contains(origin))
        {
            (origin.Content as ProjectWhiteboardView)?.CancelSource();
            EndProjectQuery();
            RememberNavigationOrigin(origin);
        }
        if (tab != ExtensionsTab) ExtensionModeHelpPopup.IsOpen = false;
        if (tab?.Content is FileDocumentView) lastFileTab = tab;
        SetValue(ShowNewTerminalButtonPropertyKey, tab?.Content is WorkspaceSearchView or TerminalSessionView);
        SetValue(WhiteboardTabActionsPropertyKey, (tab?.Content as ProjectWhiteboardView)?.TabActions);
        RefreshProjectCommands();
        RefreshPowerShellCommands();
        RefreshMarkdownModes();
        StopRequest(ref snapshotDefinition);
        RefreshSnapshotCommands();
        RefreshSharedMsBuild(tab);
        RefreshMsBuildInlayModes();
        if (tab == AboutTab) CheckForUpdates();
        else StopRequest(ref aboutRequest);

        // Let a click on the previously open file in Explorer activate it again.
        if (selectedContainer is { IsSelected: true, DataContext: ExplorerNode { Entry: { IsFolder: false } entry } } selected &&
            ReferenceEquals(selected.DataContext, Explorer.SelectedItem) &&
            !StringComparer.Ordinal.Equals(entry.Path, tab?.Tag as string))
            selected.IsSelected = false;

        if (tab is not null) _ = Dispatcher.InvokeAsync(() =>
        {
            if (tab.IsSelected) tab.BringIntoView();
        }, DispatcherPriority.Loaded);
    }

    private async void CloseDocumentTab(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TabItem tab }) await CloseDocumentTabsAsync([tab]);
    }

    private void RemoveDocumentTab(TabItem tab, bool restoreFocus)
    {
        var index = DocumentTabs.Items.IndexOf(tab);
        if (index < 0) return;
        RemoveNavigationStops(stop => stop.Tab == tab);

        if (tab.Tag is string path)
        {
            fileTabs.Remove(path);
            CloseGoFile(path);
            ClosePowerShellFile(path);
            CloseSnapshotFile(path, closing: true);
            if (IsGo(path)) UpdateWorkspaceGoIdle();
            CloseProjectSource(path);
            if (projectExtension.Supports(path)) UpdateProjectServerIdle();
        }
        if (tab.Content is TerminalSessionView terminal) terminal.Stop();
        if (tab.Content is WorkspaceSearchView search) search.DisposeSearch();
        if (tab.Content is ProjectWhiteboardView board) board.Dispose();
        if (lastFileTab == tab) lastFileTab = null;
        CancelFileOpen(tab);
        CancelAnalysis(tab);
        CancelEditAnalysis(tab);

        restoreFocus &= tab.IsSelected || tab.IsKeyboardFocusWithin;
        if (tab.IsSelected && DocumentTabs.Items.Count > 1)
            ActivateTab((TabItem)DocumentTabs.Items[index + 1 < DocumentTabs.Items.Count ? index + 1 : index - 1]);
        DocumentTabs.Items.RemoveAt(index);
        if (DocumentTabs.Items.IsEmpty) EmptyDocuments.Visibility = Visibility.Visible;
        if (restoreFocus)
        {
            if (DocumentTabs.SelectedItem is TabItem next) next.Focus();
            else if (tab.Content is WorkspaceSearchView or TerminalSessionView or ProjectWhiteboardView) ViewMenu.Focus();
            else if (tab == ExtensionsTab) ViewMenu.Focus();
            else FileMenu.Focus();
        }
    }

    private void ExitBuilder(object sender, RoutedEventArgs e) => Close();

    private void OpenRepository(object sender, RoutedEventArgs e) => OpenInBrowser(BuilderReleases.Repository);

    private void OpenReleases(object sender, RequestNavigateEventArgs e)
    {
        e.Handled = true;
        OpenInBrowser(e.Uri.AbsoluteUri);
    }

    private void OpenInBrowser(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose(); }
        catch (Win32Exception)
        {
            MessageBox.Show(this, $"Couldn’t open {url}.", "Builder", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    internal async Task OpenStartupPath(string path)
    {
        if (Directory.Exists(path)) await OpenFolderAsync(path);
        else await OpenFileAsync(path);
    }

    private async Task OpenFolderAsync(string path, bool restoring = false, FolderFailure? retry = null)
    {
        try { path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception error) when (IsFileError(error)) { }
        var localIdentity = LocalFile.DirectoryIdentity(path);
        pendingWorkspaceFolder?.Dispose();
        var folder = new ExplorerFolder(path, Dispatcher, UpdateExplorer, OnWorkspaceInventoryChanged);
        pendingWorkspaceFolder = folder;
        pendingFolderRetry = retry;
        var loadError = await folder.OpenAsync();
        if (!ReferenceEquals(pendingWorkspaceFolder, folder)) return;
        pendingWorkspaceFolder = null;
        pendingFolderRetry = null;
        if (loadError is not null)
        {
            folder.Dispose();
            if (retry is null || ReferenceEquals(folderFailure, retry))
                ShowFolderFailure(path, restoring ? FolderFailureKind.Restore : FolderFailureKind.Open, retrying: retry is not null);
            return;
        }

        var remembered = restoring || WriteWorkspaceSetting(lastFolderPath, path);
        var moveFocus = WorkspaceFolderNotice.IsKeyboardFocusWithin || OpenEmptyWorkspaceFolder.IsKeyboardFocusWithin;
        ResetWorkspaceExtensionDiscovery();
        workspaceFolder?.Dispose();
        selectedContainer = null;
        revealExplorerPath = null;
        workspacePath = path;
        foreach (var (filePath, tab) in fileTabs)
            SetDocumentBreadcrumb((FileDocumentView)tab.Content, filePath);
        whiteboardFolderIdentity = localIdentity;
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        FolderLabel.Text = string.IsNullOrEmpty(name) ? path : name;
        FolderLabel.ToolTip = path;
        FolderLabel.Visibility = Visibility.Visible;
        ExplorerHeader.Visibility = Visibility.Visible;
        explorerRootIdentity = folder.OpenedRootIdentity;
        ExplorerActionButtons.IsEnabled = explorerRootIdentity is not null;
        workspaceFolder = folder;
        UpdateExplorer(() => Explorer.DataContext = folder.Children);
        if (remembered) ClearWorkspaceFolderNotice();
        else ShowFolderFailure(path, FolderFailureKind.Save);
        RefreshSearchScope();
        RefreshWhiteboardScope();
        ApplyWorkspaceExtensionScope(path);
        if (moveFocus && remembered) Explorer.Focus();
        if (!restoring) RememberRecent(path, folder: true);
    }

    private void ExplorerExpanded(object sender, RoutedEventArgs e)
    {
        if (sender == e.OriginalSource && sender is TreeViewItem { DataContext: ExplorerNode node })
            workspaceFolder?.Expand(node);
    }

    private async void ExplorerSelectionChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (!updatingExplorer) revealExplorerPath = null;
        if (!updatingExplorer && e.NewValue is ExplorerNode { Entry: { IsFolder: false } entry })
            await OpenFileAsync(entry.Path);
    }

    private void UpdateExplorer(Action update)
    {
        var previous = Explorer.SelectedItem;
        updatingExplorer = true;
        try
        {
            update();
            // WPF may select the first remaining row when the selected item disappears.
            // Clear a fallback file selection so it neither opens now nor consumes the next click.
            if (!ReferenceEquals(previous, Explorer.SelectedItem) &&
                selectedContainer is { IsSelected: true, DataContext: ExplorerNode { Entry: { IsFolder: false } } } fallback &&
                ReferenceEquals(fallback.DataContext, Explorer.SelectedItem))
                fallback.SetCurrentValue(TreeViewItem.IsSelectedProperty, false);
        }
        finally { updatingExplorer = false; }
        ScheduleExplorerReveal();
    }

    private static string NormalizeFilePath(string path)
    {
        // Keep invalid startup paths on the normal per-tab error path.
        try { return Path.GetFullPath(path); }
        catch (Exception error) when (IsFileError(error)) { return path; }
    }

    private void SetDocumentBreadcrumb(FileDocumentView view, string path)
    {
        // Use the same identity-aware containment check as workspace extensions for casing aliases.
        var relativePath = workspacePath is { } root && IsInExtensionFolder(root, path)
            ? path[(Path.EndsInDirectorySeparator(root) ? root.Length : root.Length + 1)..]
            : null;
        view.SetBreadcrumb(path, relativePath);
    }

    private async Task OpenFileAsync(string path, bool restoring = false, MsBuildPropertySource? definition = null,
        string? msBuildProject = null, int? sourceLine = null, int? sourceColumn = null, TextDocument? verifiedSearchDocument = null,
        bool fromSearch = false)
    {
        path = NormalizeFilePath(path);
        if (pendingNewFiles.TryGetValue(path, out var savingDraft))
        {
            ActivateTab(savingDraft);
            return;
        }
        var isSourceLink = definition is not null || sourceLine is not null;
        if (isSourceLink || fromSearch) RememberNavigationOrigin();
        if (fileTabs.TryGetValue(path, out var existing))
        {
            if (existing.Content is FileDocumentView destination)
            {
                if (definition is not null)
                {
                    destination.DefinitionLine = definition.Line;
                    destination.MsBuildProject = msBuildProject;
                    if (existing.IsSelected) RefreshSharedMsBuild(existing);
                }
                else if (sourceLine is not null)
                {
                    destination.DefinitionLine = sourceLine;
                    destination.DefinitionColumn = sourceColumn;
                }
                else if (!restoring)
                    destination.DefinitionOnly = false;
            }
            ActivateTab(existing);
            if (pendingFiles.TryGetValue(existing, out var pending))
            {
                if (verifiedSearchDocument is not null && existing.Content is FileDocumentView loading)
                {
                    CancelFileOpen(existing);
                    await LoadFileAsync(path, existing, loading, restoring, isSourceLink, verifiedSearchDocument);
                }
                else if (!restoring && !isSourceLink) pending.Restoring = false;
            }
            else if (existing.Content is FileDocumentView { LoadFailed: true } failedView)
                await LoadFileAsync(path, existing, failedView, restoring, isSourceLink, verifiedSearchDocument);
            else if (existing.Content is FileDocumentView { Document: not null } loadedView)
            {
                loadedView.RevealDefinition();
                if (!restoring && !isSourceLink) RememberRecent(path, folder: false);
                if (loadedView.LanguageFailed) AnalyzeWithDocumentExtension(path, existing, loadedView);
            }
            return;
        }

        var fileName = Path.GetFileName(path);
        if (string.IsNullOrEmpty(fileName)) fileName = path;
        var view = new FileDocumentView { DefinitionLine = definition?.Line ?? sourceLine, MsBuildProject = msBuildProject,
            DefinitionOnly = isSourceLink, DefinitionColumn = sourceColumn };
        SetDocumentBreadcrumb(view, path);
        ConfigureFileDocument(path, view);
        var tab = new TabItem
        {
            Header = fileName, HeaderTemplate = (DataTemplate)FindResource("DocumentTabHeader"),
            Content = view, Tag = path
        };
        AutomationProperties.SetName(tab, fileName);
        RefreshLanguageButton(tab, view);
        fileTabs.Add(path, tab);
        ActivateTab(tab);
        await LoadFileAsync(path, tab, view, restoring, isSourceLink, verifiedSearchDocument);
    }

    private void ConfigureFileDocument(string path, FileDocumentView view)
    {
        ConfigureProjectSource(path, view);
        if (IsGo(path)) view.GoSetupRequested += () => RequestGoForFile(path);
        view.Viewport.DocumentationRequested += uri => OpenInBrowser(uri.AbsoluteUri);
        view.Viewport.DefinitionRequested += async (source, project) =>
            await OpenFileAsync(source.Path, definition: source, msBuildProject: project);
    }

    private async Task LoadFileAsync(string path, TabItem tab, FileDocumentView view, bool restoring, bool sourceLink,
        TextDocument? verifiedSearchDocument = null)
    {
        view.ShowLoading();
        var request = new FileOpenRequest(restoring);
        pendingFiles.Add(tab, request);
        var token = request.Cancellation.Token;
        try
        {
            var document = verifiedSearchDocument ?? (sourceLink ? await Task.Run(() => LocalSource.ReadDefinition(path, token), token) :
                await readDocumentAsync(path, token));
            if (!token.IsCancellationRequested)
            {
                view.ShowResult(document, null);
                if (!document.HasLongLines) EnableDocumentEditing(path, tab, view);
                if (tab.IsSelected)
                {
                    RefreshProjectCommands();
                    RefreshPowerShellCommands();
                    RefreshSnapshotCommands();
                }
                view.RevealDefinition();
                if (!request.Restoring && !view.DefinitionOnly) RememberRecent(path, folder: false);
                if (!document.HasLongLines) AnalyzeLoadedDocument(path, tab, view);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (request.Restoring && error is FileNotFoundException or DirectoryNotFoundException)
        {
            if (!token.IsCancellationRequested) RemoveDocumentTab(tab, restoreFocus: false);
        }
        catch (Exception error) when (IsFileError(error))
        {
            if (!token.IsCancellationRequested) view.ShowResult(null, error.Message);
        }
        finally
        {
            if (pendingFiles.TryGetValue(tab, out var current) && ReferenceEquals(current, request))
            {
                pendingFiles.Remove(tab);
                request.Cancellation.Dispose();
                if (IsGo(path) && view.AnalysisDocument is null) UpdateWorkspaceGoIdle();
                if (projectExtension.Supports(path) && view.AnalysisDocument is null) UpdateProjectServerIdle();
            }
        }
    }

    private void AnalyzeLoadedDocument(string path, TabItem tab, FileDocumentView view)
    {
        AnalyzeWithDocumentExtension(path, tab, view);
        AnalyzeMsBuild(path, tab, view);
        AnalyzeProjectSource(path, tab, view);
        AnalyzePowerShell(path, tab, view);
        AnalyzeSnapshot(path, tab, view);
        AnalyzeStandaloneSyntax(path, tab, view);
        AnalyzeGo(path, tab, view);
    }

    private void CancelFileOpen(TabItem tab)
    {
        if (!pendingFiles.Remove(tab, out var request)) return;
        request.Cancellation.Cancel();
        request.Cancellation.Dispose();
    }


    internal static bool IsFileError(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private static CancellationToken ReplaceRequest(ref CancellationTokenSource? current)
    {
        StopRequest(ref current);
        current = new();
        return current.Token;
    }

    private static void StopRequest(ref CancellationTokenSource? current)
    {
        current?.Cancel();
        current?.Dispose();
        current = null;
    }

    protected override void OnClosed(EventArgs e)
    {
        pendingWorkspaceFolder?.Dispose();
        pendingWorkspaceFolder = null;
        pendingFolderRetry = null;
        StopTerminals();
        SaveWorkspace();
        foreach (var tab in DocumentTabs.Items.OfType<TabItem>())
        {
            if (tab.Content is WorkspaceSearchView search) search.DisposeSearch();
            if (tab.Content is ProjectWhiteboardView board) board.Dispose();
        }
        StopExtensions();
        workspaceExtensionRefresh.Stop();
        workspaceGoIdle.Stop();
        StopRequest(ref workspaceExtensionDiscovery);
        CloseWorkspaceExtensionPopup();
        workspaceGoApprovalMonitor.Stop();
        StopGo();
        StopPowerShellServers(resetConsent: true);
        StopSnapshotServers();
        foreach (var tab in pendingEditAnalysis.Keys.ToArray()) CancelEditAnalysis(tab);
        ReleaseProject();
        workspaceFolder?.Dispose();
        workspaceFolder = null;
        CloseCodeStructure();
        foreach (var tab in pendingFiles.Keys.ToArray()) CancelFileOpen(tab);
        StopRequest(ref aboutRequest);
        base.OnClosed(e);
    }
}