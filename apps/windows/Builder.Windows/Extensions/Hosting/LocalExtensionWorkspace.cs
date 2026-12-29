using System.IO;
using Builder.Core;
using Builder.Extensions.Api;

namespace Builder.Windows.Extensions;

// The approved folder, bound to the directory identity the user approved.
internal sealed class LocalExtensionWorkspace : IExtensionWorkspace
{
    private readonly MsBuildLocalFile.Identity identity;
    private readonly string rootPrefix;

    internal LocalExtensionWorkspace(string root, MsBuildLocalFile.Identity identity)
    {
        Root = Path.TrimEndingDirectorySeparator(RequireLocal(root));
        rootPrefix = Root + Path.DirectorySeparatorChar;
        this.identity = identity;
    }

    public string Root { get; }

    public string? Resolve(string path)
    {
        if (!MsBuildLocalFile.IsLocalPath(path)) return null;
        try
        {
            var full = NormalizeDrive(Path.GetFullPath(path));
            if (full.StartsWith(rootPrefix, StringComparison.Ordinal)) return full;
            if (!full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) ||
                MsBuildLocalFile.DirectoryIdentity(full[..Root.Length]) != identity) return null;
            // Only canonicalize the approved root. Case-sensitive child names are distinct.
            return rootPrefix + full[rootPrefix.Length..];
        }
        catch (ArgumentException) { return null; }
    }

    public bool IsRegularFile(string path)
    {
        using var stream = MsBuildLocalFile.TryOpen(path, out _, ignoreCase: false);
        return stream is not null;
    }

    public WorkspaceFiles ListFiles(Func<string, bool> include, Func<string, bool> skipDirectory, int maxEntries,
        CancellationToken cancellation)
    {
        var found = new List<string>();
        var pending = new Stack<(string Path, MsBuildLocalFile.Identity Identity)>();
        pending.Push((Root, identity));
        var seen = 0;
        var complete = true;
        while (pending.TryPop(out var directory))
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                using var pin = MsBuildLocalFile.PinDirectoryPath(directory.Path, directory.Identity);
                foreach (var entry in new DirectoryInfo(directory.Path).EnumerateFileSystemInfos("*", new EnumerationOptions
                {
                    AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device,
                    IgnoreInaccessible = false,
                }))
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (++seen > maxEntries) return Result(false);
                    if (entry is not DirectoryInfo)
                    {
                        if (include(entry.Name)) found.Add(entry.FullName);
                    }
                    else if (!skipDirectory(entry.Name) && MsBuildLocalFile.DirectoryIdentity(entry.FullName) is { } child)
                        pending.Push((entry.FullName, child));
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { complete = false; }
        }
        return Result(complete);

        WorkspaceFiles Result(bool all)
        {
            found.Sort(StringComparer.Ordinal);
            return new(found, all);
        }
    }

    public IDisposable HoldRoot() => MsBuildLocalFile.PinDirectoryPath(Root, identity);

    public IDisposable? HoldFile(string path) => Hold(path, reportSharingViolation: true);

    public IHeldSource? HoldSource(string path, int maxLength, CancellationToken cancellation)
    {
        if (Hold(path, reportSharingViolation: false) is not { } held) return null;
        var keep = false;
        try
        {
            if (held.File.Length > 4L * maxLength + 4) return null;
            var text = TextDocument.Read(held.File, cancellation).Text;
            if (text.Length > maxLength) return null;
            held.Text = text;
            keep = true;
            return held;
        }
        catch (InvalidDataException) { return null; }
        finally { if (!keep) held.Dispose(); }
    }

    internal static string RequireLocal(string path) => MsBuildLocalFile.IsLocalPath(path)
        ? NormalizeDrive(Path.GetFullPath(path)) : throw new ArgumentException("A fully qualified local path is required.", nameof(path));

    private static string NormalizeDrive(string path) => char.ToUpperInvariant(path[0]) + path[1..];

    private static HeldFile? Hold(string path, bool reportSharingViolation)
    {
        var parent = Path.GetDirectoryName(path)!;
        if (MsBuildLocalFile.DirectoryIdentity(parent) is not { } parentIdentity) return null;
        IDisposable pins;
        try { pins = MsBuildLocalFile.PinDirectoryPath(parent, parentIdentity); }
        catch (IOException) { return null; }
        FileStream? file = null;
        try { file = MsBuildLocalFile.TryOpen(path, out _, ignoreCase: false, pin: true, reportSharingViolation: reportSharingViolation); }
        finally { if (file is null) pins.Dispose(); }
        return file is null ? null : new(pins, file);
    }

    private sealed class HeldFile(IDisposable pins, FileStream file) : IHeldSource
    {
        internal FileStream File => file;
        public string Text { get; set; } = "";

        public void Dispose()
        {
            file.Dispose();
            pins.Dispose();
        }
    }
}
