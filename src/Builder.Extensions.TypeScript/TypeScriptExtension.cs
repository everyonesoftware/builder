using Builder.Extensions.Api;

namespace Builder.Extensions.TypeScript;

/// <summary>The TypeScript and JavaScript extension, as the host registers it.</summary>
public sealed class TypeScriptExtension : IDocumentExtension
{
    // Saved settings and folder approvals are filed under these, so they can't change.
    public string Id => "WebScript";
    public string ModeKey => "web-script";

    public string Name => "TypeScript / JavaScript";
    public string Summary => "Syntax highlighting and diagnostics, including JSX and TSX.";
    public int MaxSourceLength => TreeSitterSyntax.MaxSourceLength;
    public string? NoResultNotice => Name + " syntax analysis exceeded its budget.";
    public string FailureNotice => Name + " syntax analysis unavailable.";
    public string? WorkerArgument => WebScriptWorker.Argument;

    public ExtensionIcon Icon { get; } = new(
    [
        new(IconShape.RoundedRectangle(0, 0, 48, 48, 11), Fill: "#293541"),
        new(IconShape.RoundedRectangle(8, 7, 26, 16, 3), Fill: "#8FC1EB"),
        new(IconShape.RoundedRectangle(14, 25, 26, 16, 3), Fill: "#EDCC7F"),
        new("M13 11h7m-3.5 0v8m13-7.5c-2.8-1.5-5.8.1-5.8 1.7 0 2.7 6 1 6 3.8 0 1.7-3.7 2.8-6.2 " +
            "1.2M24 29v5.7c0 2.6-3.2 3.2-5 1.3m16-6.5c-2.8-1.5-5.8.1-5.8 1.7 0 2.7 6 1 6 3.8 0 " +
            "1.7-3.7 2.8-6.2 1.2", Stroke: "#253440", StrokeWidth: 1.8),
    ]);

    public bool Supports(string filePath) => WebScriptAnalysis.GrammarFor(filePath) is not null;

    public Task<int> RunWorkerAsync(Stream input, Stream output) =>
        WebScriptWorker.RunAsync(input, output);

    public IAsyncSourceAnalysisExtension CreateAnalyzer(IExtensionHost host) =>
        new WebScriptWorker(host);
}
