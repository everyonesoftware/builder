using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Builder.Core;
using Block = Builder.Core.TextDocument.LongLineBlock;

namespace Builder.Windows;

public sealed partial class TextViewport
{
    private sealed class LongRow(Block[] blocks, double pitch)
    {
        public Block[] Blocks { get; } = blocks;
        public double Pitch { get; } = pitch;
        public Dictionary<int, (PaintRow Row, double Scale)> Shaped { get; } = [];
    }

    private static int BlockAt(Block[] blocks, double offset, bool byCell)
    {
        int low = 0, high = blocks.Length - 1;
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if ((byCell ? blocks[mid].Cell : blocks[mid].Start) <= offset) low = mid;
            else high = mid - 1;
        }
        return low;
    }

    private int LongGraphemeBoundary(int line, Block[] blocks, int column, bool forward, bool strict)
    {
        var index = BlockAt(blocks, column, byCell: false);
        if (strict && !forward && column == blocks[index].Start && index > 0) index--;
        var block = blocks[index];
        if (block.Length > TextDocument.LongLineBlockLength)
            return !forward || (!strict && column == block.Start) ? block.Start : block.End;
        var source = document!.GetLine(line).Slice(block.Start, block.Length);
        var previous = block.Start;
        for (var position = block.Start; position < block.End;)
        {
            if (position == column && !strict) return column;
            if (position > column) return forward ? position : previous;
            if (position == column && !forward) return previous;
            previous = position;
            position += StringInfo.GetNextTextElementLength(source[(position - block.Start)..]);
        }
        return forward ? block.End : previous;
    }

    private (PaintRow Row, double Scale) ShapeBlock(PaintRow row, LongRow longRow, int index)
    {
        if (longRow.Shaped.TryGetValue(index, out var shaped)) return shaped;
        var block = longRow.Blocks[index];
        var source = document!.GetLine(row.SourceLine).Slice(block.Start, block.Length);
        // A single oversized grapheme is one display cell. Its original source remains selectable and copyable.
        var text = block.Length > TextDocument.LongLineBlockLength ? "\uFFFD" : source.ToString();
        List<int>? tabs = null;
        for (var tab = text.IndexOf('\t'); tab >= 0; tab = text.IndexOf('\t', tab + 1)) (tabs ??= []).Add(tab);
        var fragment = Format(tabs is null ? text : text.Replace("\t", "    "));
        var width = fragment.WidthIncludingTrailingWhitespace;
        // Fixed block origins let us jump to a distant column without shaping everything before it.
        // Fit proportional fallback glyphs to the same band used by hit-testing and selection.
        var scale = width > 0 ? block.Cells * longRow.Pitch / width : 1;
        shaped = (new(row.Number, [fragment], width, null, null, Tabs: tabs?.ToArray()), scale);
        if (longRow.Shaped.Count >= 16) longRow.Shaped.Clear();
        longRow.Shaped.Add(index, shaped);
        return shaped;
    }

    private void DrawLongRow(DrawingContext drawing, PaintRow row, LongRow longRow, double origin, double top)
    {
        var first = BlockAt(longRow.Blocks, (gutter - origin - FontSizeInDips) / longRow.Pitch, byCell: true);
        for (var i = first; i < longRow.Blocks.Length; i++)
        {
            var x = origin + longRow.Blocks[i].Cell * longRow.Pitch;
            if (x >= ActualWidth) break;
            var (piece, scale) = ShapeBlock(row, longRow, i);
            var fragment = piece.Fragments[0];
            drawing.PushTransform(new ScaleTransform(scale, 1, x, 0));
            drawing.DrawText(fragment, new Point(x, top + row.Number!.Baseline - fragment.Baseline));
            drawing.Pop();
        }
    }

    private void DrawLongSelection(DrawingContext drawing, PaintRow row, LongRow longRow, int from, int to, double top)
    {
        var origin = SourceOrigin;
        var first = Math.Max(BlockAt(longRow.Blocks, from, byCell: false),
            BlockAt(longRow.Blocks, (gutter - origin) / longRow.Pitch, byCell: true));
        for (var i = first; i < longRow.Blocks.Length; i++)
        {
            var block = longRow.Blocks[i];
            var x = origin + block.Cell * longRow.Pitch;
            if (x >= ActualWidth || block.Start >= to) break;
            var (piece, scale) = ShapeBlock(row, longRow, i);
            var (start, end) = BlockSelection(piece, block, from, to);
            drawing.PushTransform(new ScaleTransform(scale, 1, x, 0));
            foreach (var geometry in SelectionGeometry(piece, x, top, start, end))
                drawing.DrawGeometry(SystemColors.HighlightBrush, null, geometry);
            drawing.Pop();
        }
    }

    private static (int Start, int End) BlockSelection(PaintRow piece, Block block, int from, int to) =>
        (DisplayColumn(piece, Math.Max(0, from - block.Start)),
            block.Length > TextDocument.LongLineBlockLength ? 1 : DisplayColumn(piece, Math.Min(block.Length, to - block.Start)));

    private Rect LongSelectionBounds(PaintRow row, LongRow longRow, int from, int to)
    {
        var first = BlockAt(longRow.Blocks, from, byCell: false);
        var last = BlockAt(longRow.Blocks, to - 1, byCell: false);
        var bounds = Bounds(first);
        if (last != first) bounds.Union(Bounds(last));
        return bounds;

        Rect Bounds(int index)
        {
            var block = longRow.Blocks[index];
            var (piece, scale) = ShapeBlock(row, longRow, index);
            var (start, end) = BlockSelection(piece, block, from, to);
            var bounds = DisplayBounds(piece, start, end);
            return bounds.IsEmpty ? Rect.Empty : new(block.Cell * longRow.Pitch + bounds.Left * scale, 0, bounds.Width * scale, 1);
        }
    }

    private int LongCaretAt(PaintRow row, LongRow longRow, double x, int start, out int? character)
    {
        character = null;
        if (x >= row.Width) return start + longRow.Blocks[^1].End;
        var i = BlockAt(longRow.Blocks, x / longRow.Pitch, byCell: true);
        var block = longRow.Blocks[i];
        var (piece, scale) = ShapeBlock(row, longRow, i);
        var localX = (x - block.Cell * longRow.Pitch) / scale;
        var blockStart = start + block.Start;
        if (block.Length > TextDocument.LongLineBlockLength)
        {
            character = blockStart;
            return localX < piece.Width / 2 ? blockStart : blockStart + block.Length;
        }
        if (DisplayHit(piece, localX) is not { } hit) return localX <= 0 ? blockStart : blockStart + block.Length;
        var left = NormalizeCaret(blockStart + SourceColumn(piece, hit));
        character = left;
        var right = Neighbor(left, forward: true);
        var bounds = DisplayBounds(piece, DisplayColumn(piece, left - blockStart), DisplayColumn(piece, right - blockStart));
        return !bounds.IsEmpty && localX < bounds.Left + bounds.Width / 2 ? left : right;
    }

    private double LongCaretX(PaintRow row, LongRow longRow, int column)
    {
        var i = BlockAt(longRow.Blocks, column, byCell: false);
        var block = longRow.Blocks[i];
        var origin = block.Cell * longRow.Pitch;
        if (block.Length > TextDocument.LongLineBlockLength) return origin;
        var (piece, scale) = ShapeBlock(row, longRow, i);
        var lineStart = document!.GetLineStart(row.SourceLine);
        var next = Neighbor(lineStart + column, forward: true) - lineStart;
        var bounds = DisplayBounds(piece, DisplayColumn(piece, column - block.Start), DisplayColumn(piece, next - block.Start));
        return bounds.IsEmpty ? origin : origin + bounds.Left * scale;
    }
}
