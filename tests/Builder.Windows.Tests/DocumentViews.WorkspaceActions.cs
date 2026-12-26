using System.Diagnostics;
using System.IO;
using System.Windows.Automation;
using System.Windows;
using System.Windows.Controls;
using Builder.Windows;

internal static partial class DocumentViews
{
    private static void CheckWorkspaceActions(MainWindow window, string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "workspace-actions")).FullName;
        var first = Path.Combine(folder, "first.txt");
        var second = Path.Combine(folder, "second.txt");
        File.WriteAllText(first, "first");
        File.WriteAllText(second, "second");
        foreach (var path in new[] { folder, first, second })
        {
            var load = window.OpenStartupPath(path);
            WaitFor(window, () => load.IsCompleted);
            load.GetAwaiter().GetResult();
        }
        var tabs = (TabControl)window.FindName("DocumentTabs");
        var firstTab = (TabItem)tabs.Items[0];
        var secondTab = (TabItem)tabs.Items[1];
        var header = (FrameworkElement)FindVisual<Button>(firstTab)!.Parent;
        var menu = header.ContextMenu ?? throw new Exception("Document header must expose a context menu.");
        menu.PlacementTarget = header;
        menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent, menu));
        CheckActionLabels(menu, "_New File", "Close", "Close all");
        if (tabs.SelectedItem != secondTab) throw new Exception("Opening the inactive tab's menu must not select it.");
        ClickAction(menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "_New File")));
        if (tabs.Items.Count != 3 || !tabs.Items.Contains(firstTab) || !tabs.Items.Contains(secondTab) ||
            tabs.SelectedItem is not TabItem { Tag: null, Content: FileDocumentView { Document.Text: "", IsDirty: false } } draft)
            throw new Exception("New File on an inactive tab must select a blank untitled document and leave both files open.");
        CloseTab(window, draft);
        tabs.SelectedItem = secondTab;
        Console.WriteLine("PASS tab header context menu opens an untitled document from an inactive file tab");
        ClickAction(menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Close")));
        if (tabs.Items.Count != 1 || tabs.SelectedItem != secondTab || !File.Exists(first))
            throw new Exception("Close must close only the tab that owns the menu, without deleting its file.");
        var reopen = window.OpenStartupPath(first);
        WaitFor(window, () => reopen.IsCompleted);
        reopen.GetAwaiter().GetResult();
        var secondHeader = (FrameworkElement)FindVisual<Button>(secondTab)!.Parent;
        secondHeader.ContextMenu.PlacementTarget = secondHeader;
        secondHeader.ContextMenu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent, secondHeader.ContextMenu));
        var closeAll = secondHeader.ContextMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Close all"));
        var dirtyView = (FileDocumentView)secondTab.Content;
        if (dirtyView.Viewport.ReplaceText?.Invoke(0, 6, "draft") != true || !dirtyView.IsDirty)
            throw new Exception("Fixture document must have an unsaved draft.");
        try
        {
            window.ConfirmUnsavedForTests = name =>
            {
                var other = (FileDocumentView)((TabItem)tabs.SelectedItem).Content;
                if (name != "second.txt" || other.Viewport.ReplaceText?.Invoke(0, 5, "late edit") != false)
                    throw new Exception("Close all must prevent edits to other tabs while confirming the batch.");
                return MessageBoxResult.Cancel;
            };
            ClickAction(closeAll);
            if (tabs.Items.Count != 2 || !dirtyView.IsDirty || File.ReadAllText(second) != "second")
                throw new Exception("Cancel from the unsaved-changes prompt must preserve every tab and keep the draft.");
            window.ConfirmUnsavedForTests = _ => MessageBoxResult.No;
            ClickAction(closeAll);
        }
        finally
        {
            if (tabs.Items.Contains(secondTab) && dirtyView.IsDirty) dirtyView.Viewport.ReplaceText?.Invoke(0, 5, "second");
            window.ConfirmUnsavedForTests = null;
        }
        if (tabs.Items.Count != 0 || !File.Exists(second) || ((TreeView)window.FindName("Explorer")).Items.Count != 2)
            throw new Exception("Close all must close the tabs but leave the workspace and its files intact.");
        Console.WriteLine("PASS workspace actions: close an inactive tab, cancel Close all without losing a draft, then discard and close all without changing files");

        foreach (var name in new[] { "CreateExplorerFile", "CreateExplorerFolder", "ExplorerActions" })
            if (window.FindName(name) is not Button { IsEnabled: true })
                throw new Exception($"The workspace header must expose the enabled {name} button.");

        var tree = (TreeView)window.FindName("Explorer");
        var rootMenu = ExplorerMenu(tree);
        CheckActionLabels(rootMenu, "Create new file", "Create new folder");
        var firstRow = Row(tree, first);
        var fileMenu = ExplorerMenu(firstRow);
        CheckActionLabels(fileMenu, "Create new file", "Create new folder", "Delete file");
        if (tabs.Items.Count != 0) throw new Exception("Opening the menu on a file must not open it in the editor.");

        void RunAction(Action click, Func<ExplorerActionDialog, Task<bool>> check)
        {
            Task? pending = null;
            window.RunExplorerDialogForTests = dialog =>
            {
                var result = check(dialog);
                pending = result;
                return result;
            };
            try
            {
                click();
                WaitFor(window, () => pending?.IsCompleted == true);
                pending!.GetAwaiter().GetResult();
            }
            finally { window.RunExplorerDialogForTests = null; }
        }

        var newFolder = Path.Combine(folder, "New folder");
        RunAction(() => ClickAction((MenuItem)rootMenu.Items[1]), async dialog =>
        {
            SetName(dialog, "CON.txt");
            if (await dialog.TrySubmitAsync() || ((TextBlock)dialog.FindName("ActionError")).Visibility != Visibility.Visible)
                throw new Exception("Invalid Windows names must be rejected inline.");
            SetName(dialog, "New folder");
            return await dialog.TrySubmitAsync() || throwAction(dialog);
        });
        WaitFor(window, () => Directory.Exists(newFolder) && (tree.SelectedItem as ExplorerNode)?.Entry?.Path == newFolder);

        var newFile = Path.Combine(newFolder, "new.txt");
        var createFile = (Button)window.FindName("CreateExplorerFile");
        RunAction(() => createFile.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)), async dialog =>
        {
            if (((TextBlock)dialog.FindName("TargetPath")).Text != newFolder)
                throw new Exception("Toolbar create must target the selected folder.");
            SetName(dialog, "new.txt");
            return await dialog.TrySubmitAsync() || throwAction(dialog);
        });
        WaitFor(window, () => File.Exists(newFile) && tabs.SelectedItem is TabItem { Tag: string path } && path == newFile);
        if (new FileInfo(newFile).Length != 0) throw new Exception("Create new file must create an empty file.");

        var folderRow = Row(tree, newFolder);
        var folderMenu = ExplorerMenu(folderRow);
        CheckActionLabels(folderMenu, "Create new file", "Create new folder", "Delete folder");
        RunAction(() => ClickAction((MenuItem)folderMenu.Items[0]), async dialog =>
        {
            File.WriteAllText(newFile, "preserve me");
            SetName(dialog, "NEW.TXT");
            if (await dialog.TrySubmitAsync() || File.ReadAllText(newFile) != "preserve me")
                throw new Exception("Create must not replace a file with a colliding name.");
            return false;
        });

        WaitFor(window, () => folderRow.Items.OfType<ExplorerNode>().Any(node => node.Entry?.Path == newFile));
        var newFileMenu = ExplorerMenu(Row(folderRow, newFile));
        RunAction(() => ClickAction((MenuItem)newFileMenu.Items[3]), dialog =>
        {
            if (((TextBlock)dialog.FindName("TargetPath")).Text != newFile)
                throw new Exception("Delete must identify the exact clicked file.");
            return Task.FromResult(false);
        });
        if (!File.Exists(newFile) || tabs.Items.Count != 1) throw new Exception("Cancelling deletion must leave the file and tab intact.");
        var aliasOpen = window.OpenStartupPath(Path.Combine(newFolder, "NEW.TXT"));
        WaitFor(window, () => aliasOpen.IsCompleted);
        aliasOpen.GetAwaiter().GetResult();
        if (tabs.Items.Count != 2) throw new Exception("The case-alias fixture must open a separate tab.");
        RunAction(() => ClickAction((MenuItem)newFileMenu.Items[3]), async dialog => await dialog.TrySubmitAsync() || throwAction(dialog));
        WaitFor(window, () => !File.Exists(newFile) && tabs.Items.Count == 0);
        if (!File.Exists(first) || !File.Exists(second)) throw new Exception("Delete file must preserve its neighbors.");

        var outside = Directory.CreateDirectory(Path.Combine(root, "outside-action-folder")).FullName;
        var outsideFile = Path.Combine(outside, "keep.txt");
        File.WriteAllText(outsideFile, "outside");
        var link = Path.Combine(newFolder, "junction");
        using (var junction = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{outside}\"") { CreateNoWindow = true }))
        {
            junction!.WaitForExit();
            if (junction.ExitCode != 0) throw new Exception("Could not create the junction fixture.");
        }
        try
        {
            var child = Path.Combine(newFolder, "child.txt");
            File.WriteAllText(child, "inside");
            var load = window.OpenStartupPath(child);
            WaitFor(window, () => load.IsCompleted);
            load.GetAwaiter().GetResult();
            folderMenu = ExplorerMenu(Row(tree, newFolder));
            RunAction(() => ClickAction((MenuItem)folderMenu.Items[3]), async dialog => await dialog.TrySubmitAsync() || throwAction(dialog));
            WaitFor(window, () => !Directory.Exists(newFolder) && tabs.Items.Count == 0 &&
                !tree.Items.OfType<ExplorerNode>().Any(node => node.Entry?.Path == newFolder));
            if (File.ReadAllText(outsideFile) != "outside" || !File.Exists(first))
                throw new Exception("Recursive deletion must remove the junction itself, never its target or a sibling.");
        }
        finally { if (Directory.Exists(link)) Directory.Delete(link); }

        fileMenu = ExplorerMenu(Row(tree, second));
        RunAction(() => ClickAction((MenuItem)fileMenu.Items[3]), async dialog =>
        {
            File.Move(second, second + ".old");
            File.WriteAllText(second, "replacement");
            if (await dialog.TrySubmitAsync() || File.ReadAllText(second) != "replacement")
                throw new Exception("A same-name replacement after confirmation opened must survive.");
            return false;
        });
        Console.WriteLine("PASS Explorer creates and deletes inside the workspace, preserves duplicates and canceled or replaced targets, and never follows a junction during deletion");

        static bool throwAction(ExplorerActionDialog dialog) => throw new Exception(((TextBlock)dialog.FindName("ActionError")).Text);
        static void SetName(ExplorerActionDialog dialog, string name) => ((TextBox)dialog.FindName("ItemName")).Text = name;
        TreeViewItem Row(ItemsControl parent, string path)
        {
            TreeViewItem? item = null;
            WaitFor(window, () => (item = parent.ItemContainerGenerator.ContainerFromItem(parent.Items.OfType<ExplorerNode>()
                .FirstOrDefault(node => node.Entry?.Path == path)) as TreeViewItem) is not null);
            return item!;
        }
    }

    private static ContextMenu ExplorerMenu(FrameworkElement anchor)
    {
        var menu = anchor.ContextMenu ?? throw new Exception("Explorer actions menu is missing.");
        menu.PlacementTarget = anchor;
        menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent, menu));
        return menu;
    }

    private static void ClickAction(MenuItem item) => item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));

    private static void CheckActionLabels(ContextMenu menu, params string[] expected)
    {
        var actual = menu.Items.OfType<MenuItem>().Select(item => item.Header as string).ToArray();
        if (!actual.SequenceEqual(expected))
            throw new Exception($"Expected context actions {string.Join(", ", expected)}; got {string.Join(", ", actual)}.");
    }
}