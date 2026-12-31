using System.Diagnostics;
using System.IO;
using Builder.Extensions.Files;
using Builder.Extensions.Rust;
using Builder.Windows.Extensions;

internal static class RustWorkspaceGraphChecks
{
    internal static void Run(string fixture)
    {
        var root = Directory.CreateDirectory(Path.Combine(fixture, "cargo-graph")).FullName;
        var identity = LocalFile.DirectoryIdentity(root) ?? throw new Exception("Fixture has no directory identity.");
        const string workspace = "[workspace]\nresolver = '2'\nmembers = [\n  'app', # lib is discovered through the path dependency\n]\n";
        const string app = "[package]\nname = 'app'\nversion = '0.1.0'\nedition = '2021'\n[dependencies]\n'other-name' = { package = 'trail-lib', path = '../lib' }\n";
        const string lib = "[package]\nname = 'trail-lib'\nversion = '1.2.3'\nedition = '2024'\n";
        Write("Cargo.toml", workspace);
        Write("app/Cargo.toml", app);
        var main = Write("app/src/main.rs", "fn main() { other_name::go(); }");
        Write("lib/Cargo.toml", lib);
        var library = Write("lib/src/lib.rs", "pub mod details; pub fn go() {}");
        Write("lib/src/details.rs", "pub fn detail() {}");
        var json = RustWorkspaceGraphBuilder.Build(root, identity, default).ToJson();
        var crates = json.GetProperty("crates");
        Require(crates.GetArrayLength() == 2, "Expected both the explicit member and its implicit path-dependency member.");
        var caller = crates.EnumerateArray().Single(c => c.GetProperty("root_module").GetString() == main);
        var dependency = caller.GetProperty("deps")[0];
        var target = crates[dependency.GetProperty("crate").GetInt32()];
        Require(dependency.GetProperty("name").GetString() == "other_name" && target.GetProperty("root_module").GetString() == library,
            "Dependency must use the Cargo rename and real target path.");
        Require(target.GetProperty("edition").GetString() == "2024" && target.GetProperty("is_workspace_member").GetBoolean(),
            "The dependency must carry its exact edition and implicit workspace membership.");
        var source = target.GetProperty("source");
        Require(source.GetProperty("include_dirs")[0].GetString() == Path.GetDirectoryName(library) &&
            source.GetProperty("exclude_dirs").GetArrayLength() == 0 && !json.TryGetProperty("sysroot", out _), "Unexpected source scope or sysroot.");
        Console.WriteLine("PASS native Cargo graph: original paths, explicit and implicit workspace members, renamed dependency and narrow source roots");

        var dualLibrary = Write("app/src/lib.rs", "pub fn own() {}");
        try
        {
            Write("app/Cargo.toml", app[..app.IndexOf("[dependencies]", StringComparison.Ordinal)] +
                "[dependencies.\"other\\u002dname\"]\npackage = 'trail-lib'\npath = '../lib'\n");
            var dual = RustWorkspaceGraphBuilder.Build(root, identity, default);
            var callerCrate = dual.Crates.Single(c => c.RootModule == main);
            Require(callerCrate.Dependencies.Length == 2 &&
                dual.Crates[callerCrate.Dependencies.Single(d => d.Name == "app").CrateIndex].RootModule == dualLibrary &&
                dual.Crates[callerCrate.Dependencies.Single(d => d.Name == "other_name").CrateIndex].RootModule == library,
                "A package with both conventional targets must retain its own library edge and escaped dependency keys.");
        }
        finally { File.Delete(dualLibrary); Write("app/Cargo.toml", app); }

        var packageHeader = app[..app.IndexOf("[dependencies]", StringComparison.Ordinal)];
        foreach (var (manifest, reason) in new[]
        {
            (packageHeader + "[dependencies]\nremote = '1'\n", "registry or git"),
            (packageHeader + "[dependencies]\nremote = { git = 'https://invalid.test/remote' }\n", "only path and package"),
            (packageHeader + "[dependencies]\nlib = { path = '../lib', features = ['x'] }\n", "only path and package"),
            (packageHeader + "[dependencies]\nlib = { path = '../lib', workspace = true }\n", "only path and package"),
            (packageHeader + "[dependencies]\nlib = { path = '../lib' }\n", "declared package name"),
            (packageHeader + "[target.'cfg(windows)'.dependencies]\n", "member manifest"),
            (packageHeader + "workspace = '../../'\n", "[package]"),
            (packageHeader + "edition = '2018'\n", "valid supported TOML"),
            (packageHeader + "[dependencies]\nremote = { path = '../../cargo-graph-external' }\n", "escapes the approved workspace"),
            (packageHeader + "[dependencies]\nremote = { path = '../lib:alternate' }\n", "alternate streams"),
            (packageHeader + "#" + new string('q', 32 * 1024), "byte budget"),
            (packageHeader + "#" + new string('[', 129), "complexity budget"),
        })
        {
            Write("app/Cargo.toml", manifest);
            Reject(reason);
        }
        Write("app/Cargo.toml", app);
        Write("Cargo.toml", "[workspace]\nresolver='2'\nmembers=['crates/*']");
        Reject("not globs");
        Write("Cargo.toml", "[workspace]\nresolver='2'\nmembers=['group/lib']");
        Write("group/Cargo.toml", "[workspace]\nmembers = ['lib']\nresolver = '2'\n");
        Write("group/lib/Cargo.toml", lib);
        Write("group/lib/src/lib.rs", "");
        Reject("intermediate Cargo manifest");
        Write("Cargo.toml", workspace);
        var upper = Write("app/src/LIB.rs", "");
        try { Reject("case-sensitive conventional target"); }
        finally { File.Delete(upper); }

        var config = Write("lib/src/.cargo/config.toml", "[source.crates-io]\nreplace-with = 'external'\n");
        try { Reject("overrides are not supported"); }
        finally { Directory.Delete(Path.GetDirectoryName(config)!, true); }
        var huge = Write("lib/src/huge.rs", "");
        try
        {
            using (var file = File.OpenWrite(huge)) file.SetLength(2 * 1024 * 1024 + 1);
            Reject("source exceeds the analysis byte budget");
        }
        finally { File.Delete(huge); }
        var hugeData = Write("lib/src/huge.inc", "");
        try
        {
            using (var file = File.OpenWrite(hugeData)) file.SetLength(2 * 1024 * 1024 + 1);
            Reject("source exceeds the analysis byte budget");
        }
        finally { File.Delete(hugeData); }

        var outside = Directory.CreateDirectory(Path.Combine(fixture, "cargo-graph-external")).FullName;
        var outsideManifest = Path.Combine(outside, "Cargo.toml");
        File.WriteAllText(outsideManifest, "[malformed-outside");
        using (var locked = File.Open(outsideManifest, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var junction = Path.Combine(root, "redirect");
            MakeLink("/J", junction, outside);
            try
            {
                Write("Cargo.toml", "[workspace]\nresolver='2'\nmembers=['redirect']");
                Reject("unreadable, redirected, or changed");
            }
            finally { Directory.Delete(junction); Write("Cargo.toml", workspace); }
        }
        var hardlink = Path.Combine(root, "lib", "src", "outside.rs");
        MakeLink("/H", hardlink, outsideManifest);
        try { Reject("hard-linked"); }
        finally { File.Delete(hardlink); }
        using (var blocked = File.Open(Path.Combine(root, "lib", "Cargo.toml"), FileMode.Open, FileAccess.Read, FileShare.None))
            Reject("locked");
        var originalRoot = root + "-original";
        Directory.Move(root, originalRoot);
        try
        {
            Directory.CreateDirectory(root);
            Write("Cargo.toml", "[malformed-replacement");
            Reject("changed");
        }
        finally { Directory.Delete(root, true); Directory.Move(originalRoot, root); }

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        try { _ = RustWorkspaceGraphBuilder.Build(root, identity, canceled.Token); }
        catch (OperationCanceledException) { Console.WriteLine("PASS native Cargo graph rejection: TOML, unsupported inputs, scope, Windows guarded handles, identity, budgets and cancellation"); return; }
        throw new InvalidOperationException("A canceled Cargo graph must not be produced.");

        void Reject(string reason)
        {
            try { _ = RustWorkspaceGraphBuilder.Build(root, identity, default); }
            catch (RustWorkspaceGraphBuilder.Rejected error) when (error.Message.Contains(reason, StringComparison.Ordinal)) { return; }
            throw new InvalidOperationException("Expected Cargo graph rejection: " + reason);
        }

        string Write(string relative, string text)
        {
            var path = Path.GetFullPath(Path.Combine(root, relative));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            return path;
        }
    }

    private static void MakeLink(string kind, string link, string target)
    {
        var command = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        using var process = Process.Start(new ProcessStartInfo(command, $"/d /c mklink {kind} \"{link}\" \"{target}\"")
        {
            UseShellExecute = false, CreateNoWindow = true,
        }) ?? throw new IOException("Could not start mklink.");
        if (!process.WaitForExit(10_000)) { process.Kill(); throw new IOException("mklink timed out."); }
        Require(process.ExitCode == 0, "mklink rejected the test fixture.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
