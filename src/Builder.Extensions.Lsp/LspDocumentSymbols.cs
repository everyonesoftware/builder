using System.Text.Json;

namespace Builder.Extensions.Lsp;

/// <summary>Reads document symbols from a language server response.</summary>
public static class LspDocumentSymbols
{
    private const int MaxDepth = 24;
    private const int MaxEntries = 4096;

    public static bool IsSupported(JsonElement capabilities) =>
        LspJson.TryProperty(capabilities, "documentSymbolProvider", out var provider) &&
        provider.ValueKind is JsonValueKind.True or JsonValueKind.Object;

    /// <summary>Reads the result array in server order, skipping malformed entries and bounding traversal.
    /// Flat symbols require an exact match with the requested document URI.</summary>
    public static LspDocumentSymbol[] Decode(JsonElement response, string? uri, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!Uri.IsWellFormedUriString(uri, UriKind.Absolute)) uri = null;
        var remaining = MaxEntries;
        var symbols = DecodeArray(response, uri, MaxDepth, ref remaining, cancellation);
        cancellation.ThrowIfCancellationRequested();
        return symbols;
    }

    private static LspDocumentSymbol[] DecodeArray(JsonElement array, string? uri, int levelsLeft,
        ref int remaining, CancellationToken cancellation)
    {
        if (levelsLeft == 0 || remaining == 0 || array.ValueKind != JsonValueKind.Array) return [];

        List<LspDocumentSymbol> symbols = [];
        foreach (var item in array.EnumerateArray())
        {
            cancellation.ThrowIfCancellationRequested();
            if (remaining == 0) break;
            remaining--; // Malformed entries also consume traversal budget.
            var name = ReadString(item, "name");
            if (string.IsNullOrWhiteSpace(name) || !LspJson.TryInt(item, "kind", out var kind) || kind <= 0)
                continue;

            if (LspJson.TryProperty(item, "location", out var location))
            {
                // Do not case-fold paths or accept filesystem aliases for a different document URI.
                if (uri is not null && string.Equals(uri, ReadString(location, "uri"), StringComparison.Ordinal) &&
                    LspJson.TryProperty(location, "range", out var locationRange) &&
                    TryStart(locationRange, out var locationLine, out var locationCharacter))
                    symbols.Add(new(name, null, kind, locationLine, locationCharacter, []));
                continue;
            }

            if (!LspJson.TryProperty(item, "selectionRange", out var range) || !TryStart(range, out var line, out var character))
                continue;

            LspJson.TryProperty(item, "children", out var children);
            symbols.Add(new(name, ReadString(item, "detail"), kind, line, character,
                DecodeArray(children, null, levelsLeft - 1, ref remaining, cancellation)));
        }
        return [.. symbols];
    }

    private static string? ReadString(JsonElement item, string key)
    {
        if (!LspJson.TryProperty(item, key, out var value) || value.ValueKind != JsonValueKind.String)
            return null;

        try { return value.GetString(); }
        catch (InvalidOperationException exception) when (exception is not ObjectDisposedException)
        {
            // The JSON parser can accept escaped lone surrogates that GetString cannot decode.
            return null;
        }
    }

    private static bool TryStart(JsonElement range, out int line, out int character)
    {
        line = character = 0;
        return LspJson.TryProperty(range, "start", out var start) &&
            LspJson.TryInt(start, "line", out line) && line >= 0 &&
            LspJson.TryInt(start, "character", out character) && character >= 0;
    }
}

/// <summary>A document symbol with a zero-based LSP position.</summary>
public sealed record LspDocumentSymbol(string Name, string? Detail, int Kind, int Line, int Character,
    IReadOnlyList<LspDocumentSymbol> Children);
