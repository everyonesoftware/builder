namespace Builder.Extensions.Api;

/// <summary>
/// Optional capability: a model of how the code in a folder is organized, built by the extension that
/// knows the language. The host draws it without interpreting names, labels or identifiers.
/// </summary>
public interface ICodeStructureProvider : IDisposable
{
    /// <summary>Starts building the model in the background. The folder and permission apply until disposal.</summary>
    /// <param name="cacheFile">
    /// Where the extension may keep what it read, to start faster next time, or null. The extension
    /// owns the format and must check it against the folder, so that a cached model is never stale
    /// or required.
    /// </param>
    void Start(IExtensionWorkspace folder, IExtensionGrant grant, string? cacheFile = null);

    /// <summary>Files changed on disk. An empty list means anything in the folder may have changed.</summary>
    void FilesChanged(IReadOnlyList<string> paths);

    /// <summary>The editor's unsaved text for a file, or null to go back to the file on disk.</summary>
    void DocumentChanged(string path, string? text);

    /// <summary>The top-level groups and the links between them, once the latest changes are read.</summary>
    Task<CodeGroupDetail> ListGroupsAsync(CancellationToken cancellation);

    /// <summary>Everything inside one group, or null if it no longer exists.</summary>
    Task<CodeGroupDetail?> DescribeGroupAsync(string groupId, CancellationToken cancellation);

    /// <summary>Raised on a background thread when the model differs from what it was.</summary>
    event Action? ModelChanged;
}

/// <summary>A one-based position in a file.</summary>
public sealed record CodeLocation(string Path, int Line = 1, int Column = 1);

/// <summary>Something that holds other things, such as a project, crate, package or namespace.</summary>
/// <param name="Kind">The extension's own label, such as "C# project". Shown to the user as written.</param>
public sealed record CodeGroup(string Id, string? ParentId, string Name, string Kind, string Detail, CodeLocation? Source = null, bool IsTest = false);

public enum CodeItemShape { Type, Function, Member }

/// <summary>A declaration inside a group or inside another item.</summary>
public sealed record CodeItem(string Id, string ParentId, string Name, CodeItemShape Shape, string Kind, string Detail, CodeLocation Source);

/// <summary>
/// HasField means the first type stores one or many of the second. Uses is any other mention of it.
/// </summary>
public enum CodeLinkKind { References, Inherits, Implements, HasField, Uses }

public sealed record CodeLink(string FromId, string ToId, CodeLinkKind Kind);

/// <param name="Notice">Why the result is empty or incomplete, in words for the user, or null.</param>
/// <param name="KindIcons">An icon for items of each <see cref="CodeItem.Kind"/>, or null.</param>
/// <param name="GroupIcon">An icon for groups that aren't tests, or null.</param>
public sealed record CodeGroupDetail(IReadOnlyList<CodeGroup> Groups, IReadOnlyList<CodeItem> Items,
    IReadOnlyList<CodeLink> Links, string? Notice,
    IReadOnlyDictionary<string, ExtensionIcon>? KindIcons = null, ExtensionIcon? GroupIcon = null);
