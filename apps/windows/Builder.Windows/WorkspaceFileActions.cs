using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Builder.Windows;

internal static class WorkspaceFileActions
{
    internal readonly record struct Identity(ulong Volume, ulong Low, ulong High);
    internal readonly record struct Target(string Path, bool Folder, Identity Id, bool Link);

    private const uint ListDirectory = 1, ReadAttributes = 0x80, DeleteAccess = 0x10000;
    private const uint OpenExisting = 3, BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
    private const FileAttributes Unsupported = FileAttributes.Device | FileAttributes.Offline;

    internal static (Builder.Core.FolderEntry[] Entries, Identity? Id) ReadRoot(string path, CancellationToken cancellation)
    {
        DirectoryPins? pins = null;
        Identity? id = null;
        try
        {
            pins = new DirectoryPins(path);
            id = ReadIdentity(pins.Last);
        }
        catch (Exception error) when (MainWindow.IsFileError(error)) { }
        using (pins) return (Builder.Core.FolderTree.ReadChildren(path, cancellation), id);
    }

    internal static Target Capture(string root, Identity rootId, string path, bool folder)
    {
        using var pins = PinParents(root, rootId, path);
        using var handle = Open(path, ReadAttributes, FileShare.ReadWrite | FileShare.Delete);
        var flags = ReadFlags(handle);
        if (flags.HasFlag(FileAttributes.Directory) != folder || (flags & Unsupported) != 0)
            throw new IOException("The selected item is no longer available as shown.");
        return new(path, folder, ReadIdentity(handle), flags.HasFlag(FileAttributes.ReparsePoint));
    }

    internal static bool IsCaseAlias(Target target, string path)
    {
        if (!StringComparer.OrdinalIgnoreCase.Equals(target.Path, path)) return false;
        try
        {
            using var handle = Open(path, ReadAttributes, FileShare.ReadWrite | FileShare.Delete);
            return ReadIdentity(handle) == target.Id;
        }
        catch (Exception error) when (MainWindow.IsFileError(error)) { return false; }
    }

    internal static string Create(string root, Identity rootId, Target destination, string name, bool folder)
    {
        if (!ValidName(name)) throw new IOException("Enter a valid Windows file or folder name.");
        var path = Path.Combine(destination.Path, name);
        using var pins = PinParents(root, rootId, path);
        if (!destination.Folder || destination.Link || ReadIdentity(pins.Last) != destination.Id)
            throw new IOException("The destination folder changed. Select it again and retry.");
        if (folder)
        {
            if (!CreateDirectoryW(NativePath(path), 0)) throw LastError();
        }
        else
        {
            // CreateNew never overwrites existing data, including if a duplicate appears after the dialog opened.
            using var file = new FileStream(NativePath(path), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }
        return path;
    }

    internal static void Delete(string root, Identity rootId, Target target)
    {
        using var pins = PinParents(root, rootId, target.Path);
        DeleteEntry(target.Path, target, 0);
    }

    private static void DeleteEntry(string path, Target? expected, int depth)
    {
        if (depth >= 256) throw new IOException("The folder is nested too deeply to delete safely here.");
        using var handle = Open(path, ReadAttributes | DeleteAccess, FileShare.Read);
        var flags = ReadFlags(handle);
        var folder = flags.HasFlag(FileAttributes.Directory);
        var link = flags.HasFlag(FileAttributes.ReparsePoint);
        if ((flags & Unsupported) != 0 || expected is { } item &&
            (item.Id != ReadIdentity(handle) || item.Folder != folder || item.Link != link))
            throw new IOException("An item changed or cannot be safely deleted. Refresh the folder and retry.");
        if (folder && !link)
            foreach (var child in Directory.GetFileSystemEntries(NativePath(path)))
                DeleteEntry(child, null, depth + 1);
        // Delete the open item, not a fresh lookup of its name. Never enumerate through a link.
        if (!SetFileInformationByHandle(handle, 4 /* FileDispositionInfo */, 1, 1)) throw LastError();
    }

    private static DirectoryPins PinParents(string root, Identity rootId, string path)
    {
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (path.Length <= prefix.Length || !path.StartsWith(prefix, StringComparison.Ordinal) ||
            !StringComparer.Ordinal.Equals(path, Path.GetFullPath(path)))
            throw new IOException("This action is only available inside the open folder.");
        return new DirectoryPins(Path.GetDirectoryName(path)!, root, rootId);
    }

    private sealed class DirectoryPins : IDisposable
    {
        private readonly List<SafeFileHandle> handles = [];
        internal SafeFileHandle Last => handles[^1];

        internal DirectoryPins(string path, string? root = null, Identity? rootId = null)
        {
            var ancestors = new Stack<string>();
            for (DirectoryInfo? directory = new(path); directory is not null; directory = directory.Parent)
                ancestors.Push(directory.FullName);
            try
            {
                while (ancestors.TryPop(out var ancestor))
                {
                    // List access makes Windows apply sharing checks; deny writes/renames to each directory
                    // while resolving descendants. The open never follows a final-component reparse point.
                    var handle = Open(ancestor, ListDirectory | ReadAttributes, FileShare.Read);
                    handles.Add(handle);
                    if ((ReadFlags(handle) & (FileAttributes.Directory | FileAttributes.ReparsePoint | Unsupported)) != FileAttributes.Directory)
                        throw new IOException("This action isn’t available through a redirected folder.");
                    if (root is not null && OrdinalPathEquals(ancestor, root))
                    {
                        if (ReadIdentity(handle) != rootId) throw new IOException("The workspace folder changed. Reopen it and retry.");
                        root = null;
                    }
                }
                if (root is not null) throw new IOException("The path is outside the open workspace.");
            }
            catch { Dispose(); throw; }
        }

        public void Dispose()
        {
            for (var i = handles.Count - 1; i >= 0; i--) handles[i].Dispose();
        }
    }

    private static bool OrdinalPathEquals(string left, string right) =>
        StringComparer.Ordinal.Equals(Path.TrimEndingDirectorySeparator(left), Path.TrimEndingDirectorySeparator(right));

    internal static bool ValidName(string name)
    {
        if (name.Length == 0 || name[^1] is ' ' or '.' || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        var stem = name.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") &&
            !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
              "123456789¹²³".Contains(stem[^1]));
    }

    private static string NativePath(string path) => path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path :
        path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;

    private static SafeFileHandle Open(string path, uint access, FileShare share)
    {
        // Reject device namespaces instead of interpreting them as Explorer paths.
        if (path.StartsWith(@"\\.\", StringComparison.Ordinal)) throw new IOException("This path is not a file-system folder.");
        var handle = CreateFileW(NativePath(path), access, share, 0, OpenExisting, BackupSemantics | OpenReparsePoint, 0);
        if (!handle.IsInvalid) return handle;
        var error = LastError();
        handle.Dispose();
        throw error;
    }

    private static FileAttributes ReadFlags(SafeFileHandle handle) => GetFileFlags(handle, 9 /* FileAttributeTagInfo */, out var flags, 8)
        ? flags.Attributes : throw LastError();
    private static Identity ReadIdentity(SafeFileHandle handle) =>
        GetFileId(handle, 18 /* FileIdInfo */, out var id, 24) && (id.Low != 0 || id.High != 0)
            ? new(id.Volume, id.Low, id.High) : throw new IOException("Cannot verify the item’s identity on this drive.");
    private static IOException LastError()
    {
        var code = Marshal.GetLastWin32Error();
        return new IOException(code is 80 or 183 ? "An item with that name already exists here." : new Win32Exception(code).Message,
            unchecked((int)0x80070000) | code);
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativeFlags { public FileAttributes Attributes; public uint Tag; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeId { public ulong Volume, Low, High; }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint security, uint creation, uint flags, nint template);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, nint security);
    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileFlags(SafeFileHandle handle, int kind, out NativeFlags flags, uint size);
    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileId(SafeFileHandle handle, int kind, out NativeId id, uint size);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, in byte delete, uint size);
}