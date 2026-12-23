using System.Text.Json;

namespace Builder.Extensions.Lsp;

public readonly record struct LfLspPosition(int Line, int Character);

// Maps physical LF lines and UTF-16 columns for clients that normalize lone CR before sending.
public sealed class LfLspPositions
{
    private readonly string source;
    private readonly int[] starts;

    public LfLspPositions(string source)
    {
        this.source = source;
        var lines = new List<int> { 0 };
        for (var i = 0; i < source.Length; i++)
            if (source[i] == '\n') lines.Add(i + 1);
        starts = [.. lines];
    }

    public bool TryOffset(int line, int character, out int offset)
    {
        offset = 0;
        if ((uint)line >= (uint)starts.Length || character < 0 || character > LineEnd(line) - starts[line])
            return false;
        offset = starts[line] + character;
        return IsBoundary(offset);
    }

    public bool TryPosition(int offset, out LfLspPosition position)
    {
        position = default;
        if ((uint)offset > (uint)source.Length || !IsBoundary(offset)) return false;
        var line = Array.BinarySearch(starts, offset);
        if (line < 0) line = ~line - 1;
        position = new(line, Math.Min(offset, LineEnd(line)) - starts[line]);
        return true;
    }

    public bool TryRange(JsonElement range, out int start, out int length)
    {
        start = length = 0;
        if (!LspJson.TryProperty(range, "start", out var from) || !TryOffset(from, out start) ||
            !LspJson.TryProperty(range, "end", out var to) || !TryOffset(to, out var end) || end < start)
            return false;
        length = end - start;
        return true;
    }

    private bool TryOffset(JsonElement position, out int offset)
    {
        offset = 0;
        return LspJson.TryInt(position, "line", out var line) &&
            LspJson.TryInt(position, "character", out var character) && TryOffset(line, character, out offset);
    }

    private int LineEnd(int line)
    {
        var end = line + 1 < starts.Length ? starts[line + 1] - 1 : source.Length;
        return line + 1 < starts.Length && end > starts[line] && source[end - 1] == '\r' ? end - 1 : end;
    }

    private bool IsBoundary(int offset) => offset == 0 || offset == source.Length ||
        !char.IsHighSurrogate(source[offset - 1]) || !char.IsLowSurrogate(source[offset]);
}