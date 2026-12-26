using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Builder.Core.Tests")]

namespace Builder.Core;

internal enum SaveStage { BackedUp, AfterWrite, BeforeRestore }

[SupportedOSPlatform("windows")]
internal static class DocumentSave
{
    internal sealed record Recovery(string Destination, byte[] PreviousBytes, string Sha256);
    internal readonly record struct FileIdentity(ulong Volume, ulong Low, ulong High);

    internal static FileIdentity? Identify(SafeFileHandle file)
    {
        const int fileIdInfo = 18;
        const uint fileIdInfoSize = 24;
        if (!GetFileId(file, fileIdInfo, out var id, fileIdInfoSize) || (id.Low == 0 && id.High == 0)) return null;
        return new(id.Volume, id.Low, id.High);
    }

    internal static void Write(string path, FileIdentity expectedIdentity, byte[] previous, byte[] draft,
        Action<SaveStage, string>? observe, string? recoveryDirectory)
    {
        path = LocalNtfsPath(path);
        // No pathname-based reads, writes, truncates, or restores after this open. In
        // particular, the stable snapshot is the unnamed stream, not a clone of its file.
        const uint genericReadWrite = 0xC0000000;
        const uint nonDirectoryFile = 0x40;
        using var target = OpenNative(path, genericReadWrite, FileShare.None, nonDirectoryFile);
        var attributes = Attributes(target);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.ReadOnly)) != 0)
            throw new IOException("Builder can only save writable, regular files without redirection.");
        if ((attributes & FileAttributes.Encrypted) != 0)
            throw new IOException("Builder won't save encrypted files because recovery would expose plaintext.");
        if (Identify(target) != expectedIdentity)
            throw new IOException("The file was replaced on disk or its identity could not be verified. Your edits were not saved.");
        if (!HasBytes(target, previous)) throw new IOException("The file changed on disk. Your edits were not saved.");

        var directory = LocalNtfsPath(recoveryDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new IOException("Cannot determine the Windows user for save recovery.");
        CheckRecoveryAncestry(directory, user);
        var recoveryPath = Path.Combine(directory, $".builder-recovery-{Guid.NewGuid():N}.json");
        var descriptor = new FileSecurity();
        descriptor.SetOwner(user);
        descriptor.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        descriptor.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        using var backup = new FileInfo(recoveryPath).Create(FileMode.CreateNew,
            FileSystemRights.FullControl, FileShare.None, 1, FileOptions.WriteThrough, descriptor);
        var keepBackup = false;
        try
        {
            var actual = ReadSecurity(backup.SafeFileHandle);
            if (actual.Owner is null || !user.Equals(actual.Owner) || (actual.ControlFlags & ControlFlags.DiscretionaryAclProtected) == 0 ||
                actual.DiscretionaryAcl is not { Count: 1 } acl || acl[0] is not CommonAce
                    { AceQualifier: AceQualifier.AccessAllowed, IsCallback: false, AceFlags: AceFlags.None } rule ||
                !rule.SecurityIdentifier.Equals(user))
                throw new IOException("Windows did not apply the private save recovery permissions.");

            // If Builder exits during a write, this record remains in LocalAppData. It
            // contains the destination, exact previous unnamed-stream bytes (base64),
            // and their SHA-256. Recovery is manual: verify the digest and destination,
            // preserve any newer edits, then restore only that stream, not the file entry.
            var record = JsonSerializer.SerializeToUtf8Bytes(new Recovery(path, previous,
                Convert.ToHexString(SHA256.HashData(previous))));
            RandomAccess.Write(backup.SafeFileHandle, record, 0);
            RandomAccess.FlushToDisk(backup.SafeFileHandle);
            if (!HasBytes(backup.SafeFileHandle, record)) throw new IOException("Could not verify the save recovery copy.");
            observe?.Invoke(SaveStage.BackedUp, recoveryPath);

            keepBackup = true;
            try
            {
                PutBytes(target, draft);
                observe?.Invoke(SaveStage.AfterWrite, recoveryPath);
                FlushAndVerify(target, draft);
                keepBackup = false;
            }
            catch (Exception writeError)
            {
                try
                {
                    observe?.Invoke(SaveStage.BeforeRestore, recoveryPath);
                    PutBytes(target, previous);
                    FlushAndVerify(target, previous);
                    keepBackup = false;
                }
                catch (Exception restoreError)
                {
                    throw new IOException($"Save failed and the previous text could not be restored. Recovery: \"{recoveryPath}\".",
                        new AggregateException(writeError, restoreError));
                }
                throw;
            }
        }
        finally
        {
            // Delete by the same exclusive handle. If disposition fails, retain the
            // private record rather than performing unsafe path-based cleanup.
            byte deleteFile = 1;
            if (!keepBackup) _ = SetFileInformationByHandle(backup.SafeFileHandle, 4, ref deleteFile, 1);
        }
    }

    internal static FileIdentity WriteNew(string path, byte[] draft)
    {
        path = LocalNtfsPath(path);
        const uint readWriteDelete = 0xC0010000;
        const uint nonDirectoryFile = 0x40;
        // Create, write, and (on failure) delete through the same non-redirected handle.
        // FILE_CREATE fails if the requested destination already exists.
        using var target = OpenNative(path, readWriteDelete, FileShare.None, nonDirectoryFile, create: true);
        try
        {
            if ((Attributes(target) & FileAttributes.Encrypted) != 0)
                throw new IOException("Builder cannot save into an encrypted folder.");
            var identity = Identify(target) ?? throw new IOException("Builder could not verify the identity of the new file.");
            PutBytes(target, draft);
            FlushAndVerify(target, draft);
            return identity;
        }
        catch
        {
            byte deleteFile = 1;
            _ = SetFileInformationByHandle(target, 4, ref deleteFile, 1);
            throw;
        }
    }

    private static void PutBytes(SafeFileHandle file, byte[] bytes)
    {
        RandomAccess.Write(file, bytes, 0);
        RandomAccess.SetLength(file, bytes.Length);
    }

    private static void FlushAndVerify(SafeFileHandle file, byte[] bytes)
    {
        RandomAccess.FlushToDisk(file);
        if (!HasBytes(file, bytes)) throw new IOException("The file did not contain the expected bytes after writing.");
    }

    private static bool HasBytes(SafeFileHandle file, ReadOnlySpan<byte> expected)
    {
        if (RandomAccess.GetLength(file) != expected.Length) return false;
        Span<byte> buffer = stackalloc byte[4096];
        for (var offset = 0; offset < expected.Length;)
        {
            var read = RandomAccess.Read(file, buffer[..Math.Min(buffer.Length, expected.Length - offset)], offset);
            if (read == 0 || !buffer[..read].SequenceEqual(expected.Slice(offset, read))) return false;
            offset += read;
        }
        return true;
    }

    private static string LocalNtfsPath(string path)
    {
        if (path.Length == 0) throw new IOException("No local path is available for safe saving.");
        path = Path.GetFullPath(path);
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' || path.AsSpan(2).Contains(':'))
            throw new IOException("Builder only saves to the default stream on local NTFS drives.");
        foreach (var part in path.AsSpan(3).Split('\\'))
            if (path.AsSpan(3)[part] is [.., ' ' or '.'])
                throw new IOException("Builder can't safely save through an ambiguous Windows path.");
        var drive = new DriveInfo(path[..3]);
        if (drive.DriveType != DriveType.Fixed || drive.DriveFormat != "NTFS")
            throw new IOException("Builder only saves to the default stream on local NTFS drives.");
        return path;
    }

    private static void CheckRecoveryAncestry(string path, SecurityIdentifier user)
    {
        var ancestors = new Stack<string>();
        for (string? folder = Path.TrimEndingDirectorySeparator(path); folder is not null; folder = Path.GetDirectoryName(folder))
            ancestors.Push(folder);
        var trusted = new SecurityIdentifier[] { user, new(WellKnownSidType.LocalSystemSid, null),
            new(WellKnownSidType.BuiltinAdministratorsSid, null),
            new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464") }; // TrustedInstaller
        // Traverse from the volume root, rejecting every owner/DACL that would let
        // another user remove a child, change a directory into a reparse point, or
        // grant themselves these rights. Creating unrelated siblings is harmless.
        while (ancestors.TryPop(out var folder))
        {
            const uint readAttributesAndDacl = 0x00020080;
            const uint directoryFile = 1;
            using var handle = OpenNative(folder, readAttributesAndDacl, FileShare.ReadWrite, directoryFile);
            if ((Attributes(handle) & FileAttributes.ReparsePoint) != 0)
                throw UnsafeRecovery();
            if (folder.Length == 3)
            {
                var name = new char[64];
                var count = GetFinalPathNameByHandle(handle, name, (uint)name.Length, 1); // VOLUME_NAME_GUID
                if (count != 49 || !name.AsSpan(0, 11).SequenceEqual(@"\\?\Volume{") || name[48] != '\\')
                    throw UnsafeRecovery(); // Do not trust an alias rooted at an arbitrary subdirectory.
            }
            var security = ReadSecurity(handle);
            if (security.Owner is null || !trusted.Contains(security.Owner) || security.DiscretionaryAcl is not { } acl)
                throw UnsafeRecovery();
            const uint readAndTraverse = 0x80000000 | 0x20000000 | 0x001200A9;
            var harmless = readAndTraverse | (folder.Length == 3 ? 6u : 0u); // Creating siblings at the volume root is harmless.
            foreach (var ace in acl)
            {
                if ((ace.AceFlags & AceFlags.InheritOnly) != 0) continue;
                if (ace is not QualifiedAce rule) throw UnsafeRecovery();
                if (rule.AceQualifier == AceQualifier.AccessAllowed && !trusted.Contains(rule.SecurityIdentifier) &&
                    ((uint)rule.AccessMask & ~harmless) != 0)
                    throw UnsafeRecovery();
            }
        }
    }

    private static IOException UnsafeRecovery() => new("Builder cannot use this Windows profile path for private save recovery.");

    private static RawSecurityDescriptor ReadSecurity(SafeFileHandle handle)
    {
        var error = GetSecurityInfo(handle, 1, 5, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out var descriptor);
        if (error != 0) throw NativeFailure("Could not inspect save recovery permissions", (int)error);
        try
        {
            var bytes = new byte[GetSecurityDescriptorLength(descriptor)];
            Marshal.Copy(descriptor, bytes, 0, bytes.Length);
            return new RawSecurityDescriptor(bytes, 0);
        }
        finally { _ = LocalFree(descriptor); }
    }

    private static FileAttributes Attributes(SafeFileHandle handle)
    {
        if (GetFileType(handle) != 1) throw new IOException("Builder can only save ordinary disk files.");
        if (!GetFileInformationByHandleEx(handle, 9, out var info, 8))
            throw NativeFailure("Could not inspect the open file", Marshal.GetLastPInvokeError());
        return (FileAttributes)info.Attributes;
    }

    private static IOException NativeFailure(string message, int code)
    {
        var error = new Win32Exception(code);
        return new IOException($"{message}: {error.Message}", error);
    }

    private static SafeFileHandle OpenNative(string path, uint access, FileShare share, uint options, bool create = false)
    {
        const uint objectDontReparse = 0x1000;
        const uint objectCaseInsensitive = 0x40;
        const uint fileOpen = 1;
        const uint fileCreate = 2;
        const uint fileSynchronousIoNonalert = 0x20;
        const uint synchronize = 0x00100000;
        var nativePath = @"\??\" + path;
        var byteLength = checked((ushort)(nativePath.Length * sizeof(char)));
        var text = Marshal.StringToHGlobalUni(nativePath);
        try
        {
            var name = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
            try
            {
                Marshal.StructureToPtr(new UnicodeString { Length = byteLength, MaximumLength = byteLength, Buffer = text }, name, false);
                var attributes = new ObjectAttributes { Length = Marshal.SizeOf<ObjectAttributes>(), Name = name,
                    Attributes = objectDontReparse | objectCaseInsensitive };
                var status = NtCreateFile(out var handle, access | synchronize, in attributes, out _, IntPtr.Zero, 0, share,
                    create ? fileCreate : fileOpen, options | fileSynchronousIoNonalert, IntPtr.Zero, 0);
                if (status >= 0) return handle;
                handle.Dispose();
                throw NativeFailure(create ? "Could not safely create a new file" : "Could not safely open the file or folder",
                    (int)RtlNtStatusToDosError(status));
            }
            finally { Marshal.FreeHGlobal(name); }
        }
        finally { Marshal.FreeHGlobal(text); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString { public ushort Length, MaximumLength; public IntPtr Buffer; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length;
        public IntPtr Root, Name;
        public uint Attributes;
        public IntPtr SecurityDescriptor, SecurityQualityOfService;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock { public IntPtr Status, Information; }
    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTagInfo { public uint Attributes, Tag; }

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtCreateFile(out SafeFileHandle file, uint access, in ObjectAttributes attributes,
        out IoStatusBlock ioStatus, IntPtr allocationSize, uint fileAttributes, FileShare share, uint disposition,
        uint options, IntPtr extendedAttributes, uint extendedAttributesLength);
    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern uint RtlNtStatusToDosError(int status);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetFileType(SafeFileHandle file);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, out AttributeTagInfo info, uint size);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo { public ulong Volume, Low, High; }

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileId(SafeFileHandle file, int infoClass, out FileIdInfo info, uint size);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, ref byte info, uint size);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, [Out] char[] name, uint size, uint flags);
    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint GetSecurityInfo(SafeFileHandle file, uint objectType, uint securityInfo,
        IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl, out IntPtr securityDescriptor);
    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint GetSecurityDescriptorLength(IntPtr securityDescriptor);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr LocalFree(IntPtr memory);
}
