using System.IO;

namespace Builder.Windows.Extensions;

internal static class PowerShellWorker
{
    internal const string Argument = "--powershell-analysis";

    internal static Task<PowerShellAnalysis?> AnalyzeAsync(string source, CancellationToken cancellation) =>
        SyntaxWorker.AnalyzeAsync<string, PowerShellAnalysis>(Argument, source, cancellation);

    internal static Task<int> RunAsync(Stream input, Stream output) =>
        SyntaxWorker.RunAsync<string, PowerShellAnalysis>(input, output, PowerShellAnalysis.MaxSourceLength * 6 + 2, PowerShellAnalysis.Parse);
}
