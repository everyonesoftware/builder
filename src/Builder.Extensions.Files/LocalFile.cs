using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Builder.Extensions.Files;

/// <summary>
/// Opens local files and folders without following redirections. Only implicit reads use this policy;
/// a file the user asks to open can still be on a network.
/// </summary>
[SupportedOSPlatform("windows")]
public static class LocalFile
{
    public readonly record struct Identity(ulong Volume, ulong Low, ulong High);

    public static bool IsLocalPath(string path) => path.Length > 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' &&
        Path.IsPathFullyQualified(path) && path.AsSpan(2).IndexOf(':') < 0;

    public sealed class SharingViolationException() : IOException("The file is temporarily locked.");

    public static FileStream? TryOpen(string path, out Identity? identity, bool ignoreCase = true, bool pin = false, bool reportSharingViolation = false)
    {
        var handle = TryOpenHandle(path, directory: false, out identity, ignoreCase, pin, reportSharingViolation);
        if (handle is null) return null;
        try { return new FileStream(handle, FileAccess.Read); }
        catch (Exception error) when (error is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
        {
            handle.Dispose();
            return null;
        }
    }

    public static Identity? DirectoryIdentity(string path)
    {
        using var handle = TryOpenHandle(path, directory: true, out var identity, ignoreCase: false);
        return identity;
    }

    public static IDisposable PinDirectoryPath(string path, Identity expected)
    {
        var components = new Stack<string>();
        for (var directory = new DirectoryInfo(path); directory.Parent is not null; directory = directory.Parent)
            components.Push(directory.FullName);
        var pinned = new DirectoryPins();
        try
        {
            // Keep each ancestor from being renamed or redirected while a worker resolves the path.
            // Sharing write, but not delete, holds each folder in place while files in it can still be
            // renamed and saved. Only an empty folder can be turned into a redirect.
            while (components.TryPop(out var component))
                pinned.Handles.Add(TryOpenHandle(component, directory: true, out _, ignoreCase: false,
                    pin: true, sharing: ShareRead | ShareWrite) ??
                    throw new IOException("Cannot protect the approved directory path."));
            if (DirectoryIdentity(path) != expected) throw new IOException("The approved directory changed.");
            return pinned;
        }
        catch { pinned.Dispose(); throw; }
    }

    public static IDisposable PinDirectory(string path) =>
        TryOpenHandle(path, directory: true, out _, ignoreCase: false, pin: true) ??
        throw new IOException("Cannot protect the directory.");

    private sealed class DirectoryPins : IDisposable
    {
        internal List<SafeFileHandle> Handles { get; } = [];
        public void Dispose()
        {
            for (var i = Handles.Count - 1; i >= 0; i--) Handles[i].Dispose();
        }
    }

    /// <summary>
    /// The opened file's own spelling of <paramref name="path"/>, or null if the handle names something else.
    /// </summary>
    public static string? FinalPath(string path, SafeFileHandle handle)
    {
        const string prefix = @"\\?\";
        var buffer = new char[1024];
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        if (length >= buffer.Length && length <= 32768)
        {
            buffer = new char[length];
            length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        }
        if (length == 0 || length >= buffer.Length) return null;
        var name = buffer.AsSpan(0, (int)length);
        if (!name.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var finalPath = name[prefix.Length..];
        // Only accept a spelling of the opened local path, not another name for it.
        return !finalPath.IsEmpty && finalPath.Equals(path.AsSpan(), StringComparison.OrdinalIgnoreCase)
            ? char.ToUpperInvariant(finalPath[0]) + finalPath[1..].ToString() : null;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, [Out] char[] path, uint size, uint flags);

    private static SafeFileHandle? TryOpenHandle(string path, bool directory, out Identity? identity,
        bool ignoreCase, bool pin = false, bool reportSharingViolation = false, uint sharing = ShareRead)
    {
        identity = null;
        if ((!IsLocalPath(path) && !(directory && path.Length == 3 && Path.IsPathFullyQualified(path))) || path.Length > 32760) return null;
        try
        {
            var root = Path.GetPathRoot(path)!;
            if (new DriveInfo(root).DriveType != DriveType.Fixed) return null;
            using var volume = CreateFileW(root, 0x80 /* FILE_READ_ATTRIBUTES */, ShareAll, 0, 3 /* OPEN_EXISTING */,
                0x02200000 /* BACKUP_SEMANTICS | OPEN_REPARSE_POINT */, 0);
            if (volume.IsInvalid || !Regular(volume, directory: true)) return null;
            if (directory && path.Length == root.Length) { identity = GetIdentity(volume); return null; }

            // Resolve relative to an already opened root. OBJ_DONT_REPARSE rejects a redirect at any
            // component inside the volume, so validation and reading refer to the very same open file.
            var relative = path[root.Length..].Replace('/', '\\');
            var characters = Marshal.StringToHGlobalUni(relative);
            var name = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeName>());
            try
            {
                var length = checked((ushort)(relative.Length * 2));
                Marshal.StructureToPtr(new UnicodeName(length, characters), name, false);
                var attributes = new ObjectAttributes(volume.DangerousGetHandle(), name, ignoreCase);
                // Pinning requests LIST_DIRECTORY (the directory equivalent of READ_DATA) so share checks apply.
                var access = directory && !pin ? 0x00100080u : 0x00100081u; // SYNCHRONIZE | READ_ATTRIBUTES [| READ_DATA]
                var result = NtOpenFile(out var handle, access, ref attributes, out _, pin ? sharing : ShareAll,
                    directory ? 0x21u : 0x60u /* SYNCHRONOUS_IO_NONALERT | DIRECTORY or NON_DIRECTORY */);
                if (result != 0 || handle.IsInvalid || !Regular(handle, directory))
                {
                    handle.Dispose();
                    if (reportSharingViolation && result == unchecked((int)0xC0000043)) // STATUS_SHARING_VIOLATION
                        throw new SharingViolationException();
                    return null;
                }
                GC.KeepAlive(volume);
                identity = GetIdentity(handle);
                return handle;
            }
            finally { Marshal.FreeHGlobal(name); Marshal.FreeHGlobal(characters); }
        }
        catch (Exception error) when (error is not SharingViolationException && error is (IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException))
        {
            return null;
        }
    }

    private static Identity? GetIdentity(SafeFileHandle handle) => GetFileId(handle, 18 /* FileIdInfo */, out var id, 24) &&
        (id.Low != 0 || id.High != 0) ? new(id.Volume, id.Low, id.High) : null;

    private const uint ShareRead = 1, ShareWrite = 2, ShareAll = 7;
    private static bool Regular(SafeFileHandle file, bool directory) => GetFileFlags(file, 9 /* FileAttributeTagInfo */, out var info, 8) &&
        (info.Flags & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) == 0 &&
        info.Flags.HasFlag(FileAttributes.Directory) == directory;

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeName(ushort length, nint buffer)
    {
        public ushort Length = length, MaximumLength = length;
        public nint Buffer = buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes(nint root, nint name, bool ignoreCase)
    {
        public int Length = Marshal.SizeOf<ObjectAttributes>();
        public nint Root = root, Name = name;
        public uint Attributes = ignoreCase ? 0x1040u : 0x1000u; // OBJ_DONT_REPARSE; opt in to OBJ_CASE_INSENSITIVE.
        public nint SecurityDescriptor = 0, SecurityQualityOfService = 0;
    }

    [StructLayout(LayoutKind.Sequential)] private struct IoStatus { public nint Status, Information; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeFlags { public FileAttributes Flags; public uint Tag; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeId { public ulong Volume, Low, High; }

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtOpenFile(out SafeFileHandle handle, uint access, ref ObjectAttributes attributes,
        out IoStatus status, uint sharing, uint options);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);
    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileFlags(SafeFileHandle file, int kind, out NativeFlags flags, uint size);
    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileId(SafeFileHandle file, int kind, out NativeId id, uint size);
}
