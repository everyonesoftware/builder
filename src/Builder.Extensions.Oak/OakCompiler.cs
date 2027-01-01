using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Builder.Extensions.Api;
using Builder.Extensions.Files;

namespace Builder.Extensions.Oak;

/// <summary>
/// The Oak compiler Builder downloads: one release, pinned by size and SHA-256, kept in Builder's settings.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class OakCompiler(HttpClient client, long length, string sha256) : IExtensionTool
{
    public const string Version = "0.1.8";
    private const string PackageUrl = "https://github.com/everyonesoftware/oak/releases/download/v" + Version +
        "/oak-" + Version + "-windows-x64.exe";
    private const long PinnedLength = 532_992;
    private const string PinnedSha256 = "faef32a92d90b7482c0fe8e7b88e7098b112abc6906df07d5c9478213d06fb85";

    public OakCompiler() : this(new HttpClient(), PinnedLength, PinnedSha256) { }

    public string Name => "Oak compiler";
    public string Source => "GitHub";
    public string Package => "Oak " + Version;
    public string Requirements => "It checks .oak files as you edit them. Building Oak programs also needs a " +
        "MinGW-w64 GCC, which Builder does not install.";
    public string InstallTerms => "Install downloads the official release from GitHub (about 0.5 MB).";
    public bool IsSupported =>
        OperatingSystem.IsWindows() && RuntimeInformation.OSArchitecture == Architecture.X64;

    public string? Discover(string settings)
    {
        if (!IsSupported || !LocalFile.IsLocalPath(settings)) return null;
        var executable = Executable(settings);
        try { return Matches(executable) ? executable : null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    public async Task<string> InstallAsync(string settings, CancellationToken cancellation)
    {
        if (!LocalFile.IsLocalPath(settings)) throw new IOException("Builder's settings are not on a local drive.");
        if (Discover(settings) is { } installed) return installed;
        var executable = Executable(settings);
        var folder = Path.GetDirectoryName(executable)!;
        Directory.CreateDirectory(folder);
        using var publication = await LocalInstall.LockPublicationAsync(Path.Combine(folder, ".install.lock"),
            cancellation).ConfigureAwait(false);
        if (Discover(settings) is { } winner) return winner;
        var staged = Path.Combine(folder, $".download-{Guid.NewGuid():N}");
        try
        {
            using (var response = await client.GetAsync(PackageUrl, HttpCompletionOption.ResponseHeadersRead,
                cancellation).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                using var body = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
                using var file = new FileStream(staged, FileMode.CreateNew, FileAccess.Write);
                await LocalInstall.CopyExactlyAsync(body, file, length, cancellation).ConfigureAwait(false);
            }
            if (!Matches(staged)) throw new InvalidDataException("The download did not match the pinned release.");
            File.Move(staged, executable, overwrite: true);
            return executable;
        }
        finally { File.Delete(staged); }
    }

    private static string Executable(string settings) =>
        Path.Combine(settings, "tools", "oak", Version + "-win-x64", "oak.exe");

    private bool Matches(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length != length) return false;
        using var stream = file.OpenRead();
        return Convert.ToHexStringLower(SHA256.HashData(stream)) == sha256;
    }
}
