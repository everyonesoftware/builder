using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using Builder.Extensions.Oak;
using ExtensionApi = Builder.Extensions.Api;

internal static class OakChecks
{
    private sealed record Snapshot(string FilePath, string Text) : ExtensionApi.IExtensionDocument;

    // The compiler is checked too when OAK_PATH names one that has `oak check`.
    internal static async Task RunAsync()
    {
        const string source = "// 🏔 add\r\nfunction add(a: Int32, b: Int32) -> Int32 {\r\n    return a + b;\r\n}\r\n" +
            "function main(process: CurrentProcess) -> Int32 { return 0; }\r\n";
        var missing = await Analyze(new OakExtension(() => null), source);
        int At(string text) => source.IndexOf(text, StringComparison.Ordinal);
        foreach (var expected in new ExtensionApi.SourceHighlight[]
        {
            new(0, "// 🏔 add".Length, ExtensionApi.SourceHighlightKind.Comment),
            new(At("function"), 8, ExtensionApi.SourceHighlightKind.Keyword),
            new(At("add(a"), 3, ExtensionApi.SourceHighlightKind.Key),
            new(At("Int32"), 5, ExtensionApi.SourceHighlightKind.Type),
        })
        {
            if (!missing.Highlights.Contains(expected))
                throw new InvalidOperationException($"Oak must highlight {expected}.");
        }
        if (missing.Diagnostics is not [{ IsError: false, Start: 0 }])
            throw new InvalidOperationException("Oak must say when it cannot find the compiler.");
        Console.WriteLine("PASS Oak highlights without a compiler and says that errors need one");

        await CheckInstallAsync();

        if (Environment.GetEnvironmentVariable("OAK_PATH") is not { Length: > 0 })
        {
            Console.WriteLine("SKIP Oak compiler diagnostics: OAK_PATH is not set");
            return;
        }
        var extension = new OakExtension();
        var error = (await Analyze(extension, source)).Diagnostics;
        if (error is not [{ IsError: true } found] || !found.Message.StartsWith("cannot prove the result fits in Int32") ||
            found.Start != At("+ b") || found.Length != 1)
            throw new InvalidOperationException($"Oak must mark the compiler's error: {string.Join("; ", error)}");
        var unproven = source.Replace("return a + b;", "unproven { return a + b; }");
        var warnings = (await Analyze(extension, unproven)).Diagnostics;
        if (warnings is not [{ IsError: false } check] || check.Start != unproven.IndexOf("+ b", StringComparison.Ordinal) ||
            !check.Message.StartsWith("checked at runtime", StringComparison.Ordinal))
            throw new InvalidOperationException($"Oak must mark runtime checks as warnings: {string.Join("; ", warnings)}");
        Console.WriteLine("PASS Oak marks compiler errors and runtime checks at their source positions");

        var hovers = (await Analyze(extension, unproven)).Hovers;
        var use = unproven.IndexOf("a + b", StringComparison.Ordinal);
        if (!hovers.Any(hover => hover.Start == use && hover.Length == 1 && hover.Documentation.Name == "a: Int32" &&
                hover.Documentation.Description == "Range: Int32.min to Int32.max") ||
            hovers.Any(hover => hover.Start == check.Start) || !check.Message.Contains("Result of `+`. Range:"))
            throw new InvalidOperationException("Oak must show types and ranges, joining them to a diagnostic in the same place.");
        Console.WriteLine("PASS Oak shows each value's type and proven range");
    }

    // With a stand-in download: a wrong one leaves nothing behind, and the pinned one is installed once.
    private static async Task CheckInstallAsync()
    {
        var settings = Directory.CreateTempSubdirectory("builder-oak-").FullName;
        try
        {
            byte[] release = [1, 2, 3, 4];
            var download = new Download { Body = [1, 2, 3, 5] };
            var compiler = new OakCompiler(new HttpClient(download), release.Length,
                Convert.ToHexStringLower(SHA256.HashData(release)));
            foreach (byte[] wrong in new byte[][] { [1, 2, 3, 5], [1, 2, 3], [1, 2, 3, 4, 5] })
            {
                download.Body = wrong;
                try
                {
                    await compiler.InstallAsync(settings, default);
                    throw new InvalidOperationException("Oak setup must reject a download that does not match.");
                }
                catch (InvalidDataException) { }
                if (compiler.Discover(settings) is not null ||
                    Directory.GetFiles(settings, "*", SearchOption.AllDirectories).Any(file => !file.EndsWith(".lock")))
                    throw new InvalidOperationException("A rejected Oak download must leave nothing installed.");
            }
            download.Body = release;
            var installed = await compiler.InstallAsync(settings, default);
            var requests = download.Requests;
            if (compiler.Discover(settings) != installed || await compiler.InstallAsync(settings, default) != installed ||
                download.Requests != requests)
                throw new InvalidOperationException("Oak setup must install the pinned compiler once.");
            File.WriteAllBytes(installed, [9, 9, 9, 9]);
            if (compiler.Discover(settings) is not null)
                throw new InvalidOperationException("Oak must not run a compiler that has changed since setup.");
            Console.WriteLine("PASS Oak setup installs only the pinned compiler and rejects anything else");
        }
        finally { Directory.Delete(settings, recursive: true); }
    }

    // The real release, which needs the network and a public Oak repository.
    internal static async Task RunLiveAsync()
    {
        var settings = Directory.CreateTempSubdirectory("builder-oak-live-").FullName;
        try
        {
            var compiler = new OakCompiler();
            var installed = await compiler.InstallAsync(settings, default);
            var result = await Analyze(new OakExtension(() => installed), "function main() -> Int32 { return 0; }");
            if (compiler.Discover(settings) != installed || result.Diagnostics is not [{ IsError: true }])
                throw new InvalidOperationException("The downloaded Oak compiler must check a file.");
            Console.WriteLine("PASS Oak setup downloads the release and it checks a file");
        }
        finally { Directory.Delete(settings, recursive: true); }
    }

    private sealed class Download : HttpMessageHandler
    {
        public byte[] Body { get; set; } = [];
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent(Body) });
        }
    }

    private static async Task<ExtensionApi.SourceAnalysis> Analyze(OakExtension extension, string source) =>
        await extension.AnalyzeAsync(new Snapshot(Path.GetFullPath("sample.oak"), source), default) ??
        throw new InvalidOperationException("Oak must analyze a small file.");
}
