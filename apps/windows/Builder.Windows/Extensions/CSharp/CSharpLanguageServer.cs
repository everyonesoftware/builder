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
    private readonly Func<Stream, Stream>? wrapOutput;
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
        Func<bool> canStart, object launchLock, Func<bool>? canUse = null, Func<IDisposable>? lockDurablePolicy = null,
        Func<Stream, Stream>? wrapOutput = null)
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
        this.wrapOutput = wrapOutput;
    }

    // Roslyn may initially return partial semantic tokens and refresh them after compilation.
    // Subscribers must post work, never block the stdio read pump.
    internal event Action? SemanticTokensRefreshRequested;

    internal bool? SupportsDocumentSymbols
    {
        get
        {
            lock (sync) return startup is { IsCompletedSuccessfully: true } initial ? initial.Result.DocumentSymbols : null;
        }
    }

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
                ValueTask? Dispatch(Func<ValueTask> write) => DispatchApprovedFrame(session, ct, ct, write);
                var open = extension == ".csproj" ? session.Rpc.TryNotifyAsync("project/open", new { projects = new[] { uri } }, Dispatch) :
                    session.Rpc.TryNotifyAsync("solution/open", new { solution = uri }, Dispatch);
                if (!await open.ConfigureAwait(false))
                {
                    ct.ThrowIfCancellationRequested();
                    throw new IOException("C# folder approval was revoked before project loading.");
                }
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

    internal async Task<JsonElement> WhiteboardDocumentSymbolsAsync(string path, string? source, int? version, CancellationToken cancellation) =>
        (await WhiteboardDocumentSnapshotAsync(path, source, version, cancellation).ConfigureAwait(false)).Response;

    // With source, only query a matching accepted editor snapshot. Otherwise, bind the reply to
    // text read from the pinned disk file. Undefined means there is no usable reply or snapshot.
    internal async Task<(JsonElement Response, string? Text)> WhiteboardDocumentSnapshotAsync(
        string path, string? source, int? version, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (LocalDocument(path) is not { } file || source is { Length: > MaxSourceLength } || source is null && version.HasValue)
            return default;
        using var budget = Budget(cancellation, 20);
        var ct = budget.Token;
        try
        {
            Session session;
            Snapshot snapshot;
            Task<JsonElement> reply;
            await documentOrder.WaitAsync(ct).ConfigureAwait(false);
            var releaseOrder = true;
            try
            {
                if (await StartedSessionAsync(ct).ConfigureAwait(false) is not { DocumentSymbols: true } started || !canUse()) return default;
                session = started;
                Snapshot? previous;
                lock (sync)
                {
                    documents.TryGetValue(file, out previous);
                    // Don't let a disk request accidentally resolve a differently cased live URI in Roslyn.
                    if (source is null && (previous is not null || documents.Keys.Any(path => path.Equals(file, StringComparison.OrdinalIgnoreCase))))
                        return default;
                }
                if (source is null)
                {
                    // Keep disk pins and serialize the temporary snapshot against an editor didOpen
                    // until its reply and cleanup, even if this caller stops waiting.
                    var diskReply = Task.Run(async () =>
                    {
                        try { return await DiskSymbolsAsync(session, file, ct).ConfigureAwait(false); }
                        finally { documentOrder.Release(); }
                    });
                    releaseOrder = false;
                    try
                    {
                        var diskResult = await diskReply.WaitAsync(ct).ConfigureAwait(false);
                        ct.ThrowIfCancellationRequested();
                        return diskResult;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        _ = diskReply.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
                            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                        throw;
                    }
                }
                if (previous is null || previous.Source != source || version is { } expected && previous.Version != expected) return default;
                snapshot = previous;
                if (await BeginSymbolRequestAsync(session, snapshot.Uri, ct, ct).ConfigureAwait(false) is not { } sent) return default;
                reply = sent;
            }
            finally { if (releaseOrder) documentOrder.Release(); }

            var result = await reply.ConfigureAwait(false);
            await documentOrder.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                if (!canUse()) return default;
                lock (sync) return result.ValueKind != JsonValueKind.Undefined && IsCurrent(session, snapshot) &&
                    documents[file].Version == snapshot.Version ? (result, snapshot.Source) : default;
            }
            finally { documentOrder.Release(); }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested && !cancellation.IsCancellationRequested) { return default; }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new TimeoutException("The C# language server did not respond in time.");
        }
    }

    private async Task<(JsonElement Response, string? Text)> DiskSymbolsAsync(Session session, string file, CancellationToken cancellation)
    {
        var parent = Path.GetDirectoryName(file)!;
        if (MsBuildLocalFile.DirectoryIdentity(parent) is not { } parentIdentity) return default;
        IDisposable pins;
        try { pins = MsBuildLocalFile.PinDirectoryPath(parent, parentIdentity); }
        catch (IOException) { return default; }
        using (pins)
        using (var safeFile = MsBuildLocalFile.TryOpen(file, out _, ignoreCase: false, pin: true))
        {
            if (safeFile is null || safeFile.Length > 4L * MaxSourceLength + 4) return default;
            string text;
            try
            {
                text = Builder.Core.TextDocument.Read(safeFile, cancellation).Text;
                if (text.Length > MaxSourceLength) return default;
            }
            catch (InvalidDataException) { return default; }

            // A project can cache an older SourceText for a closed file even while this handle is pinned.
            // Give Roslyn the verified text as a temporary overlay, with documentOrder held until it closes.
            using var responseBudget = Budget(CancellationToken.None, 20);
            var ct = responseBudget.Token;
            var uri = new Uri(file).AbsoluteUri;
            var opened = false;
            JsonElement result = default;
            try
            {
                opened = await session.Rpc.TryNotifyAsync("textDocument/didOpen", new
                {
                    textDocument = new { uri, languageId = "csharp", version = checked(++wireVersion), text },
                }, write => DispatchApprovedFrame(session, ct, cancellation, write)).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                if (opened && await BeginSymbolRequestAsync(session, uri, ct, cancellation).ConfigureAwait(false) is { } reply)
                    result = await reply.ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException || error is OperationCanceledException && ct.IsCancellationRequested)
            {
                // Don't unpin a path or reuse a server whose temporary state may be unresolved.
                await StopAndDrainAsync().ConfigureAwait(false);
                throw;
            }
            finally
            {
                if (opened)
                {
                    try
                    {
                        if (session.Rpc.IsStopped) await session.Rpc.Completion.ConfigureAwait(false);
                        else if (!await session.Rpc.TryNotifyAsync("textDocument/didClose", new { textDocument = new { uri } },
                            write => DispatchApprovedFrame(session, ct, ct, write)).ConfigureAwait(false))
                            await StopAndDrainAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        await StopAndDrainAsync().ConfigureAwait(false);
                        throw;
                    }
                }
            }
            cancellation.ThrowIfCancellationRequested();
            return result.ValueKind != JsonValueKind.Undefined && !session.Rpc.IsStopped && canUse() ? (result, text) : default;

            async Task StopAndDrainAsync()
            {
                session.Rpc.Stop();
                await session.Rpc.Completion.ConfigureAwait(false);
            }
        }
    }

    private async Task<Task<JsonElement>?> BeginSymbolRequestAsync(Session session, string uri, CancellationToken responseCancellation,
        CancellationToken callerCancellation)
    {
        var reply = await session.Rpc.TryBeginRequestAsync("textDocument/documentSymbol", new { textDocument = new { uri } },
            responseCancellation, write => DispatchApprovedFrame(session, responseCancellation, callerCancellation, write)).ConfigureAwait(false);
        // A caller cancellation after submission must not release the disk pins before its reply.
        if (reply is null) callerCancellation.ThrowIfCancellationRequested();
        return reply;
    }

    private ValueTask? DispatchApprovedFrame(Session session, CancellationToken responseCancellation, CancellationToken callerCancellation,
        Func<ValueTask> write)
    {
        lock (launchLock)
        {
            if (callerCancellation.IsCancellationRequested || responseCancellation.IsCancellationRequested || session.Rpc.IsStopped)
                return null;
            IDisposable? policy;
            try { policy = lockDurablePolicy?.Invoke(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
            using (policy)
                return canUse() && !callerCancellation.IsCancellationRequested && !responseCancellation.IsCancellationRequested && !session.Rpc.IsStopped
                    ? write() : null;
        }
    }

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
            try { rpc = transport = new(start, Notification, ClientRequest, guardedDispatch: true, wrapOutput); }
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
                        documentSymbol = new { hierarchicalDocumentSymbolSupport = true, dynamicRegistration = false },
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
            var documentSymbols = TryProperty(capabilities, "documentSymbolProvider", out var symbolProvider) &&
                symbolProvider.ValueKind is JsonValueKind.True or JsonValueKind.Object;
            return new(rpc, tokenTypes, documentSymbols);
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

    private sealed record Session(WindowsLspTransport Rpc, string[] Legend, bool DocumentSymbols);
    private sealed record Snapshot(string Path, string Uri, string Source, int Version, int WireVersion, LfLspPositions Positions);
}
