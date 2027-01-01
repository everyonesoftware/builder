using System.Windows;
using System.Windows.Media;
using Builder.Extensions.Api;

namespace Builder.Windows;

internal static class ExtensionArtwork
{
    // Draws an extension's colored vector icon. A shape with neither color takes the given brush.
    internal static DrawingImage Draw(ExtensionIcon icon, Brush? uncolored = null)
    {
        var drawing = new DrawingGroup();
        if (icon.Frame is { } frame)
            drawing.Children.Add(new GeometryDrawing(Brushes.Transparent, null,
                new RectangleGeometry(new Rect(frame.X, frame.Y, frame.Size, frame.Size))));
        foreach (var shape in icon.Shapes)
        {
            var pen = shape.Stroke is null ? null : new Pen(Color(shape.Stroke), shape.StrokeWidth)
                { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round,
                    LineJoin = PenLineJoin.Round };
            var fill = shape.Fill is not null ? Color(shape.Fill)
                : shape.Stroke is null ? uncolored : null;
            drawing.Children.Add(new GeometryDrawing(fill, pen, Geometry.Parse(shape.Path)));
        }
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;

        static Brush Color(string value) =>
            new SolidColorBrush((System.Windows.Media.Color)ColorConverter.ConvertFromString(value));
    }
}
