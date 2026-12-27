using System.Text.Json;
using Builder.Extensions.Api;
using Builder.Extensions.Lsp;
using static Builder.Extensions.Lsp.LspJson;

namespace Builder.Extensions.PowerShell;

// The host owns approval, process lifetime and navigation. The adapter consumes only
// the supplied editor snapshots; neither analysis nor a point query saves the file.
internal sealed class PowerShellLanguageServer(string root, bool workspace, Func<CancellationToken, IPowerShellLaunch> prepare,
    object launchLock, Func<IDisposable> lockPolicy, Func<bool> authorized)
    : IAsyncSourceAnalysisExtension
{
    internal const int MaxSourceLength = 512 * 1024;
    internal static bool Supports(string path) => Path.GetExtension(path).ToLowerInvariant() is ".ps1" or ".psm1" or ".psd1";

    private readonly SemaphoreSlim documentOrder = new(1);
    private readonly Dictionary<string, Overlay> overlays = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource stopped = new();
    private ILspClientTransport? rpc;
    private SourceHighlightKind[] legend = [];
    private bool semanticTokens, definitions;
    private int version;
    private DiagnosticRequest? diagnostics;
    private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task Completion => ended.Task;
    internal int? ProcessId => Volatile.Read(ref rpc)?.ProcessId;
    internal bool IsStopped => stopped.IsCancellationRequested;

    internal async Task WarmupAsync(Func<bool> stillEligible)
    {
        await documentOrder.WaitAsync(stopped.Token).ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopped.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(40));
        try
        {
            if (rpc is null) await StartAsync(deadline.Token, stillEligible).ConfigureAwait(false);
        }
        finally { documentOrder.Release(); }
    }

    internal async Task StopAndDrainAsync(CancellationToken token)
    {
        Stop();
        await documentOrder.WaitAsync(token).ConfigureAwait(false);
        documentOrder.Release();
        await Completion.WaitAsync(token).ConfigureAwait(false);
    }

    internal void Stop()
    {
        ILspClientTransport? transport;
        lock (launchLock)
        {
            if (IsStopped) return;
            stopped.Cancel();
            transport = rpc;
        }
        transport?.Stop();
        if (transport is null) ended.TrySetResult();
    }

    public async Task<SourceAnalysis?> AnalyzeAsync(IExtensionDocument document, CancellationToken cancellation)
    {
        return await WithDocumentAsync(document, async (transport, text, uri, overlay, token) =>
        {
            var tokens = semanticTokens
                ? await RequestAsync(transport, "textDocument/semanticTokens/full", new { textDocument = new { uri } }, token).ConfigureAwait(false)
                : default;
            var data = TryProperty(tokens, "data", out var values) && values.ValueKind == JsonValueKind.Array ? values : EmptyArray;
            // PSES tokens and diagnostics are independent: do not lose diagnostics if a
            // token range from this server cannot be displayed by Builder.
            try { return LspSourceAnalysis.Decode(text, data, overlay.Diagnostics, legend, token); }
            catch (InvalidDataException) when (data.GetArrayLength() != 0)
            {
                return LspSourceAnalysis.Decode(text, EmptyArray, overlay.Diagnostics, [], token);
            }
        }, cancellation).ConfigureAwait(false);
    }

    internal Task<int?> DefinitionAsync(IExtensionDocument document, int offset, CancellationToken cancellation) =>
        WithDocumentAsync<int?>(document, async (transport, text, uri, _overlay, token) =>
        {
            if (!definitions) return null;
            var positions = new LfLspPositions(text); // server input has no lone CR; both use UTF-16 columns
            if (!positions.TryPosition(offset, out var position)) return null;
            var result = await RequestAsync(transport, "textDocument/definition", new { textDocument = new { uri }, position }, token).ConfigureAwait(false);
            if (result.ValueKind == JsonValueKind.Array)
            {
                if (result.GetArrayLength() != 1) return null;
                result = result[0];
            }
            // This extension exposes same-file navigation only. Do not open a server-returned path.
            return DocumentPath(String(result, "uri")) == DocumentPath(uri) && TryProperty(result, "range", out var range) &&
                positions.TryRange(range, out var start, out _) ? start : null;
        }, cancellation);

    private async Task<T?> WithDocumentAsync<T>(IExtensionDocument document,
        Func<ILspClientTransport, string, string, Overlay, CancellationToken, Task<T>> operation, CancellationToken cancellation)
    {
        if (document.Text.Length > MaxSourceLength) return default;
        var uri = new Uri(document.FilePath).AbsoluteUri;
        var path = DocumentPath(uri) ?? throw new IOException("Invalid source URI.");
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(cancellation, stopped.Token);
        await documentOrder.WaitAsync(caller.Token).ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopped.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(40));
        try
        {
            caller.Token.ThrowIfCancellationRequested();
            // PSES folds file URIs on Windows, even in case-sensitive directories.
            // Only the exact path owning an overlay may change, query or close it.
            if (overlays.TryGetValue(path, out var previous) && previous.Path != path) return default;
            // PSES 4.7 publishes unversioned push diagnostics and debounces analysis
            // across files. Finish one overlay/publication round trip before sending
            // another change, even if its editor snapshot is already superseded.
            // If publication times out, discard the session rather than misattribute it.
            var transport = rpc ?? await StartAsync(deadline.Token).ConfigureAwait(false) ?? throw new IOException("PowerShell Editor Services did not start.");
            var text = NormalizeNewlines(document.Text);
            // didOpen trims CRLF, but PSES 4.7's full didChange splits on LF
            // without trimming CR before rebuilding CRLF on Windows. Send LF on
            // the wire, then resolve the resulting line/column ranges in the original snapshot.
            var wireText = text.Replace("\r\n", "\n", StringComparison.Ordinal);
            var overlay = await SynchronizeAsync(transport, uri, path, previous, wireText, deadline.Token).ConfigureAwait(false);
            using var query = CancellationTokenSource.CreateLinkedTokenSource(caller.Token, deadline.Token);
            query.Token.ThrowIfCancellationRequested();
            return await operation(transport, text, uri, overlay, query.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !IsStopped)
        {
            Stop();
            cancellation.ThrowIfCancellationRequested();
            throw new IOException("PowerShell Editor Services did not respond.");
        }
        finally { documentOrder.Release(); }
    }

    private async Task<Overlay> SynchronizeAsync(ILspClientTransport transport, string uri, string path, Overlay? previous,
        string text, CancellationToken token)
    {
        if (previous?.Text == text) return previous;
        var request = new DiagnosticRequest(path, checked(++version));
        Volatile.Write(ref diagnostics, request);
        try
        {
            if (previous is null)
                await transport.NotifyAsync("textDocument/didOpen", new { textDocument = new { uri, languageId = "powershell", version, text } }).WaitAsync(token).ConfigureAwait(false);
            else
                await transport.NotifyAsync("textDocument/didChange", new { textDocument = new { uri, version }, contentChanges = new[] { new { text } } }).WaitAsync(token).ConfigureAwait(false);
            return overlays[path] = new(path, text, await ReceiveDiagnosticsAsync(transport, request, token).ConfigureAwait(false));
        }
        finally { Volatile.Write(ref diagnostics, null); }
    }

    internal async Task<bool> CloseDocumentAsync(string path)
    {
        await documentOrder.WaitAsync(stopped.Token).ConfigureAwait(false);
        try
        {
            var uri = new Uri(path).AbsoluteUri;
            if (rpc is not { IsStopped: false } transport || DocumentPath(uri) is not { } exact ||
                !overlays.TryGetValue(exact, out var overlay) || overlay.Path != exact) return false;
            overlays.Remove(exact);
            // PSES sends an unversioned empty publication on close. Drain it before
            // another overlay for the same URI can accept diagnostics.
            var request = new DiagnosticRequest(exact, null);
            Volatile.Write(ref diagnostics, request);
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopped.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                await transport.NotifyAsync("textDocument/didClose", new { textDocument = new { uri } }).WaitAsync(deadline.Token).ConfigureAwait(false);
                await ReceiveDiagnosticsAsync(transport, request, deadline.Token).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (!stopped.IsCancellationRequested) { Stop(); return false; }
            finally { Volatile.Write(ref diagnostics, null); }
        }
        finally { documentOrder.Release(); }
    }

    private static async Task<JsonElement> ReceiveDiagnosticsAsync(ILspClientTransport transport, DiagnosticRequest request, CancellationToken token)
    {
        if (await Task.WhenAny(request.Published.Task, transport.Completion).WaitAsync(token).ConfigureAwait(false) != request.Published.Task)
            throw new IOException("PowerShell Editor Services stopped.");
        return await request.Published.Task.ConfigureAwait(false);
    }

    private async Task<ILspClientTransport?> StartAsync(CancellationToken token, Func<bool>? stillEligible = null)
    {
        var transport = await Task.Run<ILspClientTransport?>(() =>
        {
            token.ThrowIfCancellationRequested();
            var launch = prepare(token);
            var transferred = false;
            try
            {
                lock (launchLock)
                {
                    token.ThrowIfCancellationRequested();
                    using var policy = lockPolicy();
                    if (stillEligible is not null && !stillEligible()) return null;
                    if (IsStopped || !authorized())
                        throw new IOException("PowerShell Editor Services is no longer authorized or installed.");
                    var launched = launch.Start(OnNotification, ClientRequest);
                    Volatile.Write(ref rpc, launched);
                    transferred = true;
                    _ = FinishAsync(launched, launch);
                    return launched;
                }
            }
            finally { if (!transferred) launch.Dispose(); }
        }, token).ConfigureAwait(false);
        if (transport is null) return null;
        try
        {
            var workspaceUri = workspace ? new Uri(root).AbsoluteUri : null;
            var reply = await RequestAsync(transport, "initialize", new
            {
                processId = Environment.ProcessId,
                rootUri = workspaceUri,
                workspaceFolders = workspaceUri is null ? null : new[] { new { uri = workspaceUri, name = Path.GetFileName(root) } },
                capabilities = new { textDocument = new { publishDiagnostics = new { versionSupport = true }, semanticTokens = new
                {
                    requests = new { full = true }, formats = new[] { "relative" }, tokenTypes = Array.Empty<string>(), tokenModifiers = Array.Empty<string>()
                } } },
                initializationOptions = new { enableProfileLoading = false, initialWorkingDirectory = workspace ? root : null },
            }, token).ConfigureAwait(false);
            if (!TryProperty(reply, "capabilities", out var capabilities)) throw new IOException("PowerShell Editor Services did not initialize.");
            definitions = TryProperty(capabilities, "definitionProvider", out var provider) && provider.ValueKind is JsonValueKind.Object or JsonValueKind.True;
            semanticTokens = TryProperty(capabilities, "semanticTokensProvider", out var semantic) &&
                TryProperty(semantic, "legend", out var schema) && TryProperty(schema, "tokenTypes", out var types) && types.ValueKind == JsonValueKind.Array;
            if (semanticTokens)
                legend = semantic.GetProperty("legend").GetProperty("tokenTypes").EnumerateArray().Select(type => MapToken(type.GetString())).ToArray();
            await transport.NotifyAsync("initialized", new { }).ConfigureAwait(false);
            return transport;
        }
        catch { Stop(); throw; }
    }

    private async Task FinishAsync(ILspClientTransport transport, IPowerShellLaunch launch)
    {
        try { await transport.Completion.ConfigureAwait(false); }
        finally
        {
            launch.Dispose();
            ended.TrySetResult();
        }
    }

    private void OnNotification(string method, JsonElement parameters)
    {
        if (method == "textDocument/publishDiagnostics" && Volatile.Read(ref diagnostics) is { } request &&
            DocumentPath(String(parameters, "uri")) == request.Path &&
            (request.Version is null || !TryInt(parameters, "version", out var publishedVersion) || publishedVersion == request.Version) &&
            TryProperty(parameters, "diagnostics", out var items) && items.ValueKind == JsonValueKind.Array)
            request.Published.TrySetResult(items);
    }

    private static (bool, object?) ClientRequest(string method, JsonElement parameters) => method switch
    {
        "workspace/configuration" when TryProperty(parameters, "items", out var items) && items.ValueKind == JsonValueKind.Array
            => (true, Enumerable.Repeat<object?>(null, items.GetArrayLength()).ToArray()),
        "client/registerCapability" or "client/unregisterCapability" or "window/workDoneProgress/create" or "window/showMessageRequest" => (true, null),
        _ => (false, null), // no commands, prompts, debugger, or server-initiated edits
    };

    private static async Task<JsonElement> RequestAsync(ILspClientTransport transport, string method, object parameters, CancellationToken token) =>
        await (await transport.BeginRequestAsync(method, parameters, token).ConfigureAwait(false)).ConfigureAwait(false);

    private static string? DocumentPath(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.IsFile && !uri.IsUnc
        ? char.ToUpperInvariant(uri.LocalPath[0]) + uri.LocalPath[1..] : null;

    // Compare decoded paths conservatively: do not depend on the server's casing
    // of percent-encoded characters. The overlay still stores its exact owner.
    internal static bool UriCollides(string left, string right) => left != right &&
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static string NormalizeNewlines(string text) => System.Text.RegularExpressions.Regex.Replace(text, "\r(?!\n)", "\n");
    private static readonly JsonElement EmptyArray = JsonSerializer.SerializeToElement(Array.Empty<object>());
    private static SourceHighlightKind MapToken(string? type) => type switch
    {
        "comment" => SourceHighlightKind.Comment,
        "string" or "regexp" => SourceHighlightKind.QuotedValue,
        "keyword" or "operator" => SourceHighlightKind.Keyword,
        "function" or "method" => SourceHighlightKind.Key,
        "variable" or "parameter" => SourceHighlightKind.Alias,
        _ => SourceHighlightKind.PlainValue,
    };
    private sealed record Overlay(string Path, string Text, JsonElement Diagnostics);
    private sealed record DiagnosticRequest(string Path, int? Version)
    {
        internal TaskCompletionSource<JsonElement> Published { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}