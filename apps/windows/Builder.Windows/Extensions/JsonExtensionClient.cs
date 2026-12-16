using System.IO;
using System.Text.Json;
using Builder.Core;

namespace Builder.Windows.Extensions;

internal readonly record struct HighlightSpan(int Start, int Length, int Kind);
internal sealed record JsonAnalysis(HighlightSpan[] Highlights, SourceDiagnostic[] Diagnostics);

internal sealed class JsonExtensionClient : IDisposable
{
    private readonly ExtensionProcess process = new(JsonLanguageServer.Argument);
    private readonly SemaphoreSlim gate = new(1);
    private readonly LspConnection connection;
    private bool initialized;
    private volatile bool disposed;
    private int nextId;

    internal JsonExtensionClient() => connection = new(process.Input, process.Output);
    internal int ProcessId => process.Id;

    internal Task<JsonAnalysis> AnalyzeAsync(string path, TextDocument document, CancellationToken cancellation) =>
        Task.Run(async () =>
        {
            await gate.WaitAsync(cancellation);
            try
            {
                if (disposed) throw new IOException("The JSON extension stopped.");
                // Finish each wire transaction before handing the stream to another tab.
                // A timeout kills the child to unblock redirected Windows pipes.
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                using var abort = deadline.Token.Register(process.Stop);
                var token = deadline.Token;
                if (!initialized)
                {
                    await RequestAsync("initialize", new
                    {
                        processId = Environment.ProcessId,
                        capabilities = new
                        {
                            textDocument = new { semanticTokens = new { requests = new { full = true }, tokenTypes = new[] { "property", "string", "number", "keyword" }, tokenModifiers = Array.Empty<string>(), formats = new[] { "relative" } } }
                        }
                    }, token);
                    await NotifyAsync("initialized", new { }, token);
                    initialized = true;
                }

                var uri = new Uri(path).AbsoluteUri;
                var textDocument = new { uri };
                await NotifyAsync("textDocument/didOpen", new { textDocument = new { uri, languageId = "json", version = 1, text = document.Text } }, token);
                var diagnostics = await ReadDiagnosticsAsync(uri, token);
                var result = await RequestAsync("textDocument/semanticTokens/full", new { textDocument }, token);
                await NotifyAsync("textDocument/didClose", new { textDocument }, token);
                await ReadDiagnosticsAsync(uri, token);
                return Decode(document, result.GetProperty("data"), diagnostics);
            }
            finally { gate.Release(); }
        }, cancellation);

    private async Task<JsonElement> ReadDiagnosticsAsync(string uri, CancellationToken cancellation)
    {
        var message = await ReadAsync(cancellation);
        if (message.GetProperty("method").GetString() != "textDocument/publishDiagnostics" ||
            message.GetProperty("params").GetProperty("uri").GetString() != uri)
            throw new InvalidDataException("Unexpected JSON extension diagnostics.");
        return message.GetProperty("params").GetProperty("diagnostics");
    }

    private async Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken cancellation)
    {
        var id = ++nextId;
        await connection.WriteAsync(new { jsonrpc = "2.0", id, method, @params = parameters }, cancellation);
        var response = await ReadAsync(cancellation);
        if (!response.TryGetProperty("id", out var actual) || actual.GetInt32() != id ||
            !response.TryGetProperty("result", out var result))
            throw new InvalidDataException($"Invalid JSON extension response to {method}.");
        return result;
    }

    private Task NotifyAsync(string method, object parameters, CancellationToken cancellation) =>
        connection.WriteAsync(new { jsonrpc = "2.0", method, @params = parameters }, cancellation);

    private async Task<JsonElement> ReadAsync(CancellationToken cancellation) =>
        await connection.ReadAsync(cancellation) ?? throw new EndOfStreamException("The JSON extension stopped.");

    private static JsonAnalysis Decode(TextDocument document, JsonElement data, JsonElement diagnostics)
    {
        // LSP counts only CR/LF as line breaks; the viewport also splits at Unicode
        // separators. Map via absolute UTF-16 offsets so both coordinate systems agree.
        var text = document.Text;
        var lineStarts = new List<int> { 0 };
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] is not ('\r' or '\n')) continue;
            if (text[index] == '\r' && index + 1 < text.Length && text[index + 1] == '\n') index++;
            lineStarts.Add(index + 1);
        }
        var values = data.EnumerateArray();
        var highlights = new List<HighlightSpan>(data.GetArrayLength() / 5);
        int line = 0, column = 0;
        while (values.MoveNext())
        {
            var deltaLine = values.Current.GetInt32();
            line += deltaLine;
            column = (deltaLine == 0 ? column : 0) + Next();
            var length = Next();
            var kind = Next();
            _ = Next(); // modifiers (none in the built-in legend)
            var start = Offset(line, column);
            if (length <= 0 || length > text.Length - start || (uint)kind > 3 ||
                (highlights.Count != 0 && start < highlights[^1].Start + highlights[^1].Length))
                throw new InvalidDataException("Invalid JSON extension highlight range.");
            highlights.Add(new(start, length, kind));
        }

        SourceDiagnostic[] annotations = [];
        if (diagnostics.GetArrayLength() != 0)
        {
            var error = diagnostics[0];
            var range = error.GetProperty("range");
            var start = Position(range.GetProperty("start"));
            var end = Position(range.GetProperty("end"));
            if (end < start) throw new InvalidDataException("Invalid JSON extension diagnostic range.");

            // The worker can point at a separator the viewport doesn't draw. Like EOF,
            // an error there is an insertion-point squiggle at the end of the source row.
            var (row, columnAtStart) = document.GetPosition(start);
            var lineEnd = document.GetLineStart(row) + document.GetLine(row).Length;
            var anchor = document.GetLineStart(row) + columnAtStart;
            annotations = [new(anchor, Math.Min(end, lineEnd) - anchor,
                error.GetProperty("message").GetString() ?? "Invalid JSON.", IsError: true)];
        }
        return new(highlights.ToArray(), annotations);

        int Next() => values.MoveNext() ? values.Current.GetInt32() : throw new InvalidDataException("Incomplete JSON extension highlight.");
        int Position(JsonElement position) => Offset(position.GetProperty("line").GetInt32(), position.GetProperty("character").GetInt32());
        int Offset(int row, int character) => (uint)row < (uint)lineStarts.Count && (uint)character <= (uint)(text.Length - lineStarts[row])
            ? lineStarts[row] + character : throw new InvalidDataException("Invalid JSON extension position.");
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        process.Stop();
        _ = Task.Run(async () =>
        {
            await gate.WaitAsync();
            try { process.Dispose(); }
            finally { gate.Release(); }
        });
    }
}
