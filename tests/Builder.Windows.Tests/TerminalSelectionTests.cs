using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using VirtualTerminal;
using VirtualTerminal.Session;

internal static class TerminalSelectionTests
{
    internal static void RunAutomation()
    {
        using var session = new FixtureSession();
        using var terminal = new TerminalControl { Width = 480, Height = 120, Session = session };
        terminal.Measure(new Size(480, 120));
        terminal.Arrange(new Rect(0, 0, 480, 120));
        session.Receive("Existing terminal output");

        // WPF can create a peer before connecting it to the automation tree.
        var peer = UIElementAutomationPeer.CreatePeerForElement(terminal);
        if (peer?.GetPattern(PatternInterface.Text) is not ITextProvider text ||
            !text.DocumentRange.GetText(-1).Contains("Existing terminal output", StringComparison.Ordinal))
            throw new InvalidOperationException("The new terminal peer must expose output already in the buffer.");

        session.Receive("\r\nNew terminal output");
        terminal.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        if (!text.DocumentRange.GetText(-1).Contains("New terminal output", StringComparison.Ordinal))
            throw new InvalidOperationException("The terminal peer must expose fresh output even while disconnected.");
        Console.WriteLine("PASS WPF terminal automation: preexisting and subsequent output before provider attachment");
    }

    internal static void Run()
    {
        var screen = Color.FromRgb(24, 24, 24);
        var highlight = Color.FromRgb(229, 229, 229);
        var blue = Color.FromRgb(30, 65, 160);
        var green = Color.FromRgb(30, 160, 65);
        const int viewportWidth = 360, viewportHeight = 120;
        using var session = new FixtureSession();
        using var terminal = new TerminalControl
        {
            Width = viewportWidth,
            Height = viewportHeight,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 13,
            Padding = new Thickness(8, 4, 8, 4),
            ScreenBackground = screen,
            ScreenForeground = highlight,
            CursorVisible = false,
            Session = session
        };
        using var source = new HwndSource(new HwndSourceParameters("Terminal selection pixels", viewportWidth, viewportHeight)
        {
            WindowStyle = unchecked((int)0x80000000) // Hidden WS_POPUP, with no non-client area.
        });
        // Keep the same number of test cells regardless of the desktop's DPI.
        source.SizeToContent = SizeToContent.WidthAndHeight;
        source.RootVisual = terminal;
        terminal.UpdateLayout();
        session.Receive("H\u001b[31mH\u001b[33mH\u001b[0;48;2;30;65;160mH"
            + "\u001b[0;38;2;30;160;65;7mH\u001b[0;8mH\u001b[31mH\u001b[0m");
        var idle = Render();
        terminal.SelectAll();
        var selected = Render();

        var failures = new List<string>();
        var cases = new (string Name, int Column, int Row, Color IdleBackground)[]
        {
            ("default", 0, 0, screen), ("ANSI red", 1, 0, screen), ("ANSI yellow", 2, 0, screen),
            ("explicit background", 3, 0, blue), ("inverse", 4, 0, green),
            ("concealed default", 5, 0, screen), ("concealed ANSI", 6, 0, screen),
            ("trailing blank", 7, 0, screen), ("empty row", 0, 1, screen)
        };
        foreach (var (name, column, row, idleBackground) in cases)
        {
            var idlePixels = CellPixels(idle, column, row);
            var selectedPixels = CellPixels(selected, column, row);
            // H leaves most interior pixels at the background color. Sampling the interior
            // avoids assumptions about glyph antialiasing and fractional cell edges.
            var idlePaint = Background(idlePixels);
            var selectedPaint = Background(selectedPixels);
            Console.WriteLine($"{name}: idle {idlePaint}, selected {selectedPaint}");
            Check(idlePaint == idleBackground, $"idle {name}: expected {idleBackground}, got {idlePaint}");
            Check(selectedPaint == highlight, $"selected {name}: expected {highlight}, got {selectedPaint}");
            if (column < 5 && row == 0)
                Check(selectedPixels.Any(c => c.R < 130 && c.R == c.G && c.G == c.B), $"selected {name}: dark text did not paint");
            else
            {
                Check(idlePixels.All(c => c == idleBackground), $"idle {name}: unexpected ink");
                Check(selectedPixels.All(c => c == highlight), $"selected {name}: expected only highlight pixels");
            }
        }
        Check(CellPixels(idle, 1, 0).Any(c => c.R >= 90 && c.R - c.G > 50 && c.G == c.B), "idle red text did not paint red");
        Check(CellPixels(idle, 2, 0).Any(c => c.G >= 90 && c.G - c.B > 50 && c.R == c.G), "idle yellow text did not paint yellow");
        if (failures.Count != 0)
            throw new InvalidOperationException("Terminal selection pixels:\n" + string.Join("\n", failures));
        Console.WriteLine("PASS WPF terminal selection pixels: default, ANSI red/yellow, explicit background, inverse, concealed and blank cells");

        void Check(bool condition, string failure)
        {
            if (!condition) failures.Add(failure);
        }

        RenderTargetBitmap Render()
        {
            terminal.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            terminal.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)terminal.ActualWidth, (int)terminal.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(terminal);
            return bitmap;
        }

        Color[] CellPixels(RenderTargetBitmap bitmap, int column, int row)
        {
            var cell = terminal.CellSize;
            int x = (int)Math.Ceiling(terminal.Padding.Left + column * cell.Width) + 1;
            int y = (int)Math.Ceiling(terminal.Padding.Top + row * cell.Height) + 1;
            int width = (int)Math.Floor(terminal.Padding.Left + (column + 1) * cell.Width) - x - 1;
            int height = (int)Math.Floor(terminal.Padding.Top + (row + 1) * cell.Height) - y - 1;
            if (width <= 0 || height <= 0 || x < 0 || y < 0 || x + width > bitmap.PixelWidth || y + height > bitmap.PixelHeight)
                throw new InvalidOperationException($"Terminal cell ({column}, {row}) sample [{x},{y} {width}×{height}] must be inside the " +
                    $"{bitmap.PixelWidth}×{bitmap.PixelHeight} render (cell: {cell}; DPI scale: {VisualTreeHelper.GetDpi(terminal).DpiScaleX}).");
            var bytes = new byte[width * height * 4];
            bitmap.CopyPixels(new Int32Rect(x, y, width, height), bytes, width * 4, 0);
            var colors = new Color[width * height];
            for (int i = 0; i < colors.Length; i++)
                colors[i] = Color.FromArgb(bytes[4 * i + 3], bytes[4 * i + 2], bytes[4 * i + 1], bytes[4 * i]);
            return colors;
        }

        static Color Background(Color[] pixels) => pixels.GroupBy(c => c).MaxBy(g => g.Count())!.Key;
    }

    private sealed class FixtureSession : TerminalSession
    {
        internal void Receive(string text)
        {
            Decoder.Write(System.Text.Encoding.UTF8.GetBytes(text));
            Decoder.Flush();
            NotifyBufferUpdated();
        }

        protected override void Dispose(bool disposing) { }
    }
}