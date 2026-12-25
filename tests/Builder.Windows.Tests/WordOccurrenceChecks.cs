using System.Diagnostics;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Builder.Core;
using Builder.Windows;

internal static class WordOccurrenceChecks
{
    internal static void Run(string root)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { Check(root); }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }

    private static void Check(string root)
    {
        const int width = 420, height = 280;
        var lines = Enumerable.Repeat("", 60).ToArray();
        lines[0] = "route  route routeName Route route\u0301";
        lines[1] = "\t🧭 route";
        lines[2] = "route_ route_";
        lines[3] = "Route route\u0301";
        lines[40] = "route";
        lines[57] = "route route";
        var path = Path.Combine(root, "word-occurrences.txt");
        File.WriteAllText(path, string.Join("\r\n", lines));
        var doc = TextDocument.Open(path);
        var view = new FileDocumentView { Background = Brushes.White };
        view.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/Builder;component/Scrollbars.xaml"),
        });
        view.Resources["TextFillColorSecondaryBrush"] = Brushes.Black;
        view.Resources["TextFillColorPrimaryBrush"] = Brushes.Black;
        using var host = new HwndSource(new HwndSourceParameters("Builder word occurrence fixture")
        {
            WindowStyle = unchecked((int)0x80000000), // Hidden WS_POPUP.
        });
        host.SizeToContent = SizeToContent.WidthAndHeight;
        view.Width = width;
        view.Height = height;
        host.RootVisual = view;
        view.ShowResult(doc, null);
        var editor = view.Viewport;
        editor.PlaceCaret(6); // Whitespace between the first two words.
        Layout();
        var scroll = view.SourceScroll;
        var bar = (ScrollBar)scroll.Template.FindName("PART_VerticalScrollBar", scroll);
        var track = (Track)bar.Template.FindName("PART_Track", bar);
        var baseline = Render();
        editor.PlaceCaret(2);
        var painted = WaitForPaint((pixels) => BlueRows(pixels).Any(), "caret word and full-file scrollbar marks");
        var sourceTop = editor.TranslatePoint(new Point(), view).Y;
        Require(ChangedOnLine(baseline, painted, 0) && ChangedOnLine(baseline, painted, 1), "Caret word and other visible matches must paint behind the text.");
        Require(!ChangedOnLine(baseline, painted, 2), "A longer identifier with the same prefix must not paint.");
        var top = track.TranslatePoint(new Point(), view).Y;
        var markers = BlueRows(painted);
        var markerLines = new[] { 0, 1, 40, 57 };
        Require(markerLines.All(line => markers.Any(y => Math.Abs(y + .5 - (top + (line + .5) / lines.Length * track.ActualHeight)) < 2)),
            $"The track must show visible and offscreen occurrences at their proportional positions; got {string.Join(',', markers)}.");
        Require(markers.All(y => markerLines.Any(line => Math.Abs(y + .5 - (top + (line + .5) / lines.Length * track.ActualHeight)) < 2)),
            "The track must not mark prefix, differently cased, or combining-mark variants.");
        Require(editor.WordOverview.Lines.SequenceEqual(markerLines), "Only whole words of the same case and spelling belong to the overview.");
        editor.SelectSearchMatch(0, 5);
        var selected = Render();
        Require(FirstWordTint(baseline, painted) < FirstWordTint(baseline, selected), "A caret-word tint must be weaker than real text selection.");
        Require(BlueRows(selected).Length == 0, "A text selection must not publish occurrences for an adjacent word.");
        editor.PlaceCaret(2);
        WaitForPaint(pixels => BlueRows(pixels).SequenceEqual(markers), "the original overview restored after collapsing selection");
        var thumb = track.Thumb;
        var local = track.TranslatePoint(new Point(track.ActualWidth / 2, track.ActualHeight * 1.5 / lines.Length), bar);
        var hit = bar.InputHitTest(local);
        Require(hit is DependencyObject node && IsInside(node, thumb), $"A marker over the thumb must not block hit testing: {hit} at {local}, thumb height {thumb.ActualHeight}.");
        var thumbX = (int)track.TranslatePoint(new Point(track.ActualWidth / 2, 0), view).X;
        var thumbY = (int)(top + track.ActualHeight / 20);
        var channel = painted[(thumbY * width + thumbX) * 4];
        Require(channel is > 0 and < 255, "The scrollbar thumb should paint translucent gray over the white backing.");
        scroll.ScrollToBottom();
        Layout();
        Require(BlueRows(Render()).SequenceEqual(markers), "Scrolling the document must not move the marks.");
        editor.PlaceCaret(6);
        Require(BlueRows(Render()).Length == 0, "Whitespace must clear the marks immediately.");
        editor.PlaceCaret(2);
        editor.ShowEditedDocument(doc.WithText("  changed\n" + string.Join('\n', lines.Skip(1))), 0, lines[0].Length + 2, 10);
        Require(BlueRows(Render()).Length == 0, "An edit must clear marks from the superseded snapshot immediately.");
        editor.PlaceCaret(4);
        WaitForPaint(pixels => BlueRows(pixels).Length > 0, "marks for the edited caret word");
        view.ShowResult(doc.WithText("   "), null);
        Require(BlueRows(Render()).Length == 0, "Replacing the open document must discard its former marks.");
        const string rtlWord = "שלום";
        var rtlLine = string.Join(' ', Enumerable.Repeat(rtlWord, 160));
        view.ShowResult(doc.WithText(rtlLine + new string('\n', 50) + rtlWord), null);
        editor.PlaceCaret(rtlWord.Length); // Separator; keep the same glyph layout with no highlights.
        var rtlPlain = Render();
        editor.PlaceCaret(rtlLine.Length - 2);
        editor.SetHorizontalOffset(0);
        var rtlMarked = WaitForPaint(pixels => BlueRows(pixels).Length > 0, "the bidirectional overview");
        Require(FirstWordTint(rtlPlain, rtlMarked) > 0 && ChangedOnLine(rtlPlain, rtlMarked, 0),
            "Horizontally clipped RTL runs must paint occurrences before the physical right edge, even at high logical offsets.");
        var rtlMarks = BlueRows(rtlMarked);
        editor.SetHorizontalOffset(editor.ExtentWidth / 2);
        Require(BlueRows(Render()).SequenceEqual(rtlMarks), "Horizontal scrolling must not move document marks.");
        Console.WriteLine("PASS native word occurrences: visible pixels, exact matches, proportional scrollbar pixels, thumb hit testing, scrolling, and snapshot invalidation");

        void Layout()
        {
            view.Measure(new Size(width, height));
            view.Arrange(new Rect(0, 0, width, height));
            view.UpdateLayout();
        }

        byte[] Render()
        {
            Layout();
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(view);
            var bytes = new byte[width * height * 4];
            bitmap.CopyPixels(bytes, width * 4, 0);
            return bytes;
        }

        int[] BlueRows(byte[] pixels)
        {
            var x = (int)track.TranslatePoint(new Point(track.ActualWidth / 2, 0), view).X;
            if ((uint)x >= width) return [];
            return Enumerable.Range(0, height).Where(y =>
            {
                var index = (y * width + x) * 4;
                return pixels[index] > pixels[index + 2] + 15;
            }).ToArray();
        }

        bool ChangedOnLine(byte[] before, byte[] after, int line)
        {
            var start = ((int)sourceTop + 22 * line) * width * 4;
            for (var y = 2; y < 20; y++)
            {
                var from = start + (y * width + 35) * 4;
                if (!before.AsSpan(from, 330 * 4).SequenceEqual(after.AsSpan(from, 330 * 4))) return true;
            }
            return false;
        }

        int FirstWordTint(byte[] before, byte[] after)
        {
            var start = editor.TranslatePoint(new Point(), view);
            var sum = 0;
            for (var y = (int)start.Y + 3; y < (int)start.Y + 19; y++)
                for (var x = 35; x < 80; x++)
                    for (var channel = 0; channel < 3; channel++)
                    {
                        var offset = (y * width + x) * 4 + channel;
                        sum += Math.Abs(before[offset] - after[offset]);
                    }
            return sum;
        }

        byte[] WaitForPaint(Func<byte[], bool> condition, string description)
        {
            var clock = Stopwatch.StartNew();
            do
            {
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
                var pixels = Render();
                if (condition(pixels)) return pixels;
                Thread.Sleep(10);
            } while (clock.Elapsed < TimeSpan.FromSeconds(4));
            throw new InvalidOperationException($"Timed out waiting for {description}.");
        }
    }

    private static bool IsInside(DependencyObject hit, DependencyObject ancestor)
    {
        for (DependencyObject? node = hit; node is not null; node = VisualTreeHelper.GetParent(node))
            if (node == ancestor) return true;
        return false;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
