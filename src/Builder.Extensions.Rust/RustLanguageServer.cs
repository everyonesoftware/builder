using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Builder.Extensions.Api;
using Builder.Extensions.Lsp;
using static Builder.Extensions.Lsp.LspJson;

namespace Builder.Extensions.Rust;

internal sealed class RustLanguageServer : IAsyncSourceAnalysisExtension
{
    internal const int MaxSourceLength = 512 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly string[] TokenTypes = ["comment", "string", "keyword", "operator", "function", "method",
        "macro", "variable", "parameter", "property", "enumMember", "type", "struct", "enum", "namespace", "number", "typeParameter", "interface"];
    private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(Array.Empty<int>());
    private readonly string root;
    private readonly bool workspace;
    private readonly string? standaloneServerPath;
    private readonly object[] linkedProjects;
    private readonly Func<Action<string, JsonElement>, Func<string, JsonElement, (bool Supported, object? Result)>, ILspClientTransport> launch;
    private readonly string? workspaceSysroot;
    private readonly SemaphoreSlim documentOrder = new(1);
    private readonly ConcurrentDictionary<string, Overlay> overlays = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource stopped = new();
    private readonly object launchGate = new();
    private readonly TaskCompletionSource completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task<ILspClientTransport>? startup;
    private ILspClientTransport? transport;
    private SourceHighlightKind[] legend = [];
    private bool pullDiagnostics;
    private string? diagnosticIdentifier;
    private int version;

    internal RustLanguageServer(string root, bool workspace,
        Func<Action<string, JsonElement>, Func<string, JsonElement, (bool Supported, object? Result)>, ILspClientTransport> launch,
        string? standaloneServerPath = null, string? workspaceSysroot = null, string? workspaceManifest = null,
        JsonElement? workspaceProject = null)
    {
        if (!IsLocalPath(root) || !workspace && !Supports(root))
            throw new ArgumentException("Use an absolute local Rust scope.", nameof(root));
        if (workspace ? standaloneServerPath is not null : !IsLocalPath(standaloneServerPath) || !Supports(standaloneServerPath))
            throw new ArgumentException("Standalone Rust analysis requires a private local .rs file staged by the host.", nameof(standaloneServerPath));
        this.root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        this.workspace = workspace;
        this.standaloneServerPath = standaloneServerPath is null ? null : Path.GetFullPath(standaloneServerPath);
        if (workspace != (workspaceProject is not null || workspaceManifest is not null) ||
            workspaceProject is not null && workspaceManifest is not null)
            throw new ArgumentException("Workspace Rust analysis requires exactly one explicit project.", nameof(workspaceProject));
        if (workspaceProject is { } project)
        {
            // The host supplies a sealed graph. Do not load a path, discover Cargo metadata,
            // or let the caller's JsonDocument lifetime race asynchronous startup.
            if (!TryArray(project, "crates", out var crates) || crates.GetArrayLength() == 0)
                throw new ArgumentException("Use an inline Rust workspace graph with at least one crate.", nameof(workspaceProject));
            linkedProjects = [project.Clone()];
        }
        else if (workspaceManifest is not null)
        {
            // Legacy explicit-Cargo test fixtures. The Windows host uses only workspaceProject.
            if (!IsLocalPath(workspaceManifest) || !string.Equals(Path.GetFileName(workspaceManifest), "Cargo.toml", StringComparison.Ordinal) ||
                !IsWithinWorkspace(Path.GetFullPath(workspaceManifest)))
                throw new ArgumentException("Use an explicit local Cargo.toml inside the Rust scope.", nameof(workspaceManifest));
            linkedProjects = [Path.GetFullPath(workspaceManifest)];
        }
        else
        {
            linkedProjects = [new { crates = new[] { new { root_module = this.standaloneServerPath, edition = "2024", deps = Array.Empty<object>() } } }];
        }
        if (workspaceSysroot is not null && (!workspace || !IsLocalPath(workspaceSysroot)))
            throw new ArgumentException("Use a trusted local sysroot for workspace analysis.", nameof(workspaceSysroot));
        this.workspaceSysroot = workspaceSysroot;
        this.launch = launch;
    }

    // Compatibility for tests with an already isolated source file. Production must pass a staged path.
    internal RustLanguageServer(string path,
        Func<Action<string, JsonElement>, Func<string, JsonElement, (bool Supported, object? Result)>, ILspClientTransport> launch)
        : this(path, false, launch, path) { }

    internal static bool Supports(string? path) => string.Equals(Path.GetExtension(path), ".rs", StringComparison.OrdinalIgnoreCase);
    internal int? ProcessId => Volatile.Read(ref transport)?.ProcessId;
    internal Task Completion => completed.Task;

    internal async Task WarmupAsync(CancellationToken cancellation)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(stopped.Token, cancellation);
        await GetStartup(wait.Token).WaitAsync(wait.Token).ConfigureAwait(false);
        wait.Token.ThrowIfCancellationRequested();
    }

    public Task<SourceAnalysis?> AnalyzeAsync(IExtensionDocument document, CancellationToken cancellation) =>
        QueryAsync<SourceAnalysis?>(document, null, ["textDocument/semanticTokens/full", "textDocument/diagnostic"], (text, result, token) =>
        {
            var hasTokens = TryArray(result[0], "data", out var data);
            var diagnostics = Empty;
            var hasDiagnostics = String(result[1], "kind") == "full" && TryArray(result[1], "items", out diagnostics);
            return hasTokens || hasDiagnostics
                ? LspSourceAnalysis.Decode(text, hasTokens ? data : Empty, hasDiagnostics ? diagnostics : Empty, legend, token) : null;
        }, cancellation);

    internal Task<string?> HoverAsync(IExtensionDocument document, int offset, CancellationToken cancellation) =>
        QueryAsync<string?>(document, offset, ["textDocument/hover"], (_, result, _) =>
            TryProperty(result[0], "contents", out var contents) ? String(contents, "value") : null, cancellation);

    internal Task<(string Path, int Line, int Character)?> DefinitionAsync(IExtensionDocument document, int offset, CancellationToken cancellation) =>
        QueryAsync<(string Path, int Line, int Character)?>(document, offset, ["textDocument/definition"],
            (_, result, token) => FindDefinition(result[0], token), cancellation);

    // A definition location has no destination document version. Re-query with the exact
    // destination text in an ordered overlay; never infer its revision from a disk read alone.
    internal async Task<(int Line, int Character)?> DefinitionInSnapshotAsync(IExtensionDocument source, int offset,
        IExtensionDocument destination, bool allowTemporaryOverlay, CancellationToken cancellation)
    {
        if (!workspace || !TryDocumentUri(source.FilePath, out var sourceUri) ||
            !TryDocumentUri(destination.FilePath, out var destinationUri) || sourceUri == destinationUri ||
            source.Text.Length > MaxSourceLength || destination.Text.Length > MaxSourceLength) return null;
        var sourceText = NormalizeText(source.Text);
        var destinationText = NormalizeText(destination.Text);
        if (!new LfLspPositions(sourceText).TryPosition(offset, out var position)) return null;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopped.Token, cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        var rpc = await GetStartup(token).WaitAsync(token).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        await documentOrder.WaitAsync(token).ConfigureAwait(false);
        bool temporary = false;
        try
        {
            token.ThrowIfCancellationRequested();
            if (rpc.IsStopped || !overlays.TryGetValue(sourceUri, out var sourceOverlay) || sourceOverlay.Text != sourceText)
                return null;
            // The Windows host supplies handle-verified paths. Keep URI comparisons ordinal:
            // different casing can denote distinct files in a case-sensitive directory.
            if (overlays.TryGetValue(destinationUri, out var destinationOverlay))
            {
                if (destinationOverlay.Text != destinationText) return null;
            }
            else
            {
                if (!allowTemporaryOverlay) return null;
                temporary = true;
                await OpenOverlayAsync(rpc, destinationUri, new(destinationText, checked(++version))).ConfigureAwait(false);
            }

            var result = await RequestAsync(rpc, "textDocument/definition", new { textDocument = new { uri = sourceUri }, position }, token)
                .ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return !rpc.IsStopped && FindDefinition(result, token) is { } location &&
                TryDocumentUri(location.Path, out var resultUri) && resultUri == destinationUri
                ? (location.Line, location.Character) : null;
        }
        finally
        {
            // Own the URI through cleanup, even on cancellation. A real analysis or close
            // queued meanwhile cannot publish an overlay that this request would remove.
            try
            {
                if (temporary && !rpc.IsStopped)
                    await rpc.NotifyAsync("textDocument/didClose", new { textDocument = new { uri = destinationUri } }).ConfigureAwait(false);
            }
            finally { documentOrder.Release(); }
        }
    }

    internal void Stop()
    {
        ILspClientTransport? running;
        lock (launchGate)
        {
            if (stopped.IsCancellationRequested) return;
            _ = stopped.CancelAsync();
            running = transport;
            if (startup is null) completed.TrySetResult();
        }
        running?.Stop();
    }

    internal async Task CloseDocumentAsync(string path, CancellationToken cancellation = default)
    {
        if (!TryDocumentUri(path, out var uri)) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopped.Token, cancellation);
        await documentOrder.WaitAsync(deadline.Token).ConfigureAwait(false);
        try
        {
            // The transport may write synchronously before its first await.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            deadline.Token.ThrowIfCancellationRequested();
            await CloseOverlayAsync(uri).ConfigureAwait(false);
        }
        finally { documentOrder.Release(); }
    }

    private async Task<T> QueryAsync<T>(IExtensionDocument document, int? offset, string[] methods,
        Func<string, JsonElement[], CancellationToken, T> decode, CancellationToken cancellation)
    {
        if (!TryDocumentUri(document.FilePath, out var uri)) return default!;
        var snapshot = document.Text;
        if (snapshot.Length > MaxSourceLength)
        {
            await CloseDocumentAsync(document.FilePath, cancellation).ConfigureAwait(false);
            return default!;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopped.Token, cancellation);
        deadline.CancelAfter(RequestTimeout);
        var token = deadline.Token;
        var rpc = await GetStartup(token).WaitAsync(token).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        token.ThrowIfCancellationRequested();
        var text = NormalizeText(snapshot);
        object parameters = new { textDocument = new { uri } };
        if (offset is { } index)
        {
            if (!new LfLspPositions(text).TryPosition(index, out var position)) return default!;
            parameters = new { textDocument = new { uri }, position };
        }

        Overlay overlay;
        var replies = new Task<JsonElement>[methods.Length];
        await documentOrder.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            if (rpc.IsStopped) throw new IOException("rust-analyzer stopped.");
            overlays.TryGetValue(uri, out var previous);
            if (previous?.Text == text) overlay = previous;
            else
            {
                overlay = new(text, checked(++version));
                overlays[uri] = overlay;
                if (previous is null)
                    await OpenOverlayAsync(rpc, uri, overlay).ConfigureAwait(false);
                else
                    await rpc.NotifyAsync("textDocument/didChange", new { textDocument = new { uri, overlay.Version }, contentChanges = new[] { new { text } } }).ConfigureAwait(false);
            }
            for (var i = 0; i < methods.Length; i++)
            {
                // Pull native diagnostics for this ordered overlay instead of combining it with push results.
                if (methods[i] == "textDocument/diagnostic")
                    replies[i] = pullDiagnostics
                        ? await rpc.BeginRequestAsync(methods[i], new { textDocument = new { uri }, identifier = diagnosticIdentifier }, token).ConfigureAwait(false)
                        : Task.FromResult(default(JsonElement));
                else
                    replies[i] = await rpc.BeginRequestAsync(methods[i], parameters, token).ConfigureAwait(false);
            }
        }
        finally { documentOrder.Release(); }

        var result = await Task.WhenAll(replies).WaitAsync(token).ConfigureAwait(false);
        if (!Current()) return default!;
        var decoded = decode(text, result, token);
        token.ThrowIfCancellationRequested();
        return Current() ? decoded : default!;

        bool Current() => !rpc.IsStopped && overlays.TryGetValue(uri, out var current) && ReferenceEquals(current, overlay);
    }

    private static string NormalizeText(string text) => Regex.Replace(text, "\r(?!\n)", "\n");

    private static Task OpenOverlayAsync(ILspClientTransport rpc, string uri, Overlay overlay) =>
        rpc.NotifyAsync("textDocument/didOpen", new { textDocument = new { uri, languageId = "rust", overlay.Version, text = overlay.Text } });

    private async Task CloseOverlayAsync(string uri)
    {
        if (overlays.TryRemove(uri, out _) && Volatile.Read(ref transport) is { IsStopped: false } active)
            await active.NotifyAsync("textDocument/didClose", new { textDocument = new { uri } }).ConfigureAwait(false);
    }

    private Task<ILspClientTransport> GetStartup(CancellationToken cancellation)
    {
        lock (launchGate)
        {
            cancellation.ThrowIfCancellationRequested();
            stopped.Token.ThrowIfCancellationRequested();
            if (startup is not null) return startup;
            startup = Task.Run(StartAsync);
            _ = MonitorAsync(startup);
            return startup;
        }
    }

    private async Task MonitorAsync(Task<ILspClientTransport> start)
    {
        try { await start.ConfigureAwait(false); }
        catch { }
        try
        {
            if (Volatile.Read(ref transport) is { } active) await active.Completion.ConfigureAwait(false);
            completed.TrySetResult();
        }
        catch (Exception error) { completed.TrySetException(error); }
    }

    private async Task<ILspClientTransport> StartAsync()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopped.Token);
        deadline.CancelAfter(RequestTimeout);
        var token = deadline.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            var settled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            // The host checks permission at actual process creation. Do not hold the lifetime lock across launch.
            var rpc = launch((method, parameters) =>
            {
                if (method == "experimental/serverStatus" && !settled.Task.IsCompleted &&
                    TryProperty(parameters, "quiescent", out var value) && value.ValueKind == JsonValueKind.True)
                    settled.TrySetResult(IsReadyStatus(parameters));
            }, static (method, _) => (method == "window/workDoneProgress/create", null));
            bool revoked;
            lock (launchGate)
            {
                Volatile.Write(ref transport, rpc);
                revoked = stopped.IsCancellationRequested;
            }
            if (revoked)
            {
                // Stop did not have a transport to retire while launch was in flight.
                rpc.Stop();
                stopped.Token.ThrowIfCancellationRequested();
            }
            token.ThrowIfCancellationRequested();
            var rootUri = workspace ? new Uri(root).AbsoluteUri : null;
            var result = await RequestAsync(rpc, "initialize", new
            {
                processId = Environment.ProcessId,
                rootUri,
                workspaceFolders = workspace ? new[] { new { uri = rootUri, name = Path.GetFileName(root) } } : [],
                capabilities = new
                {
                    general = new { positionEncodings = new[] { "utf-16" } },
                    experimental = new { serverStatusNotification = true },
                    textDocument = new
                    {
                        hover = new { contentFormat = new[] { "plaintext" } },
                        definition = new { linkSupport = true },
                        diagnostic = new { relatedDocumentSupport = false },
                        semanticTokens = new { requests = new { full = true }, formats = new[] { "relative" }, tokenTypes = TokenTypes, tokenModifiers = Array.Empty<string>() },
                    },
                },
                initializationOptions = new
                {
                    linkedProjects,
                    cargo = new { sysroot = workspaceSysroot, buildScripts = new { enable = false } },
                    procMacro = new { enable = false },
                    checkOnSave = false,
                    cachePriming = new { enable = false },
                },
            }, token).ConfigureAwait(false);
            if (!TryProperty(result, "capabilities", out var capabilities) || String(capabilities, "positionEncoding") is not (null or "utf-16"))
                throw new IOException("rust-analyzer did not initialize with UTF-16 positions.");
            if (TryProperty(capabilities, "semanticTokensProvider", out var semantic) &&
                TryProperty(semantic, "legend", out var schema) && TryArray(schema, "tokenTypes", out var types))
                legend = types.EnumerateArray().Select(type => MapToken(type.GetString())).ToArray();
            if (TryProperty(capabilities, "diagnosticProvider", out var diagnostic) && diagnostic.ValueKind == JsonValueKind.Object)
            {
                pullDiagnostics = true;
                diagnosticIdentifier = String(diagnostic, "identifier");
            }
            await rpc.NotifyAsync("initialized", new { }).ConfigureAwait(false);
            if (await Task.WhenAny(settled.Task, rpc.Completion).WaitAsync(token).ConfigureAwait(false) != settled.Task || rpc.IsStopped)
                throw new IOException("rust-analyzer stopped before its project was ready.");
            if (!await settled.Task.ConfigureAwait(false))
                throw new IOException(!workspace ? "rust-analyzer could not load the standalone Rust document."
                    : linkedProjects[0] is string ? "rust-analyzer could not load the Cargo workspace. Check its Cargo manifest and dependencies, then retry Rust."
                    : "rust-analyzer could not load the Rust workspace graph. Retry Rust.");
            return rpc;
        }
        catch
        {
            // Preserve the startup fault for all waiters. Only explicit revocation cancels their lifetime.
            if (!stopped.IsCancellationRequested) Volatile.Read(ref transport)?.Stop();
            throw;
        }
    }

    private bool IsReadyStatus(JsonElement status)
    {
        var health = String(status, "health");
        if (health != "warning") return health == "ok";
        if (!workspace || String(status, "message") is not { } message) return true;

        // The pinned server concatenates its warnings. A missing sysroot is usable, but
        // discovery failure or falling back to cargo metadata --no-deps is not workspace readiness.
        using var lines = new StringReader(message);
        while (lines.ReadLine() is { } line)
        {
            if (line.StartsWith("Failed to load workspace", StringComparison.Ordinal) ||
                line.StartsWith("Failed to discover workspace", StringComparison.Ordinal) ||
                line.StartsWith("Failed to read Cargo metadata with dependencies for `", StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private bool TryDocumentUri(string? path, out string uri)
    {
        uri = "";
        if (!Supports(path) || !IsLocalPath(path)) return false;
        var normalized = Path.GetFullPath(path!);
        if (workspace ? !IsWithinWorkspace(normalized) : !string.Equals(normalized, root, StringComparison.Ordinal)) return false;
        uri = new Uri(standaloneServerPath ?? normalized).AbsoluteUri;
        return true;
    }

    private bool IsWithinWorkspace(string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private (string Path, int Line, int Character)? FindDefinition(JsonElement result, CancellationToken token)
    {
        if (result.ValueKind == JsonValueKind.Object) return Location(result);
        if (result.ValueKind != JsonValueKind.Array) return null;
        foreach (var entry in result.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (Location(entry) is { } target) return target;
        }
        return null;
    }

    private (string Path, int Line, int Character)? Location(JsonElement entry)
    {
        var targetUri = String(entry, "targetUri");
        if (!Uri.TryCreate(targetUri ?? String(entry, "uri"), UriKind.Absolute, out var uri) ||
            !uri.IsFile || uri.Host.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            !TryProperty(entry, targetUri is null ? "range" : "targetSelectionRange", out var range) ||
            !TryProperty(range, "start", out var start) || !TryInt(start, "line", out var line) || line < 0 ||
            !TryInt(start, "character", out var character) || character < 0)
            return null;
        var path = uri.LocalPath;
        if (!IsLocalPath(path)) return null;
        try { path = Path.GetFullPath(path); }
        catch (ArgumentException) { return null; }
        if (OperatingSystem.IsWindows()) path = char.ToUpperInvariant(path[0]) + path[1..];
        // The host still needs to validate filesystem identity before opening a workspace destination.
        if (workspace) return TryDocumentUri(path, out _) ? (path, line, character) : null;
        var staged = OperatingSystem.IsWindows() ? char.ToUpperInvariant(standaloneServerPath![0]) + standaloneServerPath[1..] : standaloneServerPath;
        return string.Equals(path, staged, StringComparison.Ordinal) ? (root, line, character) : null;
    }

    private static bool IsLocalPath(string? path) => path is not null && Path.IsPathFullyQualified(path) &&
        Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.IsFile && !uri.IsUnc;

    private static bool TryArray(JsonElement element, string name, out JsonElement value) =>
        TryProperty(element, name, out value) && value.ValueKind == JsonValueKind.Array;

    private static async Task<JsonElement> RequestAsync(ILspClientTransport rpc, string method, object parameters, CancellationToken token) =>
        await (await rpc.BeginRequestAsync(method, parameters, token).ConfigureAwait(false)).WaitAsync(token).ConfigureAwait(false);

    private static SourceHighlightKind MapToken(string? type) => type switch
    {
        "comment" => SourceHighlightKind.Comment,
        "string" or "character" => SourceHighlightKind.QuotedValue,
        "keyword" or "operator" => SourceHighlightKind.Keyword,
        "function" or "method" or "macro" => SourceHighlightKind.Key,
        "variable" or "parameter" or "property" => SourceHighlightKind.Alias,
        _ => SourceHighlightKind.PlainValue,
    };

    private sealed record Overlay(string Text, int Version);
}
