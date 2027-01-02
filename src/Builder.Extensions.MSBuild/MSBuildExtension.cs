using System.Runtime.Versioning;
using System.Xml;
using Builder.Core;
using Builder.Extensions.Api;

namespace Builder.Extensions.MSBuild;

/// <summary>The MSBuild extension, as the host registers it.</summary>
[SupportedOSPlatform("windows")]
public sealed class MSBuildExtension : IDocumentExtension, IAsyncSourceAnalysisExtension
{
    // Saved settings and folder approvals are filed under this, so it can't change.
    public string Id => "MsBuild";

    public string Name => "MSBuild";
    public string Summary => "Project-file highlighting and documentation on hover.";
    public int DefaultIndentWidth => 2;

    public ExtensionIcon Icon { get; } = new(
    [
        new(IconShape.RoundedRectangle(0, 0, 48, 48, 11), Fill: "#352A45"),
        new("M24 17v6m-9 8v-8h18v8", Stroke: "#E5CBFA", StrokeWidth: 2.7),
        new(IconShape.RoundedRectangle(19.5, 9, 9, 8, 2), Stroke: "#E5CBFA", StrokeWidth: 2.7),
        new(IconShape.RoundedRectangle(10.5, 31, 9, 8, 2), Stroke: "#E5CBFA", StrokeWidth: 2.7),
        new(IconShape.RoundedRectangle(28.5, 31, 9, 8, 2), Stroke: "#E5CBFA", StrokeWidth: 2.7),
    ]);

    public bool Supports(string filePath) => MsBuildAnalysis.Supports(filePath);

    // A shared file's properties come from whichever open project includes it.
    public bool ReadsOtherFiles(string filePath) => !MsBuildAnalysis.IsProject(filePath);

    public IAsyncSourceAnalysisExtension CreateAnalyzer(IExtensionHost host) => this;

    public Task<SourceAnalysis?> AnalyzeAsync(IExtensionDocument document,
        CancellationToken cancellation) =>
        Task.Run<SourceAnalysis?>(() => Analyze(document, cancellation), cancellation);

    public bool OpensIndentedBlock(string textBeforeCaret)
    {
        if (!textBeforeCaret.EndsWith('>')) return false;
        const string probeName = "builder-indent-probe";
        if (textBeforeCaret.Contains(probeName, StringComparison.Ordinal)) return false;
        // The probe must be the next XML node, not text inside an attribute, comment or CDATA.
        // Open parent elements can be incomplete; we never need to parse past the probe.
        using var reader = XmlReader.Create(
            new StringReader(textBeforeCaret + "<?" + probeName + "?>"), new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreWhitespace = true,
            });
        try
        {
            var justOpened = false;
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.ProcessingInstruction &&
                    reader.Name == probeName) return justOpened;
                justOpened = reader.NodeType == XmlNodeType.Element && !reader.IsEmptyElement;
            }
        }
        catch (XmlException) { } // Leave invalid or incomplete markup to plain auto-indent.
        return false;
    }

    private static SourceAnalysis Analyze(IExtensionDocument document,
        CancellationToken cancellation)
    {
        var path = document.FilePath;
        var text = TextDocument.CreateEmpty().WithText(document.Text);
        string[] projects = MsBuildAnalysis.IsProject(path)
            ? [] : [.. document.OpenFiles.Where(MsBuildAnalysis.IsProject)];
        var trace = new MsBuildPropertyGraph(path, text, cancellation)
            .Trace(document.Project, projects);
        var analysis = MsBuildAnalysis.Parse(document.Text, cancellation, trace, path);
        return new(analysis.Highlights, [],
            [.. analysis.Hovers.Select(hover =>
                new SourceHover(hover.Start, hover.Length, Describe(hover.Documentation)))])
        {
            Inlays = [.. analysis.Inlays.Select(inlay => new SourceInlay(
                inlay.Offset, inlay.BeforeLine, inlay.Xml, Describe(inlay.Help)))],
        };
    }

    private static SourceDocumentation Describe(ElementDocumentation documentation) =>
        new(documentation.Name, documentation.Description, documentation.Link,
            "Microsoft Learn documentation")
        {
            Project = documentation.Project,
            Definitions = documentation.Sources is { } sources
                ? [.. sources.Select(source =>
                    new SourceDefinition(source.Path, source.Line, Details(source)))]
                : null,
        };

    private static string Details(MsBuildPropertySource source)
    {
        var details = (source.InTarget ? "Assigned when target runs: " : "Declared: ") +
            (source.Value.Length == 0 ? "(empty)" : source.Value);
        return source.Condition is { } condition ? details + "\nApplies if: " + condition : details;
    }
}
