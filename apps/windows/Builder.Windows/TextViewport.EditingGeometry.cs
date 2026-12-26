using System.Windows;
using System.Windows.Media;

namespace Builder.Windows;

public sealed partial class TextViewport
{
    // The retained layers can change independently of the glyph and inlay drawing.
    private readonly DrawingGroup selectionLayer = new();
    private readonly DrawingGroup caretLayer = new();

    private void RefreshEditingLayers()
    {
        using (var drawing = wordOccurrenceLayer.Open()) DrawWordOccurrences(drawing);
        using (var drawing = selectionLayer.Open()) DrawSelection(drawing);
        using (var drawing = caretLayer.Open()) DrawCaret(drawing);
    }

    private double SourceOrigin => gutter + Inset - HorizontalOffset;
    private static int DisplayColumn(PaintRow row, int column)
    {
        if (row.Tabs is not { } tabs) return column;
        var index = Array.BinarySearch(tabs, column);
        return column + 3 * (index < 0 ? ~index : index);
    }

    private static int SourceColumn(PaintRow row, int display)
    {
        if (row.Tabs is not { } tabs) return display;
        int low = 0, high = tabs.Length;
        while (low < high)
        {
            var mid = (low + high) / 2;
            var tabStart = tabs[mid] + 3 * mid;
            if (display < tabStart) high = mid;
            else if (display < tabStart + 4) return tabs[mid];
            else low = mid + 1;
        }
        return display - 3 * low;
    }

    private PaintRow? VisibleSourceRow(int line)
    {
        var index = VisualRowForLine(line) - firstRow;
        return (uint)index < (uint)rows.Count ? rows[index] : null;
    }

    internal int? CaretAt(Point point) => CaretAt(point, out _);

    private int? CaretAt(Point point, out int? character)
    {
        character = null;
        if (document is null || point.Y < 0 || point.Y >= ViewportHeight) return null;
        PrepareRows();
        var visual = (int)((point.Y + VerticalOffset) / RowHeight);
        if (visual >= document.LineCount + inlays.Length) return document.Text.Length;
        var index = visual - firstRow;
        if ((uint)index >= (uint)rows.Count || rows[index] is not { SourceLine: >= 0 } row) return null;
        return CaretInRow(row, point.X < gutter ? -Inset : point.X - SourceOrigin, out character);
    }

    private int CaretInRow(PaintRow row, double x, out int? character)
    {
        character = null;
        var start = document!.GetLineStart(row.SourceLine);
        if (x < 0) return start;
        if (row.Long is { } longRow) return LongCaretAt(row, longRow, x, start, out character);
        if (DisplayHit(row, x) is not { } display) return x == 0 ? start : start + document.GetLine(row.SourceLine).Length;
        var left = NormalizeCaret(start + SourceColumn(row, display));
        character = left;
        if (x == 0) return start;
        var right = Neighbor(left, forward: true);
        var bounds = DisplayBounds(row, DisplayColumn(row, left - start), DisplayColumn(row, right - start));
        return !bounds.IsEmpty && x < bounds.Left + bounds.Width / 2 ? left : right;
    }

    // Use the same shaped glyph geometry as source hover and painting, including fragment origins.
    private static int? DisplayHit(PaintRow row, double x)
    {
        var offset = 0;
        foreach (var fragment in row.Fragments)
        {
            var width = fragment.WidthIncludingTrailingWhitespace;
            if (x < width) return Find(0, fragment.Text.Length) is { } found ? offset + found : null;
            x -= width;
            offset += fragment.Text.Length;

            int? Find(int start, int end)
            {
                if (start >= end || fragment.BuildHighlightGeometry(new Point(), start, end - start) is not { Bounds: var bounds } ||
                    x < bounds.Left || x >= bounds.Right) return null;
                if (end - start == 1) return start;
                var middle = start + (end - start) / 2;
                if (char.IsLowSurrogate(fragment.Text[middle]) && char.IsHighSurrogate(fragment.Text[middle - 1])) middle--;
                if (middle == start) return start;
                return Find(start, middle) ?? Find(middle, end);
            }
        }
        return null;
    }

    private static Rect DisplayBounds(PaintRow row, int start, int end)
    {
        var bounds = Rect.Empty;
        foreach (var geometry in SelectionGeometry(row, origin: 0, top: 0, start, end)) bounds.Union(geometry.Bounds);
        return bounds;
    }

    private static IEnumerable<Geometry> SelectionGeometry(PaintRow row, double origin, double top, int start, int end,
        double clipLeft = double.NegativeInfinity, double clipRight = double.PositiveInfinity)
    {
        var column = 0;
        foreach (var fragment in row.Fragments)
        {
            if (column >= end || origin >= clipRight) break;
            var width = fragment.WidthIncludingTrailingWhitespace;
            var from = Math.Max(start - column, 0);
            var to = Math.Min(end - column, fragment.Text.Length);
            if (to > from && origin + width > clipLeft &&
                fragment.BuildHighlightGeometry(new Point(origin, top + row.Number!.Baseline - fragment.Baseline),
                    from, to - from) is { } geometry) yield return geometry;
            origin += width;
            column += fragment.Text.Length;
        }
    }

    private double CaretX(PaintRow row, int column)
    {
        var line = row.SourceLine;
        var end = document!.GetLine(line).Length;
        if (column == end) return row.Width;
        if (row.Long is { } longRow) return LongCaretX(row, longRow, column);
        var start = document.GetLineStart(line);
        var next = Neighbor(start + column, forward: true) - start;
        var bounds = DisplayBounds(row, DisplayColumn(row, column), DisplayColumn(row, next));
        return bounds.IsEmpty ? 0 : bounds.Left;
    }

    private void MoveCaretVertically(int line, int direction, bool extend)
    {
        var destination = Math.Clamp(line + direction, 0, document!.LineCount - 1);
        if (destination == line) return;
        PrepareRows();
        preferredColumn ??= CaretX(VisibleSourceRow(line) ?? FormatRow(line), document.GetPosition(CaretOffset).Column);
        var row = VisibleSourceRow(destination) ?? FormatRow(destination);
        MoveCaret(CaretInRow(row, preferredColumn.Value, out _), extend, keepColumn: true);
    }

    private void RevealCaret(bool revealMatch = false)
    {
        if (document is null) return;
        revealAfterMeasure = ViewportWidth <= 0 || ViewportHeight <= 0;
        revealMatchAfterMeasure = revealAfterMeasure && revealMatch;
        if (revealAfterMeasure) return;
        var (line, column) = document.GetPosition(CaretOffset);
        var y = VisualRowForLine(line) * RowHeight;
        if (y < VerticalOffset) SetVerticalOffset(y);
        else if (y + RowHeight > VerticalOffset + ViewportHeight) SetVerticalOffset(y + RowHeight - ViewportHeight);
        PrepareRows();
        if (VisibleSourceRow(line) is not { } row) return;
        var width = ViewportWidth - gutter;
        if (width <= 0) return;
        if (revealMatch && document.HasLongLines && selection.Start != selection.End &&
            document.GetPosition(selection.Anchor) is var anchor && anchor.Line == line)
        {
            var from = Math.Min(anchor.Column, column);
            var to = Math.Max(anchor.Column, column);
            var match = row.Long is { } longRow ? LongSelectionBounds(row, longRow, from, to) :
                DisplayBounds(row, DisplayColumn(row, from), DisplayColumn(row, to));
            if (!match.IsEmpty)
            {
                if (row.Width + 2 * Inset <= width) SetHorizontalOffset(0);
                else if (match.Left < HorizontalOffset || match.Width + 2 * Inset > width) SetHorizontalOffset(match.Left);
                else if (match.Right + 2 * Inset > HorizontalOffset + width) SetHorizontalOffset(match.Right + 2 * Inset - width);
                return;
            }
        }
        var x = CaretX(row, column) + Inset;
        if (x < HorizontalOffset + 1) SetHorizontalOffset(row.Width + 2 * Inset <= width ? 0 : x - Inset);
        else if (x + 2 > HorizontalOffset + width) SetHorizontalOffset(x + Inset - width);
    }

    private void DrawSelection(DrawingContext drawing)
    {
        if (document is null || selection.Start == selection.End) return;
        drawing.PushOpacity(IsKeyboardFocused ? 0.42 : 0.28);
        var y = firstRow * RowHeight - VerticalOffset + 2;
        foreach (var row in rows)
        {
            if (row.SourceLine >= 0)
            {
                var start = document.GetLineStart(row.SourceLine);
                var end = start + document.GetLine(row.SourceLine).Length;
                var from = Math.Max(start, selection.Start);
                var to = Math.Min(end, selection.End);
                if (from < to && row.Long is { } longRow)
                    DrawLongSelection(drawing, row, longRow, from - start, to - start, y);
                else if (from < to)
                    foreach (var geometry in SelectionGeometry(row, SourceOrigin, y, DisplayColumn(row, from - start),
                                 DisplayColumn(row, to - start), gutter, ActualWidth))
                        drawing.DrawGeometry(SystemColors.HighlightBrush, null, geometry);
                if (row.SourceLine + 1 < document.LineCount && from <= end && selection.End > end)
                    drawing.DrawRectangle(SystemColors.HighlightBrush, null, new Rect(SourceOrigin + row.Width, y, FontSizeInDips / 2, RowHeight - 4));
            }
            y += RowHeight;
        }
        drawing.Pop();
    }

    private void DrawCaret(DrawingContext drawing)
    {
        if (!IsKeyboardFocused || document is null) return;
        var (line, column) = document.GetPosition(CaretOffset);
        if (VisibleSourceRow(line) is not { } row) return;
        var x = SourceOrigin + CaretX(row, column);
        var y = VisualRowForLine(line) * RowHeight - VerticalOffset;
        drawing.DrawRectangle(color ?? SystemColors.WindowTextBrush, null, new Rect(x, y + 2, 1.5, RowHeight - 4));
    }
}
