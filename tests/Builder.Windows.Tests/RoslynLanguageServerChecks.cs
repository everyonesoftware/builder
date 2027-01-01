using System.IO;
using System.Text.Json;
using Builder.Extensions.CSharp;
using Builder.Extensions.Files;
using Builder.Windows.Extensions;

internal static class RoslynLanguageServerChecks
{
    // Run with the full path to the pinned Microsoft.CodeAnalysis.LanguageServer.exe.
    internal static async Task RunAsync(string executable, string scratchRoot)
    {
        var target = Directory.CreateDirectory(Path.Combine(scratchRoot, $"builder-roslyn-{Guid.NewGuid():N}")).FullName;
        try
        {
            await CheckAsync(executable, Directory.CreateDirectory(Path.Combine(target, "approved # folder")).FullName,
                Directory.CreateDirectory(Path.Combine(target, "outside folder")).FullName);
        }
        finally { Directory.Delete(target, recursive: true); }
    }

    private static async Task CheckAsync(string executable, string root, string outside)
    {
        var source = "class A\r\n{\r\t/* 😀 */ static string F() => B.F(); static int G() => Missing;\n}\r\n";
        var path = Path.Combine(root, "A.cs");
        var other = Path.Combine(root, "B.cs");
        var loose = Path.Combine(root, "Loose.cs");
        var outsideSource = Path.Combine(outside, "Outside.cs");
        var project = Path.Combine(root, "Sample.csproj");
        var solution = Path.Combine(root, "Selected.slnx");
        var marker = Path.Combine(outside, "auto-load-marker");
        var poison = Path.Combine(outside, "Ignore.csproj");
        var poisonSolution = Path.Combine(outside, "Ignore.slnx");
        File.WriteAllText(path, source);
        File.WriteAllText(other, "public class B { public static string F() => \"ok\"; }\r\n");
        File.WriteAllText(loose, "class Loose { class Nested { void Method() { } } }");
        File.WriteAllText(outsideSource, "class Outside { }");
        File.WriteAllText(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        File.WriteAllText(solution, "<Solution><Project Path=\"Sample.csproj\" /></Solution>");
        File.WriteAllText(poisonSolution, "<Solution><Project Path=\"Ignore.csproj\" /></Solution>");
        File.WriteAllText(poison, $"""
            <Project Sdk="Microsoft.NET.Sdk" InitialTargets="Marker">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <Target Name="Marker">
                <WriteLinesToFile File="{marker}" Lines="unexpected evaluation" />
              </Target>
            </Project>
            """);
        Directory.CreateDirectory(Path.Combine(root, ".vscode"));
        File.WriteAllText(Path.Combine(root, ".vscode", "settings.json"),
            System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { ["dotnet.defaultSolution"] = poisonSolution }));
        var identity = LocalFile.DirectoryIdentity(root) ?? throw new Exception("Fixture is not a local directory.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        var launchLock = new object();
        var launched = 0;
        using (var denied = CreateServer(Path.Combine(root, "nonexistent.exe"), root, identity,
            () => { Require(Monitor.IsEntered(launchLock), "Final launch predicate runs under the policy lock"); Interlocked.Increment(ref launched); return false; }, launchLock))
        {
            Require((await denied.AnalyzeAsync(path, source, 1, token)).Length == 0 && launched == 0,
                "Document analysis does not launch an unstarted session");
            Require(denied.SupportsDocumentSymbols is null &&
                (await denied.WhiteboardDocumentSymbolsAsync(path, null, null, token)).ValueKind == JsonValueKind.Undefined && launched == 0,
                "Document symbols neither assume capability nor launch an unstarted session");
            try { await denied.RunApprovedSessionAsync().WaitAsync(token); throw new Exception("Expected approval denial."); }
            catch (IOException error) when (error.Message.Contains("approval", StringComparison.OrdinalIgnoreCase)) { }
            Require(launched == 1, "Denied startup checks policy once and before process creation");
        }

        using (var unrestored = CreateServer(executable, root, identity, () => true, launchLock))
        {
            var loading = unrestored.RunApprovedSessionAsync();
            try
            {
                try { await unrestored.OpenProjectAsync(poisonSolution, token); throw new Exception("Expected outside project rejection."); }
                catch (ArgumentException) { }
                await unrestored.OpenProjectAsync(project, token);
                Require(!File.Exists(marker), "Explicit project load ignores the .vscode auto-load setting");
                Require(!File.Exists(Path.Combine(root, "obj", "project.assets.json")), "Project load does not restore automatically");
            }
            finally { unrestored.Dispose(); await loading.WaitAsync(token); }
        }
        // Roslyn does not emit semantic tokens until it has all project references. Restore
        // this trusted synthetic project explicitly, without contacting any package feed.
        var config = Path.Combine(root, "NuGet.config");
        File.WriteAllText(config, "<configuration><packageSources><clear /></packageSources></configuration>");
        var sdk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
        var restore = new System.Diagnostics.ProcessStartInfo(sdk) { WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "restore", project, "--configfile", config, "--nologo" }) restore.ArgumentList.Add(argument);
        using (var process = System.Diagnostics.Process.Start(restore) ?? throw new IOException("Could not run fixture restore."))
        {
            await process.WaitForExitAsync(token);
            Require(process.ExitCode == 0 && File.Exists(Path.Combine(root, "obj", "project.assets.json")), "Explicit fixture restore succeeded");
        }
        var alias = Path.Combine(Path.GetDirectoryName(root)!, Path.GetFileName(root).ToUpperInvariant());
        Require(LocalFile.DirectoryIdentity(alias) == identity, "Case-only fixture path must identify the same workspace");
        var pinsChecked = false;
        var checkProjectPins = false;
        var symbolPinsChecked = false;
        var checkSymbolPins = false;
        var blockSymbolSend = false;
        var revoked = false;
        HeldProjectFrame? output = null;
        var policyPath = Path.Combine(outside, "policy.lock");
        IDisposable LockPolicy() => File.Open(policyPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var server = CreateServer(executable, root, identity, () => true, launchLock, () =>
        {
            if (checkProjectPins && !pinsChecked)
            {
                try
                {
                    using var writable = File.Open(solution, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    throw new InvalidOperationException("The project entry must deny writes while Roslyn opens it.");
                }
                catch (IOException) { pinsChecked = true; }
            }
            if (Monitor.IsEntered(launchLock) && checkSymbolPins && !symbolPinsChecked)
            {
                try
                {
                    using var writable = File.Open(loose, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    throw new InvalidOperationException("The disk symbol target must deny writes when handed to Roslyn.");
                }
                catch (IOException) { symbolPinsChecked = true; }
            }
            return !Volatile.Read(ref revoked) && (!blockSymbolSend || !Monitor.IsEntered(launchLock));
        }, LockPolicy, wrapOutput: stream => output = new HeldProjectFrame(stream));
        var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.SemanticTokensRefreshRequested += () => refreshed.TrySetResult();
        var running = server.RunApprovedSessionAsync();
        try
        {
            checkSymbolPins = true;
            var looseSymbols = await server.WhiteboardDocumentSymbolsAsync(loose, null, null, token);
            Require(server.SupportsDocumentSymbols == true, "Pinned Roslyn advertises document symbols");
            Require(Symbol(Symbol(Symbol(looseSymbols, "Loose"), "Nested"), "Method() : void").TryGetProperty("selectionRange", out _),
                "Unopened loose C# file returns hierarchical document symbols before explicit project loading");
            Require(symbolPinsChecked, "A disk symbols request pins the exact source at the final policy check");
            Require((await server.WhiteboardDocumentSymbolsAsync(outsideSource, null, null, token)).ValueKind == JsonValueKind.Undefined,
                "Document symbols reject an existing source file outside the approved root");
            blockSymbolSend = true;
            Require((await server.WhiteboardDocumentSymbolsAsync(loose, null, null, token)).ValueKind == JsonValueKind.Undefined,
                "Document symbols recheck approval at the final send boundary");
            blockSymbolSend = false;
            checkProjectPins = true;
            await server.OpenProjectAsync(Path.Combine(alias, Path.GetFileName(solution)), token);
            Require(pinsChecked, "The final load check runs while the exact solution is pinned");
            Require(Symbol(Symbol(await server.WhiteboardDocumentSymbolsAsync(other, null, null, token), "B"), "F() : string")
                .TryGetProperty("selectionRange", out _), "Unopened project C# file returns hierarchical document symbols");
            File.WriteAllText(loose, "class EditedOnDisk { }");
            Require(Symbol(await server.WhiteboardDocumentSymbolsAsync(loose, null, null, token), "EditedOnDisk").ValueKind == JsonValueKind.Object,
                "A later unopened-file query sees disk edits even after a project has loaded");
            var at = source.IndexOf("B.F()", StringComparison.Ordinal) + 2;
            var expectedColumn = at - (source.LastIndexOf('\r', at) + 1);
            var bad = source.IndexOf("Missing", StringComparison.Ordinal);
            var diagnostics = await server.DiagnosticsAsync(path, source, 1, token);
            Require(diagnostics.Any(d => d.IsError && d.Start == bad && d.Length == 7 && d.Message.Contains("Missing", StringComparison.Ordinal)),
                "Pull diagnostics contain the compiler error at the exact UTF-16 range");
            _ = await server.AnalyzeAsync(path, source, 1, token);
            await refreshed.Task.WaitAsync(token);
            var spans = await server.AnalyzeAsync(path, source, 1, token);
            Require(spans.Any(s => s.Start == at && s.Length == 1), "Refreshed semantic token maps the exact UTF-16 function range");
            var info = await server.HoverAsync(Path.Combine(alias, Path.GetFileName(path)), source, at, token);
            Require(info is not null && info.Value.Start == at &&
                info.Value.Signature.Contains("B.F()", StringComparison.Ordinal),
                "Plain-text hover resolves across source files at the exact UTF-16 range");
            var definitions = await server.DefinitionAsync(path, source, at, token);
            Require(definitions is [{ Path: var definition, Line: 1, Column: 39 }] && definition == other,
                "Source definition decodes Roslyn's percent-encoded drive URI and excludes external paths");
            var references = await server.ReferencesAsync(path, source, at, token);
            Require(references is [{ Path: var reference, Line: 3, Column: var column }] && reference == path && column == expectedColumn + 1,
                "References use standard LSP locations and exclude the declaration");
            var changed = source.Replace("Missing", "1", StringComparison.Ordinal).Replace("class A", "class DraftA", StringComparison.Ordinal);
            var fixedDiagnostics = await server.DiagnosticsAsync(path, changed, 2, token);
            Require(!fixedDiagnostics.Any(d => d.Message.Contains("Missing", StringComparison.Ordinal)) &&
                File.ReadAllText(path) == source, "Unsaved full-buffer edit clears the old diagnostic without writing source");
            Require(await server.HoverAsync(path, source, at, token) is null, "Old snapshots cannot issue position queries");
            var draft = await server.WhiteboardDocumentSnapshotAsync(path, changed, 2, token);
            Require(draft.Text == changed && Symbol(draft.Response, "DraftA").GetProperty("kind").GetInt32() == 5,
                "Whiteboard reads symbols from the accepted unsaved editor snapshot");
            var writer = output ?? throw new InvalidOperationException("The Roslyn transport did not expose its output.");
            writer.Arm();
            var projectOpen = server.OpenProjectAsync(project, token);
            await writer.Entered.Task.WaitAsync(token);
            var sentBeforeRevoke = writer.SymbolFrames;
            var queued = server.WhiteboardDocumentSnapshotAsync(path, changed, 2, token);
            try
            {
                Require(!queued.IsCompleted, "The symbols request must wait behind the real wire write gate");
                lock (launchLock)
                using (LockPolicy()) Volatile.Write(ref revoked, true);
            }
            finally { writer.Release.TrySetResult(); }
            await projectOpen;
            Require(await queued is { Response.ValueKind: JsonValueKind.Undefined, Text: null } && writer.SymbolFrames == sentBeforeRevoke,
                "A queued symbols request revoked before dispatch must not write its URI to the wire");
            lock (launchLock) Volatile.Write(ref revoked, false);

            const string diskText = "\r\n  class BoundToDisk { }\r\n";
            File.WriteAllText(loose, diskText);
            var bound = await server.WhiteboardDocumentSnapshotAsync(loose, null, null, token);
            File.WriteAllText(loose, "class Replacement { }");
            Require(bound.Text == diskText && Symbol(bound.Response, "BoundToDisk").GetProperty("selectionRange")
                .GetProperty("start").GetProperty("line").GetInt32() == 1,
                "Disk symbols retain the exact verified text for their coordinates after the file changes");
            var refreshedDisk = await server.WhiteboardDocumentSnapshotAsync(loose, null, null, token);
            Require(refreshedDisk.Text == "class Replacement { }" && Symbol(refreshedDisk.Response, "Replacement").ValueKind == JsonValueKind.Object,
                "A later query binds symbols to the new verified text, not the prior snapshot");
            writer.ArmSymbolCompletion();
            using (var cancelDisk = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                var cancelledDisk = server.WhiteboardDocumentSnapshotAsync(loose, null, null, cancelDisk.Token);
                try
                {
                    await writer.SymbolWritten.Task.WaitAsync(token);
                    lock (launchLock)
                    using (LockPolicy()) { /* Policy is not held across write completion. */ }
                    cancelDisk.Cancel();
                    try { await cancelledDisk; throw new InvalidOperationException("Expected disk caller cancellation."); }
                    catch (OperationCanceledException) when (cancelDisk.IsCancellationRequested) { }
                    try
                    {
                        using var writable = File.Open(loose, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                        throw new InvalidOperationException("Caller cancellation must not release a dispatched disk symbol request's source pin.");
                    }
                    catch (IOException) { }
                }
                finally { writer.CompleteSymbolWrite.TrySetResult(); }
            }
            Require(Symbol(await server.WhiteboardDocumentSymbolsAsync(loose, null, null, token), "Replacement").ValueKind == JsonValueKind.Object,
                "A later disk query can proceed once the cancelled caller's temporary overlay is retired");
            Require((await server.WhiteboardDocumentSymbolsAsync(path, changed, 1, token)).ValueKind == JsonValueKind.Undefined &&
                (await server.WhiteboardDocumentSymbolsAsync(path, source, 2, token)).ValueKind == JsonValueKind.Undefined &&
                (await server.WhiteboardDocumentSymbolsAsync(path, source, 3, token)).ValueKind == JsonValueKind.Undefined,
                "An older editor version or different source cannot replace the accepted overlay");
            Require((await server.WhiteboardDocumentSymbolsAsync(path, null, null, token)).ValueKind == JsonValueKind.Undefined &&
                Symbol(await server.WhiteboardDocumentSymbolsAsync(path, changed, 2, token), "DraftA").ValueKind == JsonValueKind.Object,
                "A disk-only query must not overwrite, close or return symbols for the live overlay");
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            try { await server.WhiteboardDocumentSymbolsAsync(path, changed, 2, cancelled.Token); throw new Exception("Expected cancellation."); }
            catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { }
            await server.CloseAsync(path);
            Require((await server.DefinitionAsync(path, changed, at, token)).Length == 0, "Closing retires live document queries");
            Require((await server.AnalyzeAsync(path, source, 1, token)).Length > 0, "Reopen accepts a new editor lifecycle");
            var oversized = new string(' ', 1024 * 1024 + 1);
            Require((await server.AnalyzeAsync(path, oversized, 2, token)).Length == 0 &&
                await server.HoverAsync(path, source, at, token) is null, "Oversized text retires the previous overlay");
            Console.WriteLine("Pinned Roslyn: explicit load/no restore, UTF-16 tokens/hover/diagnostics, definition/references, queued symbol revocation, pinned disk and overlay snapshots, close/reopen and oversized retirement passed.");
        }
        finally
        {
            server.Dispose();
            await running.WaitAsync(token);
        }
    }

    // The host's own path to the registered extension, typed so the checks can reach the Whiteboard queries.
    private static CSharpLanguageServer CreateServer(string executable, string root, LocalFile.Identity identity,
        Func<bool> canStart, object launchLock, Func<bool>? canUse = null, Func<IDisposable>? lockDurablePolicy = null,
        Func<Stream, Stream>? wrapOutput = null) => (CSharpLanguageServer)LanguageServerHost.Create(Builder.Windows.BuiltInExtensions.ProjectServer,
            executable, root, identity, canStart, launchLock, canUse, lockDurablePolicy, wrapOutput);

    private static JsonElement Symbol(JsonElement symbols, string name)
    {
        if (symbols.ValueKind == JsonValueKind.Object && symbols.TryGetProperty("children", out var children)) symbols = children;
        Require(symbols.ValueKind == JsonValueKind.Array, $"Expected Roslyn document symbol array for {name}, got {symbols.ValueKind}.");
        foreach (var symbol in symbols.EnumerateArray())
            if (symbol.GetProperty("name").GetString() == name) return symbol;
        throw new InvalidOperationException($"Missing Roslyn document symbol {name} in {symbols}.");
    }

    private sealed class HeldProjectFrame(Stream inner) : Stream
    {
        private int armed;
        private int holdSymbolCompletion;
        private int symbolFrames;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SymbolWritten { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CompleteSymbolWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int SymbolFrames => Volatile.Read(ref symbolFrames);
        public void Arm() => Volatile.Write(ref armed, 1);
        public void ArmSymbolCompletion() => Volatile.Write(ref holdSymbolCompletion, 1);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var symbol = buffer.Span.IndexOf("\"method\":\"textDocument/documentSymbol\""u8) >= 0;
            if (symbol) Interlocked.Increment(ref symbolFrames);
            if (Volatile.Read(ref armed) != 0 && buffer.Span.IndexOf("\"method\":\"project/open\""u8) >= 0)
            {
                Volatile.Write(ref armed, 0);
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            await inner.WriteAsync(buffer, cancellationToken);
            if (symbol && Interlocked.Exchange(ref holdSymbolCompletion, 0) != 0)
            {
                SymbolWritten.TrySetResult();
                await CompleteSymbolWrite.Task.WaitAsync(cancellationToken);
            }
        }
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
