using System.Runtime.InteropServices;

internal static class NativeWheel
{
    private const byte Shift = 0x10;
    private const uint KeyUp = 0x0002;
    private const uint Wheel = 0x0800;

    public static void CheckMaximizeHitTarget(nint window)
    {
        const int captionButtonBounds = 5, hitTest = 0x0084, hitMaximize = 9;
        if (DwmGetWindowAttribute(window, captionButtonBounds, out var buttons, Marshal.SizeOf<Rect>()) != 0 ||
            !GetWindowRect(window, out var bounds) || buttons.Right <= buttons.Left)
            throw new InvalidOperationException("Could not read the native caption button bounds.");
        var x = bounds.Left + (buttons.Left + buttons.Right) / 2;
        var y = bounds.Top + (buttons.Top + buttons.Bottom) / 2;
        var point = (nint)((y << 16) | (x & 0xffff));
        if (SendMessage(window, hitTest, 0, point) != hitMaximize)
            throw new InvalidOperationException("Maximize does not expose the native Snap Layouts hit target.");
    }

    public static void Focus(nint window)
    {
        SetForegroundWindow(window);
        if (!SpinWait.SpinUntil(() => GetForegroundWindow() == window, TimeSpan.FromSeconds(2)))
            throw new InvalidOperationException("Could not bring the disposable Builder window to the foreground.");
    }

    internal static void SubmitFocusedDialog(nint window)
    {
        if (window == 0 || GetForegroundWindow() != window)
            throw new InvalidOperationException("The disposable picker is not in the foreground.");
        const byte enter = 0x0D;
        keybd_event(enter, 0, 0, 0);
        keybd_event(enter, 0, KeyUp, 0);
    }

    public static void Run(nint window, int x, int y, int delta, bool shift, Action check)
    {
        if (!GetCursorPos(out var original) || !SetCursorPos(x, y))
            throw new InvalidOperationException("Could not position the mouse over the fixture pane.");
        var shiftPressed = false;
        try
        {
            // Allow WPF to update Mouse.DirectlyOver before sending the wheel event.
            Thread.Sleep(150);
            if (GetForegroundWindow() != window || WindowFromPoint(new Point { X = x, Y = y }) != window)
                throw new InvalidOperationException("The disposable Builder window is not under the mouse.");
            if (shift)
            {
                keybd_event(Shift, 0, 0, 0);
                shiftPressed = true;
            }
            mouse_event(Wheel, 0, 0, delta, 0);
            check();
        }
        finally
        {
            if (shiftPressed) keybd_event(Shift, 0, KeyUp, 0);
            SetCursorPos(original.X, original.Y);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out Rect value, int size);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Rect bounds);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")] private static extern nint SendMessage(nint window, int message, nint wParam, nint lParam);

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, nuint extra);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, int dx, int dy, int data, nuint extra);
}
