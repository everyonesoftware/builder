using System.IO;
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
        var project = Path.Combine(root, "Sample.csproj");
        var solution = Path.Combine(root, "Selected.slnx");
        var marker = Path.Combine(outside, "auto-load-marker");
        var poison = Path.Combine(outside, "Ignore.csproj");
        var poisonSolution = Path.Combine(outside, "Ignore.slnx");
        File.WriteAllText(path, source);
        File.WriteAllText(other, "public class B { public static string F() => \"ok\"; }\r\n");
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
        var identity = MsBuildLocalFile.DirectoryIdentity(root) ?? throw new Exception("Fixture is not a local directory.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        var launchLock = new object();
        var launched = 0;
        using (var denied = new CSharpLanguageServer(Path.Combine(root, "nonexistent.exe"), root, identity,
            () => { Require(Monitor.IsEntered(launchLock), "Final launch predicate runs under the policy lock"); Interlocked.Increment(ref launched); return false; }, launchLock))
        {
            Require((await denied.AnalyzeAsync(path, source, 1, token)).Length == 0 && launched == 0,
                "Document analysis does not launch an unstarted session");
            try { await denied.RunApprovedSessionAsync().WaitAsync(token); throw new Exception("Expected approval denial."); }
            catch (IOException error) when (error.Message.Contains("approval", StringComparison.OrdinalIgnoreCase)) { }
            Require(launched == 1, "Denied startup checks policy once and before process creation");
        }

        using (var unrestored = new CSharpLanguageServer(executable, root, identity, () => true, launchLock))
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
        Require(MsBuildLocalFile.DirectoryIdentity(alias) == identity, "Case-only fixture path must identify the same workspace");
        var pinsChecked = false;
        using var server = new CSharpLanguageServer(executable, root, identity, () => true, launchLock, () =>
        {
            if (!pinsChecked)
            {
                try
                {
                    using var writable = File.Open(solution, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    throw new InvalidOperationException("The project entry must deny writes while Roslyn opens it.");
                }
                catch (IOException) { pinsChecked = true; }
            }
            return true;
        });
        var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.SemanticTokensRefreshRequested += () => refreshed.TrySetResult();
        var running = server.RunApprovedSessionAsync();
        try
        {
            await server.OpenProjectAsync(Path.Combine(alias, Path.GetFileName(solution)), token);
            Require(pinsChecked, "The final load check runs while the exact solution is pinned");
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
            Require(info is { Documentation.Link: null } && info.Value.Start == at &&
                info.Value.Documentation.Signature?.Contains("B.F()", StringComparison.Ordinal) == true,
                "Plain-text hover resolves across source files at the exact UTF-16 range");
            var definitions = await server.DefinitionAsync(path, source, at, token);
            Require(definitions is [{ Path: var definition, Line: 0, Column: 38 }] && definition == other,
                "Source definition decodes Roslyn's percent-encoded drive URI and excludes external paths");
            var references = await server.ReferencesAsync(path, source, at, token);
            Require(references is [{ Path: var reference, Line: 2, Column: var column }] && reference == path && column == expectedColumn,
                "References use standard LSP locations and exclude the declaration");
            var changed = source.Replace("Missing", "1", StringComparison.Ordinal);
            var fixedDiagnostics = await server.DiagnosticsAsync(path, changed, 2, token);
            Require(!fixedDiagnostics.Any(d => d.Message.Contains("Missing", StringComparison.Ordinal)) &&
                File.ReadAllText(path) == source, "Unsaved full-buffer edit clears the old diagnostic without writing source");
            Require(await server.HoverAsync(path, source, at, token) is null, "Old snapshots cannot issue position queries");
            await server.CloseAsync(path);
            Require((await server.DefinitionAsync(path, changed, at, token)).Length == 0, "Closing retires live document queries");
            Require((await server.AnalyzeAsync(path, source, 1, token)).Length > 0, "Reopen accepts a new editor lifecycle");
            var oversized = new string(' ', 1024 * 1024 + 1);
            Require((await server.AnalyzeAsync(path, oversized, 2, token)).Length == 0 &&
                await server.HoverAsync(path, source, at, token) is null, "Oversized text retires the previous overlay");
            Console.WriteLine("Pinned Roslyn: approval gate, explicit load/no restore, UTF-16 tokens/hover/diagnostics, definition/references, edit, close/reopen and oversized retirement passed.");
        }
        finally
        {
            server.Dispose();
            await running.WaitAsync(token);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
