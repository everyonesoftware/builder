using System.Buffers;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Builder.Extensions.Files;

/// <summary>Steps shared by the installers of downloaded tools.</summary>
public static class LocalInstall
{
    /// <summary>Waits for other windows to finish publishing, then holds the lock until disposed.</summary>
    public static async Task<FileStream> LockPublicationAsync(string path, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException error) when (attempt < 40 && (error.HResult & 0xffff) == 32)
            {
                await Task.Delay(125, token).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Copies a download, failing unless it has exactly the pinned length.</summary>
    public static async Task CopyExactlyAsync(Stream source, Stream target, long length, CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            long remaining = length;
            while (true)
            {
                int read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), token).ConfigureAwait(false);
                if (read == 0) break;
                remaining -= read;
                if (remaining < 0) throw new InvalidDataException("The download exceeded the pinned size.");
                await target.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            }
            if (remaining != 0) throw new InvalidDataException("The download was incomplete.");
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    /// <summary>Makes the user the owner. Returns false if nothing needed to change.</summary>
    [SupportedOSPlatform("windows")]
    public static bool NormalizeOwner(FileSystemSecurity security, SecurityIdentifier user)
    {
        if (user.Equals(security.GetOwner(typeof(SecurityIdentifier)))) return false;
        security.SetOwner(user);
        return true;
    }
}
