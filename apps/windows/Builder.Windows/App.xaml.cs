using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Builder.Windows;

public partial class App : Application
{
    static App() => EventManager.RegisterClassHandler(typeof(ScrollViewer), Mouse.PreviewMouseWheelEvent,
        new MouseWheelEventHandler(OnPreviewMouseWheel));

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Shift || e.Delta == 0) return;

        e.Handled = true;
        var viewer = (ScrollViewer)sender;
        var right = e.Delta < 0;
        var lines = SystemParameters.WheelScrollLines;
        if (lines < 0)
        {
            if (right) viewer.PageRight();
            else viewer.PageLeft();
            return;
        }

        for (var i = 0; i < lines; i++)
        {
            if (right) viewer.LineRight();
            else viewer.LineLeft();
        }
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        TaskbarRecents.Enable(this);
        var window = new MainWindow();
        window.PathOpened += TaskbarRecents.Add;
        MainWindow = window;
        window.Show();
        await StartWorkspaceAsync(window, e.Args);
    }

    internal static Task StartWorkspaceAsync(MainWindow window, string[] args) =>
        window.RestoreWorkspaceAsync(args is [var path] ? path : null);
}