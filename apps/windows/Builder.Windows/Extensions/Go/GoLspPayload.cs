using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Builder.Windows.Extensions;

internal static class GoLspPayload
{
    internal static readonly string[] TokenTypes =
    [
        "namespace", "type", "class", "enum", "interface", "struct", "typeParameter", "parameter", "variable", "property",
        "enumMember", "event", "function", "method", "macro", "keyword", "modifier", "comment", "string", "number",
        "regexp", "operator", "decorator", "label",
    ];
    internal static readonly string[] TokenModifiers =
    [
        "declaration", "definition", "readonly", "static", "deprecated", "abstract", "async", "modification",
        "documentation", "defaultLibrary", "array", "bool", "chan", "interface", "map", "number", "pointer", "signature",
        "slice", "string", "struct", "shadowing",
    ];

    internal static bool TryProperty(JsonElement element, string name, out JsonElement value)
    {
        value = default;
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out value);
    }

    internal static bool TryInt(JsonElement element, string name, out int value)
    {
        value = 0;
        return TryProperty(element, name, out var node) && node.ValueKind == JsonValueKind.Number && node.TryGetInt32(out value);
    }

    internal static string? String(JsonElement element, string name) =>
        TryProperty(element, name, out var node) && node.ValueKind == JsonValueKind.String ? node.GetString() : null;

    internal static HighlightSpan[] Highlights(JsonElement result, GoLspPositions map, string[] legend, CancellationToken cancellation)
    {
        if (!TryProperty(result, "data", out var data) || data.ValueKind != JsonValueKind.Array ||
            data.GetArrayLength() % 5 != 0) return [];
        using var items = data.EnumerateArray();
        var highlights = new List<HighlightSpan>();
        int line = 0, column = 0, previousEnd = 0;
        while (items.MoveNext())
        {
            cancellation.ThrowIfCancellationRequested();
            if (!Nonnegative(items.Current, out var lineDelta) || !Next(out var columnDelta) || !Next(out var length) ||
                !Next(out var type) || !Next(out _) || lineDelta > int.MaxValue - line ||
                (lineDelta == 0 && columnDelta > int.MaxValue - column)) return [];
            line += lineDelta;
            column = lineDelta == 0 ? column + columnDelta : columnDelta;
            if (length == 0 || length > int.MaxValue - column || (uint)type >= (uint)legend.Length ||
                !map.TryOffset(line, column, out var start) || !map.TryOffset(line, column + length, out var end) ||
                start < previousEnd) continue;
            var kind = legend[type] switch
            {
                "keyword" or "modifier" => 0,
                "string" or "regexp" => 1,
                "comment" => 2,
                "type" or "class" or "enum" or "interface" or "struct" or "typeParameter" or "enumMember" or
                "function" or "method" or "macro" or "number" or "namespace" => 3,
                _ => -1,
            };
            if (kind < 0) continue;
            highlights.Add(new(start, length, kind));
            previousEnd = end;
        }
        return [.. highlights];

        bool Next(out int value)
        {
            value = 0;
            return items.MoveNext() && Nonnegative(items.Current, out value);
        }
    }

    internal static SourceDiagnostic[] Diagnostics(JsonElement entries, GoLspPositions map)
    {
        if (entries.ValueKind != JsonValueKind.Array) return [];
        var diagnostics = new List<SourceDiagnostic>();
        foreach (var entry in entries.EnumerateArray())
        {
            if (diagnostics.Count == 1024) break;
            if (!TryProperty(entry, "range", out var range) || !map.TryRange(range, out var start, out var length) ||
                String(entry, "message") is not { } raw || Clean(raw, 2048) is not { Length: > 0 } message) continue;
            diagnostics.Add(new(start, length, message, TryInt(entry, "severity", out var severity) && severity == 1));
        }
        // The viewport indexes disjoint spans. Merge overlaps without losing distinct messages
        // or shrinking a merged range; keep insertion-point diagnostics when not covered.
        var ordered = diagnostics.OrderBy(d => d.Start).ThenByDescending(d => d.Length).ToArray();
        var merged = new List<SourceDiagnostic>(ordered.Length);
        for (var i = 0; i < ordered.Length;)
        {
            var first = ordered[i++];
            var end = first.Start + first.Length;
            var error = first.IsError;
            var message = first.Message;
            if (i < ordered.Length && Overlaps(ordered[i]))
            {
                var messages = new StringBuilder(message);
                var seen = new HashSet<string>(StringComparer.Ordinal) { message };
                while (i < ordered.Length && Overlaps(ordered[i]))
                {
                    var next = ordered[i++];
                    end = Math.Max(end, next.Start + next.Length);
                    error |= next.IsError;
                    if (messages.Length + next.Message.Length < 8192 && seen.Add(next.Message))
                        messages.Append('\n').Append(next.Message);
                }
                message = messages.ToString();
            }
            merged.Add(new(first.Start, end - first.Start, message, error));

            bool Overlaps(SourceDiagnostic next) => next.Start == first.Start || next.Start < end;
        }
        return [.. merged];
    }

    internal static DocumentationSpan? Hover(JsonElement result, GoLspPositions map, string source, int offset)
    {
        if (!TryProperty(result, "contents", out var contents) || String(contents, "kind") != "plaintext" ||
            String(contents, "value") is not { } raw || Clean(raw, 8192) is not { Length: > 0 } text) return null;

        int start, length;
        if (TryProperty(result, "range", out var range) && range.ValueKind != JsonValueKind.Null)
        {
            if (!map.TryRange(range, out start, out length) || offset < start || offset >= start + length) return null;
        }
        else
        {
            // Hover range is optional. Only synthesize a range on a source word under the pointer.
            if ((uint)offset >= (uint)source.Length || !IsWord(source[offset])) return null;
            start = offset;
            var end = offset + 1;
            while (start > 0 && IsWord(source[start - 1])) start--;
            while (end < source.Length && IsWord(source[end])) end++;
            length = end - start;
        }
        var separator = text.IndexOf("\n\n", StringComparison.Ordinal);
        var title = Clean(source.AsSpan(start, length), 256);
        var signature = separator >= 0 ? text[..separator] : text;
        var description = separator >= 0 ? text[(separator + 2)..].Trim() : "";
        return new(start, length, new(title.Length == 0 ? "Go" : title, description, null, Signature: signature));
    }

    private static bool IsWord(char c) => c == '_' || char.IsLetterOrDigit(c) || char.IsSurrogate(c);

    private static bool Nonnegative(JsonElement node, out int value)
    {
        value = 0;
        return node.ValueKind == JsonValueKind.Number && node.TryGetInt32(out value) && value >= 0;
    }

    // The UI consumes plain TextBlock strings only. Drop control and formatting characters,
    // including bidi overrides, and bound each field at a Unicode scalar boundary.
    private static string Clean(ReadOnlySpan<char> text, int limit)
    {
        var clean = new StringBuilder(Math.Min(text.Length, limit));
        foreach (var rune in text.EnumerateRunes())
        {
            if (clean.Length + rune.Utf16SequenceLength > limit) break;
            if (rune.Value is '\t' or '\n' || Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Control or UnicodeCategory.Format))
                clean.Append(rune.ToString());
        }
        return clean.ToString().Trim();
    }
}
