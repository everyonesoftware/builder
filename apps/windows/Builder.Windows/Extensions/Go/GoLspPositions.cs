using System.Text.Json;

namespace Builder.Windows.Extensions;

internal readonly record struct GoLspPosition(int Line, int Character);

// gopls counts physical LF lines (not go/token //line directives). Columns are UTF-16.
internal sealed class GoLspPositions
{
    private readonly string source;
    private readonly int[] starts;

    internal GoLspPositions(string source)
    {
        this.source = source;
        var lines = new List<int> { 0 };
        for (var i = 0; i < source.Length; i++)
            if (source[i] == '\n') lines.Add(i + 1);
        starts = [.. lines];
    }

    internal bool TryOffset(int line, int character, out int offset)
    {
        offset = 0;
        if ((uint)line >= (uint)starts.Length || character < 0 || character > LineEnd(line) - starts[line])
            return false;
        offset = starts[line] + character;
        return IsBoundary(offset);
    }

    internal bool TryPosition(int offset, out GoLspPosition position)
    {
        position = default;
        if ((uint)offset > (uint)source.Length || !IsBoundary(offset)) return false;
        var line = Array.BinarySearch(starts, offset);
        if (line < 0) line = ~line - 1;
        position = new(line, Math.Min(offset, LineEnd(line)) - starts[line]);
        return true;
    }

    internal bool TryRange(JsonElement range, out int start, out int length)
    {
        start = length = 0;
        if (!GoLspPayload.TryProperty(range, "start", out var from) || !TryOffset(from, out start) ||
            !GoLspPayload.TryProperty(range, "end", out var to) || !TryOffset(to, out var end) || end < start)
            return false;
        length = end - start;
        return true;
    }

    private bool TryOffset(JsonElement position, out int offset)
    {
        offset = 0;
        return GoLspPayload.TryInt(position, "line", out var line) &&
            GoLspPayload.TryInt(position, "character", out var character) && TryOffset(line, character, out offset);
    }

    private int LineEnd(int line)
    {
        var end = line + 1 < starts.Length ? starts[line + 1] - 1 : source.Length;
        return line + 1 < starts.Length && end > starts[line] && source[end - 1] == '\r' ? end - 1 : end;
    }

    private bool IsBoundary(int offset) => offset == 0 || offset == source.Length ||
        !char.IsHighSurrogate(source[offset - 1]) || !char.IsLowSurrogate(source[offset]);
}
