using System.IO;
using System.Text.Json;
using Builder.Extensions.Api;

namespace Builder.Extensions.Lsp;

/// <summary>Converts UTF-16 LSP analysis for one snapshot into Builder source annotations.</summary>
public static class LspSourceAnalysis
{
    public static SourceAnalysis Decode(string source, JsonElement tokens, JsonElement diagnostics,
        ReadOnlySpan<SourceHighlightKind> legend, CancellationToken cancellation)
    {
        // LSP counts only CR and LF as line breaks. Keep editor-specific row layout out of the adapter.
        List<int> lineStarts = [0];
        for (var index = 0; index < source.Length; index++)
        {
            if ((index & 0x3fff) == 0) cancellation.ThrowIfCancellationRequested();
            if (source[index] is not ('\r' or '\n')) continue;
            if (source[index] == '\r' && index + 1 < source.Length && source[index + 1] == '\n') index++;
            lineStarts.Add(index + 1);
        }

        var values = tokens.EnumerateArray();
        var highlights = new List<SourceHighlight>(tokens.GetArrayLength() / 5);
        int line = 0, column = 0, previousEnd = 0;
        while (values.MoveNext())
        {
            cancellation.ThrowIfCancellationRequested();
            var deltaLine = values.Current.GetInt32();
            var deltaColumn = Next();
            if (deltaLine < 0 || deltaLine >= lineStarts.Count - line || deltaColumn < 0 ||
                (deltaLine == 0 && deltaColumn > int.MaxValue - column))
                throw new InvalidDataException("Invalid LSP semantic token position.");
            line += deltaLine;
            column = deltaLine == 0 ? column + deltaColumn : deltaColumn;
            var length = Next();
            var kind = Next();
            _ = Next(); // token modifiers are not part of this snapshot capability
            var start = Offset(line, column);
            if (start < previousEnd || length <= 0 || length > LineEnd(line) - start || (uint)kind >= (uint)legend.Length)
                throw new InvalidDataException("Invalid LSP semantic token range.");
            highlights.Add(new(start, length, legend[kind]));
            previousEnd = start + length;
        }

        var annotations = new List<SourceDiagnostic>(diagnostics.GetArrayLength());
        foreach (var diagnostic in diagnostics.EnumerateArray())
        {
            cancellation.ThrowIfCancellationRequested();
            var range = diagnostic.GetProperty("range");
            var start = Position(range.GetProperty("start"));
            var end = Position(range.GetProperty("end"));
            if (end < start) throw new InvalidDataException("Invalid LSP diagnostic range.");
            annotations.Add(new(start, end - start, diagnostic.GetProperty("message").GetString() ?? "",
                diagnostic.TryGetProperty("severity", out var severity) && severity.GetInt32() == 1));
        }
        return new(highlights, annotations, []);

        int Next() => values.MoveNext() ? values.Current.GetInt32() : throw new InvalidDataException("Incomplete LSP semantic token.");
        int Position(JsonElement position) => Offset(position.GetProperty("line").GetInt32(), position.GetProperty("character").GetInt32());
        int Offset(int row, int character) => (uint)row < (uint)lineStarts.Count && (uint)character <= (uint)(LineEnd(row) - lineStarts[row])
            ? lineStarts[row] + character : throw new InvalidDataException("Invalid LSP position.");
        int LineEnd(int row)
        {
            if (row + 1 == lineStarts.Count) return source.Length;
            var end = lineStarts[row + 1] - 1;
            return source[end] == '\n' && end > lineStarts[row] && source[end - 1] == '\r' ? end - 1 : end;
        }
    }
}
