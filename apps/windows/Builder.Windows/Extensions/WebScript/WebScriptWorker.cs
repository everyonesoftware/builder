using System.IO;

namespace Builder.Windows.Extensions;

internal static class WebScriptWorker
{
    internal const string Argument = "--web-script-analysis";
    private sealed record Request(string Source, WebScriptGrammar Grammar);

    internal static Task<WebScriptAnalysis?> AnalyzeAsync(string source, WebScriptGrammar grammar, CancellationToken cancellation) =>
        SyntaxWorker.AnalyzeAsync<Request, WebScriptAnalysis>(Argument, new(source, grammar), cancellation);

    internal static Task<int> RunAsync(Stream input, Stream output) =>
        SyntaxWorker.RunAsync<Request, WebScriptAnalysis>(input, output, WebScriptAnalysis.MaxSourceLength * 6 + 64,
            request => request.Source is { } source ? WebScriptAnalysis.Parse(source, request.Grammar) : null);
}
