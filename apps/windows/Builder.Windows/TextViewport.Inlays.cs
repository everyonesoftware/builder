using System.Windows;
using System.Windows.Media;
using Builder.Windows.Extensions;

namespace Builder.Windows;

public sealed partial class TextViewport
{
    // Only the few synthetic rows are stored; source lines are still addressed directly.
    private (int VisualIndex, MsBuildInlay Hint)[] inlays = [];

    internal void ShowInlays(MsBuildInlay[] value)
    {
        if (document is null || (value.Length == 0 && inlays.Length == 0)) return;
        ClearHovers();
        var previousRow = (int)(VerticalOffset / RowHeight);
        var sourceRow = Math.Max(0, previousRow - inlays.Count(entry => entry.VisualIndex < previousRow));
        inlays = value.Select(hint => (Index: document.GetPosition(hint.Offset).Line + (hint.BeforeLine ? 0 : 1), Hint: hint))
            .OrderBy(entry => entry.Index).Select((entry, index) => (entry.Index + index, entry.Hint)).ToArray();
        if (previousRow > 0) VerticalOffset = VisualRowForLine(sourceRow) * RowHeight + VerticalOffset % RowHeight;
        firstRow = -1;
        rows.Clear();
        contentWidth = 0;
        EnsureDocumentationHover();
        ScrollOwner?.InvalidateScrollInfo();
        InvalidateMeasure();
        InvalidateVisual();
    }

    private int VisualRowForLine(int line)
    {
        foreach (var entry in inlays)
        {
            if (entry.VisualIndex > line) break;
            line++;
        }
        return line;
    }

    private PaintRow FormatVisualRow(int index)
    {
        var preceding = 0;
        foreach (var entry in inlays)
        {
            if (entry.VisualIndex > index) break;
            if (entry.VisualIndex == index)
            {
                var text = Format(entry.Hint.Xml);
                text.SetForegroundBrush(InlayBrush());
                return new(null, [text], text.WidthIncludingTrailingWhitespace + Inset, null, null, entry.Hint);
            }
            preceding++;
        }
        return FormatRow(index - preceding);
    }

    private Brush InlayBrush() => SystemParameters.HighContrast ? SystemColors.WindowTextBrush :
        color is SolidColorBrush brush && brush.Color.R + brush.Color.G + brush.Color.B >= 480
            ? Brushes.LightSteelBlue : Brushes.DarkSlateGray;

    private void DrawInlay(DrawingContext drawing, PaintRow row, double origin, double top)
    {
        drawing.PushOpacity(SystemParameters.HighContrast ? 0.45 : 0.26);
        drawing.DrawRoundedRectangle(null, new Pen(InlayBrush(), 1),
            new Rect(origin + Inset - 4, top, row.Width - Inset + 8, RowHeight - 3), 3, 3);
        drawing.Pop();
        drawing.DrawText(row.Fragments[0], new Point(origin + Inset, top));
    }

    private DocumentationSpan? InlayDocumentationAt(Point point)
    {
        var visualRow = VisualRowAt(point);
        var row = visualRow - firstRow;
        if (visualRow < 0 || (uint)row >= (uint)rows.Count || rows[row].Hint is not { } hint) return null;
        var x = point.X - (gutter + Inset - HorizontalOffset);
        return x >= Inset - 4 && x <= rows[row].Width + 4 ? new(-visualRow - 1, 0, hint.Help) : null;
    }
}
