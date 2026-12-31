using System.IO;
using Builder.Core;
using Builder.Extensions.Files;

namespace Builder.Windows.Extensions;

internal static class LocalSource
{
    internal static TextDocument ReadDefinition(string path, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using var stream = LocalFile.TryOpen(path, out _) ??
            throw new IOException("This source is no longer available as a regular local file.");
        return TextDocument.Read(stream, cancellation);
    }
}
