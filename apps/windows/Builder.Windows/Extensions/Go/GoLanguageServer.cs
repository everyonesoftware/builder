using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Builder.Extensions.Lsp;
using static Builder.Extensions.Lsp.LspJson;
using static Builder.Windows.Extensions.GoLspPayload;

namespace Builder.Windows.Extensions;

internal sealed class GoLanguageServer : IDisposable
{
    private static readonly object Settings = new
    {
        semanticTokens = true, hoverKind = "FullDocumentation", linkTarget = "", linksInHover = false,
        telemetryPrompt = false, vulncheck = "Off", staticcheck = false,
    };

    private readonly string go;
    private readonly string gopls;
    private readonly string workspace;
    private readonly string workspaceUri;
    private readonly string workspacePrefix;
    private readonly bool approvedSessionOnly;
    private readonly MsBuildLocalFile.Identity? approvedIdentity;
    private readonly Func<bool>? isApproved;
    private readonly object approvalLock;
    private readonly object sync = new();
    private readonly SemaphoreSlim documentOrder = new(1);
    private readonly Dictionary<string, Snapshot> documents = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource lifetime = new();
    private int wireVersion;
    private Task<Session>? startup;
    private WindowsLspTransport? transport;
    private IDisposable? workspacePins;

    internal GoLanguageServer(string go, string gopls, string workspace, bool approvedSessionOnly = false,
        MsBuildLocalFile.Identity? approvedIdentity = null, Func<bool>? isApproved = null, object? approvalLock = null)
    {
        this.go = RequireAbsolute(go);
        this.gopls = RequireAbsolute(gopls);
        this.approvedSessionOnly = approvedSessionOnly;
        this.approvedIdentity = approvedIdentity;
        this.isApproved = isApproved;
        this.approvalLock = approvalLock ?? sync;
        this.workspace = Path.TrimEndingDirectorySeparator(RequireAbsolute(workspace));
        workspaceUri = new Uri(this.workspace).AbsoluteUri;
        workspacePrefix = NormalizeDriveLetter(Path.EndsInDirectorySeparator(this.workspace)
            ? this.workspace : this.workspace + Path.DirectorySeparatorChar);
    }

    // Raised on the read pump; subscribers must post UI work, never wait on it.
    internal event Action<string, int, SourceDiagnostic[]>? Diagnostics;

    internal async Task RunApprovedSessionAsync()
    {
        Task<Session> initial;
        lock (sync)
        {
            lifetime.Token.ThrowIfCancellationRequested();
            initial = startup ??= Task.Run(StartAsync);
        }
        var session = await initial.ConfigureAwait(false);
        await session.Rpc.Completion.ConfigureAwait(false);
    }

    internal async Task<HighlightSpan[]> AnalyzeAsync(string path, string source, int version, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (LocalDocument(path) is not { } file) return [];
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        var token = budget.Token;
        try
        {
            await documentOrder.WaitAsync(token).ConfigureAwait(false);
            Session session;
            Snapshot snapshot;
            Task<JsonElement> reply;
            try
            {
                // Keep an initial didOpen ordered with CloseAsync even while the process is booting.
                session = await GetSession().WaitAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                Snapshot? previous;
                lock (sync)
                {
                    if (transport != session.Rpc || session.Rpc.IsStopped) return [];
                    documents.TryGetValue(file, out previous);
                    if (previous is not null && (version < previous.Version ||
                        (version == previous.Version && source != previous.Source))) return [];
                    snapshot = previous is not null && previous.Version == version
                        ? previous : new(file, path, new Uri(file).AbsoluteUri, source, version, checked(++wireVersion), new(source));
                    documents[file] = snapshot;
                }
                if (previous is null)
                    await session.Rpc.NotifyAsync("textDocument/didOpen", new
                    {
                        textDocument = new { snapshot.Uri, languageId = "go", version = snapshot.WireVersion, text = source },
                    }).ConfigureAwait(false);
                else if (previous != snapshot)
                    await session.Rpc.NotifyAsync("textDocument/didChange", new
                    {
                        textDocument = new { snapshot.Uri, version = snapshot.WireVersion }, contentChanges = new[] { new { text = source } },
                    }).ConfigureAwait(false);
                if (session.Legend.Length == 0) return [];
                reply = await session.Rpc.BeginRequestAsync("textDocument/semanticTokens/full",
                    new { textDocument = new { snapshot.Uri } }, token).ConfigureAwait(false);
            }
            finally { documentOrder.Release(); }

            var result = await reply.ConfigureAwait(false);
            if (session.Rpc.IsStopped) throw new IOException("The Go language server connection closed.");
            var spans = Highlights(result, snapshot.Positions, session.Legend, token);
            token.ThrowIfCancellationRequested();
            return IsCurrent(session, snapshot) ? spans : [];
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            if (lifetime.IsCancellationRequested) return [];
            throw new TimeoutException("The Go language server did not respond in time.");
        }
    }

    internal async Task<DocumentationSpan?> HoverAsync(string path, string source, int offset, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (LocalDocument(path) is not { } file) return null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        var token = budget.Token;
        try
        {
            // Hover never opens a document or replays older source over an active overlay.
            Session session;
            Snapshot snapshot;
            lock (sync)
            {
                if (startup is not { IsCompletedSuccessfully: true } current || !documents.TryGetValue(file, out var found) ||
                    found.Source != source) return null;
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
                    textDocument = new { snapshot.Uri }, position,
                }, token).ConfigureAwait(false);
            }
            finally { documentOrder.Release(); }
            var result = Hover(await reply.ConfigureAwait(false), snapshot.Positions, source, offset);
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

    internal async Task CloseAsync(string path)
    {
        if (LocalDocument(path) is not { } file) return;
        try
        {
            await documentOrder.WaitAsync(lifetime.Token).ConfigureAwait(false);
            try
            {
                WindowsLspTransport? rpc;
                Snapshot? snapshot;
                lock (sync)
                {
                    if (!documents.Remove(file, out snapshot)) return;
                    rpc = transport;
                }
                if (rpc is { IsStopped: false }) await rpc.NotifyAsync("textDocument/didClose",
                    new { textDocument = new { snapshot.Uri } }).ConfigureAwait(false);
            }
            finally { documentOrder.Release(); }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException) { }
    }

    private Task<Session> GetSession()
    {
        lock (sync)
        {
            lifetime.Token.ThrowIfCancellationRequested();
            if (approvedSessionOnly)
            {
                if (startup is null || transport is { IsStopped: true }) throw new IOException("The approved Go session is no longer available.");
                return startup;
            }
            // An exited server can be restarted by the next analysis; do not start a second server while booting.
            if (startup is null || (startup.IsCompleted && transport is { IsStopped: true }))
            {
                documents.Clear();
                startup = Task.Run(StartAsync);
            }
            return startup;
        }
    }

    private async Task<Session> StartAsync()
    {
        WindowsLspTransport rpc;
        // Process.Start and environment inspection are performed off the UI thread.
        lock (sync)
        {
            lifetime.Token.ThrowIfCancellationRequested();
            if (approvedIdentity is { } identity) workspacePins = MsBuildLocalFile.PinDirectoryPath(workspace, identity);
            try
            {
                var startInfo = StartInfo();
                lock (approvalLock)
                {
                    if (isApproved?.Invoke() == false) throw new IOException("Go approval was revoked before startup.");
                    rpc = transport = new(startInfo, Notification, ClientRequest);
                }
            }
            catch
            {
                workspacePins?.Dispose();
                workspacePins = null;
                throw;
            }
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
                            requests = new { full = true }, tokenTypes = TokenTypes, tokenModifiers = TokenModifiers,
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
        var result = GoLspPayload.Diagnostics(diagnostics, snapshot.Positions);
        lock (sync)
        {
            if (lifetime.IsCancellationRequested || !documents.TryGetValue(file, out var current) || !ReferenceEquals(current, snapshot)) return;
            // A subscriber failure must not take down stdio or prevent fellow subscribers from receiving diagnostics.
            foreach (var subscriber in Diagnostics?.GetInvocationList() ?? [])
                try { ((Action<string, int, SourceDiagnostic[]>)subscriber)(snapshot.DisplayPath, snapshot.Version, result); }
                catch (Exception) { }
        }
    }

    private bool IsCurrent(Session session, Snapshot snapshot)
    {
        lock (sync) return !lifetime.IsCancellationRequested && transport == session.Rpc && !session.Rpc.IsStopped &&
            documents.TryGetValue(snapshot.Path, out var current) && ReferenceEquals(current, snapshot);
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (lifetime.IsCancellationRequested) return;
            lifetime.Cancel();
            documents.Clear();
            transport?.Stop();
            workspacePins?.Dispose();
            workspacePins = null;
        }
    }

    private ProcessStartInfo StartInfo()
    {
        var start = new ProcessStartInfo(gopls)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, WorkingDirectory = Environment.SystemDirectory,
        };
        start.ArgumentList.Add("serve");
        // Do not inherit user Go overrides, auth helpers, compiler wrappers, proxies, VCS config,
        // tool paths, or roaming telemetry configuration. This is defense in depth, not a sandbox.
        start.Environment.Clear();
        foreach (var key in new[] { "SystemRoot", "SystemDrive", "WINDIR", "USERPROFILE", "LOCALAPPDATA", "HOMEDRIVE", "HOMEPATH", "TEMP", "TMP" })
            if (Environment.GetEnvironmentVariable(key) is { } value) start.Environment[key] = value;
        start.Environment["PATH"] = Path.GetDirectoryName(go)!;
        start.Environment["PATHEXT"] = ".EXE";
        start.Environment["NoDefaultCurrentDirectoryInExePath"] = "1";
        start.Environment["GOPROXY"] = "off";
        start.Environment["GOTOOLCHAIN"] = "local";
        start.Environment["GOSUMDB"] = "off";
        start.Environment["GOENV"] = "off";
        start.Environment["GOPACKAGESDRIVER"] = "off";
        start.Environment["GOVCS"] = "*:off";
        start.Environment["GOAUTH"] = "off";
        start.Environment["CGO_ENABLED"] = "0";
        start.Environment["GOFLAGS"] = "-buildvcs=false -mod=readonly";
        var workFile = Path.Combine(workspace, "go.work");
        start.Environment["GOWORK"] = File.Exists(workFile) ? workFile : "off";
        return start;
    }

    private string? LocalDocument(string path)
    {
        if (!Path.IsPathFullyQualified(path)) return null;
        var full = NormalizeDriveLetter(Path.GetFullPath(path));
        if (!Path.GetExtension(full).Equals(".go", StringComparison.OrdinalIgnoreCase)) return null;
        if (full.StartsWith(workspacePrefix, StringComparison.Ordinal)) return full;
        if (approvedSessionOnly && full.StartsWith(workspacePrefix, StringComparison.OrdinalIgnoreCase) &&
            MsBuildLocalFile.DirectoryIdentity(workspace) is { } id &&
            MsBuildLocalFile.DirectoryIdentity(Path.TrimEndingDirectorySeparator(full[..workspacePrefix.Length])) == id)
            return workspacePrefix + full[workspacePrefix.Length..];
        return null;
    }

    // gopls may canonicalize the drive letter in a response URI, but directory and file names must match exactly.
    private static string NormalizeDriveLetter(string path) =>
        path.Length > 1 && path[1] == ':' ? char.ToUpperInvariant(path[0]) + path[1..] : path;

    private static string RequireAbsolute(string path) => Path.IsPathFullyQualified(path)
        ? Path.GetFullPath(path) : throw new ArgumentException("A fully qualified path is required.", nameof(path));

    private sealed record Session(WindowsLspTransport Rpc, string[] Legend);
    private sealed record Snapshot(string Path, string DisplayPath, string Uri, string Source, int Version, int WireVersion, LfLspPositions Positions);
}
