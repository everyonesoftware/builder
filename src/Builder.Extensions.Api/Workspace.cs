namespace Builder.Extensions.Api;

/// <summary>
/// One folder the user has approved, as an extension sees it. The host verifies identity and rejects
/// redirected files. This is a source-level boundary, not a sandbox for the tools an extension starts.
/// Members may be called from several threads at once.
/// </summary>
public interface IExtensionWorkspace
{
    /// <summary>The full path of the folder, without a trailing separator.</summary>
    string Root { get; }

    /// <summary>Returns the canonical full path if <paramref name="path"/> is inside the folder, otherwise null.</summary>
    string? Resolve(string path);

    bool IsRegularFile(string path);

    /// <summary>
    /// Lists the folder's files that <paramref name="include"/> accepts, without following redirections or
    /// entering directories that <paramref name="skipDirectory"/> accepts. Both are given names, not paths.
    /// </summary>
    WorkspaceFiles ListFiles(Func<string, bool> include, Func<string, bool> skipDirectory, int maxEntries, CancellationToken cancellation);

    /// <summary>Keeps the folder from being renamed or replaced until disposed.</summary>
    IDisposable HoldRoot();

    /// <summary>Keeps a file and its parent folders unchanged until disposed. Returns null if it is not a regular file.</summary>
    IDisposable? HoldFile(string path);

    /// <summary>Holds a file and reads it. Returns null if it can't be verified or is longer than <paramref name="maxLength"/>.</summary>
    IHeldSource? HoldSource(string path, int maxLength, CancellationToken cancellation);
}

/// <param name="Paths">Full paths in ordinal order.</param>
/// <param name="Complete">False if something couldn't be listed or there were too many entries.</param>
public sealed record WorkspaceFiles(IReadOnlyList<string> Paths, bool Complete);

/// <summary>The text of a file that stays unchanged on disk until disposed.</summary>
public interface IHeldSource : IDisposable
{
    string Text { get; }
}

/// <summary>The user's permission for one extension session. The host can withdraw it at any time.</summary>
public interface IExtensionGrant
{
    /// <summary>Whether the running session may still be used.</summary>
    bool IsGranted { get; }

    /// <summary>Runs <paramref name="start"/> if a session may start now. The permission can't change while it runs.</summary>
    bool TryStart(Action start);

    /// <summary>Runs <paramref name="use"/> if the session may still be used. The permission can't change while it runs.</summary>
    bool TryUse(Action use);
}
