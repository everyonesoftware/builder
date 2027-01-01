using System.IO;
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

    private static async Task<ExtensionApi.SourceAnalysis> Analyze(OakExtension extension, string source) =>
        await extension.AnalyzeAsync(new Snapshot(Path.GetFullPath("sample.oak"), source), default) ??
        throw new InvalidOperationException("Oak must analyze a small file.");
}
