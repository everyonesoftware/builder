using System.Diagnostics;
using System.IO;
using Builder.Extensions.Api;
using Builder.Extensions.Rust;
using Builder.Windows.Extensions;

internal static class RustLspChecks
{
    internal static async Task RunAsync(string executable)
    {
        var root = Directory.CreateTempSubdirectory("builder-rust-");
        try
        {
            var path = Path.Combine(root.FullName, "draft.rs");
            const string disk = "fn saved() {}\n";
            File.WriteAllText(path, disk);
            const string text = "fn trail_distance() -> u32 { 42 }\r\nfn main() { let _ = \"🥾\"; trail_distance(); }\n";
            const string revised = "fn trail_distance() -> bool { true }\r\nfn main() { let _ = \"🥾\"; trail_distance(); }\n";
            var first = new Snapshot(path, text);
            var second = new Snapshot(path, revised);
            var start = new ProcessStartInfo(Path.GetFullPath(executable))
            {
                WorkingDirectory = root.FullName, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            start.Environment["__TEST_RA_USER_CONFIG_DIR"] = root.FullName;
            start.Environment["CARGO_NET_OFFLINE"] = "true";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            WindowsLspTransport? worker = null;
            var session = new RustLanguageServer(path, (notification, request) => worker = new(start, notification, request));
            try
            {
                Require(worker is null, "Constructing the Rust adapter must not launch the server.");
                Require(await session.AnalyzeAsync(new Snapshot(path + ".txt", text), timeout.Token) is null && worker is null,
                    "An unrelated snapshot must not launch the Rust server.");
                Require(await session.AnalyzeAsync(new Snapshot(path, new string('x', 512 * 1024 + 1)), timeout.Token) is null && worker is null,
                    "An oversized snapshot must not launch the Rust server.");
                var analysis = await session.AnalyzeAsync(first, timeout.Token);
                Require(analysis is not null && analysis.Highlights.Any(token => token is { Start: 0, Length: 2, Kind: SourceHighlightKind.Keyword }),
                    "rust-analyzer must return semantic highlighting for the unsaved Rust buffer.");
                var initialHover = await session.HoverAsync(first, text.LastIndexOf("trail_distance", StringComparison.Ordinal), timeout.Token);
                Require(initialHover?.Contains("-> u32", StringComparison.Ordinal) == true,
                    $"rust-analyzer must resolve hover after a supplementary character using UTF-16 columns (received: {initialHover ?? "<none>"}).");
                var editedHover = await session.HoverAsync(second, revised.LastIndexOf("trail_distance", StringComparison.Ordinal), timeout.Token);
                Require(editedHover?.Contains("-> bool", StringComparison.Ordinal) == true,
                    "rust-analyzer must analyze an unsaved edit rather than the saved file or previous snapshot.");
                Require(await session.AnalyzeAsync(new Snapshot(path, new string('x', 512 * 1024 + 1)), timeout.Token) is null,
                    "A buffer that grows beyond the limit must return to plain text.");
                var reopenedHover = await session.HoverAsync(first, text.LastIndexOf("trail_distance", StringComparison.Ordinal), timeout.Token);
                Require(reopenedHover?.Contains("-> u32", StringComparison.Ordinal) == true,
                    "A buffer back under the limit must reopen its overlay in the original session.");
                Require(File.ReadAllText(path) == disk, "Rust analysis must not save the buffer.");
            }
            finally
            {
                session.Stop();
                if (worker is not null) await worker.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            }
            Require(worker is { IsStopped: true }, "Stopping the Rust session must stop the Windows worker.");
            Console.WriteLine("PASS rust-analyzer semantic highlighting, UTF-16 hover, unsaved edits, and worker teardown");
        }
        finally { root.Delete(recursive: true); }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed record Snapshot(string FilePath, string Text) : IExtensionDocument;
}
