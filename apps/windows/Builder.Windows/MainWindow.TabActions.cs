using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Builder.Windows;

public partial class MainWindow
{
    private void NewFileFromTabBar(object sender, RoutedEventArgs e)
    {
        if (NewFileCommand.CanExecute(null, this)) NewFileCommand.Execute(null, this);
    }

    private void NewFileFromTabBarDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || !NewFileCommand.CanExecute(null, this)) return;
        e.Handled = true;
        NewFileCommand.Execute(null, this);
    }

    private async void CloseTabFromMenu(object sender, RoutedEventArgs e)
    {
        if (ContextTab(sender) is { } tab) await CloseDocumentTabsAsync([tab]);
    }

    private async void CloseAllTabsFromMenu(object sender, RoutedEventArgs e)
    {
        if (ContextTab(sender) is { } tab && DocumentTabs.Items.Contains(tab))
            await CloseDocumentTabsAsync(DocumentTabs.Items.OfType<TabItem>().ToArray());
    }

    private void RememberContextTab(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu)
            menu.Tag = menu.PlacementTarget is FrameworkElement { Tag: TabItem tab } ? new WeakReference<TabItem>(tab) : null;
    }

    private static TabItem? ContextTab(object sender) => sender is MenuItem item &&
        ItemsControl.ItemsControlFromItemContainer(item) is ContextMenu { Tag: WeakReference<TabItem> target } &&
        target.TryGetTarget(out var tab) ? tab : null;

    private async Task CloseDocumentTabsAsync(TabItem[] tabs)
    {
        if (resolvingWindowClose || closingDocumentTabs.Count != 0 || tabs.Any(tab => !DocumentTabs.Items.Contains(tab))) return;
        closingDocumentTabs.UnionWith(tabs);
        try
        {
            // Keep all tabs open if a dirty document cancels the operation. Close the selected tab last
            // to avoid selecting each of the tabs being removed and starting their background work.
            foreach (var tab in tabs)
                if (!await ConfirmCloseDocumentAsync(tab)) return;
            foreach (var tab in tabs.OrderBy(tab => tab.IsSelected).ToArray()) RemoveDocumentTab(tab, restoreFocus: true);
        }
        finally { closingDocumentTabs.Clear(); }
    }

    private void DocumentTabMenuKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Apps && (e.Key != Key.F10 || Keyboard.Modifiers != ModifierKeys.Shift)) return;
        if (e.OriginalSource is not TabItem tab || !DocumentTabs.Items.Contains(tab) || FindTabHeader(tab) is not { } header) return;
        e.Handled = true;
        ShowActionsMenu(header.ContextMenu, header);
    }

    private static DockPanel? FindTabHeader(Visual visual)
    {
        if (visual is DockPanel { Tag: TabItem, ContextMenu: not null } header) return header;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(visual); i++)
            if (VisualTreeHelper.GetChild(visual, i) is Visual child && FindTabHeader(child) is { } found) return found;
        return null;
    }

    private static void ShowActionsMenu(ContextMenu menu, FrameworkElement anchor)
    {
        menu.PlacementTarget = anchor;
        menu.Placement = PlacementMode.Bottom;
        menu.Closed += RestorePlacement;
        menu.IsOpen = true;

        void RestorePlacement(object sender, RoutedEventArgs e)
        {
            menu.Closed -= RestorePlacement;
            _ = menu.Dispatcher.InvokeAsync(() =>
            {
                if (menu.IsOpen) return;
                menu.ClearValue(ContextMenu.PlacementTargetProperty);
                menu.ClearValue(ContextMenu.PlacementProperty);
            }, DispatcherPriority.ContextIdle);
        }
    }
}