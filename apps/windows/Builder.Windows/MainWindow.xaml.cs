using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Builder.Core;
using Microsoft.Win32;

namespace Builder.Windows;

public partial class MainWindow : Window
{
    public static RoutedCommand OpenFileCommand { get; } = new();
    public static RoutedCommand OpenFolderCommand { get; } = new();

    private CancellationTokenSource? workspaceRequest;
    private CancellationTokenSource? fileRequest;
    private string? workspacePath;
    private TreeViewItem? selectedContainer;

    public MainWindow()
    {
        InitializeComponent();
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

    internal async void OpenStartupPath(string path)
    {
        if (Directory.Exists(path)) await OpenFolderAsync(path);
        else await OpenFileAsync(path);
    }

    private async Task OpenFolderAsync(string path)
    {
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
        base.OnClosed(e);
    }
}