using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using Builder.Windows;

internal static class DocumentViews
{
    internal static void Check()
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var window = new MainWindow();
                try { CheckExtensions(window); }
                finally { window.Close(); }
            }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
        Console.WriteLine("PASS View → Extensions opens and closes in the document pane");
    }

    private static void CheckExtensions(MainWindow window)
    {
        if (window.FindName("ViewMenu") is not MenuItem viewMenu ||
            window.FindName("ExtensionsItem") is not MenuItem item || !viewMenu.Items.Contains(item))
            throw new InvalidOperationException("Expected Extensions under the top-level View menu.");

        var file = (FrameworkElement)window.FindName("FileDocument");
        var tool = (FrameworkElement)window.FindName("ToolDocument");
        var title = (TextBlock)window.FindName("ToolDocumentTitle");
        var close = (Button)window.FindName("CloseToolDocumentButton");
        var about = (FrameworkElement)window.FindName("AboutContent");
        var explorer = (TreeView)window.FindName("Explorer");

        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
        if (title.Text != "Extensions" || tool.Visibility != Visibility.Visible ||
            file.Visibility == Visibility.Visible || about.Visibility == Visibility.Visible ||
            explorer.Visibility != Visibility.Visible)
            throw new InvalidOperationException("Extensions should replace the file view, not the Explorer or About content.");

        close.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, close));
        if (file.Visibility != Visibility.Visible || tool.Visibility == Visibility.Visible)
            throw new InvalidOperationException("Closing Extensions should restore the file view.");
    }
}
