using System.Globalization;

namespace Builder.Extensions.Api;

/// <summary>What every registered extension tells the host about itself.</summary>
public interface IExtension
{
    /// <summary>A permanent identifier. Saved settings and folder approvals are filed under it.</summary>
    string Id { get; }

    string Name { get; }

    /// <summary>One sentence on what the extension does.</summary>
    string Summary { get; }

    /// <summary>Whether this is a file the extension analyzes.</summary>
    bool Supports(string filePath);
}

/// <summary>
/// An extension that analyzes one document at a time. The host lists it, keeps its settings and approvals,
/// and asks it for an analyzer when a matching file needs one.
/// </summary>
public interface IDocumentExtension : IExtension
{
    ExtensionIcon Icon { get; }

    /// <summary>The name its mode is saved under.</summary>
    string ModeKey => Id.ToLowerInvariant();

    /// <summary>The host doesn't send longer documents, in UTF-16 code units.</summary>
    int MaxSourceLength => int.MaxValue;

    /// <summary>Whether this file's analysis also depends on other files that are open.</summary>
    bool ReadsOtherFiles(string filePath) => false;

    /// <summary>Whether a new line after this text should be indented one level further.</summary>
    bool OpensIndentedBlock(string textBeforeCaret) => false;

    /// <summary>How far to indent inside a block when nearby lines don't show it.</summary>
    int DefaultIndentWidth => 4;

    /// <summary>Whether the analysis includes a <see cref="SourceAnalysis.Preview"/> to show beside the source.</summary>
    bool HasPreview => false;

    /// <summary>What to tell the user when an analyzer returns nothing, or null to say nothing.</summary>
    string? NoResultNotice => null;

    /// <summary>What to tell the user when an analyzer fails.</summary>
    string FailureNotice => Name + " extension unavailable.";

    /// <summary>
    /// The command-line argument that runs this extension's worker in a separate process, or null if it
    /// analyzes in the host's process.
    /// </summary>
    string? WorkerArgument => null;

    /// <summary>The worker process's whole run. Only called if <see cref="WorkerArgument"/> isn't null.</summary>
    Task<int> RunWorkerAsync(Stream input, Stream output) => throw new NotSupportedException();

    /// <summary>A program the user installs from the extension's row, or null if it needs none.</summary>
    IExtensionTool? Tool => null;

    /// <summary>
    /// Creates what analyzes documents. The host keeps it until it fails or the extension is disabled, and
    /// disposes it if it is disposable.
    /// </summary>
    IAsyncSourceAnalysisExtension CreateAnalyzer(IExtensionHost host);
}

/// <summary>
/// A program a document extension needs. The host draws its setup dialog and passes the folder to keep it
/// in; the extension downloads and verifies it.
/// </summary>
public interface IExtensionTool
{
    string Name { get; }

    /// <summary>Where it is downloaded from, as the user would name it.</summary>
    string Source { get; }

    /// <summary>What gets installed, with its version.</summary>
    string Package { get; }

    /// <summary>What else the user should know before installing.</summary>
    string Requirements { get; }

    /// <summary>What Install downloads.</summary>
    string InstallTerms { get; }

    bool IsSupported { get; }

    /// <summary>The verified installation's executable, or null.</summary>
    string? Discover(string settings);

    /// <summary>Downloads, verifies and installs, returning the executable.</summary>
    Task<string> InstallAsync(string settings, CancellationToken cancellation);
}

/// <summary>What the host does for an extension.</summary>
public interface IExtensionHost
{
    /// <summary>Where Builder keeps settings, including installed tools.</summary>
    string SettingsDirectory { get; }

    /// <summary>Starts a contained process that calls <see cref="IDocumentExtension.RunWorkerAsync"/>.</summary>
    IExtensionWorker StartWorker(string workerArgument);
}

/// <summary>A running worker process. Disposing it ends the process.</summary>
public interface IExtensionWorker : IDisposable
{
    int ProcessId { get; }

    /// <summary>What the worker writes to its standard output, for the caller to read.</summary>
    Stream Input { get; }

    /// <summary>The worker's standard input, for the caller to write to.</summary>
    Stream Output { get; }

    void Stop();
}

/// <summary>Runs a synchronous analysis away from the caller's thread.</summary>
public sealed class BackgroundAnalyzer(ISourceAnalysisExtension extension) : IAsyncSourceAnalysisExtension
{
    public Task<SourceAnalysis?> AnalyzeAsync(IExtensionDocument document, CancellationToken cancellation) =>
        Task.Run(() => extension.Analyze(document, cancellation), cancellation);
}

/// <summary>A square vector drawing. Coordinates run from 0 to 48 unless every shape uses the theme color.</summary>
/// <param name="EvenOdd">How overlapping outlines of theme-colored shapes fill.</param>
/// <param name="Frame">The area to draw, if not just what the shapes cover.</param>
public sealed record ExtensionIcon(IReadOnlyList<IconShape> Shapes, bool EvenOdd = false,
    IconFrame? Frame = null);

/// <summary>A square within an icon's coordinates.</summary>
public sealed record IconFrame(double X, double Y, double Size);

/// <param name="Path">SVG-style path data.</param>
/// <param name="Fill">A #RRGGBB color, or null.</param>
/// <param name="Stroke">A #RRGGBB color, or null. A shape with neither color is filled with the theme's text color.</param>
public sealed record IconShape(string Path, string? Fill = null, string? Stroke = null, double StrokeWidth = 0)
{
    public static string RoundedRectangle(double x, double y, double width, double height, double radius) =>
        string.Create(CultureInfo.InvariantCulture,
            $"M{x + radius},{y} H{x + width - radius} A{radius},{radius} 0 0 1 {x + width},{y + radius} V{y + height - radius} " +
            $"A{radius},{radius} 0 0 1 {x + width - radius},{y + height} H{x + radius} A{radius},{radius} 0 0 1 {x},{y + height - radius} " +
            $"V{y + radius} A{radius},{radius} 0 0 1 {x + radius},{y} Z");
}
