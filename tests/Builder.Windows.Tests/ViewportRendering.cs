using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Builder.Core;
using Builder.Windows;

internal static class ViewportRendering
{
    public static void CheckWheel(string root)
    {
        var path = Path.Combine(root, "precise-wheel.txt");
        File.WriteAllText(path, string.Join('\n', Enumerable.Repeat(new string('x', 150), 200)));
        var document = TextDocument.Open(path);
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                RuntimeHelpers.RunClassConstructor(typeof(App).TypeHandle);
                var view = new FileDocumentView();
                view.ShowResult(document, null);
                view.Measure(new Size(400, 300));
                view.Arrange(new Rect(0, 0, 400, 300));
                view.UpdateLayout();
                var viewport = view.Viewport;
                if (viewport.ScrollOwner != view.SourceScroll || viewport.ViewportHeight <= 0)
                    throw new InvalidOperationException("The wheel fixture must use the laid-out document scroller.");

                const int notch = 120;
                const int smallDelta = 15;
                var distance = SystemParameters.WheelScrollLines < 0
                    ? viewport.ViewportHeight
                    : 22 * SystemParameters.WheelScrollLines;
                var maxY = viewport.ExtentHeight - viewport.ViewportHeight;
                var startingOffset = Math.Min(viewport.ViewportHeight, maxY);
                viewport.SetVerticalOffset(startingOffset);
                Wheel(-notch);
                Offset(Math.Min(maxY, startingOffset + distance), "a full wheel notch");
                viewport.SetVerticalOffset(startingOffset);
                for (var i = 1; i <= notch / smallDelta; i++)
                {
                    Wheel(-smallDelta);
                    Offset(Math.Min(maxY, startingOffset + i * distance * smallDelta / notch), $"precision wheel event {i}");
                }
                var afterReverse = Math.Max(0, Math.Min(maxY, startingOffset + distance) - distance * smallDelta / notch);
                Wheel(smallDelta);
                Offset(afterReverse, "a reverse precision wheel event");
                Wheel(0);
                Offset(afterReverse, "a zero wheel event");
                viewport.SetVerticalOffset(0);
                Wheel(smallDelta);
                Wheel(-smallDelta);
                Offset(Math.Min(maxY, distance * smallDelta / notch), "reversing immediately at the top edge");

                viewport.SetVerticalOffset(0);
                var maxX = viewport.ExtentWidth - viewport.ViewportWidth;
                var horizontalDistance = SystemParameters.WheelScrollLines < 0 ? viewport.ViewportWidth : distance;
                viewport.ScrollWheel(-smallDelta, horizontal: true);
                Offset(0, "a horizontal precision step", Math.Min(maxX, horizontalDistance * smallDelta / notch));
                viewport.SetHorizontalOffset(0);
                viewport.ScrollWheel(-notch, horizontal: true);
                Offset(0, "a horizontal full notch", Math.Min(maxX, horizontalDistance));
                Console.WriteLine($"PASS document precision wheel: {smallDelta} delta → {distance * smallDelta / notch:F2} DIPs; one notch → {distance:F2} DIPs");

                using var host = new HwndSource(new HwndSourceParameters("Builder horizontal wheel fixture", 400, 300)
                {
                    PositionX = -500,
                    PositionY = -400,
                    WindowStyle = unchecked((int)0x80000000) // Hidden WS_POPUP.
                });
                view.Width = 400;
                view.Height = 300;
                host.SizeToContent = SizeToContent.WidthAndHeight;
                host.RootVisual = view;
                view.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                view.UpdateLayout();
                var inside = viewport.PointToScreen(new Point(40, 40));
                var breadcrumb = view.DocumentBreadcrumb.PointToScreen(new Point(20, 4));
                if (inside.X >= 0 || inside.Y >= 0 || maxX <= 0)
                    throw new InvalidOperationException("The native wheel fixture must have horizontal overflow and negative screen coordinates.");
                var step = horizontalDistance * smallDelta / notch;
                viewport.SetHorizontalOffset(0);
                viewport.SetVerticalOffset(startingOffset);
                NativeHorizontalWheel(inside, smallDelta);
                Offset(startingOffset, "a native sideways gesture to the right", Math.Min(maxX, step));
                NativeHorizontalWheel(breadcrumb, -smallDelta);
                Offset(startingOffset, "a sideways gesture over the breadcrumb", Math.Min(maxX, step));
                NativeHorizontalWheel(inside, -smallDelta);
                Offset(startingOffset, "a native sideways gesture to the left");
                viewport.SetHorizontalOffset(maxX);
                NativeHorizontalWheel(inside, smallDelta);
                Offset(startingOffset, "a native sideways gesture at the right edge", maxX);
                NativeHorizontalWheel(inside, -smallDelta);
                Offset(startingOffset, "reversing at the right edge", Math.Max(0, maxX - step));
                host.RootVisual = null;
                NativeHorizontalWheel(inside, smallDelta);
                Offset(startingOffset, "a sideways gesture after detaching the editor", Math.Max(0, maxX - step));
                host.RootVisual = view;
                view.UpdateLayout();
                NativeHorizontalWheel(viewport.PointToScreen(new Point(40, 40)), smallDelta);
                Offset(startingOffset, "a sideways gesture after reattaching the editor", maxX);
                Console.WriteLine("PASS native horizontal wheel routes only to the document viewport, preserving vertical position");

                void NativeHorizontalWheel(Point screen, int delta)
                {
                    const int horizontalWheelMessage = 0x020E;
                    var point = (ushort)(int)screen.X | ((int)(ushort)(int)screen.Y << 16);
                    SendMessage(host.Handle, horizontalWheelMessage, delta << 16, point);
                }

                void Wheel(int delta)
                {
                    var args = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, delta) { RoutedEvent = Mouse.PreviewMouseWheelEvent };
                    viewport.RaiseEvent(args);
                    if (args.Handled) return;
                    args.RoutedEvent = Mouse.MouseWheelEvent;
                    viewport.RaiseEvent(args);
                }

                void Offset(double expected, string action, double expectedX = 0)
                {
                    view.UpdateLayout();
                    if (Math.Abs(viewport.VerticalOffset - expected) > 0.01 ||
                        Math.Abs(view.SourceScroll.VerticalOffset - expected) > 0.01 ||
                        Math.Abs(viewport.HorizontalOffset - expectedX) > 0.01 ||
                        Math.Abs(view.SourceScroll.HorizontalOffset - expectedX) > 0.01)
                        throw new InvalidOperationException($"Document scrolling after {action}: expected ({expectedX:F2}, {expected:F2}), got " +
                            $"({viewport.HorizontalOffset:F2}, {viewport.VerticalOffset:F2}); scrollbar offsets " +
                            $"({view.SourceScroll.HorizontalOffset:F2}, {view.SourceScroll.VerticalOffset:F2}).");
                }
            }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
        File.Delete(path);
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint window, int message, nint wParam, nint lParam);

    public static void Check(string root)
    {
        var path = Path.Combine(root, "long.txt");
        File.WriteAllText(path, new string(' ', 32_760) + "BUILDER!");
        var document = TextDocument.Open(path);
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                const int width = 250;
                const int height = 75;
                var viewport = new TextViewport();
                TextElement.SetForeground(viewport, Brushes.Black);
                viewport.ShowDocument(document);
                viewport.Measure(new Size(width, height));
                viewport.Arrange(new Rect(0, 0, width, height));
                viewport.SetHorizontalOffset(double.PositiveInfinity);
                viewport.UpdateLayout();
                var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(viewport);
                var pixels = new byte[width * height * 4];
                bitmap.CopyPixels(pixels, width * 4, 0);
                bool InkAt(int x, int y) => pixels[(y * width + x) * 4 + 3] > 32;
                if (!Enumerable.Range(22, width - 22).Any(x => Enumerable.Range(0, 22).Any(y => InkAt(x, y))) ||
                    Enumerable.Range(0, width).Any(x => Enumerable.Range(22, height - 22).Any(y => InkAt(x, y))))
                    throw new InvalidOperationException($"The end of a maximum-length line must paint on its original row after horizontal scrolling. " +
                        $"Extent {viewport.ExtentWidth}, offset {viewport.HorizontalOffset}; " +
                        $"ink rows: {string.Join(',', Enumerable.Range(0, height).Where(y => Enumerable.Range(0, width).Any(x => InkAt(x, y))))}.");
                Console.WriteLine("PASS Windows rendered pixels at the end of a maximum-length line");
            }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
        File.Delete(path);
    }
}