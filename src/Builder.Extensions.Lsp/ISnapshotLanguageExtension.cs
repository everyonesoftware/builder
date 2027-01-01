using System.Diagnostics;
using System.Text.Json;
using Builder.Extensions.Api;

namespace Builder.Extensions.Lsp;

/// <summary>Starts one server process. The two callbacks receive its notifications and requests.</summary>
public delegate ILspClientTransport SnapshotServerLauncher(Action<string, JsonElement> notification,
    Func<string, JsonElement, (bool Supported, object? Result)> request);

/// <summary>A position in a file, with a zero-based line and UTF-16 character.</summary>
public readonly record struct SourceLocation(string Path, int Line, int Character);

/// <summary>
/// A language extension whose server analyzes unsaved snapshots: either a whole approved folder, or one file
/// by itself without its project. The host lists it, keeps its settings and approvals, draws its setup
/// dialog, and starts each server as a single contained process, which can't start others.
/// </summary>
public interface ISnapshotLanguageExtension : IExtension
{
    /// <summary>A permanent name that the saved mode is filed under.</summary>
    string ModeKey { get; }

    /// <summary>A permanent name that saved folder approvals are filed under.</summary>
    string ApprovalKey { get; }

    ExtensionIcon Icon { get; }

    /// <summary>What the user should know before approving a folder.</summary>
    string TrustHint { get; }

    /// <summary>What the user should know before approving a single file.</summary>
    string FileConsentDetail { get; }

    /// <summary>The server doesn't analyze longer documents, in UTF-16 code units.</summary>
    int MaxSourceLength { get; }

    /// <summary>Whether this file shows that a folder has something for the extension.</summary>
    bool MatchesFolder(string filePath);

    /// <summary>How the folder's Extensions menu names this kind of match, such as ".rs".</summary>
    string MatchLabel(string filePath) => Path.GetExtension(filePath).ToLowerInvariant();

    ISnapshotServerTool Tool { get; }

    /// <summary>Whether the server may start processes of its own.</summary>
    bool AllowsChildProcesses => false;

    /// <summary>Whether to color keywords, comments and plain text as a scripting language.</summary>
    bool UsesScriptColors => false;

    /// <summary>What to tell the user when the server returns no analysis, or null.</summary>
    string? NoResultNotice => null;

    /// <summary>
    /// Whether to stop an approved folder's server once the folder has no matching file, on disk or open.
    /// </summary>
    bool StopsWhenUnused => false;

    /// <summary>Whether the servers can find where a symbol is defined.</summary>
    bool ProvidesDefinitions => true;

    /// <summary>
    /// The folder to serve for a file opened outside an approved folder, which the host asks the user to
    /// approve for the session. Null analyzes the file by itself, through <see cref="PlanFile"/>.
    /// </summary>
    string? StandaloneRoot(string filePath) => null;

    /// <summary>
    /// Reads an approved folder and decides how to serve it. The host keeps the folder from being replaced
    /// meanwhile. Throws <see cref="ExtensionRejectedException"/> if the folder can't be served.
    /// </summary>
    ISnapshotServerPlan PlanFolder(string root, CancellationToken cancellation);

    /// <summary>Decides how to serve one file, away from its folder.</summary>
    /// <param name="filePath">The file the user opened.</param>
    /// <param name="stagedPath">An empty stand-in the host creates, named <see cref="StagedFileName"/>.</param>
    ISnapshotServerPlan PlanFile(string filePath, string stagedPath);

    /// <summary>The name of the stand-in file for a single-file session.</summary>
    string StagedFileName { get; }
}

/// <summary>The server program an extension depends on, which it downloads and verifies itself.</summary>
public interface ISnapshotServerTool
{
    /// <summary>The program's name, as the user would know it.</summary>
    string Name { get; }

    /// <summary>What setup should say beyond the standard explanation.</summary>
    string SetupGuidance { get; }

    bool IsSupported { get; }

    bool IsInstalled(string settingsDirectory);

    Task InstallAsync(string settingsDirectory, CancellationToken cancellation);

    /// <summary>Verifies the installation and holds it unchanged until disposed.</summary>
    IVerifiedServerTool Open(string settingsDirectory, CancellationToken cancellation);
}

/// <summary>
/// A server tool that can be verified and reinstalled from its setup dialog. The host stops the
/// tool's servers before reinstalling it.
/// </summary>
public interface IRepairableServerTool : ISnapshotServerTool
{
    /// <summary>Where it is downloaded from, as the user would name it.</summary>
    string Source { get; }

    /// <summary>What gets installed, with its version.</summary>
    string Package { get; }

    /// <summary>What else the user should know before installing.</summary>
    string Requirements { get; }

    /// <summary>Whether there is an installation worth verifying. Must be quick.</summary>
    bool HasInstallation(string settingsDirectory);

    /// <summary>The verified installation's executable, or null.</summary>
    string? Verify(string settingsDirectory, CancellationToken cancellation);

    /// <summary>Downloads, verifies and installs, returning the executable.</summary>
    Task<string> InstallAsync(string settingsDirectory, bool reinstall,
        CancellationToken cancellation);
}

/// <summary>
/// A server tool the user may already have, or installs in steps. The host draws its setup dialog from
/// what the tool says.
/// </summary>
public interface IGuidedServerTool : ISnapshotServerTool
{
    /// <summary>Finds what is installed and what to do next.</summary>
    GuidedSetupState Inspect(string settingsDirectory);

    /// <summary>A program the user can point to instead of installing it, or null.</summary>
    ExistingProgram? Existing => null;

    /// <summary>
    /// Remembers the program the user chose. Throws <see cref="ExtensionRejectedException"/> if it isn't
    /// one this tool can use.
    /// </summary>
    void UseExisting(string settingsDirectory, string path) => throw new NotSupportedException();
}

/// <param name="Path">Where it was found, or null.</param>
/// <param name="Missing">What to show when it wasn't.</param>
public sealed record ToolComponent(string Name, string? Path, string Missing);

/// <param name="Next">The step that installs what is missing, or null when the tool is ready.</param>
public sealed record GuidedSetupState(IReadOnlyList<ToolComponent> Components, string Summary,
    GuidedSetupStep? Next);

/// <param name="Action">The button's caption.</param>
/// <param name="Question">What the user must agree to first, under <paramref name="Title"/>.</param>
/// <param name="Warn">Whether agreeing runs code already on this computer.</param>
/// <param name="Run">Does the step, reporting what it is doing.</param>
/// <param name="Failure">What to say if it fails.</param>
/// <param name="Undetected">What to say if it finishes but nothing new is found.</param>
public sealed record GuidedSetupStep(string Action, string Title, string Question, bool Warn,
    Func<Action<string>, CancellationToken, Task> Run, string Failure, string Undetected);

/// <param name="Action">The button and menu caption.</param>
/// <param name="PickerTitle">The file picker's title.</param>
/// <param name="Filter">The file picker's filter.</param>
public sealed record ExistingProgram(string Action, string PickerTitle, string Filter);

public interface IVerifiedServerTool : IDisposable
{
    /// <summary>How to start the program in a private working directory.</summary>
    ProcessStartInfo CreateStartInfo(string workingDirectory);
}

public interface ISnapshotServerPlan
{
    /// <summary>Files the server writes in its session directory, for the host to delete.</summary>
    IReadOnlyList<string> SessionFiles => [];

    /// <summary>Adjusts how the host is about to start the server.</summary>
    void Configure(ProcessStartInfo start) { }

    /// <summary>Creates a server. Nothing starts until it is first used.</summary>
    ISnapshotLanguageServer CreateServer(SnapshotServerLauncher launch);
}

/// <summary>A language service over unsaved snapshots. Positions passed in are UTF-16 offsets.</summary>
public interface ISnapshotLanguageServer : IAsyncSourceAnalysisExtension
{
    int? ProcessId { get; }

    /// <summary>Completes when the server has stopped.</summary>
    Task Completion { get; }

    /// <summary>Starts the server and completes when it is ready.</summary>
    Task WarmupAsync(CancellationToken cancellation);

    void Stop();

    Task<string?> HoverAsync(IExtensionDocument document, int offset, CancellationToken cancellation);

    /// <summary>
    /// Raised off the UI thread when the server revises what it said about a snapshot it was given.
    /// </summary>
    event Action<IExtensionDocument, SourceAnalysis>? AnalysisChanged { add { } remove { } }

    /// <summary>Whether to ask <see cref="SymbolHoverAsync"/> for hovers instead.</summary>
    bool ProvidesSymbolHover => false;

    /// <summary>A hover with the symbol's signature apart from its description.</summary>
    Task<SourceSymbolHover?> SymbolHoverAsync(IExtensionDocument document, int offset,
        CancellationToken cancellation) => Task.FromResult<SourceSymbolHover?>(null);

    Task<SourceLocation?> DefinitionAsync(IExtensionDocument document, int offset, CancellationToken cancellation);

    /// <summary>
    /// Asks again with the destination's exact text in the server, so that the position matches that text.
    /// </summary>
    Task<(int Line, int Character)?> DefinitionInSnapshotAsync(IExtensionDocument source, int offset,
        IExtensionDocument destination, bool allowTemporaryOverlay, CancellationToken cancellation);

    Task CloseDocumentAsync(string path, CancellationToken cancellation = default);
}
