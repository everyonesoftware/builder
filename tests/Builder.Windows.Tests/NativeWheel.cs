using System.Runtime.InteropServices;

internal static class NativeWheel
{
    private const byte Shift = 0x10;
    private const uint KeyUp = 0x0002;
    private const uint Wheel = 0x0800;

    public static void Focus(nint window)
    {
        SetForegroundWindow(window);
        if (!SpinWait.SpinUntil(() => GetForegroundWindow() == window, TimeSpan.FromSeconds(2)))
            throw new InvalidOperationException("Could not bring the disposable Builder window to the foreground.");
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

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, nuint extra);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, int dx, int dy, int data, nuint extra);
}
