using System.IO;
using System.Runtime.InteropServices;
using Builder.Core;
using Microsoft.Win32.SafeHandles;

namespace Builder.Windows.Extensions;

internal static class RustSourcePath
{
    internal static string? ResolveOverlay(string path, TextDocument document, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using var file = Open(path, out var canonical);
        // A tab can outlive the directory entry it originally opened. Do not grant an
        // alias ownership of another file's URI if its entry was since replaced.
        return file is not null && (canonical == path || document.HasSameFileIdentity(TextDocument.Read(file, cancellation)))
            ? canonical : null;
    }

    internal static (string Path, TextDocument Document) Read(string path, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using var file = Open(path, out var canonical) ?? throw new IOException("This Rust source is no longer a verified local file.");
        return (canonical!, TextDocument.Read(file, cancellation));
    }

    private static FileStream? Open(string path, out string? canonical)
    {
        canonical = null;
        // Prefer the exact file in a case-sensitive directory. A case-insensitive lookup
        // is only a fallback, and the URI spelling always comes from the returned handle.
        var file = MsBuildLocalFile.TryOpen(path, out var identity, ignoreCase: false) ??
            MsBuildLocalFile.TryOpen(path, out identity);
        if (file is null) return null;
        try
        {
            if (identity is null) return null;
            canonical = FromVerifiedHandle(path, file.SafeFileHandle);
            return canonical is null ? null : file;
        }
        finally { if (canonical is null) file.Dispose(); }
    }

    internal static string? FromVerifiedHandle(string path, SafeFileHandle handle)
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
}
