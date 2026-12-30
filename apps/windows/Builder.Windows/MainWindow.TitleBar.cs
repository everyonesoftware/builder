using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace Builder.Windows;

// Builder draws Minimize, Maximize and Close itself so that they fill the title bar. Windows still has to
// know where Maximize is, or it cannot offer its snap layouts there.
public partial class MainWindow
{
    private const int WM_NCHITTEST = 0x84, WM_NCLBUTTONDOWN = 0xA1, WM_NCLBUTTONUP = 0xA2, WM_NCMOUSELEAVE = 0x2A2;
    private const int HTMAXBUTTON = 9;
    // A maximized window hangs past every edge of the screen by this much.
    private const double MaximizedInset = 7;

    private void InitializeTitleBar()
    {
        SourceInitialized += (_, _) => HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(HitTestMaximize);
        StateChanged += (_, _) => ShowWindowState();
        ShowWindowState();
    }

    private void ShowWindowState()
    {
        var maximized = WindowState == WindowState.Maximized;
        ((FrameworkElement)Content).Margin = new Thickness(maximized ? MaximizedInset : 0);
        var name = maximized ? "Restore" : "Maximize";
        MaximizeWindowButton.Content = maximized ? "\uE923" : "\uE922";
        MaximizeWindowButton.ToolTip = name;
        System.Windows.Automation.AutomationProperties.SetName(MaximizeWindowButton, name);
    }

    private void MinimizeWindowClick(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void MaximizeWindowClick(object sender, RoutedEventArgs e) => ToggleMaximized();
    private void CloseWindowClick(object sender, RoutedEventArgs e) => Close();

    private void ToggleMaximized()
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    // Over Maximize, Windows treats the pointer as outside the client area, so WPF sees neither the
    // hover nor the click. Both are passed on here.
    private nint HitTestMaximize(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        switch (message)
        {
            case WM_NCHITTEST:
                var screen = new Point((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
                if (!MaximizeWindowButton.IsVisible ||
                    !new Rect(MaximizeWindowButton.RenderSize).Contains(MaximizeWindowButton.PointFromScreen(screen)))
                {
                    MaximizeWindowButton.Tag = null;
                    break;
                }
                if (MaximizeWindowButton.Tag is null)
                {
                    MaximizeWindowButton.Tag = "Hover";
                    var track = new TrackedMouse { Size = Marshal.SizeOf<TrackedMouse>(), Flags = 0x12, Window = window };
                    TrackMouseEvent(ref track);
                }
                handled = true;
                return HTMAXBUTTON;
            case WM_NCLBUTTONDOWN when wParam == HTMAXBUTTON:
                MaximizeWindowButton.Tag = "Pressed";
                handled = true;
                break;
            case WM_NCLBUTTONUP when wParam == HTMAXBUTTON:
                handled = true;
                if (MaximizeWindowButton.Tag is "Pressed") ToggleMaximized();
                MaximizeWindowButton.Tag = null;
                break;
            case WM_NCMOUSELEAVE:
                MaximizeWindowButton.Tag = null;
                break;
        }
        return 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrackedMouse { public int Size, Flags; public nint Window; public int HoverTime; }

    [DllImport("user32.dll")]
    private static extern bool TrackMouseEvent(ref TrackedMouse track);
}
