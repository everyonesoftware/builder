using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Builder.Core;
using Builder.Windows;

internal static class ViewportRendering
{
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