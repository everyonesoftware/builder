using System.IO;
using System.Text;
using System.Text.Json;
using Builder.Extensions.Lsp;

namespace Builder.Extensions.Json;

/// <summary>Runs the built-in JSON language server over caller-owned streams.</summary>
public static class JsonLanguageServer
{
    private const string ProtocolVersion = "2.0";
    private const int MaxSemanticTokens = 250_000;
    internal static readonly string[] TokenTypes = ["property", "string", "number", "keyword"];

    public static async Task<int> RunAsync(Stream input, Stream output)
    {
        var connection = new LspConnection(input, output);
        var documents = new Dictionary<string, string>(StringComparer.Ordinal);
        var initialized = false;
        var shutdown = false;
        try
        {
            while (true)
            {
                JsonElement? frame;
                try
                {
                    frame = await connection.ReadAsync().ConfigureAwait(false);
                }
                catch (JsonException)
                {
                    await WriteErrorAsync(connection, null, -32700, "Parse error.").ConfigureAwait(false);
                    continue;
                }

                if (frame is not { } message)
                    return shutdown ? 0 : 1;

                var id = Property(message, "id");
                var hasId = id.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Null;
                var method = StringProperty(message, "method");
                if (StringProperty(message, "jsonrpc") != ProtocolVersion || method is null || (!hasId && id.ValueKind != JsonValueKind.Undefined))
                {
                    await WriteErrorAsync(connection, hasId ? id : null, -32600, "Invalid request.").ConfigureAwait(false);
                    continue;
                }

                if (!hasId && method == "exit")
                    return shutdown ? 0 : 1;
                if (shutdown)
                {
                    if (hasId)
                        await WriteErrorAsync(connection, id, -32600, "Server has shut down.").ConfigureAwait(false);
                    continue;
                }

                if (initialized is false && method != "initialize")
                {
                    if (hasId)
                        await WriteErrorAsync(connection, id, -32002, "Server has not been initialized.").ConfigureAwait(false);
                    continue;
                }

                var document = Property(Property(message, "params"), "textDocument");
                var uri = StringProperty(document, "uri");
                switch (method)
                {
                    case "initialize" when hasId && !initialized:
                        initialized = true;
                        await WriteResultAsync(connection, id, new
                        {
                            capabilities = new
                            {
                                positionEncoding = "utf-16",
                                textDocumentSync = new { openClose = true, change = 0 },
                                semanticTokensProvider = new
                                {
                                    legend = new { tokenTypes = TokenTypes, tokenModifiers = Array.Empty<string>() },
                                    full = true
                                }
                            }
                        }).ConfigureAwait(false);
                        break;
                    case "textDocument/didOpen" when !hasId && uri is not null && StringProperty(document, "text") is { } text:
                        var versionField = Property(document, "version");
                        var version = versionField.ValueKind == JsonValueKind.Number && versionField.TryGetInt32(out var number) ? number : (int?)null;
                        documents[uri] = text;
                        var diagnostic = FindDiagnostic(text);
                        await PublishDiagnosticsAsync(connection, uri, version, diagnostic is null ? [] : [diagnostic]).ConfigureAwait(false);
                        break;
                    case "textDocument/semanticTokens/full" when hasId:
                        if (uri is null)
                            await WriteErrorAsync(connection, id, -32602, "Missing text document URI.").ConfigureAwait(false);
                        else
                            await WriteResultAsync(connection, id, new { data = documents.TryGetValue(uri, out var source) ? GetSemanticTokens(source) : [] }).ConfigureAwait(false);
                        break;
                    case "textDocument/didClose" when !hasId && uri is not null:
                        documents.Remove(uri);
                        await PublishDiagnosticsAsync(connection, uri, null, []).ConfigureAwait(false);
                        break;
                    case "shutdown" when hasId:
                        shutdown = true;
                        await WriteResultAsync<object?>(connection, id, null).ConfigureAwait(false);
                        break;
                    default:
                        // Notifications have no response, including initialized, $/setTrace and $/cancelRequest.
                        if (hasId)
                            await WriteErrorAsync(connection, id, -32601, "Method not supported.").ConfigureAwait(false);
                        break;
                }
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException)
        {
            return 1;
        }
    }

    private static Task WriteResultAsync<T>(LspConnection connection, JsonElement id, T result) =>
        connection.WriteAsync(new { jsonrpc = ProtocolVersion, id, result });

    private static Task WriteErrorAsync(LspConnection connection, JsonElement? id, int code, string message) =>
        connection.WriteAsync(new { jsonrpc = ProtocolVersion, id, error = new { code, message } });

    private static Task PublishDiagnosticsAsync(LspConnection connection, string uri, int? version, Diagnostic[] diagnostics)
    {
        var parameters = version is { } number ? (object)new { uri, version = number, diagnostics } : new { uri, diagnostics };
        return connection.WriteAsync(new { jsonrpc = ProtocolVersion, method = "textDocument/publishDiagnostics", @params = parameters });
    }

    private static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var property) ? property : default;

    private static string? StringProperty(JsonElement element, string name) =>
        Property(element, name) is { ValueKind: JsonValueKind.String } property ? property.GetString() : null;

    private sealed record Position(int Line, int Character);
    private sealed record Range(Position Start, Position End);
    private sealed record Diagnostic(Range Range, string Message, string Source = "json", int Severity = 1);

    private static Diagnostic? FindDiagnostic(string text)
    {
        var utf8 = Encoding.UTF8.GetBytes(text);
        try
        {
            // Keep the default strict grammar but avoid diagnosing valid JSON solely for nesting depth.
            var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { MaxDepth = int.MaxValue });
            while (reader.Read()) { }
            return null;
        }
        catch (JsonException error)
        {
            var range = DiagnosticRange(utf8, error.LineNumber ?? 0, error.BytePositionInLine ?? 0);
            const string locationSuffix = " LineNumber:";
            var suffix = error.Message.LastIndexOf(locationSuffix, StringComparison.Ordinal);
            var description = suffix < 0 ? error.Message : error.Message[..suffix];
            // Some runtime messages quote the entire offending literal. Do not echo
            // document-sized snippets (or line breaks) into a tooltip or back over stdio.
            if (description.Length > 160 || description.AsSpan().ContainsAny('\r', '\n'))
                description = "Invalid JSON token.";
            return new Diagnostic(range, description);
        }
    }

    private static Range DiagnosticRange(ReadOnlySpan<byte> utf8, long jsonLine, long jsonColumn)
    {
        // Utf8JsonReader counts only LF as a new line and reports byte columns. Recover the
        // byte offset first, then count LSP CRLF/CR/LF lines and UTF-16 code units.
        var offset = 0;
        for (var line = 0L; line < jsonLine && offset < utf8.Length; line++)
        {
            var newline = utf8[offset..].IndexOf((byte)'\n');
            offset = newline < 0 ? utf8.Length : offset + newline + 1;
        }
        offset += (int)Math.Clamp(jsonColumn, 0, utf8.Length - offset);
        if (offset > 0 && offset < utf8.Length && utf8[offset] == '\n' && utf8[offset - 1] == '\r')
            offset--;
        while (offset > 0 && offset < utf8.Length && IsUtf8Continuation(utf8[offset]))
            offset--;

        var lspLine = 0;
        var lineStart = 0;
        while (lineStart < offset)
        {
            var newline = utf8[lineStart..offset].IndexOfAny((byte)'\r', (byte)'\n');
            if (newline < 0)
                break;
            lineStart += newline + 1;
            if (utf8[lineStart - 1] == '\r' && lineStart < offset && utf8[lineStart] == '\n')
                lineStart++;
            lspLine++;
        }

        var column = Encoding.UTF8.GetCharCount(utf8[lineStart..offset]);
        var width = 0;
        if (offset < utf8.Length && utf8[offset] is not ((byte)'\r' or (byte)'\n') &&
            Rune.DecodeFromUtf8(utf8[offset..], out var rune, out _) == System.Buffers.OperationStatus.Done)
            width = rune.Utf16SequenceLength;
        return new Range(new Position(lspLine, column), new Position(lspLine, column + width));
    }

    private static bool IsUtf8Continuation(byte value) => (value & 0xC0) == 0x80;

    // Separate lexical highlighting from strict parsing so a syntax error does not erase
    // coloring for the rest of the document. Only JSON's three line endings split tokens.
    private static List<int> GetSemanticTokens(string text)
    {
        var data = new List<int>();
        var containers = new Stack<char>();
        var expectsProperty = false;
        var line = 0;
        var lineStart = 0;
        var previousLine = 0;
        var previousColumn = 0;
        var index = 0;
        while (index < text.Length && data.Count < MaxSemanticTokens * 5)
        {
            var start = index;
            var value = text[index++];
            var type = -1;
            switch (value)
            {
                case '\r' or '\n':
                    AdvanceLine(text, value, ref index, ref line, ref lineStart);
                    continue;
                case ' ' or '\t':
                    continue;
                case '{' or '[':
                    containers.Push(value);
                    expectsProperty = value == '{';
                    continue;
                case '}' or ']':
                    if (containers.Count != 0)
                        containers.Pop();
                    break;
                case ',':
                    expectsProperty = containers.TryPeek(out var container) && container == '{';
                    continue;
                case '"':
                    index = ScanString(text, index);
                    type = expectsProperty || IsFollowedByColon(text, index) ? 0 : 1;
                    break;
                case '-' or (>= '0' and <= '9'):
                    index = ScanNumber(text, start);
                    if (index > start)
                        type = 2;
                    else
                        index = start + 1;
                    break;
                case '/' when index < text.Length && text[index] == '/':
                    while (index < text.Length && text[index] is not ('\r' or '\n'))
                        index++;
                    continue;
                case '/' when index < text.Length && text[index] == '*':
                    index++;
                    while (index < text.Length)
                    {
                        var character = text[index++];
                        if (character == '*' && index < text.Length && text[index] == '/')
                        {
                            index++;
                            break;
                        }
                        if (character is '\r' or '\n')
                            AdvanceLine(text, character, ref index, ref line, ref lineStart);
                    }
                    continue;
                default:
                    if (IsWordCharacter(value))
                    {
                        while (index < text.Length && IsWordCharacter(text[index]))
                            index++;
                        if (text.AsSpan(start, index - start) is "true" or "false" or "null")
                            type = 3;
                    }
                    break;
            }
            expectsProperty = false;
            if (type < 0)
                continue;

            var column = start - lineStart;
            data.Add(line - previousLine);
            data.Add(line == previousLine ? column - previousColumn : column);
            data.Add(index - start);
            data.Add(type);
            data.Add(0);
            previousLine = line;
            previousColumn = column;
        }
        return data;
    }

    private static void AdvanceLine(string text, char first, ref int index, ref int line, ref int lineStart)
    {
        if (first == '\r' && index < text.Length && text[index] == '\n')
            index++;
        line++;
        lineStart = index;
    }

    private static int ScanString(string text, int index)
    {
        while (index < text.Length && text[index] is not ('\r' or '\n'))
        {
            var character = text[index++];
            if (character == '"')
                break;
            if (character == '\\' && index < text.Length && text[index] is not ('\r' or '\n'))
                index++;
        }
        return index;
    }

    private static bool IsFollowedByColon(string text, int index)
    {
        while (index < text.Length && text[index] is ' ' or '\t' or '\r' or '\n')
            index++;
        return index < text.Length && text[index] == ':';
    }

    private static bool IsWordCharacter(char character) => char.IsAsciiLetterOrDigit(character) || character == '_' || character >= 0x80;

    private static int ScanNumber(string text, int start)
    {
        var index = text[start] == '-' ? start + 1 : start;
        if (!IsDigitAt(text, index))
            return start;
        while (IsDigitAt(text, index))
            index++;
        if (index < text.Length && text[index] == '.' && IsDigitAt(text, index + 1))
        {
            index++;
            while (IsDigitAt(text, index))
                index++;
        }
        if (index < text.Length && text[index] is 'e' or 'E')
        {
            var exponent = index + 1;
            if (exponent < text.Length && text[exponent] is '+' or '-')
                exponent++;
            if (IsDigitAt(text, exponent))
            {
                index = exponent + 1;
                while (IsDigitAt(text, index))
                    index++;
            }
        }
        return index;
    }

    private static bool IsDigitAt(string text, int index) => index < text.Length && char.IsAsciiDigit(text[index]);
}
