using System.Diagnostics;
using System.Globalization;
using System.IO;
using Builder.Core;
using Builder.Windows.Extensions;

internal static class ExtensionChecks
{
    internal static void Run(string root)
    {
        var hook = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Builder.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true
        };
        hook.ArgumentList.Add("--veloapp-install");
        hook.ArgumentList.Add("0.1.0");
        using (var app = Process.Start(hook) ?? throw new InvalidOperationException("Builder's installer hook did not start."))
        {
            if (!app.WaitForExit(5000))
            {
                app.Kill();
                throw new InvalidOperationException("Builder's installer hook must exit without creating the desktop app.");
            }
            if (app.ExitCode != 0)
                throw new InvalidOperationException($"Builder's installer hook exited with code {app.ExitCode}.");
        }
        Console.WriteLine("PASS Builder's Velopack startup hook exits successfully before the UI");

        var path = Path.Combine(root, "valid #100%.json");
        var source = "{\r\t\"name\": \"猫\u2028😀\",\r\t\"value\": -1e2, \"flag\": null}";
        File.WriteAllText(path, source);
        using (var client = new JsonExtensionClient())
        using (var worker = Process.GetProcessById(client.ProcessId))
        {
            var analysis = client.AnalyzeAsync(path, TextDocument.Open(path), CancellationToken.None).GetAwaiter().GetResult();
            if (analysis.Diagnostic is not null || worker.Id == Environment.ProcessId || worker.HasExited ||
                !analysis.Highlights.Select(token => source.Substring(token.Start, token.Length)).SequenceEqual(
                    ["\"name\"", "\"猫\u2028😀\"", "\"value\"", "-1e2", "\"flag\"", "null"]))
                throw new InvalidOperationException("The packaged worker should parse valid JSON and report UTF-16 token ranges.");

            var invalidPath = Path.Combine(root, "invalid.json");
            File.WriteAllText(invalidPath, "{\r\"猫😀\": /* comment */ 1}");
            var invalid = client.AnalyzeAsync(invalidPath, TextDocument.Open(invalidPath), CancellationToken.None).GetAwaiter().GetResult();
            if (invalid.Diagnostic?.StartsWith("JSON · 2:8 ·", StringComparison.Ordinal) != true)
                throw new InvalidOperationException($"JSON should reject comments at the UTF-16 column after non-ASCII text; got {invalid.Diagnostic}.");

            client.Dispose();
            if (!worker.WaitForExit(5000)) throw new InvalidOperationException("Stopping the extension did not stop its worker.");
        }

        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Builder.Windows.Tests.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardInput = true
        };
        info.ArgumentList.Add("--extension-host");
        info.ArgumentList.Add(path);
        using var host = Process.Start(info) ?? throw new InvalidOperationException("The extension host did not start.");
        try
        {
            var pid = host.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
            if (!int.TryParse(pid, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                throw new InvalidOperationException("The host did not report a live worker process.");
            using var worker = Process.GetProcessById(id);
            host.Kill();
            if (!host.WaitForExit(5000) || !worker.WaitForExit(5000))
                throw new InvalidOperationException("Terminating the host must also stop its extension worker.");
        }
        finally { if (!host.HasExited) host.Kill(); }
        Console.WriteLine("PASS separate JSON worker, valid JSON highlighting, worker disposal, and abrupt host termination");
    }

    internal static void HoldWorker(string path)
    {
        using var client = new JsonExtensionClient();
        client.AnalyzeAsync(path, TextDocument.Open(path), CancellationToken.None).GetAwaiter().GetResult();
        Console.WriteLine(client.ProcessId.ToString(CultureInfo.InvariantCulture));
        Console.ReadLine();
    }
}
