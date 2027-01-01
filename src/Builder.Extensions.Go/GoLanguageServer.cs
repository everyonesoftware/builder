using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using System.Text.Json;
using Builder.Extensions.Api;
using Builder.Extensions.Files;
using Builder.Extensions.Lsp;
using static Builder.Extensions.Lsp.LspJson;

namespace Builder.Extensions.Go;

// One gopls process over one folder's unsaved snapshots. The host approves, launches and replaces it.
[SupportedOSPlatform("windows")]
internal sealed class GoLanguageServer : ISnapshotLanguageServer
{
    internal const int MaxSourceLength = 512 * 1024;

    private static readonly object Settings = new
    {
        semanticTokens = true, hoverKind = "FullDocumentation", linkTarget = "", linksInHover = false,
        telemetryPrompt = false, vulncheck = "Off", staticcheck = false,
    };

    private readonly string workspace;
    private readonly string workspaceUri;
    private readonly string workspacePrefix;
    private readonly SnapshotServerLauncher launch;
    private readonly object sync = new();
    private readonly SemaphoreSlim documentOrder = new(1);
    private readonly Dictionary<string, Snapshot> documents = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource lifetime = new();
    private readonly TaskCompletionSource completed =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int wireVersion;
    private Task<Session>? startup;
    private ILspClientTransport? transport;

    internal GoLanguageServer(string workspace, SnapshotServerLauncher launch)
    {
        this.launch = launch;
        this.workspace = Path.TrimEndingDirectorySeparator(RequireAbsolute(workspace));
        workspaceUri = new Uri(this.workspace).AbsoluteUri;
        workspacePrefix = NormalizeDriveLetter(Path.EndsInDirectorySeparator(this.workspace)
            ? this.workspace : this.workspace + Path.DirectorySeparatorChar);
    }

    // Raised on the read pump; subscribers must post UI work, never wait on it.
    public event Action<IExtensionDocument, SourceAnalysis>? AnalysisChanged;

    public int? ProcessId => Volatile.Read(ref transport)?.ProcessId;
    public Task Completion => completed.Task;
    public bool ProvidesSymbolHover => true;

    public async Task WarmupAsync(CancellationToken cancellation)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellation);
        await GetStartup().WaitAsync(wait.Token).ConfigureAwait(false);
    }

    public async Task<SourceAnalysis?> AnalyzeAsync(IExtensionDocument document,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (LocalDocument(document.FilePath) is not { } file) return null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        var token = budget.Token;
        var source = document.Text;
        try
        {
            await documentOrder.WaitAsync(token).ConfigureAwait(false);
            Session session;
            Snapshot snapshot;
            Task<JsonElement> reply;
            try
            {
                // Keep an initial didOpen ordered with CloseDocumentAsync while the process boots.
                session = await GetStartup().WaitAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                Snapshot? previous;
                lock (sync)
                {
                    if (session.Rpc.IsStopped) return null;
                    documents.TryGetValue(file, out previous);
                    snapshot = previous is not null && previous.Source == source ? previous
                        : new(file, new Uri(file).AbsoluteUri, source, checked(++wireVersion), new(source));
                    snapshot.Document = document;
                    documents[file] = snapshot;
                }
                if (previous is null)
                    await session.Rpc.NotifyAsync("textDocument/didOpen", new
                    {
                        textDocument = new
                        {
                            uri = snapshot.Uri, languageId = "go", version = snapshot.WireVersion, text = source,
                        },
                    }).ConfigureAwait(false);
                else if (previous != snapshot)
                    await session.Rpc.NotifyAsync("textDocument/didChange", new
                    {
                        textDocument = new { uri = snapshot.Uri, version = snapshot.WireVersion },
                        contentChanges = new[] { new { text = source } },
                    }).ConfigureAwait(false);
                if (session.Legend.Length == 0) return Current(snapshot);
                reply = await session.Rpc.BeginRequestAsync("textDocument/semanticTokens/full",
                    new { textDocument = new { uri = snapshot.Uri } }, token).ConfigureAwait(false);
            }
            finally { documentOrder.Release(); }

            var result = await reply.ConfigureAwait(false);
            if (session.Rpc.IsStopped) throw new IOException("The Go language server connection closed.");
            var spans = LspEditorPayload.Highlights(result, snapshot.Positions, session.Legend, token);
            token.ThrowIfCancellationRequested();
            if (!IsCurrent(session, snapshot)) return null;
            lock (sync)
            {
                snapshot.Highlights = [.. spans.Select(Paint)];
                return Current(snapshot);
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            if (lifetime.IsCancellationRequested) return null;
            throw new TimeoutException("The Go language server did not respond in time.");
        }
    }

    private static SourceAnalysis Current(Snapshot snapshot) =>
        new(snapshot.Highlights, snapshot.Diagnostics, []);

    // The kinds whose colors match the ones gopls' tokens have always had in the editor.
    private static SourceHighlight Paint(SourceHighlight span) => span with
    {
        Kind = span.Kind switch
        {
            SourceHighlightKind.Keyword => SourceHighlightKind.Key,
            SourceHighlightKind.QuotedValue => SourceHighlightKind.QuotedValue,
            SourceHighlightKind.Comment => SourceHighlightKind.PlainValue,
            _ => SourceHighlightKind.Alias,
        },
    };

    public async Task<string?> HoverAsync(IExtensionDocument document, int offset,
        CancellationToken cancellation) =>
        await SymbolHoverAsync(document, offset, cancellation).ConfigureAwait(false) is { } hover
            ? string.Join("\n\n", hover.Signature, hover.Description).Trim() : null;

    public async Task<SourceSymbolHover?> SymbolHoverAsync(IExtensionDocument document, int offset,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (LocalDocument(document.FilePath) is not { } file) return null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        var token = budget.Token;
        var source = document.Text;
        try
        {
            // Hover never opens a document or replays older source over an active overlay.
            Session session;
            Snapshot snapshot;
            lock (sync)
            {
                if (startup is not { IsCompletedSuccessfully: true } current ||
                    !documents.TryGetValue(file, out var found) || found.Source != source) return null;
                session = current.Result;
                snapshot = found;
            }
            await documentOrder.WaitAsync(token).ConfigureAwait(false);
            Task<JsonElement> reply;
            try
            {
                if (!IsCurrent(session, snapshot)) return null;
                if (!snapshot.Positions.TryPosition(offset, out var position)) return null;
                reply = await session.Rpc.BeginRequestAsync("textDocument/hover", new
                {
                    textDocument = new { uri = snapshot.Uri }, position,
                }, token).ConfigureAwait(false);
            }
            finally { documentOrder.Release(); }
            var result = LspEditorPayload.Hover(await reply.ConfigureAwait(false), snapshot.Positions,
                source, offset, "Go");
            token.ThrowIfCancellationRequested();
            return IsCurrent(session, snapshot) ? result : null;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException)
        {
            cancellation.ThrowIfCancellationRequested();
            return null;
        }
    }

    // gopls definitions aren't offered.
    public Task<SourceLocation?> DefinitionAsync(IExtensionDocument document, int offset,
        CancellationToken cancellation) => Task.FromResult<SourceLocation?>(null);

    public Task<(int Line, int Character)?> DefinitionInSnapshotAsync(IExtensionDocument source, int offset,
        IExtensionDocument destination, bool allowTemporaryOverlay, CancellationToken cancellation) =>
        Task.FromResult<(int Line, int Character)?>(null);

    public async Task CloseDocumentAsync(string path, CancellationToken cancellation = default)
    {
        if (LocalDocument(path) is not { } file) return;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
                lifetime.Token, cancellation);
            await documentOrder.WaitAsync(deadline.Token).ConfigureAwait(false);
            try
            {
                ILspClientTransport? rpc;
                Snapshot? snapshot;
                lock (sync)
                {
                    if (!documents.Remove(file, out snapshot)) return;
                    rpc = transport;
                }
                if (rpc is { IsStopped: false }) await rpc.NotifyAsync("textDocument/didClose",
                    new { textDocument = new { uri = snapshot.Uri } }).ConfigureAwait(false);
            }
            finally { documentOrder.Release(); }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException) { }
    }

    // One process for the server's life: the host replaces a server that has stopped.
    private Task<Session> GetStartup()
    {
        lock (sync)
        {
            lifetime.Token.ThrowIfCancellationRequested();
            return startup ??= Task.Run(StartAsync);
        }
    }

    private async Task<Session> StartAsync()
    {
        ILspClientTransport rpc;
        try
        {
            // Outside the lock: the host may wait on its own policy lock while launching.
            rpc = launch(Notification, ClientRequest);
        }
        catch
        {
            completed.TrySetResult();
            throw;
        }
        _ = rpc.Completion.ContinueWith(_ => completed.TrySetResult(), TaskScheduler.Default);
        lock (sync)
        {
            transport = rpc;
            if (lifetime.IsCancellationRequested) rpc.Stop();
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var reply = await rpc.BeginRequestAsync("initialize", new
            {
                processId = Environment.ProcessId, rootUri = workspaceUri,
                workspaceFolders = new[] { new { uri = workspaceUri, name = WorkspaceName } },
                capabilities = new
                {
                    general = new { positionEncodings = new[] { "utf-16" } },
                    workspace = new { configuration = true, workspaceFolders = true },
                    textDocument = new
                    {
                        hover = new { contentFormat = new[] { "plaintext" } },
                        publishDiagnostics = new { versionSupport = true },
                        semanticTokens = new
                        {
                            requests = new { full = true }, tokenTypes = LspEditorPayload.TokenTypes,
                            tokenModifiers = LspEditorPayload.TokenModifiers,
                            formats = new[] { "relative" }, multilineTokenSupport = false, overlappingTokenSupport = false,
                        },
                    },
                },
                initializationOptions = Settings,
            }, deadline.Token).ConfigureAwait(false);
            if (!TryProperty(await reply.ConfigureAwait(false), "capabilities", out var caps) ||
                String(caps, "positionEncoding") is { } encoding && encoding != "utf-16")
                throw new IOException("The Go language server did not initialize with UTF-16 positions.");
            var legend = TryProperty(caps, "semanticTokensProvider", out var provider) &&
                TryProperty(provider, "legend", out var legendNode) && TryProperty(legendNode, "tokenTypes", out var types) &&
                types.ValueKind == JsonValueKind.Array
                ? types.EnumerateArray().Select(t => t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "").ToArray()
                : [];
            await rpc.NotifyAsync("initialized", new { }).ConfigureAwait(false);
            return new(rpc, legend);
        }
        catch { rpc.Stop(); throw; }
    }

    private string WorkspaceName => Path.GetFileName(workspace) is { Length: > 0 } name ? name : workspace;

    private (bool Supported, object? Result) ClientRequest(string method, JsonElement parameters) => method switch
    {
        "workspace/configuration" when TryProperty(parameters, "items", out var items) && items.ValueKind == JsonValueKind.Array =>
            (true, items.EnumerateArray().Select(item => String(item, "section") is null or "gopls" ? Settings : null).ToArray()),
        "workspace/workspaceFolders" => (true, new[] { new { uri = workspaceUri, name = WorkspaceName } }),
        "window/showMessageRequest" => (true, null),
        "workspace/applyEdit" => (true, new { applied = false }),
        _ => (false, null),
    };

    private void Notification(string method, JsonElement parameters)
    {
        if (method != "textDocument/publishDiagnostics" || !TryInt(parameters, "version", out var version) ||
            String(parameters, "uri") is not { } uri || !Uri.TryCreate(uri, UriKind.Absolute, out var documentUri) ||
            !documentUri.IsFile || LocalDocument(documentUri.LocalPath) is not { } file ||
            !TryProperty(parameters, "diagnostics", out var diagnostics) || diagnostics.ValueKind != JsonValueKind.Array) return;
        Snapshot snapshot;
        lock (sync)
        {
            if (!documents.TryGetValue(file, out var found) || found.WireVersion != version) return;
            snapshot = found;
        }
        var result = LspEditorPayload.Diagnostics(diagnostics, snapshot.Positions);
        IExtensionDocument? document;
        SourceAnalysis analysis;
        lock (sync)
        {
            if (lifetime.IsCancellationRequested || !documents.TryGetValue(file, out var current) ||
                !ReferenceEquals(current, snapshot)) return;
            snapshot.Diagnostics = result;
            document = snapshot.Document;
            analysis = Current(snapshot);
        }
        // A subscriber failure must not take down stdio or keep the others from hearing.
        foreach (var subscriber in AnalysisChanged?.GetInvocationList() ?? [])
            try { ((Action<IExtensionDocument, SourceAnalysis>)subscriber)(document!, analysis); }
            catch (Exception) { }
    }

    private bool IsCurrent(Session session, Snapshot snapshot)
    {
        lock (sync) return !lifetime.IsCancellationRequested && !session.Rpc.IsStopped &&
            documents.TryGetValue(snapshot.Path, out var current) && ReferenceEquals(current, snapshot);
    }

    public void Stop()
    {
        ILspClientTransport? running;
        lock (sync)
        {
            if (lifetime.IsCancellationRequested) return;
            lifetime.Cancel();
            documents.Clear();
            running = transport;
            if (startup is null) completed.TrySetResult();
        }
        running?.Stop();
    }

    private string? LocalDocument(string path)
    {
        if (!Path.IsPathFullyQualified(path)) return null;
        var full = NormalizeDriveLetter(Path.GetFullPath(path));
        if (!Path.GetExtension(full).Equals(".go", StringComparison.OrdinalIgnoreCase)) return null;
        if (full.StartsWith(workspacePrefix, StringComparison.Ordinal)) return full;
        if (full.StartsWith(workspacePrefix, StringComparison.OrdinalIgnoreCase) &&
            LocalFile.DirectoryIdentity(workspace) is { } id &&
            LocalFile.DirectoryIdentity(Path.TrimEndingDirectorySeparator(full[..workspacePrefix.Length])) == id)
            return workspacePrefix + full[workspacePrefix.Length..];
        return null;
    }

    // gopls may canonicalize the drive letter in a response URI, but directory and file names must match exactly.
    private static string NormalizeDriveLetter(string path) =>
        path.Length > 1 && path[1] == ':' ? char.ToUpperInvariant(path[0]) + path[1..] : path;

    private static string RequireAbsolute(string path) => Path.IsPathFullyQualified(path)
        ? Path.GetFullPath(path) : throw new ArgumentException("A fully qualified path is required.", nameof(path));

    private sealed record Session(ILspClientTransport Rpc, string[] Legend);

    private sealed class Snapshot(string path, string uri, string source, int wireVersion,
        LfLspPositions positions)
    {
        public string Path { get; } = path;
        public string Uri { get; } = uri;
        public string Source { get; } = source;
        public int WireVersion { get; } = wireVersion;
        public LfLspPositions Positions { get; } = positions;
        public IExtensionDocument? Document;
        public SourceHighlight[] Highlights = [];
        public SourceDiagnostic[] Diagnostics = [];
    }
}
