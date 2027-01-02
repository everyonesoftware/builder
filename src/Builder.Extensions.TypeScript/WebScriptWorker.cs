using Builder.Extensions.Api;

namespace Builder.Extensions.TypeScript;

// Parses each snapshot in a worker process of its own.
internal sealed class WebScriptWorker(IExtensionHost host) : IAsyncSourceAnalysisExtension
{
    internal const string Argument = "--web-script-analysis";
    private sealed record Request(string Source, WebScriptGrammar Grammar);

    public async Task<SourceAnalysis?> AnalyzeAsync(IExtensionDocument document,
        CancellationToken cancellation)
    {
        if (WebScriptAnalysis.GrammarFor(document.FilePath) is not { } grammar) return null;
        var result = await SyntaxWorker.AnalyzeAsync<Request, SyntaxAnalysis>(host, Argument,
            new(document.Text, grammar), cancellation).ConfigureAwait(false);
        return result is null ? null : new(result.Highlights, result.Diagnostics, result.Hovers);
    }

    internal static Task<int> RunAsync(Stream input, Stream output) =>
        SyntaxWorker.RunAsync<Request, SyntaxAnalysis>(input, output,
            TreeSitterSyntax.MaxSourceLength * 6 + 64,
            request => request.Source is { } source
                ? WebScriptAnalysis.Parse(source, request.Grammar) : null);
}
