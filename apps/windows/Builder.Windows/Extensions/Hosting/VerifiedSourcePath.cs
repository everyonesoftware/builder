using System.IO;
using Builder.Core;
using Builder.Extensions.Files;

namespace Builder.Windows.Extensions;

internal static class VerifiedSourcePath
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
        using var file = Open(path, out var canonical) ?? throw new IOException("This source is no longer a verified local file.");
        return (canonical!, TextDocument.Read(file, cancellation));
    }

    private static FileStream? Open(string path, out string? canonical)
    {
        canonical = null;
        // Prefer the exact file in a case-sensitive directory. A case-insensitive lookup
        // is only a fallback, and the URI spelling always comes from the returned handle.
        var file = LocalFile.TryOpen(path, out var identity, ignoreCase: false) ??
            LocalFile.TryOpen(path, out identity);
        if (file is null) return null;
        try
        {
            if (identity is null) return null;
            canonical = LocalFile.FinalPath(path, file.SafeFileHandle);
            return canonical is null ? null : file;
        }
        finally { if (canonical is null) file.Dispose(); }
    }
}
