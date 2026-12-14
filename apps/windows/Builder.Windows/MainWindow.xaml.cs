using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Navigation;
using Builder.Core;
using Microsoft.Win32;

namespace Builder.Windows;

public partial class MainWindow : Window
{
    public static RoutedCommand OpenFileCommand { get; } = new();
    public static RoutedCommand OpenFolderCommand { get; } = new();

    private static readonly HttpClient ReleaseClient = new() { Timeout = TimeSpan.FromSeconds(6) };
    private CancellationTokenSource? workspaceRequest;
    private CancellationTokenSource? fileRequest;
    private CancellationTokenSource? aboutRequest;
    private string? workspacePath;
    private TreeViewItem? selectedContainer;

    public MainWindow()
    {
        InitializeComponent();
        AboutVersion.Text = typeof(MainWindow).Assembly.GetName().Version!.ToString(3);
        Explorer.AddHandler(TreeViewItem.SelectedEvent, new RoutedEventHandler((_, e) =>
            selectedContainer = e.OriginalSource as TreeViewItem));
        CommandBindings.Add(new(OpenFileCommand, async (_, _) =>
        {
            var picker = new OpenFileDialog { Title = "Open File in Builder", Filter = "All files|*.*", InitialDirectory = workspacePath ?? "" };
            if (picker.ShowDialog(this) == true)
            {
                if (selectedContainer is { IsSelected: true } selected && ReferenceEquals(selected.DataContext, Explorer.SelectedItem))
                    selected.IsSelected = false;
                await OpenFileAsync(picker.FileName);
            }
        }));
        CommandBindings.Add(new(OpenFolderCommand, async (_, _) =>
        {
            var picker = new OpenFolderDialog { Title = "Open Folder in Builder", InitialDirectory = workspacePath ?? "" };
            if (picker.ShowDialog(this) == true) await OpenFolderAsync(picker.FolderName);
        }));
    }

    private async void ShowAbout(object sender, RoutedEventArgs e)
    {
        if (AboutContent.Visibility == Visibility.Visible) return;
        ShowToolDocument(isAbout: true);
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

    private void ShowExtensions(object sender, RoutedEventArgs e)
    {
        StopRequest(ref aboutRequest);
        ShowToolDocument(isAbout: false);
    }

    private void ShowToolDocument(bool isAbout)
    {
        var title = isAbout ? "About Builder" : "Extensions";
        var closeLabel = $"Close {title}";
        ToolDocumentTitle.Text = title;
        CloseToolDocumentButton.ToolTip = closeLabel;
        AutomationProperties.SetName(CloseToolDocumentButton, closeLabel);
        FileDocument.Visibility = Visibility.Hidden;
        AboutContent.Visibility = isAbout ? Visibility.Visible : Visibility.Collapsed;
        ToolDocument.Visibility = Visibility.Visible;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (ToolDocument.IsVisible) CloseToolDocumentButton.Focus();
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    private void ShowFileDocument()
    {
        StopRequest(ref aboutRequest);
        ToolDocument.Visibility = Visibility.Collapsed;
        AboutContent.Visibility = Visibility.Collapsed;
        FileDocument.Visibility = Visibility.Visible;
    }

    private void CloseToolDocument(object sender, RoutedEventArgs e)
    {
        var menu = AboutContent.Visibility == Visibility.Visible ? FileMenu : ViewMenu;
        ShowFileDocument();
        menu.Focus();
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

    internal async void OpenStartupPath(string path)
    {
        if (Directory.Exists(path)) await OpenFolderAsync(path);
        else await OpenFileAsync(path);
    }

    private async Task OpenFolderAsync(string path)
    {
        ShowFileDocument();
        var token = ReplaceRequest(ref workspaceRequest);
        StopRequest(ref fileRequest);
        selectedContainer = null;
        SetFileView("No file open", null, "Open a file or choose one from the folder tree.");
        workspacePath = path;
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        FolderLabel.Text = string.IsNullOrEmpty(name) ? path : name;
        FolderLabel.ToolTip = path;
        Explorer.DataContext = new[] { ExplorerNode.Note("Loading…") };

        try
        {
            var entries = await ReadFolderAsync(path, token);
            if (!token.IsCancellationRequested)
                Explorer.DataContext = entries.Length == 0 ? new[] { ExplorerNode.Note("Empty folder") } : entries;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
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

    private async Task OpenFileAsync(string path)
    {
        ShowFileDocument();
        var token = ReplaceRequest(ref fileRequest);
        var fileName = Path.GetFileName(path);
        FileLabel.ToolTip = path;
        SetFileView(fileName, null, "Opening file…");
        try
        {
            var document = await Task.Run(() => TextDocument.Open(path, token), token);
            if (!token.IsCancellationRequested) SetFileView(fileName, document, null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (IsFileError(error))
        {
            if (!token.IsCancellationRequested) SetFileView(fileName, null, error.Message);
        }
    }

    private void SetFileView(string name, TextDocument? document, string? message)
    {
        FileLabel.Text = name;
        if (name == "No file open") FileLabel.ClearValue(ToolTipProperty);
        Viewport.ShowDocument(document);
        FileStatus.Text = document is null ? "Read only" : $"{document.LineCount:N0} lines  ·  Read only";
        Message.Text = message ?? "";
        Message.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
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
        StopRequest(ref workspaceRequest);
        StopRequest(ref fileRequest);
        StopRequest(ref aboutRequest);
        base.OnClosed(e);
    }
}