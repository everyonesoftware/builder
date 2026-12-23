using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Builder.Extensions.Lsp;
using static Builder.Extensions.Lsp.LspJson;
using static Builder.Windows.Extensions.GoLspPayload;

namespace Builder.Windows.Extensions;

internal sealed record CSharpLanguageLocation(string Path, int Line, int Column);

// One approved folder and one worker. Only RunApprovedSessionAsync can start it.
internal sealed class CSharpLanguageServer : IDisposable
{
    internal const int MaxSourceLength = 1024 * 1024;
    private readonly string executable, root, rootPrefix, rootUri;
    private readonly MsBuildLocalFile.Identity identity;
    private readonly Func<bool> canStart;
    private readonly Func<bool> canUse;
    private readonly Func<IDisposable>? lockDurablePolicy;
    private readonly object launchLock;
    private readonly object sync = new();
    private readonly SemaphoreSlim documentOrder = new(1);
    private readonly SemaphoreSlim projectOrder = new(1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly Dictionary<string, Snapshot> documents = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource configurationRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource? projectLoaded;
    private Task<Session>? startup;
    private WindowsLspTransport? transport;
    private IDisposable? rootPins;
    private int wireVersion;

    internal CSharpLanguageServer(string executable, string root, MsBuildLocalFile.Identity identity,
        Func<bool> canStart, object launchLock, Func<bool>? canUse = null, Func<IDisposable>? lockDurablePolicy = null)
    {
        this.executable = RequireLocal(executable);
        this.root = Path.TrimEndingDirectorySeparator(RequireLocal(root));
        rootPrefix = this.root + Path.DirectorySeparatorChar;
        rootUri = new Uri(this.root).AbsoluteUri;
        this.identity = identity;
        this.canStart = canStart;
        this.canUse = canUse ?? canStart;
        this.lockDurablePolicy = lockDurablePolicy;
        this.launchLock = launchLock;
    }

    // Roslyn may initially return partial semantic tokens and refresh them after compilation.
    // Subscribers must post work, never block the stdio read pump.
    internal event Action? SemanticTokensRefreshRequested;

    internal async Task RunApprovedSessionAsync()
    {
        Task<Session> initial;
        lock (sync)
        {
            if (lifetime.IsCancellationRequested) return;
            initial = startup ??= Task.Run(StartAsync);
        }
        try
        {
            var session = await initial.ConfigureAwait(false);
            await session.Rpc.Completion.ConfigureAwait(false);
        }
        catch (Exception ex) when (lifetime.IsCancellationRequested && ex is IOException or OperationCanceledException) { }
        finally
        {
            lock (sync)
            {
                documents.Clear();
                rootPins?.Dispose();
                rootPins = null;
            }
        }
    }

    // This intentionally opens only a caller-selected entry point. Project/solution imports,
    // references, design-time targets and analyzers remain trusted code, not sandboxed.
    // Completion means Roslyn finished initial loading, not that every project evaluated successfully.
    internal async Task OpenProjectAsync(string path, CancellationToken cancellation)
    {
        var file = LocalPath(path);
        var extension = file is null ? "" : Path.GetExtension(file).ToLowerInvariant();
        if (file is null || extension is not (".csproj" or ".sln" or ".slnx"))
            throw new ArgumentException("Choose a C# project or solution in the approved folder.", nameof(path));
        using var budget = Budget(cancellation, 60);
        var ct = budget.Token;
        await projectOrder.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var session = await StartedSessionAsync(ct).ConfigureAwait(false) ??
                throw new IOException("The approved C# language server is not running.");
            // Roslyn reopens this path independently. Keep its whole parent chain
            // and the exact file immutable until Roslyn acknowledges loading it.
            var parent = Path.GetDirectoryName(file)!;
            var parentId = MsBuildLocalFile.DirectoryIdentity(parent) ?? throw new IOException("The C# project directory is unavailable.");
            using var projectPins = MsBuildLocalFile.PinDirectoryPath(parent, parentId);
            using var entry = MsBuildLocalFile.TryOpen(file, out _, ignoreCase: false, pin: true, reportSharingViolation: true) ??
                throw new IOException("The C# project or solution is not a regular local file.");
            var uri = new Uri(file).AbsoluteUri;
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ct.ThrowIfCancellationRequested();
            Volatile.Write(ref projectLoaded, loaded);
            try
            {
                IDisposable? policy = null;
                try
                {
                    Task open;
                    lock (launchLock)
                    {
                        ct.ThrowIfCancellationRequested();
                        policy = lockDurablePolicy?.Invoke();
                        if (!canUse()) throw new IOException("C# folder approval was revoked before project loading.");
                        open = extension == ".csproj" ? session.Rpc.NotifyAsync("project/open", new { projects = new[] { uri } }) :
                            session.Rpc.NotifyAsync("solution/open", new { solution = uri });
                    }
                    await open.ConfigureAwait(false);
                }
                finally { policy?.Dispose(); }
                await WaitForAsync(session.Rpc, loaded.Task, ct).ConfigureAwait(false);
            }
            catch
            {
                // The acknowledgement has no request ID. Never let a late completion for this load
                // acknowledge another project after cancellation or timeout.
                session.Rpc.Stop();
                await session.Rpc.Completion.ConfigureAwait(false);
                throw;
            }
            finally { Volatile.Write(ref projectLoaded, null); }
        }
        finally { projectOrder.Release(); }
    }

    internal Task<HighlightSpan[]> AnalyzeAsync(string path, string source, int version, CancellationToken cancellation) =>
        DocumentRequestAsync(path, source, version, null, "textDocument/semanticTokens/full",
            (result, snapshot, session, ct) => Highlights(result, snapshot.Positions, session.Legend, ct), [], cancellation);

    internal Task<SourceDiagnostic[]> DiagnosticsAsync(string path, string source, int version, CancellationToken cancellation) =>
        DocumentRequestAsync(path, source, version, null, "textDocument/diagnostic",
            (result, snapshot, _, _) => String(result, "kind") == "full" && TryProperty(result, "items", out var items) && items.ValueKind == JsonValueKind.Array
                ? GoLspPayload.Diagnostics(JsonSerializer.SerializeToElement(items.EnumerateArray()
                    .Where(item => !TryInt(item, "severity", out var severity) || severity is 1 or 2).Take(1024).ToArray()), snapshot.Positions) : [], [], cancellation);

    internal Task<DocumentationSpan?> HoverAsync(string path, string source, int offset, CancellationToken cancellation) =>
        DocumentRequestAsync(path, source, null, offset, "textDocument/hover",
            (result, snapshot, _, _) => Hover(result, snapshot.Positions, snapshot.Source, offset), null, cancellation);

    internal Task<CSharpLanguageLocation[]> DefinitionAsync(string path, string source, int offset, CancellationToken cancellation) =>
        DocumentRequestAsync(path, source, null, offset, "textDocument/definition", (result, _, _, ct) => Locations(result, ct), [], cancellation);

    internal Task<CSharpLanguageLocation[]> ReferencesAsync(string path, string source, int offset, CancellationToken cancellation) =>
        DocumentRequestAsync(path, source, null, offset, "textDocument/references", (result, _, _, ct) => Locations(result, ct), [], cancellation);

    private async Task<T> DocumentRequestAsync<T>(string path, string source, int? version, int? offset, string method,
        Func<JsonElement, Snapshot, Session, CancellationToken, T> convert, T empty, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (LocalDocument(path) is not { } file) return empty;
        if (source.Length > MaxSourceLength)
        {
            if (version is { } oversizedVersion) await CloseAsync(file, oversizedVersion).ConfigureAwait(false);
            return empty;
        }
        using var budget = Budget(cancellation, offset.HasValue ? 8 : 20);
        var ct = budget.Token;
        try
        {
            Session session;
            Snapshot snapshot;
            Task<JsonElement> reply;
            await documentOrder.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (await StartedSessionAsync(ct).ConfigureAwait(false) is not { } started || !canUse()) return empty;
                session = started;
                Snapshot? previous;
                lock (sync) documents.TryGetValue(file, out previous);
                if (version is not { } newVersion)
                {
                    // A point request can only query an existing overlay; it cannot reopen it or replay old source.
                    if (previous is null || previous.Source != source) return empty;
                    snapshot = previous;
                }
                else
                {
                    if (previous is not null && (newVersion < previous.Version || (newVersion == previous.Version && previous.Source != source))) return empty;
                    if (previous is null)
                    {
                        using var safeFile = await Task.Run(() => MsBuildLocalFile.TryOpen(file, out _, ignoreCase: false), ct).ConfigureAwait(false);
                        if (safeFile is null) return empty;
                    }
                    snapshot = previous is not null && previous.Source == source ? previous with { Version = newVersion } :
                        new(file, new Uri(file).AbsoluteUri, source, newVersion, checked(++wireVersion), Positions(source));
                    ct.ThrowIfCancellationRequested();
                    if (previous is null)
                        await session.Rpc.NotifyAsync("textDocument/didOpen", new
                        {
                            textDocument = new { snapshot.Uri, languageId = "csharp", version = snapshot.WireVersion, text = source },
                        }).ConfigureAwait(false);
                    else if (previous.WireVersion != snapshot.WireVersion)
                        await session.Rpc.NotifyAsync("textDocument/didChange", new
                        {
                            textDocument = new { snapshot.Uri, version = snapshot.WireVersion }, contentChanges = new[] { new { text = source } },
                        }).ConfigureAwait(false);
                    lock (sync)
                    {
                        if (lifetime.IsCancellationRequested || session.Rpc.IsStopped) return empty;
                        documents[file] = snapshot;
                    }
                }

                var document = new { snapshot.Uri };
                object parameters = new { textDocument = document };
                if (offset is { } at)
                {
                    if (!snapshot.Positions.TryPosition(at, out var position)) return empty;
                    parameters = method == "textDocument/references"
                        ? new { textDocument = document, position, context = new { includeDeclaration = false } }
                        : new { textDocument = document, position };
                }
                reply = await session.Rpc.BeginRequestAsync(method, parameters, ct).ConfigureAwait(false);
            }
            finally { documentOrder.Release(); }
            var result = await reply.ConfigureAwait(false);
            lock (sync)
                if (!IsCurrent(session, snapshot)) return empty;
            var converted = convert(result, snapshot, session, ct);
            ct.ThrowIfCancellationRequested();
            lock (sync) return IsCurrent(session, snapshot) ? converted : empty;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested && !cancellation.IsCancellationRequested) { return empty; }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new TimeoutException("The C# language server did not respond in time.");
        }
    }

    internal Task CloseAsync(string path) => CloseAsync(path, null);

    private async Task CloseAsync(string path, int? version)
    {
        if (LocalDocument(path) is not { } file) return;
        try
        {
            await documentOrder.WaitAsync(lifetime.Token).ConfigureAwait(false);
            try
            {
                WindowsLspTransport? rpc;
                Snapshot snapshot;
                lock (sync)
                {
                    if (!documents.TryGetValue(file, out var previous) || version < previous.Version) return;
                    snapshot = previous;
                    documents.Remove(file);
                    rpc = transport;
                }
                if (rpc is { IsStopped: false })
                    await rpc.NotifyAsync("textDocument/didClose", new { textDocument = new { snapshot.Uri } }).ConfigureAwait(false);
            }
            finally { documentOrder.Release(); }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
    }

    private bool IsCurrent(Session session, Snapshot snapshot) => !lifetime.IsCancellationRequested &&
        !session.Rpc.IsStopped && documents.TryGetValue(snapshot.Path, out var current) && current.WireVersion == snapshot.WireVersion;

    private async Task<Session?> StartedSessionAsync(CancellationToken cancellation)
    {
        Task<Session>? initial;
        lock (sync) initial = startup;
        if (initial is null) return null;
        var session = await initial.WaitAsync(cancellation).ConfigureAwait(false);
        return session.Rpc.IsStopped ? null : session;
    }

    private async Task<Session> StartAsync()
    {
        WindowsLspTransport rpc;
        var start = StartInfo();
        lock (launchLock)
        lock (sync)
        {
            lifetime.Token.ThrowIfCancellationRequested();
            using var policy = lockDurablePolicy?.Invoke();
            if (!canStart()) throw new IOException("C# folder approval was revoked before startup.");
            rootPins = MsBuildLocalFile.PinDirectoryPath(root, identity);
            try { rpc = transport = new(start, Notification, ClientRequest); }
            catch { rootPins.Dispose(); rootPins = null; throw; }
        }
        using var budget = Budget(CancellationToken.None, 20);
        try
        {
            var request = await rpc.BeginRequestAsync("initialize", new
            {
                processId = Environment.ProcessId, rootUri,
                workspaceFolders = new[] { new { uri = rootUri, name = Path.GetFileName(root) } },
                initializationOptions = new { autoLoadProjects = 0 },
                capabilities = new
                {
                    general = new { positionEncodings = new[] { "utf-16" } },
                    workspace = new { configuration = true, semanticTokens = new { refreshSupport = true } },
                    textDocument = new
                    {
                        hover = new { contentFormat = new[] { "plaintext" } },
                        diagnostic = new { dynamicRegistration = false },
                        semanticTokens = new
                        {
                            requests = new { full = true }, tokenTypes = TokenTypes, tokenModifiers = TokenModifiers,
                            formats = new[] { "relative" }, multilineTokenSupport = false, overlappingTokenSupport = false,
                        },
                    },
                },
            }, budget.Token).ConfigureAwait(false);
            var result = await request.ConfigureAwait(false);
            if (!TryProperty(result, "capabilities", out var capabilities) ||
                String(capabilities, "positionEncoding") is { } encoding && encoding != "utf-16" ||
                !TryProperty(capabilities, "semanticTokensProvider", out var provider) ||
                !TryProperty(provider, "legend", out var legend) ||
                !TryProperty(legend, "tokenTypes", out var types) || types.ValueKind != JsonValueKind.Array)
                throw new IOException("Roslyn did not initialize with UTF-16 semantic token support.");
            var tokenTypes = types.EnumerateArray().Select(TokenType).ToArray();
            await rpc.NotifyAsync("initialized", new { }).ConfigureAwait(false);
            // Require the pinned server's safety-related configuration query before sending any documents/projects.
            // Roslyn handles initialized as a mutating queue barrier and applies its response before later messages.
            await WaitForAsync(rpc, configurationRequested.Task, budget.Token).ConfigureAwait(false);
            return new(rpc, tokenTypes);
        }
        catch
        {
            rpc.Stop();
            await rpc.Completion.ConfigureAwait(false);
            throw;
        }
    }

    private ProcessStartInfo StartInfo()
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, WorkingDirectory = Environment.SystemDirectory,
        };
        foreach (var argument in new[] { "--stdio", "--telemetryLevel", "off", "--logLevel", "Warning", "--sourceGeneratorExecutionPreference", "Balanced" })
            start.ArgumentList.Add(argument);
        // Do not inherit MSBuild/SDK overrides, environment proxy settings or the user's arbitrary PATH.
        start.Environment.Clear();
        foreach (var key in new[] { "SystemRoot", "SystemDrive", "WINDIR", "USERPROFILE", "LOCALAPPDATA", "APPDATA", "HOMEDRIVE", "HOMEPATH", "TEMP", "TMP", "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "ProgramData" })
            if (Environment.GetEnvironmentVariable(key) is { } value) start.Environment[key] = value;
        start.Environment["PATH"] = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet") + ";" + Environment.SystemDirectory;
        start.Environment["PATHEXT"] = ".EXE";
        start.Environment["NoDefaultCurrentDirectoryInExePath"] = "1";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        return start;
    }

    private (bool Supported, object? Result) ClientRequest(string method, JsonElement parameters)
    {
        if (method == "workspace/semanticTokens/refresh")
        {
            if (!lifetime.IsCancellationRequested)
                foreach (var subscriber in SemanticTokensRefreshRequested?.GetInvocationList() ?? [])
                    try { ((Action)subscriber)(); }
                    catch (Exception) { /* An observer cannot break the shared read pump. */ }
            return (true, null);
        }
        if (method != "workspace/configuration" || !TryProperty(parameters, "items", out var items) ||
            items.ValueKind != JsonValueKind.Array || items.GetArrayLength() > 512) return (false, null);
        var restore = false;
        var fileBased = false;
        var values = new object?[items.GetArrayLength()];
        var i = 0;
        foreach (var item in items.EnumerateArray())
        {
            switch (String(item, "section"))
            {
                case "projects.dotnet_enable_automatic_restore": restore = true; values[i] = false; break;
                case "projects.dotnet_enable_file_based_programs": fileBased = true; values[i] = false; break;
                case "projects.dotnet_enable_file_based_programs_when_ambiguous":
                case "navigation.dotnet_navigate_to_decompiled_sources": values[i] = false; break;
            }
            i++;
        }
        if (restore && fileBased) configurationRequested.TrySetResult();
        return (true, values);
    }

    private void Notification(string method, JsonElement parameters)
    {
        if (method == "workspace/projectInitializationComplete") Volatile.Read(ref projectLoaded)?.TrySetResult();
    }

    private CancellationTokenSource Budget(CancellationToken cancellation, int seconds)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
        budget.CancelAfter(TimeSpan.FromSeconds(seconds));
        return budget;
    }

    private static async Task WaitForAsync(WindowsLspTransport rpc, Task signal, CancellationToken cancellation)
    {
        await Task.WhenAny(signal, rpc.Completion).WaitAsync(cancellation).ConfigureAwait(false);
        if (!signal.IsCompletedSuccessfully || rpc.IsStopped) throw new IOException("The C# language server connection closed.");
    }

    private CSharpLanguageLocation[] Locations(JsonElement result, CancellationToken cancellation)
    {
        if (result.ValueKind == JsonValueKind.Object) return Location(result) is { } only ? [only] : [];
        if (result.ValueKind != JsonValueKind.Array) return [];
        var locations = new HashSet<CSharpLanguageLocation>();
        foreach (var entry in result.EnumerateArray().Take(1024))
        {
            cancellation.ThrowIfCancellationRequested();
            if (Location(entry) is { } location) locations.Add(location);
        }
        return [.. locations];
    }

    private CSharpLanguageLocation? Location(JsonElement value)
    {
        var isLink = String(value, "targetUri") is not null;
        var address = String(value, isLink ? "targetUri" : "uri");
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || !uri.IsFile || uri.Host.Length != 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            !TryProperty(value, isLink ? "targetSelectionRange" : "range", out var range) ||
            !TryProperty(range, "start", out var start) || !TryInt(start, "line", out var line) || line < 0 ||
            !TryInt(start, "character", out var column) || column < 0) return null;
        // The pinned Roslyn server percent-encodes the drive colon in result URIs.
        var decoded = Uri.UnescapeDataString(uri.AbsolutePath);
        if (decoded.StartsWith('/')) decoded = decoded[1..];
        if (LocalDocument(decoded) is not { } file) return null;
        using var stream = MsBuildLocalFile.TryOpen(file, out _, ignoreCase: false);
        return stream is null ? null : new(file, line, column);
    }

    private string? LocalDocument(string path) => LocalPath(path) is { } full &&
        Path.GetExtension(full).Equals(".cs", StringComparison.OrdinalIgnoreCase) ? full : null;

    private string? LocalPath(string path)
    {
        if (!MsBuildLocalFile.IsLocalPath(path)) return null;
        try
        {
            var full = NormalizeDrive(Path.GetFullPath(path));
            if (full.StartsWith(rootPrefix, StringComparison.Ordinal)) return full;
            if (!full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) ||
                MsBuildLocalFile.DirectoryIdentity(full[..root.Length]) != identity) return null;
            // Only canonicalize the approved root. Case-sensitive child names are distinct.
            return rootPrefix + full[rootPrefix.Length..];
        }
        catch (ArgumentException) { return null; }
    }

    private static string NormalizeDrive(string path) => char.ToUpperInvariant(path[0]) + path[1..];
    private static string RequireLocal(string path) => MsBuildLocalFile.IsLocalPath(path)
        ? NormalizeDrive(Path.GetFullPath(path)) : throw new ArgumentException("A fully qualified local path is required.", nameof(path));

    private static LfLspPositions Positions(string source)
    {
        // Roslyn uses SourceText lines (CR/LF/CRLF, NEL, LS and PS); preserve all raw UTF-16 offsets.
        char[]? normalized = null;
        for (var i = 0; i < source.Length; i++)
            if (source[i] is '\u0085' or '\u2028' or '\u2029' || source[i] == '\r' && (i + 1 == source.Length || source[i + 1] != '\n'))
                (normalized ??= source.ToCharArray())[i] = '\n';
        return new(normalized is null ? source : new(normalized));
    }

    private static string TokenType(JsonElement value) => (value.ValueKind == JsonValueKind.String ? value.GetString() : null) switch
    {
        "controlKeyword" => "keyword",
        "stringVerbatim" or "stringEscapeCharacter" => "string",
        "recordClass" or "recordStruct" or "delegate" => "type",
        "extensionMethod" => "method",
        { } comment when comment.StartsWith("xmlDocComment", StringComparison.Ordinal) => "comment",
        { } name => name,
        _ => "",
    };

    public void Dispose()
    {
        lock (sync)
        {
            if (lifetime.IsCancellationRequested) return;
            lifetime.Cancel();
            documents.Clear();
            transport?.Stop();
        }
    }

    private sealed record Session(WindowsLspTransport Rpc, string[] Legend);
    private sealed record Snapshot(string Path, string Uri, string Source, int Version, int WireVersion, LfLspPositions Positions);
}
