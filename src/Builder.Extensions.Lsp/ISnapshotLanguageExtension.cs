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

    Task<SourceLocation?> DefinitionAsync(IExtensionDocument document, int offset, CancellationToken cancellation);

    /// <summary>
    /// Asks again with the destination's exact text in the server, so that the position matches that text.
    /// </summary>
    Task<(int Line, int Character)?> DefinitionInSnapshotAsync(IExtensionDocument source, int offset,
        IExtensionDocument destination, bool allowTemporaryOverlay, CancellationToken cancellation);

    Task CloseDocumentAsync(string path, CancellationToken cancellation = default);
}
