using System.Diagnostics;
using System.Text.Json;
using Builder.Extensions.Api;

namespace Builder.Extensions.Lsp;

/// <summary>
/// How the host starts a language server's process: contained, with its standard streams connected.
/// The two callbacks receive the server's notifications and requests.
/// </summary>
public delegate IGuardedLspClientTransport LspLauncher(ProcessStartInfo start, Action<string, JsonElement> notification,
    Func<string, JsonElement, (bool Supported, object? Result)> request);

/// <summary>
/// What an extension with a language server for a whole folder tells the host about itself. The host lists it,
/// keeps its settings and folder approvals, installs nothing on its behalf, and creates a server once allowed.
/// </summary>
public interface ILanguageServerExtension : IExtension
{
    /// <summary>A permanent name that the saved mode is filed under.</summary>
    string ModeKey { get; }

    /// <summary>A permanent name that saved folder approvals are filed under.</summary>
    string ApprovalKey { get; }

    /// <summary>What the user should know before approving a folder.</summary>
    string TrustHint { get; }

    /// <summary>The server doesn't analyze longer documents, in UTF-16 code units.</summary>
    int MaxSourceLength { get; }

    /// <summary>File name patterns, such as "*.csproj", that the user can choose to load.</summary>
    IReadOnlyList<string> ProjectFilePatterns { get; }

    /// <summary>Whether this file shows that a folder has something for the extension.</summary>
    bool MatchesFolder(string filePath);

    /// <summary>The file to load without asking, chosen from the folder's top-level files, or null.</summary>
    string? PickDefaultProject(IReadOnlyCollection<string> topLevelFiles);

    /// <summary>Whether a change to this path, relative to the folder, means the project must be reloaded.</summary>
    /// <param name="structural">Something was created, deleted or renamed.</param>
    /// <param name="directory">The path is, or was, a directory.</param>
    bool AffectsProject(string relativePath, bool structural, bool directory);

    /// <summary>Whether a change to this path, relative to the folder, can change the code structure.</summary>
    bool AffectsCodeStructure(string relativePath, bool structural);

    /// <summary>Creates a server. Nothing starts until <see cref="ILanguageServer.RunApprovedSessionAsync"/>.</summary>
    /// <param name="executable">The full path of the server the host installed.</param>
    ILanguageServer CreateServer(string executable, IExtensionWorkspace folder, IExtensionGrant grant, LspLauncher launch);

    ICodeStructureProvider CreateCodeStructure();

    ExtensionIcon Icon { get; }

    /// <summary>
    /// What the host calls the language in menus and headings, such as "C# Project".
    /// </summary>
    string LanguageName => Name;

    ILanguageServerTool Tool { get; }

    /// <summary>How far to indent inside a block when nearby lines don't show it.</summary>
    int DefaultIndentWidth => 4;

    /// <summary>
    /// Whether the text up to the caret ends by opening a block. Runs while the user types, so it
    /// must be quick and read nothing else.
    /// </summary>
    bool OpensIndentedBlock(string textBeforeCaret) => false;
}
