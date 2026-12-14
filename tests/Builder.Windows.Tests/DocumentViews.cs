using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Builder.Windows;

internal static class DocumentViews
{
    internal static void Check(string root)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
                var window = new MainWindow();
                try
                {
                    CheckFileTabs(window, root);
                    CheckRetry(window, root);
                }
                finally { window.Close(); }
            }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }

    private static void CheckFileTabs(MainWindow window, string root)
    {
        var first = Path.Combine(root, "first.txt");
        var second = Path.Combine(root, "second.txt");
        var firstText = string.Join('\n', Enumerable.Repeat(new string('a', 250), 100));
        var secondText = "Second file";
        File.WriteAllText(first, firstText);
        File.WriteAllText(second, secondText);
        window.OpenStartupPath(first);
        window.OpenStartupPath(second);
        var tabs = window.FindName("DocumentTabs") as TabControl;
        if (tabs?.Items.Count != 2 || tabs.SelectedIndex != 1)
            throw new InvalidOperationException("Opening two files should keep both tabs and select the second.");
        WaitFor(window, () => VisibleText(tabs) == secondText);
        var firstTab = (TabItem)tabs.Items[0];
        var secondTab = (TabItem)tabs.Items[1];
        firstTab.IsSelected = true;
        WaitFor(window, () => VisibleText(tabs) == firstText);
        var viewport = FindVisual<TextViewport>((DependencyObject)tabs.SelectedContent)!;
        var scroll = viewport.ScrollOwner!;
        scroll.ScrollToVerticalOffset(300);
        scroll.ScrollToHorizontalOffset(100);
        WaitFor(window, () => scroll.VerticalOffset == 300 && scroll.HorizontalOffset == 100);

        secondTab.IsSelected = true;
        WaitFor(window, () => VisibleText(tabs) == secondText);
        window.OpenStartupPath(Path.Combine(root, ".", "first.txt"));
        WaitFor(window, () => VisibleText(tabs) == firstText && scroll.VerticalOffset == 300 && scroll.HorizontalOffset == 100);
        if (tabs.Items.Count != 2 || tabs.SelectedItem != firstTab)
            throw new InvalidOperationException("Reopening an existing file should select its tab without duplicating it.");

        CheckExtensions(window, tabs, firstTab, secondTab);
        secondTab.IsSelected = true;
        CloseTab(window, firstTab);
        if (tabs.Items.Count != 1 || tabs.SelectedItem != secondTab)
            throw new InvalidOperationException("Closing a background tab should preserve the selected document.");
        WaitFor(window, () => VisibleText(tabs) == secondText);
        CloseTab(window, secondTab);
        if (!tabs.Items.IsEmpty || tabs.Visibility != Visibility.Collapsed ||
            ((FrameworkElement)window.FindName("EmptyDocuments")).Visibility != Visibility.Visible)
            throw new InvalidOperationException("Closing the last document should restore the empty state.");
        Console.WriteLine("PASS multiple documents, independent loading, selection, scroll restoration, duplicate prevention, and tab closing");
    }

    private static void CheckRetry(MainWindow window, string root)
    {
        var path = Path.Combine(root, "not-yet-created.txt");
        window.OpenStartupPath(path);
        var tabs = (TabControl)window.FindName("DocumentTabs");
        var view = (FileDocumentView)tabs.SelectedContent;
        var message = (TextBlock)view.FindName("Message");
        WaitFor(window, () => message.Visibility == Visibility.Visible && message.Text != "Opening file…");
        File.WriteAllText(path, "Now available");
        window.OpenStartupPath(path);
        WaitFor(window, () => VisibleText(tabs) == "Now available");
        if (tabs.Items.Count != 1 || tabs.SelectedContent != view)
            throw new InvalidOperationException("Retrying a failed open should reuse the same tab.");
        Console.WriteLine("PASS reopening a failed document retries the read in its existing tab");
    }

    private static void CheckExtensions(MainWindow window, TabControl tabs, TabItem firstTab, TabItem secondTab)
    {
        if (window.FindName("ViewMenu") is not MenuItem viewMenu ||
            window.FindName("ExtensionsItem") is not MenuItem item || !viewMenu.Items.Contains(item))
            throw new InvalidOperationException("Expected Extensions under the top-level View menu.");

        var explorer = (TreeView)window.FindName("Explorer");

        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
        if (tabs.SelectedItem is not TabItem { Header: "Extensions" } extensions || tabs.Items.Count != 3 ||
            explorer.Visibility != Visibility.Visible)
            throw new InvalidOperationException("Extensions should open as a tab alongside the files and keep Explorer visible.");

        CloseTab(window, extensions);
        if (tabs.Items.Count != 2 || tabs.SelectedItem != secondTab || !tabs.Items.Contains(firstTab))
            throw new InvalidOperationException("Closing the selected tab should fall back to its neighbor without closing files.");
        Console.WriteLine("PASS View → Extensions shares the document tabs and closes independently");
    }

    private static void CloseTab(MainWindow window, TabItem tab)
    {
        var close = FindVisual<Button>(tab);
        if (close is null || AutomationProperties.GetName(close) != $"Close {tab.Header}")
        {
            WaitFor(window, () => (close = FindVisual<Button>(tab)) is not null &&
                AutomationProperties.GetName(close) == $"Close {tab.Header}");
        }
        var label = ((DockPanel)VisualTreeHelper.GetParent(close!)).Children.OfType<TextBlock>().Single();
        if (close!.TranslatePoint(new Point(0, 0), tab).X < label.TranslatePoint(new Point(label.ActualWidth, 0), tab).X)
            throw new InvalidOperationException("The close button should be to the right of the tab title.");
        close.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, close));
    }

    private static string? VisibleText(TabControl tabs)
    {
        var viewport = FindVisual<TextViewport>(tabs);
        return viewport is null ? null :
            (UIElementAutomationPeer.CreatePeerForElement(viewport)?.GetPattern(PatternInterface.Value) as IValueProvider)?.Value;
    }

    private static T? FindVisual<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if ((child as T ?? FindVisual<T>(child)) is { } found) return found;
        }
        return null;
    }

    private static void WaitFor(MainWindow window, Func<bool> condition)
    {
        var layout = (FrameworkElement)window.Content;
        var size = new Size(1000, 650);
        var end = Environment.TickCount64 + 5000;
        do
        {
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            layout.Measure(size);
            layout.Arrange(new Rect(size));
            layout.UpdateLayout();
            if (condition()) return;
            Thread.Sleep(10);
        } while (Environment.TickCount64 < end);
        throw new InvalidOperationException("Timed out waiting for the document tab layout or file content.");
    }
}
