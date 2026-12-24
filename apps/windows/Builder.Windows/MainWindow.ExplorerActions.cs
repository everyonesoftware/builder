using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Builder.Core;

namespace Builder.Windows;

public partial class MainWindow
{
    private WorkspaceFileActions.Identity? explorerRootIdentity;
    private bool explorerActionInProgress;
    private string? revealExplorerPath;
    internal Func<ExplorerActionDialog, Task>? RunExplorerDialogForTests { get; set; }

    private async void CreateExplorerFileClick(object sender, RoutedEventArgs e) => await RunExplorerActionAsync(SelectedExplorerEntry, createFolder: false);
    private async void CreateExplorerFolderClick(object sender, RoutedEventArgs e) => await RunExplorerActionAsync(SelectedExplorerEntry, createFolder: true);
    private FolderEntry? SelectedExplorerEntry => (Explorer.SelectedItem as ExplorerNode)?.Entry;

    private void ExplorerContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (workspaceFolder is null) e.Handled = true;
    }

    private void OpenExplorerActions(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu } button)
        {
            if (menu.IsOpen) menu.IsOpen = false;
            else ShowActionsMenu(menu, button);
        }
    }

    private void PopulateExplorerActions(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu) return;
        var target = menu.PlacementTarget switch
        {
            TreeViewItem { DataContext: ExplorerNode node } => node.Entry,
            var anchor when anchor == ExplorerActions => SelectedExplorerEntry,
            _ => null,
        };
        menu.Items.Clear();
        var available = explorerRootIdentity is not null && workspaceFolder is not null && !explorerActionInProgress;
        var createHere = available && target is not { IsFolder: true, CanExpand: false };
        Add("Create new file", "\uE7C3", false, createHere);
        Add("Create new folder", "\uE8F4", true, createHere);
        if (target is not null)
        {
            menu.Items.Add(new Separator());
            Add(target.IsFolder ? "Delete folder" : "Delete file", "\uE74D", null, available);
        }

        void Add(string text, string glyph, bool? folder, bool enabled)
        {
            var item = new MenuItem
            {
                Header = text, IsEnabled = enabled,
                Icon = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 14 },
            };
            item.Click += async (_, _) => await RunExplorerActionAsync(target, folder);
            menu.Items.Add(item);
        }
    }

    // null deletes the clicked item. File creation from a file targets its containing folder.
    private async Task RunExplorerActionAsync(FolderEntry? entry, bool? createFolder)
    {
        if (explorerActionInProgress || closingDocumentTabs.Count != 0 || resolvingWindowClose || pendingWorkspaceFolder is not null ||
            workspaceFolder is not { } workspace || workspacePath is not { } root || explorerRootIdentity is not { } rootId ||
            (createFolder is null && entry is null)) return;
        explorerActionInProgress = true;
        try
        {
            bool creating = createFolder.HasValue;
            var path = creating ? entry switch
            {
                { IsFolder: true } => entry.Path,
                not null => Path.GetDirectoryName(entry.Path)!,
                _ => root,
            } : entry!.Path;
            var target = creating && path == root ? new WorkspaceFileActions.Target(root, true, rootId, false) :
                await Task.Run(() => WorkspaceFileActions.Capture(root, rootId, path, creating || entry!.IsFolder));
            if (!ReferenceEquals(workspaceFolder, workspace) || pendingWorkspaceFolder is not null || closingDocumentTabs.Count != 0 || resolvingWindowClose) return;
            if (creating && target.Link) throw new IOException("Select a regular folder rather than a folder link.");

            var affected = creating ? [] : TabsForDeletion(target);
            var hasEdits = affected.Any(tab => tab.Content is FileDocumentView { IsDirty: true });
            var kind = (createFolder ?? target.Folder) ? "folder" : "file";
            var title = creating ? $"Create new {kind}" : $"Delete {kind}?";
            var description = creating ? "Create in:" :
                $"Permanently delete “{entry!.Name}”{(target.Folder && !target.Link ? " and everything inside it" : "")}?";
            if (hasEdits) description += " Unsaved changes in affected tabs will be lost.";
            var dialog = new ExplorerActionDialog(title, description, path, creating ? "Create" : $"Delete {kind}", creating, ApplyAsync);
            if (RunExplorerDialogForTests is { } run)
            {
                try { await run(dialog); }
                finally { dialog.Close(); }
            }
            else
            {
                dialog.Owner = this;
                dialog.ShowDialog();
            }

            async Task ApplyAsync(string name)
            {
                if (!ReferenceEquals(workspaceFolder, workspace) || pendingWorkspaceFolder is not null)
                    throw new IOException("The open workspace changed.");
                if (creating)
                {
                    var isFolder = createFolder!.Value;
                    var created = await Task.Run(() => WorkspaceFileActions.Create(root, rootId, target, name, isFolder));
                    if (!ReferenceEquals(workspaceFolder, workspace)) return;
                    revealExplorerPath = created;
                    if (FindExplorerRow(path) is { } parent) parent.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
                    workspace.RefreshAfterAction(created, isFolder);
                    if (!isFolder) await OpenFileAsync(created);
                    return;
                }
                var current = TabsForDeletion(target);
                if (current.Any(tab => tab.Content is FileDocumentView { PendingSave: not null }))
                    throw new IOException("An affected file is being saved. Wait for the save and try again.");
                if (current.Any(tab => tab.Content is FileDocumentView { IsDirty: true } && (!hasEdits || !affected.Contains(tab))))
                    throw new IOException("An affected tab now has unsaved changes. Reopen this confirmation to review it.");
                try { await Task.Run(() => WorkspaceFileActions.Delete(root, rootId, target)); }
                catch (IOException error) when (target is { Folder: true, Link: false })
                {
                    throw new IOException($"Could not finish deleting the folder. Some contents may have been removed. {error.Message}", error);
                }
                finally { if (ReferenceEquals(workspaceFolder, workspace)) workspace.RefreshAfterAction(target.Path, target.Folder); }
                foreach (var tab in current.OrderBy(tab => tab.IsSelected).ToArray()) RemoveDocumentTab(tab, restoreFocus: false);
            }
        }
        catch (Exception error) when (IsFileError(error))
        {
            if (ReferenceEquals(workspaceFolder, workspace))
                MessageBox.Show(this, error.Message, "Explorer actions", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { explorerActionInProgress = false; }
    }

    private TabItem[] TabsForDeletion(WorkspaceFileActions.Target target) => fileTabs
        .Where(pair => StringComparer.Ordinal.Equals(pair.Key, target.Path) || WorkspaceFileActions.IsCaseAlias(target, pair.Key) ||
            target is { Folder: true, Link: false } && IsInExtensionFolder(target.Path, pair.Key))
        .Select(pair => pair.Value).ToArray();

    private TreeViewItem? FindExplorerRow(string path)
    {
        if (workspacePath is not { } root || root == path) return null;
        var prefixLength = Path.EndsInDirectorySeparator(root) ? root.Length : root.Length + 1;
        ItemsControl listing = Explorer;
        var current = root;
        foreach (var segment in path[prefixLength..].Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, segment);
            var node = listing.Items.OfType<ExplorerNode>().FirstOrDefault(node => node.Entry?.Path == current);
            if (node is null || listing.ItemContainerGenerator.ContainerFromItem(node) is not TreeViewItem row) return null;
            listing = row;
        }
        return listing as TreeViewItem;
    }

    private void ScheduleExplorerReveal()
    {
        if (revealExplorerPath is not { } path) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (revealExplorerPath != path || FindExplorerRow(path) is not { } row) return;
            revealExplorerPath = null;
            var previous = updatingExplorer;
            updatingExplorer = true;
            try { row.SetCurrentValue(TreeViewItem.IsSelectedProperty, true); row.BringIntoView(); }
            finally { updatingExplorer = previous; }
        }, DispatcherPriority.Loaded);
    }
}