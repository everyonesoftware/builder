using System.IO;
using System.Text.Json;
using Builder.Extensions.Api;
using Builder.Extensions.Lsp;

namespace Builder.Extensions.Json;

/// <summary>Adapts the built-in JSON worker to Builder's snapshot API over host-owned streams.</summary>
/// <remarks>Serialize calls and replace the stream session after a failed or interrupted transaction.</remarks>
public sealed class JsonSourceAnalysisExtension(Stream input, Stream output) : IAsyncSourceAnalysisExtension
{
    private readonly LspConnection connection = new(input, output);
    private bool initialized;
    private int nextId;

    public async Task<SourceAnalysis?> AnalyzeAsync(IExtensionDocument document, CancellationToken cancellation)
    {
        if (!initialized)
        {
            await RequestAsync("initialize", new
            {
                processId = Environment.ProcessId,
                capabilities = new
                {
                    textDocument = new { semanticTokens = new { requests = new { full = true }, tokenTypes = JsonLanguageServer.TokenTypes, tokenModifiers = Array.Empty<string>(), formats = new[] { "relative" } } }
                }
            }, cancellation).ConfigureAwait(false);
            await NotifyAsync("initialized", new { }, cancellation).ConfigureAwait(false);
            initialized = true;
        }

        var uri = new Uri(document.FilePath).AbsoluteUri;
        var textDocument = new { uri };
        await NotifyAsync("textDocument/didOpen", new { textDocument = new { uri, languageId = "json", version = 1, text = document.Text } }, cancellation).ConfigureAwait(false);
        // The built-in worker sends diagnostics before answering the next request, and clears them on close.
        var diagnostics = await ReadDiagnosticsAsync(uri, cancellation).ConfigureAwait(false);
        var result = await RequestAsync("textDocument/semanticTokens/full", new { textDocument }, cancellation).ConfigureAwait(false);
        await NotifyAsync("textDocument/didClose", new { textDocument }, cancellation).ConfigureAwait(false);
        await ReadDiagnosticsAsync(uri, cancellation).ConfigureAwait(false);
        return LspSourceAnalysis.Decode(document.Text, result.GetProperty("data"), diagnostics,
            [SourceHighlightKind.Key, SourceHighlightKind.QuotedValue, SourceHighlightKind.PlainValue, SourceHighlightKind.Keyword], cancellation);
    }

    private async Task<JsonElement> ReadDiagnosticsAsync(string uri, CancellationToken cancellation)
    {
        var message = await ReadAsync(cancellation).ConfigureAwait(false);
        if (message.GetProperty("method").GetString() != "textDocument/publishDiagnostics" ||
            message.GetProperty("params").GetProperty("uri").GetString() != uri)
            throw new InvalidDataException("Unexpected JSON extension diagnostics.");
        return message.GetProperty("params").GetProperty("diagnostics");
    }

    private async Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken cancellation)
    {
        var id = ++nextId;
        await connection.WriteAsync(new { jsonrpc = "2.0", id, method, @params = parameters }, cancellation).ConfigureAwait(false);
        var response = await ReadAsync(cancellation).ConfigureAwait(false);
        if (!response.TryGetProperty("id", out var actual) || actual.GetInt32() != id ||
            !response.TryGetProperty("result", out var result))
            throw new InvalidDataException($"Invalid JSON extension response to {method}.");
        return result;
    }

    private Task NotifyAsync(string method, object parameters, CancellationToken cancellation) =>
        connection.WriteAsync(new { jsonrpc = "2.0", method, @params = parameters }, cancellation);

    private async Task<JsonElement> ReadAsync(CancellationToken cancellation) =>
        await connection.ReadAsync(cancellation).ConfigureAwait(false) ?? throw new EndOfStreamException("The JSON extension stopped.");
}
