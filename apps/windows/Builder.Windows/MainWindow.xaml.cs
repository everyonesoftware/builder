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
    private CancellationTokenSource? workspaceRequest;
    private CancellationTokenSource? aboutRequest;
    private string? workspacePath;
    private TreeViewItem? selectedContainer;

    public MainWindow() : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Everyone Software", "Builder")) { }

    internal MainWindow(string settingsDirectory, Func<string, CancellationToken, Task<TextDocument>>? readDocumentAsync = null)
    {
        this.readDocumentAsync = readDocumentAsync ?? ((path, token) => Task.Run(() => TextDocument.Open(path, token), token));
        InitializeComponent();
        OpenFileItem.CommandTarget = OpenFolderItem.CommandTarget = this;
        InitializeExtensions(settingsDirectory);
        InitializeMarkdown(settingsDirectory);
        InitializeMsBuild(settingsDirectory);
        InitializeRecentItems(settingsDirectory);
        sessionPath = Path.Combine(settingsDirectory, "workspace.json");
        DocumentTabs.Items.Clear();
        DocumentTabs.SelectionChanged += DocumentSelectionChanged;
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

    private void ActivateTab(TabItem tab)
    {
        EmptyDocuments.Visibility = Visibility.Collapsed;
        DocumentTabs.Visibility = Visibility.Visible;
        if (!DocumentTabs.Items.Contains(tab)) DocumentTabs.Items.Add(tab);
        DocumentTabs.SelectedItem = tab;
    }

    private void DocumentSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source != DocumentTabs) return;
        var tab = DocumentTabs.SelectedItem as TabItem;
        RefreshMarkdownModes();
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

    private void CloseDocumentTab(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TabItem tab }) RemoveDocumentTab(tab, restoreFocus: true);
    }

    private void RemoveDocumentTab(TabItem tab, bool restoreFocus)
    {
        var index = DocumentTabs.Items.IndexOf(tab);
        if (index < 0) return;

        if (tab.Tag is string path) fileTabs.Remove(path);
        CancelFileOpen(tab);
        CancelAnalysis(tab);

        restoreFocus &= tab.IsSelected || tab.IsKeyboardFocusWithin;
        if (tab.IsSelected && DocumentTabs.Items.Count > 1)
            DocumentTabs.SelectedIndex = index + 1 < DocumentTabs.Items.Count ? index + 1 : index - 1;
        DocumentTabs.Items.RemoveAt(index);
        if (DocumentTabs.Items.IsEmpty)
        {
            DocumentTabs.Visibility = Visibility.Collapsed;
            EmptyDocuments.Visibility = Visibility.Visible;
        }
        if (restoreFocus)
        {
            if (DocumentTabs.SelectedItem is TabItem next) next.Focus();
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

    private async Task OpenFolderAsync(string path, bool restoring = false)
    {
        try { path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception error) when (IsFileError(error)) { }
        var token = ReplaceRequest(ref workspaceRequest);
        selectedContainer = null;
        workspacePath = path;
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        FolderLabel.Text = string.IsNullOrEmpty(name) ? path : name;
        FolderLabel.ToolTip = path;
        Explorer.DataContext = new[] { ExplorerNode.Note("Loading…") };

        try
        {
            var entries = await ReadFolderAsync(path, token);
            if (!token.IsCancellationRequested)
            {
                Explorer.DataContext = entries.Length == 0 ? new[] { ExplorerNode.Note("Empty folder") } : entries;
                if (!restoring) RememberRecent(path, folder: true);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (DirectoryNotFoundException) when (restoring)
        {
            if (!token.IsCancellationRequested)
            {
                workspacePath = null;
                FolderLabel.Text = "No folder open";
                FolderLabel.ToolTip = null;
                Explorer.DataContext = null;
            }
        }
        catch (Exception error) when (IsFileError(error))
        {
            if (!token.IsCancellationRequested)
                Explorer.DataContext = new[] { ExplorerNode.Note("Cannot read folder", error.Message) };
        }
    }

    private async void ExplorerExpanded(object sender, RoutedEventArgs e)
    {
        if (sender != e.OriginalSource || sender is not TreeViewItem { DataContext: ExplorerNode node } ||
            node.Entry is not { CanExpand: true } entry || node.LoadStarted || workspaceRequest is null) return;

        var token = workspaceRequest.Token;
        node.LoadStarted = true;
        try
        {
            var children = await ReadFolderAsync(entry.Path, token);
            if (!token.IsCancellationRequested)
                node.Children = children.Length == 0 ? [ExplorerNode.Note("Empty folder")] : children;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (IsFileError(error))
        {
            if (!token.IsCancellationRequested)
            {
                node.Children = [ExplorerNode.Note("Cannot read folder", error.Message)];
                node.LoadStarted = false;
            }
        }
    }

    private async void ExplorerSelectionChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is ExplorerNode { Entry: { IsFolder: false } entry }) await OpenFileAsync(entry.Path);
    }

    private static string NormalizeFilePath(string path)
    {
        // Keep invalid startup paths on the normal per-tab error path.
        try { return Path.GetFullPath(path); }
        catch (Exception error) when (IsFileError(error)) { return path; }
    }

    private async Task OpenFileAsync(string path, bool restoring = false)
    {
        path = NormalizeFilePath(path);
        if (fileTabs.TryGetValue(path, out var existing))
        {
            ActivateTab(existing);
            if (pendingFiles.TryGetValue(existing, out var pending))
            {
                if (!restoring) pending.Restoring = false;
            }
            else if (existing.Content is FileDocumentView { LoadFailed: true } failedView)
                await LoadFileAsync(path, existing, failedView, restoring);
            else if (existing.Content is FileDocumentView { Document: not null } loadedView)
            {
                if (!restoring) RememberRecent(path, folder: false);
                if (loadedView.LanguageFailed) AnalyzeJson(path, existing, loadedView);
            }
            return;
        }

        var fileName = Path.GetFileName(path);
        if (string.IsNullOrEmpty(fileName)) fileName = path;
        var view = new FileDocumentView();
        view.Viewport.DocumentationRequested += uri => OpenInBrowser(uri.AbsoluteUri);
        var tab = new TabItem
        {
            Header = fileName, HeaderTemplate = (DataTemplate)FindResource("DocumentTabHeader"),
            Content = view, ToolTip = path, Tag = path
        };
        AutomationProperties.SetName(tab, fileName);
        fileTabs.Add(path, tab);
        ActivateTab(tab);
        await LoadFileAsync(path, tab, view, restoring);
    }

    private async Task LoadFileAsync(string path, TabItem tab, FileDocumentView view, bool restoring)
    {
        view.ShowLoading();
        var request = new FileOpenRequest(restoring);
        pendingFiles.Add(tab, request);
        var token = request.Cancellation.Token;
        try
        {
            var document = await readDocumentAsync(path, token);
            if (!token.IsCancellationRequested)
            {
                view.ShowResult(document, null);
                if (!request.Restoring) RememberRecent(path, folder: false);
                AnalyzeJson(path, tab, view);
                AnalyzeMarkdown(path, tab, view);
                AnalyzeMsBuild(path, tab, view);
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
            if (pendingFiles.Remove(tab)) request.Cancellation.Dispose();
        }
    }

    private void CancelFileOpen(TabItem tab)
    {
        if (!pendingFiles.Remove(tab, out var request)) return;
        request.Cancellation.Cancel();
        request.Cancellation.Dispose();
    }

    private static Task<ExplorerNode[]> ReadFolderAsync(string path, CancellationToken token) => Task.Run(() =>
        Array.ConvertAll(FolderTree.ReadChildren(path, token), static entry => new ExplorerNode(entry)), token);

    private static bool IsFileError(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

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
        SaveWorkspace();
        StopExtensions();
        StopRequest(ref workspaceRequest);
        foreach (var tab in pendingFiles.Keys.ToArray()) CancelFileOpen(tab);
        StopRequest(ref aboutRequest);
        base.OnClosed(e);
    }
}