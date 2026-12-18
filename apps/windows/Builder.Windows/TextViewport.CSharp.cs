using System.Windows;

namespace Builder.Windows;

public sealed partial class TextViewport
{
    // Use the same formatted rows as drawing, including scroll, tabs and shaped glyphs.
    internal int? CSharpSourceOffsetAt(Point point) => SourceOffsetAt(point);

    internal int? SourceOffsetAt(Point point)
    {
        if (document is null || inlays.Length != 0) return null;
        PrepareRows();
        var visual = VisualRowAt(point);
        var index = visual - firstRow;
        if (visual < 0 || (uint)index >= (uint)rows.Count) return null;
        var row = rows[index];
        var x = point.X - SourceOrigin;
        if (x < 0 || DisplayHit(row, x) is not { } display) return null;
        var start = document.GetLineStart(row.SourceLine);
        var offset = NormalizeCaret(start + SourceColumn(row, display));
        return offset >= document.Text.Length || char.IsWhiteSpace(document.Text[offset]) ? null : offset;
    }
}
