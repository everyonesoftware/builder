using System.Text.Json;
using System.Text.RegularExpressions;
using Builder.Extensions.Api;
using Builder.Extensions.Lsp;
using static Builder.Extensions.Lsp.LspJson;

namespace Builder.Extensions.Rust;

internal sealed class RustLanguageServer(string path,
    Func<Action<string, JsonElement>, Func<string, JsonElement, (bool Supported, object? Result)>, ILspClientTransport> launch)
    : IAsyncSourceAnalysisExtension
{
    // One standalone buffer per session. The caller must approve and own the process launch.
    internal const int MaxSourceLength = 512 * 1024;
    private static readonly string[] TokenTypes = ["comment", "string", "keyword", "operator", "function", "method",
        "macro", "variable", "parameter", "property", "enumMember", "type", "struct", "enum", "namespace", "number", "typeParameter", "interface"];
    private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(Array.Empty<int>());
    private readonly string path = RequireSourcePath(path);
    private readonly SemaphoreSlim documentOrder = new(1);
    private readonly CancellationTokenSource stopped = new();
    private readonly object launchGate = new();
    private ILspClientTransport? transport;
    private SourceHighlightKind[] legend = [];
    private string? openText;
    private int version;

    public Task<SourceAnalysis?> AnalyzeAsync(IExtensionDocument document, CancellationToken cancellation) =>
        WithDocumentAsync(document, async (rpc, text, uri, token) =>
        {
            if (legend.Length == 0) return null;
            var result = await RequestAsync(rpc, "textDocument/semanticTokens/full", new { textDocument = new { uri } }, token).ConfigureAwait(false);
            return TryProperty(result, "data", out var data) && data.ValueKind == JsonValueKind.Array
                ? LspSourceAnalysis.Decode(text, data, Empty, legend, token) : null;
        }, cancellation);

    internal Task<string?> HoverAsync(IExtensionDocument document, int offset, CancellationToken cancellation) =>
        WithDocumentAsync(document, async (rpc, text, uri, token) =>
        {
            if (!new LfLspPositions(text).TryPosition(offset, out var position)) return null;
            var result = await RequestAsync(rpc, "textDocument/hover", new { textDocument = new { uri }, position }, token).ConfigureAwait(false);
            return TryProperty(result, "contents", out var contents) ? String(contents, "value") : null;
        }, cancellation);

    internal void Stop()
    {
        ILspClientTransport? running;
        lock (launchGate)
        {
            if (stopped.IsCancellationRequested) return;
            stopped.Cancel();
            running = transport;
        }
        running?.Stop();
    }

    private async Task<T?> WithDocumentAsync<T>(IExtensionDocument document,
        Func<ILspClientTransport, string, string, CancellationToken, Task<T?>> query, CancellationToken cancellation) where T : class
    {
        if (document.FilePath != path) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopped.Token, cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        await documentOrder.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            var uri = new Uri(path).AbsoluteUri;
            if (document.Text.Length > MaxSourceLength)
            {
                if (openText is not null && transport is { IsStopped: false } active)
                {
                    await active.NotifyAsync("textDocument/didClose", new { textDocument = new { uri } }).ConfigureAwait(false);
                    openText = null;
                }
                return null;
            }
            var rpc = transport ?? await StartAsync(token).ConfigureAwait(false);
            if (rpc.IsStopped) throw new IOException("rust-analyzer stopped.");
            // rust-analyzer uses LF lines. Replacing lone CR preserves the editor's UTF-16 offsets.
            var text = Regex.Replace(document.Text, "\r(?!\n)", "\n");
            if (openText != text)
            {
                version = checked(version + 1);
                if (openText is null)
                    await rpc.NotifyAsync("textDocument/didOpen", new { textDocument = new { uri, languageId = "rust", version, text } }).ConfigureAwait(false);
                else
                    await rpc.NotifyAsync("textDocument/didChange", new { textDocument = new { uri, version }, contentChanges = new[] { new { text } } }).ConfigureAwait(false);
                openText = text;
            }
            var result = await query(rpc, text, uri, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return result;
        }
        finally { documentOrder.Release(); }
    }

    private async Task<ILspClientTransport> StartAsync(CancellationToken token)
    {
        try
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var rpc = await Task.Run(() =>
            {
                lock (launchGate)
                {
                    token.ThrowIfCancellationRequested();
                    return transport = launch((method, parameters) =>
                    {
                        if (method == "experimental/serverStatus" && TryProperty(parameters, "quiescent", out var value) && value.ValueKind == JsonValueKind.True)
                            ready.TrySetResult();
                    }, static (method, _) => (method == "window/workDoneProgress/create", null));
                }
            }, token).ConfigureAwait(false);
            var result = await RequestAsync(rpc, "initialize", new
            {
                processId = Environment.ProcessId,
                rootUri = (string?)null,
                workspaceFolders = Array.Empty<object>(),
                capabilities = new
                {
                    general = new { positionEncodings = new[] { "utf-16" } },
                    experimental = new { serverStatusNotification = true },
                    textDocument = new
                    {
                        hover = new { contentFormat = new[] { "plaintext" } },
                        semanticTokens = new { requests = new { full = true }, formats = new[] { "relative" }, tokenTypes = TokenTypes, tokenModifiers = Array.Empty<string>() },
                    },
                },
                initializationOptions = new
                {
                    // Model just this buffer rather than discovering Cargo manifests or enabling build hooks.
                    linkedProjects = new[] { new { crates = new[] { new { root_module = path, edition = "2024", deps = Array.Empty<object>() } } } },
                    cargo = new { sysroot = (string?)null, buildScripts = new { enable = false } },
                    procMacro = new { enable = false },
                    checkOnSave = false,
                    cachePriming = new { enable = false },
                },
            }, token).ConfigureAwait(false);
            if (!TryProperty(result, "capabilities", out var capabilities) || String(capabilities, "positionEncoding") is not (null or "utf-16"))
                throw new IOException("rust-analyzer did not initialize with UTF-16 positions.");
            if (TryProperty(capabilities, "semanticTokensProvider", out var semantic) &&
                TryProperty(semantic, "legend", out var schema) && TryProperty(schema, "tokenTypes", out var types) && types.ValueKind == JsonValueKind.Array)
                legend = types.EnumerateArray().Select(type => MapToken(type.GetString())).ToArray();
            await rpc.NotifyAsync("initialized", new { }).ConfigureAwait(false);
            // The initialize response precedes workspace loading; early hover can return null.
            if (await Task.WhenAny(ready.Task, rpc.Completion).WaitAsync(token).ConfigureAwait(false) != ready.Task)
                throw new IOException("rust-analyzer stopped before its project was ready.");
            return rpc;
        }
        catch { Stop(); throw; }
    }

    private static async Task<JsonElement> RequestAsync(ILspClientTransport rpc, string method, object parameters, CancellationToken token) =>
        await (await rpc.BeginRequestAsync(method, parameters, token).ConfigureAwait(false)).ConfigureAwait(false);

    private static string RequireSourcePath(string path) =>
        Path.IsPathFullyQualified(path) && Path.GetExtension(path).Equals(".rs", StringComparison.OrdinalIgnoreCase) &&
        Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.IsFile && !uri.IsUnc ? path :
        throw new ArgumentException("Use an absolute local Rust source path.", nameof(path));

    private static SourceHighlightKind MapToken(string? type) => type switch
    {
        "comment" => SourceHighlightKind.Comment,
        "string" or "character" => SourceHighlightKind.QuotedValue,
        "keyword" or "operator" => SourceHighlightKind.Keyword,
        "function" or "method" or "macro" => SourceHighlightKind.Key,
        "variable" or "parameter" or "property" => SourceHighlightKind.Alias,
        _ => SourceHighlightKind.PlainValue,
    };
}
