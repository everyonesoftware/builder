using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Builder.Windows.Extensions;

internal static class RoslynToolchain
{
    internal const string Version = "5.13.0-1.26514.10";
    internal const string ExecutableName = "Microsoft.CodeAnalysis.LanguageServer.exe";
    private const string PackageId = "roslyn-language-server.win-x64";
    private const string RuntimeId = "win-x64";
    private const string PayloadPrefix = "tools/net10.0/" + RuntimeId + "/";
    private const string Notices = "ThirdPartyNotices.rtf";
    private const string PayloadLengths = ".payload-lengths";
    private const long PackageLength = 66_766_070;
    // Exact NuGet artifact, independently verified with `dotnet nuget verify --all`
    // (Microsoft author signature and NuGet.org repository signature).
    private const string PackageSha256 = "84422D583F0D5F6524C4758617042662DD30D3F600238546CFE937705D71D366";
    private static readonly Uri PackageUri = new($"https://api.nuget.org/v3-flatcontainer/{PackageId}/{Version}/{PackageId}.{Version}.nupkg");
    private static readonly HttpClient PackageClient = new(new HttpClientHandler { AllowAutoRedirect = false });
    private static readonly string[] RequiredFiles =
    [
        ExecutableName, "Microsoft.CodeAnalysis.LanguageServer.dll", "Microsoft.CodeAnalysis.LanguageServer.deps.json",
        "Microsoft.CodeAnalysis.LanguageServer.runtimeconfig.json", Notices,
    ];

    internal static bool IsSupported => OperatingSystem.IsWindows() && RuntimeInformation.OSArchitecture == Architecture.X64;

    internal static string? Discover(string settingsDirectory)
    {
        if (!IsSupported || !Path.IsPathFullyQualified(settingsDirectory)) return null;
        var root = Path.GetFullPath(settingsDirectory);
        var tools = Path.Combine(root, "tools");
        var roslyn = Path.Combine(tools, "roslyn");
        var version = Path.Combine(roslyn, Version);
        var payload = Path.Combine(version, RuntimeId);
        return IsPlainDirectory(root) && IsPlainDirectory(tools) && IsPlainDirectory(roslyn) && IsPlainDirectory(version) &&
            IsPlainDirectory(payload) && HasPayload(payload) ? Path.Combine(payload, ExecutableName) : null;
    }

    internal static Task<string> InstallAsync(string settingsDirectory, CancellationToken token, bool reinstall = false) =>
        InstallAsync(settingsDirectory, PackageClient, PackageLength, PackageSha256, token, reinstall);

    internal static async Task<string> InstallAsync(string settingsDirectory, HttpClient client, long packageLength,
        string packageSha256, CancellationToken token, bool reinstall = false)
    {
        token.ThrowIfCancellationRequested();
        if (!IsSupported) throw new PlatformNotSupportedException("This Roslyn package requires x64 Windows.");
        if (!Path.IsPathFullyQualified(settingsDirectory)) throw new ArgumentException("Settings location must be absolute.", nameof(settingsDirectory));
        if (!reinstall && Discover(settingsDirectory) is { } installed) return installed;

        var root = Path.GetFullPath(settingsDirectory);
        var tools = Path.Combine(root, "tools");
        var roslyn = Path.Combine(tools, "roslyn");
        var destination = Path.Combine(roslyn, Version);
        foreach (var directory in new[] { root, tools, roslyn })
        {
            Directory.CreateDirectory(directory);
            if (!IsPlainDirectory(directory)) throw new IOException("The Roslyn installation location is redirected.");
        }

        var staging = Path.Combine(roslyn, $".install-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            var versionStage = Path.Combine(staging, Version);
            var payload = Path.Combine(versionStage, RuntimeId);
            var download = Path.Combine(staging, "roslyn.nupkg");
            using var response = await client.GetAsync(PackageUri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is { } declaredLength && declaredLength != packageLength)
                throw new InvalidDataException("Roslyn package has the wrong size.");

            // Hash and extract through the same exclusively held file handle.
            await using (var archive = new FileStream(download, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                81920, FileOptions.Asynchronous))
            {
                await using (var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
                    await DownloadAsync(source, archive, packageLength, token).ConfigureAwait(false);
                archive.Position = 0;
                var actualHash = await SHA256.HashDataAsync(archive, token).ConfigureAwait(false);
                if (!actualHash.AsSpan().SequenceEqual(Convert.FromHexString(packageSha256)))
                    throw new InvalidDataException("Roslyn package did not match the pinned checksum.");

                archive.Position = 0;
                using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
                foreach (var entry in zip.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    if (entry.FullName.EndsWith('/')) continue;
                    var relative = entry.FullName.StartsWith(PayloadPrefix, StringComparison.Ordinal)
                        ? entry.FullName[PayloadPrefix.Length..] : entry.FullName == Notices ? Notices : null;
                    if (relative is null) continue;

                    var parts = relative.Split('/');
                    if (parts.Any(part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
                        part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
                        throw new InvalidDataException("Roslyn package contains an invalid file name.");
                    var output = Path.Combine(payload, Path.Combine(parts));
                    Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                    await using var extracted = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                        81920, FileOptions.Asynchronous);
                    await using var compressed = entry.Open();
                    await compressed.CopyToAsync(extracted, token).ConfigureAwait(false);
                }
            }

            WritePayloadLengths(payload);
            token.ThrowIfCancellationRequested();
            using (await LockPublicationAsync(Path.Combine(roslyn, ".install.lock"), token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                if (!reinstall && Discover(settingsDirectory) is { } winner) return winner;
                var previous = Path.Combine(staging, "previous");
                var movedPrevious = Directory.Exists(destination);
                if (movedPrevious)
                {
                    if (!IsPlainDirectory(destination)) throw new IOException("The previous Roslyn installation is redirected.");
                    Directory.Move(destination, previous);
                }
                try { Directory.Move(versionStage, destination); }
                catch (IOException) when (movedPrevious && !Directory.Exists(destination))
                {
                    Directory.Move(previous, destination);
                    throw;
                }
            }
            return Discover(settingsDirectory) ?? throw new IOException("The installed Roslyn files are unavailable.");
        }
        finally
        {
            // Nothing in staging is eligible for discovery, even if cleanup is blocked.
            try { Directory.Delete(staging, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static async Task<FileStream> LockPublicationAsync(string path, CancellationToken token)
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

    internal static async Task DownloadAsync(Stream source, Stream target, long length, CancellationToken token)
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
                if (remaining < 0) throw new InvalidDataException("Roslyn package exceeded the pinned size.");
                await target.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            }
            if (remaining != 0) throw new InvalidDataException("Roslyn package download was incomplete.");
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static void WritePayloadLengths(string directory)
    {
        var lengths = RequiredFiles.Select(file => PayloadLength(Path.Combine(directory, file))).ToArray();
        if (lengths.Any(length => length <= 0)) throw new InvalidDataException("Roslyn package is missing required files.");
        using var written = new BinaryWriter(new FileStream(Path.Combine(directory, PayloadLengths), FileMode.CreateNew, FileAccess.Write));
        foreach (var length in lengths) written.Write(length);
    }

    private static bool HasPayload(string directory)
    {
        var marker = Path.Combine(directory, PayloadLengths);
        if (!HasAttributes(marker, 0)) return false;
        try
        {
            using var file = File.OpenRead(marker);
            if (file.Length != RequiredFiles.Length * sizeof(long)) return false;
            using var lengths = new BinaryReader(file);
            foreach (var name in RequiredFiles)
            {
                var size = lengths.ReadInt64();
                if (size <= 0 || size != PayloadLength(Path.Combine(directory, name))) return false;
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static long PayloadLength(string path) => HasAttributes(path, 0) ? new FileInfo(path).Length : 0;

    private static bool IsPlainDirectory(string path) => HasAttributes(path, FileAttributes.Directory);

    private static bool HasAttributes(string path, FileAttributes expected)
    {
        try { return (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == expected; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
