using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Builder.Extensions.Api;
using Builder.Extensions.Lsp;
using Builder.Extensions.Rust;
using Builder.Windows.Extensions;

internal static class RustLspChecks
{
    internal static async Task RunAsync(string executable)
    {
        var root = Directory.CreateTempSubdirectory("builder-rust-");
        try
        {
            var project = root.CreateSubdirectory("project");
            var path = Path.Combine(project.FullName, "draft.rs");
            var isolated = root.CreateSubdirectory("isolated");
            var synthetic = Path.Combine(isolated.FullName, "buffer.rs");
            File.WriteAllText(synthetic, "");
            File.WriteAllText(Path.Combine(project.FullName, "neighbor.rs"), "pub fn neighbor_call() {}\n");
            const string disk = "fn saved() {}\n";
            File.WriteAllText(path, disk);
            const string text = "fn trail_distance() -> u32 { 42 }\r\nfn main() { let _ = \"🥾\"; trail_distance(); }\n";
            const string revised = "fn trail_distance() -> bool { true }\r\nfn main() { let _ = \"🥾\"; trail_distance(); }\n";
            var first = new Snapshot(path, text);
            var second = new Snapshot(path, revised);
            var start = new ProcessStartInfo(Path.GetFullPath(executable))
            {
                WorkingDirectory = isolated.FullName, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            start.Environment["__TEST_RA_USER_CONFIG_DIR"] = isolated.FullName;
            start.Environment["CARGO_NET_OFFLINE"] = "true";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            WindowsLspTransport? worker = null;
            ReplyGate? gate = null;
            using var startupEntered = new ManualResetEventSlim();
            using var releaseStartup = new ManualResetEventSlim();
            var session = new RustLanguageServer(path, false, (notification, request) =>
            {
                startupEntered.Set();
                if (!releaseStartup.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                worker = new(start, notification, request);
                return gate = new(worker, "textDocument/diagnostic");
            }, synthetic);
            try
            {
                Require(worker is null, "Constructing the Rust adapter must not launch the server.");
                Require(await session.AnalyzeAsync(new Snapshot(path + ".txt", text), timeout.Token) is null && worker is null,
                    "An unrelated snapshot must not launch the Rust server.");
                Require(await session.AnalyzeAsync(new Snapshot(path, new string('x', 512 * 1024 + 1)), timeout.Token) is null && worker is null,
                    "An oversized snapshot must not launch the Rust server.");
                using var obsolete = new CancellationTokenSource();
                var canceledAnalysis = session.AnalyzeAsync(first, obsolete.Token);
                Require(startupEntered.Wait(TimeSpan.FromSeconds(10)), "Rust startup must reach the launch boundary.");
                obsolete.Cancel();
                releaseStartup.Set();
                try
                {
                    await canceledAnalysis.WaitAsync(timeout.Token);
                    throw new InvalidOperationException("Canceled startup caller unexpectedly received analysis.");
                }
                catch (OperationCanceledException) when (obsolete.IsCancellationRequested && !timeout.IsCancellationRequested) { }
                var analysis = await session.AnalyzeAsync(first, timeout.Token);
                Require(analysis is not null && analysis.Highlights.Any(token => token is { Start: 0, Length: 2, Kind: SourceHighlightKind.Keyword }),
                    "rust-analyzer must return semantic highlighting for the unsaved Rust buffer.");
                const string broken = "fn main() { let _ = \"🥾\"; let _ = ; }\n";
                var diagnostic = await session.AnalyzeAsync(new Snapshot(path, broken), timeout.Token);
                Require(diagnostic?.Diagnostics.Any(d => d.IsError && d.Start == broken.IndexOf("; }", StringComparison.Ordinal)) == true,
                    "rust-analyzer must report a native diagnostic at the exact UTF-16 range after a supplementary character.");
                Require((await session.AnalyzeAsync(first, timeout.Token))?.Diagnostics.Count == 0,
                    "A corrected unsaved buffer must clear the diagnostic.");
                var held = gate!.HoldNextReply();
                var oldAnalysis = session.AnalyzeAsync(new Snapshot(path, broken), timeout.Token);
                try
                {
                    var reply = await held.Reply.Task.WaitAsync(timeout.Token);
                    Require(reply.GetProperty("items").GetArrayLength() != 0, "The withheld reply must contain real native diagnostics.");
                    await session.CloseDocumentAsync(path, timeout.Token);
                    Require((await session.AnalyzeAsync(first, timeout.Token))?.Diagnostics.Count == 0,
                        "A newer overlay must be analyzed while an old reply is still pending.");
                }
                finally { held.Release.TrySetResult(); }
                Require(await oldAnalysis is null, "A diagnostic reply from an earlier overlay must be discarded after close and reopen.");
                var initialHover = await session.HoverAsync(first, text.LastIndexOf("trail_distance", StringComparison.Ordinal), timeout.Token);
                Require(initialHover?.Contains("-> u32", StringComparison.Ordinal) == true,
                    $"rust-analyzer must resolve hover after a supplementary character using UTF-16 columns (received: {initialHover ?? "<none>"}).");
                var definition = await session.DefinitionAsync(first, text.LastIndexOf("trail_distance", StringComparison.Ordinal), timeout.Token);
                Require(definition == new SourceLocation(path, 0, 3), $"Standalone definition must map the synthetic path to the original document (received: {definition}).");
                const string neighbor = "mod neighbor; fn main() { neighbor::neighbor_call(); }";
                var neighborSnapshot = new Snapshot(path, neighbor);
                var neighborOffset = neighbor.IndexOf("neighbor_call", StringComparison.Ordinal);
                Require(await session.DefinitionAsync(neighborSnapshot, neighborOffset, timeout.Token) is null &&
                        await session.HoverAsync(neighborSnapshot, neighborOffset, timeout.Token) is null,
                    "Standalone analysis must not resolve siblings of the real source file.");
                var editedHover = await session.HoverAsync(second, revised.LastIndexOf("trail_distance", StringComparison.Ordinal), timeout.Token);
                Require(editedHover?.Contains("-> bool", StringComparison.Ordinal) == true,
                    "rust-analyzer must analyze an unsaved edit rather than the saved file or previous snapshot.");
                Require(await session.AnalyzeAsync(new Snapshot(path, new string('x', 512 * 1024 + 1)), timeout.Token) is null,
                    "A buffer that grows beyond the limit must return to plain text.");
                var reopenedHover = await session.HoverAsync(first, text.LastIndexOf("trail_distance", StringComparison.Ordinal), timeout.Token);
                Require(reopenedHover?.Contains("-> u32", StringComparison.Ordinal) == true,
                    "A buffer back under the limit must reopen its overlay in the original session.");
                Require(File.ReadAllText(path) == disk, "Rust analysis must not save the buffer.");
                Require(File.ReadAllText(synthetic) == "", "Rust analysis must not save unsaved text to the private staged file.");
            }
            finally
            {
                session.Stop();
                await session.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            }
            Require(worker is { IsStopped: true }, "Stopping the Rust session must stop the Windows worker.");
            await CheckRevocationAsync(start, synthetic);
            Console.WriteLine("PASS rust-analyzer standalone semantic highlighting, UTF-16 hover and diagnostics, definition, isolation, and worker teardown");
            await CheckInlineWorkspaceAsync(executable, root.CreateSubdirectory("inline"));
            if (Environment.GetEnvironmentVariable("BUILDER_TEST_RUST_WORKSPACE") == "1")
            {
                await CheckWorkspaceStartupFailureAsync(executable, root.CreateSubdirectory("missing-member").FullName,
                    "[workspace]\nmembers = [\"missing-member\"]\n", "error", "Failed to load workspace");
                await CheckWorkspaceStartupFailureAsync(executable, root.CreateSubdirectory("missing-dependency").FullName,
                    "[package]\nname = \"app\"\nversion = \"0.1.0\"\nedition = \"2021\"\n[dependencies]\nmissing = { path = \"missing-dependency\" }\n",
                    "warning", "Failed to read Cargo metadata with dependencies for `");
                await CheckWorkspaceAsync(executable, root.CreateSubdirectory("workspace").FullName);
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task CheckRevocationAsync(ProcessStartInfo start, string path)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        WindowsLspTransport? worker = null;
        var session = new RustLanguageServer(path, (notification, request) =>
        {
            entered.Set();
            release.Wait(timeout.Token);
            return worker = new(start, notification, request);
        });
        var warmup = session.WarmupAsync(timeout.Token);
        try
        {
            entered.Wait(timeout.Token);
            await Task.Run(session.Stop).WaitAsync(TimeSpan.FromSeconds(2));
            Require(!session.Completion.IsCompleted, "Session completion must wait for the launch callback to unwind.");
            try
            {
                await warmup.WaitAsync(TimeSpan.FromSeconds(2));
                throw new InvalidOperationException("Revoked startup must not produce a ready session.");
            }
            catch (OperationCanceledException) when (!timeout.IsCancellationRequested) { }
        }
        finally
        {
            release.Set();
            session.Stop();
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Require(worker is { IsStopped: true } && worker.Completion.IsCompleted,
            "A real transport returned after revocation must be terminated and drained.");
    }

    private static async Task CheckWorkspaceStartupFailureAsync(string executable, string workspace, string cargoToml,
        string expectedHealth, string expectedMessage)
    {
        var manifest = Path.Combine(workspace, "Cargo.toml");
        File.WriteAllText(manifest, cargoToml);
        var source = Path.Combine(Directory.CreateDirectory(Path.Combine(workspace, "src")).FullName, "main.rs");
        File.WriteAllText(source, "fn main() {}\n");
        var start = new ProcessStartInfo(Path.GetFullPath(executable))
        {
            WorkingDirectory = workspace, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        var cargoHome = Directory.CreateDirectory(Path.Combine(workspace, "cargo-home")).FullName;
        start.Environment["__TEST_RA_USER_CONFIG_DIR"] = cargoHome;
        start.Environment["CARGO_HOME"] = cargoHome;
        start.Environment["CARGO_NET_OFFLINE"] = "true";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var settled = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new RustLanguageServer(workspace, true, (notification, request) => new WindowsLspTransport(start, (method, parameters) =>
        {
            if (method == "experimental/serverStatus" && parameters.GetProperty("quiescent").GetBoolean())
                settled.TrySetResult(parameters.Clone());
            notification(method, parameters);
        }, request), workspaceManifest: manifest);
        try
        {
            var warmup = session.WarmupAsync(timeout.Token);
            var status = await settled.Task.WaitAsync(timeout.Token);
            Require(status.GetProperty("health").GetString() == expectedHealth && status.TryGetProperty("message", out var message) &&
                    message.GetString()?.Contains(expectedMessage, StringComparison.OrdinalIgnoreCase) == true,
                $"The real server must report Cargo startup {expectedHealth} ({expectedMessage}); received {status}.");
            var fault = await StartupFaultAsync(warmup);
            Require(fault.Message.Contains("Cargo workspace", StringComparison.Ordinal), "Cargo startup must return an actionable workspace failure.");
            var queryFault = await StartupFaultAsync(session.HoverAsync(new Snapshot(source, "fn main() {}"), 3, timeout.Token));
            Require(queryFault.Message == fault.Message, "Workspace queries must observe the same startup failure as warmup.");
            await session.Completion.WaitAsync(timeout.Token);
        }
        finally
        {
            session.Stop();
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Console.WriteLine($"PASS rust-analyzer rejects quiescent Cargo startup {expectedHealth} and retires the worker");

        static async Task<IOException> StartupFaultAsync(Task startup)
        {
            try { await startup; }
            catch (IOException error) { return error; }
            throw new InvalidOperationException("A quiescent rust-analyzer with a failed Cargo workspace must not report ready.");
        }
    }

    private static async Task CheckWorkspaceAsync(string executable, string scope)
    {
        var workspace = Directory.CreateDirectory(Path.Combine(scope, "selected-workspace")).FullName;
        var app = Directory.CreateDirectory(Path.Combine(workspace, "app", "src"));
        var lib = Directory.CreateDirectory(Path.Combine(workspace, "lib", "src"));
        var cargoHome = Directory.CreateDirectory(Path.Combine(workspace, "cargo-home"));
        var manifest = Path.Combine(workspace, "Cargo.toml");
        File.WriteAllText(manifest, "[workspace]\nresolver = \"2\"\nmembers = [\"app\", \"lib\"]\n");
        // The Folder root has an unrelated manifest. Implicit discovery must not choose it.
        File.WriteAllText(Path.Combine(scope, "Cargo.toml"), "[workspace]\nmembers = [\"missing-member\"]\n");
        File.WriteAllText(Path.Combine(app.Parent!.FullName, "Cargo.toml"),
            "[package]\nname = \"app\"\nversion = \"0.1.0\"\nedition = \"2021\"\n[dependencies]\ntrail = { path = \"../lib\" }\n");
        File.WriteAllText(Path.Combine(lib.Parent!.FullName, "Cargo.toml"),
            "[package]\nname = \"trail\"\nversion = \"0.1.0\"\nedition = \"2021\"\n");
        File.WriteAllText(Path.Combine(lib.Parent!.FullName, "build.rs"),
            "fn main() { std::fs::write(\"ran-build-script\", \"unexpected\").unwrap(); }\n");
        var appPath = Path.Combine(app.FullName, "main.rs");
        var libPath = Path.Combine(lib.FullName, "lib.rs");
        const string disk = "fn main() {}\n";
        File.WriteAllText(appPath, disk);
        File.WriteAllText(libPath, "pub fn distance() -> u32 { 42 }\n");
        var snapshot = new Snapshot(appPath, "fn main() { let _ = \"🥾\"; trail::distance(); }\n");
        var offset = snapshot.Text.IndexOf("distance", StringComparison.Ordinal);
        var start = new ProcessStartInfo(Path.GetFullPath(executable))
        {
            WorkingDirectory = scope, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.Environment["__TEST_RA_USER_CONFIG_DIR"] = cargoHome.FullName;
        start.Environment["CARGO_HOME"] = cargoHome.FullName;
        var targetDirectory = Path.Combine(workspace, "target");
        start.Environment["CARGO_TARGET_DIR"] = targetDirectory;
        start.Environment["CARGO_NET_OFFLINE"] = "true";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        WindowsLspTransport? worker = null;
        var emptySysroot = Directory.CreateDirectory(Path.Combine(workspace, "empty-sysroot")).FullName;
        var settled = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new RustLanguageServer(scope, true, (notification, request) => worker = new(start, (method, parameters) =>
        {
            if (method == "experimental/serverStatus" && parameters.GetProperty("quiescent").GetBoolean())
                settled.TrySetResult(parameters.Clone());
            notification(method, parameters);
        }, request), workspaceSysroot: emptySysroot, workspaceManifest: manifest);
        try
        {
            var outside = new Snapshot(Path.Combine(scope + "-sibling", "file.rs"), "fn outside() {}\n");
            Require(await session.AnalyzeAsync(outside, timeout.Token) is null && worker is null,
                "A similarly prefixed outside path must not start the workspace server.");
            await session.WarmupAsync(timeout.Token);
            var status = await settled.Task.WaitAsync(timeout.Token);
            Require(status.GetProperty("health").GetString() == "warning" && status.TryGetProperty("message", out var message) &&
                    message.GetString()?.Contains("has sysroot errors", StringComparison.OrdinalIgnoreCase) == true,
                $"Cargo workspace warmup must tolerate the real server's missing standard library warning; received {status}.");
            Require(worker is { IsStopped: false } && session.ProcessId == worker.ProcessId,
                "Cargo workspace warmup must start a real worker without a source snapshot.");
            var target = await session.DefinitionAsync(snapshot, offset, timeout.Token);
            Require(target == new SourceLocation(libPath, 0, 7), $"Cargo workspace definition must resolve to the other crate's declaration (received: {target}).");
            var hover = await session.HoverAsync(snapshot, offset, timeout.Token);
            Require(hover?.Contains("-> u32", StringComparison.Ordinal) == true, "Cargo workspace hover must resolve the cross-crate call.");

            var overlay = new Snapshot(libPath, "pub fn distance() -> bool { true }\n");
            _ = await session.AnalyzeAsync(overlay, timeout.Token);
            hover = await session.HoverAsync(snapshot, offset, timeout.Token);
            Require(hover?.Contains("-> bool", StringComparison.Ordinal) == true, "Another open crate member must see the unsaved overlay.");

            await session.CloseDocumentAsync(libPath, timeout.Token);
            // didClose invalidates the server's VFS entry and schedules an asynchronous disk read.
            var reload = Stopwatch.StartNew();
            do
            {
                hover = await session.HoverAsync(snapshot, offset, timeout.Token);
                if (hover?.Contains("-> u32", StringComparison.Ordinal) == true) break;
                await Task.Delay(25, timeout.Token);
            } while (reload.Elapsed < TimeSpan.FromSeconds(5));
            Require(hover?.Contains("-> u32", StringComparison.Ordinal) == true,
                $"Closing the crate member must retire its unsaved overlay (received: {hover ?? "<none>"}).");
            Require(File.ReadAllText(appPath) == disk && !Directory.Exists(targetDirectory) &&
                    !File.Exists(Path.Combine(lib.Parent!.FullName, "ran-build-script")),
                "Cargo analysis must neither save source, start a build, nor execute build scripts.");
        }
        finally
        {
            session.Stop();
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Console.WriteLine("PASS rust-analyzer explicit Cargo manifest, eager start with sysroot warning, cross-crate navigation and overlays, and no build script execution");
    }

    private static async Task CheckInlineWorkspaceAsync(string executable, DirectoryInfo fixture)
    {
        var parent = fixture.CreateSubdirectory("unapproved-parent");
        var workspace = parent.CreateSubdirectory("selected-workspace");
        var isolated = fixture.CreateSubdirectory("isolated").FullName;
        var app = workspace.CreateSubdirectory("app/src").FullName;
        var lib = workspace.CreateSubdirectory("lib/src").FullName;
        var appPath = Path.Combine(app, "main.rs");
        var libPath = Path.Combine(lib, "lib.rs");
        var detailsPath = Path.Combine(lib, "details.rs");
        const string appDisk = "fn main() {}\n";
        const string libDisk = "pub fn distance() -> u32 { details::offset() }\npub mod details;\n";
        File.WriteAllText(appPath, appDisk);
        File.WriteAllText(libPath, libDisk);
        File.WriteAllText(detailsPath, "pub fn offset() -> u32 { 42 }\n");
        var manifest = Path.Combine(workspace.FullName, "Cargo.toml");
        File.WriteAllText(manifest, "[workspace]\nmembers = [\"app\", \"lib\"]\n");
        File.WriteAllText(Path.Combine(workspace.FullName, "app", "Cargo.toml"),
            "[package]\nname = \"app\"\nversion = \"0.1.0\"\nedition = \"2021\"\n[dependencies]\ntrail = { package = \"trail-lib\", path = \"../lib\" }\n");
        File.WriteAllText(Path.Combine(workspace.FullName, "lib", "Cargo.toml"),
            "[package]\nname = \"trail-lib\"\nversion = \"0.1.0\"\nedition = \"2021\"\n");
        var parentManifest = Path.Combine(parent.FullName, "Cargo.toml");
        var parentConfig = Path.Combine(parent.FullName, ".cargo", "config.toml");
        const string invalidToml = "[deliberately-invalid\n";
        var draft = new Snapshot(appPath, "fn main() { let _ = \"🥾\"; trail::distance(); }\n");
        var call = draft.Text.IndexOf("distance", StringComparison.Ordinal);
        foreach (var withEdge in new[] { true, false })
        {
            File.Delete(parentManifest);
            if (File.Exists(parentConfig)) File.Delete(parentConfig);
            var home = Directory.CreateDirectory(Path.Combine(isolated, withEdge ? "edge" : "no-edge")).FullName;
            var log = Path.Combine(home, "analyzer.log");
            var start = new ProcessStartInfo(Path.GetFullPath(executable))
            {
                WorkingDirectory = home, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var key in start.Environment.Keys.Where(key =>
                         key.StartsWith("CARGO", StringComparison.OrdinalIgnoreCase) ||
                         key.StartsWith("RUST", StringComparison.OrdinalIgnoreCase) ||
                         key.StartsWith("RA_", StringComparison.OrdinalIgnoreCase)).ToArray())
                start.Environment.Remove(key);
            start.Environment["PATH"] = home;
            start.Environment["CARGO_HOME"] = home;
            start.Environment["RUSTUP_HOME"] = home;
            start.Environment["__TEST_RA_USER_CONFIG_DIR"] = home;
            start.Environment["CARGO"] = Path.Combine(home, "missing-cargo.exe");
            start.Environment["RUSTC"] = Path.Combine(home, "missing-rustc.exe");
            start.Environment["CARGO_NET_OFFLINE"] = "true";
            start.Environment["RA_LOG"] = "project_model=info,rust_analyzer=info";
            start.ArgumentList.Add("--log-file");
            start.ArgumentList.Add(log);
            start.ArgumentList.Add("--no-log-buffering");

            WindowsLspTransport? worker = null;
            FileStream? denyManifestRead = null;
            FileStream? denyConfigRead = null;
            ReplyGate? definitionGate = null;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var token = timeout.Token;
            using var graph = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                crates = new[]
                {
                    new { display_name = "app", root_module = appPath, edition = "2021", is_workspace_member = true,
                        source = new { include_dirs = new[] { app }, exclude_dirs = Array.Empty<string>() },
                        deps = withEdge ? new object[] { new { name = "trail", crate = 1 } } : [] },
                    new { display_name = "trail_lib", root_module = libPath, edition = "2021", is_workspace_member = true,
                        source = new { include_dirs = new[] { lib }, exclude_dirs = Array.Empty<string>() },
                        deps = Array.Empty<object>() },
                },
            }));
            var session = new RustLanguageServer(workspace.FullName, true, (notification, request) =>
            {
                worker = new(start, notification, request, singleProcess: true);
                return definitionGate = new(new InitializeGate(worker, () =>
                {
                    Require(worker.ProcessId > 0 && !worker.IsStopped &&
                            !File.Exists(parentManifest) && !File.Exists(parentConfig),
                        "The unapproved parent files must be absent until the real worker launches.");
                    File.WriteAllText(parentManifest, invalidToml);
                    Directory.CreateDirectory(Path.GetDirectoryName(parentConfig)!);
                    File.WriteAllText(parentConfig, invalidToml);
                    denyManifestRead = File.Open(parentManifest, FileMode.Open, FileAccess.Read, FileShare.None);
                    denyConfigRead = File.Open(parentConfig, FileMode.Open, FileAccess.Read, FileShare.None);
                }), "textDocument/definition");
            }, workspaceProject: graph.RootElement);
            graph.Dispose(); // The adapter owns the captured graph, not the caller's document.
            try
            {
                var outside = new Snapshot(Path.Combine(workspace.FullName + "-sibling", "outside.rs"), "fn outside() {}\n");
                Require(await session.DefinitionAsync(outside, 3, token) is null && worker is null,
                    "A similarly prefixed outside path must not launch the server.");
                await session.WarmupAsync(token);
                Require(worker is { IsStopped: false } && session.ProcessId == worker.ProcessId,
                    "Inline workspace warmup must start a real worker before any source snapshot.");
                var target = await session.DefinitionAsync(draft, call, token);
                if (!withEdge)
                {
                    Require(target is null, $"Removing only the graph edge must break definition (received: {target}).");
                }
                else
                {
                    Require(target == new SourceLocation(libPath, 0, 7), $"Cross-crate definition must resolve to the real library file (received: {target}).");
                    var hover = await session.HoverAsync(draft, call, token);
                    Require(hover?.Contains("-> u32", StringComparison.Ordinal) == true, $"Expected cross-crate hover after the UTF-16 prefix (received: {hover}).");
                    var temporary = new Snapshot(libPath, "\npub fn distance() -> u32 { 42 }\n");
                    Require(await session.DefinitionInSnapshotAsync(draft, call, temporary, allowTemporaryOverlay: true, token) == (1, 7),
                        "A closed-target definition must use the exact temporary text, not the server's disk coordinates.");

                    var live = new Snapshot(libPath, "\n\npub fn distance() -> bool { true }\n");
                    using var retired = CancellationTokenSource.CreateLinkedTokenSource(token);
                    var held = definitionGate!.HoldNextReply();
                    var pending = session.DefinitionInSnapshotAsync(draft, call, temporary, allowTemporaryOverlay: true, retired.Token);
                    try
                    {
                        await held.Reply.Task.WaitAsync(token);
                        var publishing = session.AnalyzeAsync(live, token);
                        retired.Cancel();
                        try
                        {
                            await pending;
                            throw new InvalidOperationException("A canceled temporary definition returned a location.");
                        }
                        catch (OperationCanceledException) when (retired.IsCancellationRequested && !token.IsCancellationRequested) { }
                        _ = await publishing;
                    }
                    finally { held.Release.TrySetResult(); }

                    Require(await session.DefinitionInSnapshotAsync(draft, call, temporary, allowTemporaryOverlay: true, token) is null,
                        "A temporary definition must never replace a real overlay.");
                    Require(await session.DefinitionInSnapshotAsync(draft, call, live, allowTemporaryOverlay: false, token) == (2, 7),
                        "Canceling the temporary definition must not close the concurrently published real overlay.");
                    hover = await session.HoverAsync(draft, call, token);
                    target = await session.DefinitionAsync(draft, call, token);
                    Require(hover?.Contains("-> bool", StringComparison.Ordinal) == true && target == new SourceLocation(libPath, 2, 7),
                        $"Cross-crate hover and definition must see the unsaved library edit (received: {hover} / {target}).");
                    await session.CloseDocumentAsync(libPath, token);
                    var reload = Stopwatch.StartNew();
                    do
                    {
                        target = await session.DefinitionAsync(draft, call, token);
                        if (target == new SourceLocation(libPath, 0, 7)) break;
                        await Task.Delay(25, token);
                    } while (reload.Elapsed < TimeSpan.FromSeconds(5));
                    Require(target == new SourceLocation(libPath, 0, 7), $"Closing the unsaved overlay must restore the on-disk definition (received: {target}).");
                    var module = new Snapshot(appPath, "fn main() { trail::details::offset(); }\n");
                    Require(await session.DefinitionAsync(module, module.Text.IndexOf("offset", StringComparison.Ordinal), token) == new SourceLocation(detailsPath, 0, 7),
                        "The worker must resolve an unopened module not listed in the inline graph.");
                }
            }
            finally
            {
                session.Stop();
                try { await session.Completion.WaitAsync(TimeSpan.FromSeconds(10)); }
                finally { denyManifestRead?.Dispose(); denyConfigRead?.Dispose(); }
            }
            var trace = File.ReadAllText(log);
            Require(trace.Contains("Ok(Json { n_crates: 2", StringComparison.Ordinal) &&
                    trace.Contains("discovered_projects_from_filesystem: [],", StringComparison.Ordinal) &&
                    !trace.Contains("missing-cargo.exe", StringComparison.Ordinal),
                "Expected a two-crate inline graph, no filesystem-discovered project, and no logged Cargo invocation.");
            Require(File.ReadAllText(parentManifest) == invalidToml && File.ReadAllText(parentConfig) == invalidToml &&
                    File.ReadAllText(appPath) == appDisk && File.ReadAllText(libPath) == libDisk &&
                    !File.Exists(Path.Combine(workspace.FullName, "Cargo.lock")),
                "Rust workspace analysis must not change fixture input files or generate a Cargo.lock.");
        }
        Console.WriteLine("PASS rust-analyzer inline workspace: late read-locked Cargo parent files, no Cargo/rustc executables, real cross-crate definitions and unsaved hover, and no-edge control");
    }

    private sealed class InitializeGate(ILspClientTransport transport, Action beforeInitialize) : ILspClientTransport
    {
        public int ProcessId => transport.ProcessId;
        public bool IsStopped => transport.IsStopped;
        public Task Completion => transport.Completion;
        public void Stop() => transport.Stop();
        public Task NotifyAsync(string method, object parameters) => transport.NotifyAsync(method, parameters);

        public Task<Task<JsonElement>> BeginRequestAsync(string method, object parameters, CancellationToken cancellation)
        {
            if (method == "initialize") beforeInitialize();
            return transport.BeginRequestAsync(method, parameters, cancellation);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed record Snapshot(string FilePath, string Text) : IExtensionDocument;

    private sealed class ReplyGate(ILspClientTransport transport, string gatedMethod) : ILspClientTransport
    {
        private HeldReply? next;
        public int ProcessId => transport.ProcessId;
        public bool IsStopped => transport.IsStopped;
        public Task Completion => transport.Completion;
        public void Stop() => transport.Stop();
        public Task NotifyAsync(string method, object parameters) => transport.NotifyAsync(method, parameters);

        internal HeldReply HoldNextReply()
        {
            var held = new HeldReply();
            if (Interlocked.CompareExchange(ref next, held, null) is not null)
                throw new InvalidOperationException("A reply is already pending.");
            return held;
        }

        public async Task<Task<JsonElement>> BeginRequestAsync(string method, object parameters, CancellationToken cancellation)
        {
            var reply = await transport.BeginRequestAsync(method, parameters, cancellation);
            if (method != gatedMethod || Interlocked.Exchange(ref next, null) is not { } hold) return reply;
            return DeferAsync(reply, hold, cancellation);
        }

        private static async Task<JsonElement> DeferAsync(Task<JsonElement> response, HeldReply hold, CancellationToken cancellation)
        {
            var result = await response;
            hold.Reply.TrySetResult(result);
            await hold.Release.Task.WaitAsync(cancellation);
            return result;
        }
    }

    private sealed class HeldReply
    {
        internal TaskCompletionSource<JsonElement> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
