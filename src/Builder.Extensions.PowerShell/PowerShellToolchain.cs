using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Builder.Extensions.Files;
using Builder.Extensions.Lsp;

namespace Builder.Extensions.PowerShell;

internal sealed record PowerShellTools(string Runtime, string Bootstrap, string BundledModules);

[SupportedOSPlatform("windows")]
internal static class PowerShellToolchain
{
    internal const string SessionDetailsFile = "session.json";
    internal const string ServerVersion = "4.7.0";
    internal const string RuntimeVersion = "7.7.1";
    private const string VersionDirectory = "pses-" + ServerVersion + "-pwsh-" + RuntimeVersion + "-win-x64";
    private static readonly HttpClient Client = new();
    private sealed record Package(string Url, long Size, string Sha256, string Directory);
    private static readonly Package[] Packages =
    [
        new($"https://github.com/PowerShell/PowerShellEditorServices/releases/download/v{ServerVersion}/PowerShellEditorServices.zip",
            20_484_361, "5084f0326cc88539e9d880b08f6c52ce5be4672bb8ecee8921e35f8895a6b9d7", "services"),
        new($"https://github.com/PowerShell/PowerShell/releases/download/v{RuntimeVersion}/PowerShell-{RuntimeVersion}-win-x64.zip",
            115_465_936, "8f4c3878c8da9a5a599c23294fd585ab3c4269a4ec140cf18b7904cdca132a48", "runtime"),
    ];
    private static readonly Lazy<ManifestDirectory> Manifest = new(ReadManifest);
    // DELETE permits repair and uninstall after the pins are released. It does not
    // grant DELETE_CHILD, directory entry creation or file data/metadata writes.
    private const FileSystemRights SealedRights = FileSystemRights.ReadAndExecute | FileSystemRights.Delete | FileSystemRights.Synchronize;

    internal static bool IsSupported => OperatingSystem.IsWindows() && RuntimeInformation.OSArchitecture == Architecture.X64;
    private static string ToolsDirectory(string settings) => Path.Combine(settings, "tools", "powershell");
    private static string InstallPath(string settings) => Path.Combine(ToolsDirectory(settings), VersionDirectory);

    internal static bool HasInstallationDirectory(string settings) => IsSupported && Path.IsPathFullyQualified(settings) &&
        Directory.Exists(InstallPath(settings));

    internal static PowerShellTools? Discover(string settings, CancellationToken cancellation = default)
    {
        using var verified = VerifyInstalled(settings, cancellation);
        return verified?.Tools;
    }

    internal static VerifiedPayload? VerifyInstalled(string settings, CancellationToken cancellation)
    {
        if (!HasInstallationDirectory(settings)) return null;
        try { return Verify(InstallPath(settings), cancellation); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) { return null; }
    }

    private static VerifiedPayload Verify(string candidate, CancellationToken cancellation)
    {
        var verified = new VerifiedPayload(candidate);
        try
        {
            cancellation.ThrowIfCancellationRequested();
            RequireLocalNtfs(candidate);
            using var identity = WindowsIdentity.GetCurrent();
            var user = identity.User ?? throw new IOException("Cannot determine the PowerShell tools owner.");
            verified.Add(LocalFile.PinDirectoryPath(candidate, LocalFile.DirectoryIdentity(candidate)
                ?? throw new IOException("The PowerShell payload is unavailable.")));
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[128 * 1024];
            CheckDirectory(candidate, Manifest.Value, isRoot: true);
            return verified;

            void CheckDirectory(string directory, ManifestDirectory expected, bool isRoot = false)
            {
                // A read-sharing directory handle pins its name, not its namespace.
                // Verify the Windows write restriction before enumerating any children.
                RequireSealed(new DirectoryInfo(directory).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner),
                    user, isRoot, directory: true);
                // Reject extra paths too: the runtime and module loader can discover
                // dependencies beyond the bootstrap files, including new modules.
                var count = 0;
                foreach (var child in Directory.EnumerateFileSystemEntries(directory))
                {
                    cancellation.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(child);
                    if (expected.Directories.TryGetValue(name, out var nested))
                    {
                        verified.Add(LocalFile.PinDirectory(child));
                        CheckDirectory(child, nested);
                    }
                    else if (expected.Files.TryGetValue(name, out var file))
                    {
                        var stream = LocalFile.TryOpen(child, out _, ignoreCase: false, pin: true)
                            ?? throw new IOException("A PowerShell payload file is unavailable.");
                        verified.Add(stream);
                        RequireSealed(new FileInfo(child).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner),
                            user, isRoot: false, directory: false);
                        if (stream.Length != file.Length) throw new InvalidDataException("The PowerShell payload has changed.");
                        int read;
                        while ((read = stream.Read(buffer)) != 0)
                        {
                            cancellation.ThrowIfCancellationRequested();
                            hasher.AppendData(buffer.AsSpan(0, read));
                        }
                        if (!hasher.GetHashAndReset().AsSpan().SequenceEqual(file.Digest))
                            throw new InvalidDataException("The PowerShell payload has changed.");
                    }
                    else throw new InvalidDataException("The PowerShell payload contains unexpected files.");
                    count++;
                }
                if (count != expected.Directories.Count + expected.Files.Count)
                    throw new InvalidDataException("The PowerShell payload is incomplete.");
            }
        }
        catch { verified.Dispose(); throw; }
    }

    private static void RequireLocalNtfs(string path)
    {
        if (!LocalFile.IsLocalPath(path) || new DriveInfo(Path.GetPathRoot(path)!) is not
            { DriveType: DriveType.Fixed, DriveFormat: "NTFS" })
            throw new IOException("PowerShell Editor Services tools require a local NTFS volume.");
    }

    private static void RequireSealed(FileSystemSecurity security, SecurityIdentifier user, bool isRoot, bool directory)
    {
        var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        var flags = directory ? AceFlags.ContainerInherit | AceFlags.ObjectInherit : AceFlags.None;
        if (!isRoot) flags |= AceFlags.Inherited;
        if (descriptor.Owner is not { } owner || !user.Equals(owner) ||
            descriptor.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected) != isRoot ||
            descriptor.DiscretionaryAcl is not { Count: 1 } acl || acl[0] is not CommonAce
                { AceQualifier: AceQualifier.AccessAllowed, IsCallback: false } rule ||
            rule.AceFlags != flags || !user.Equals(rule.SecurityIdentifier) || rule.AccessMask != (int)SealedRights)
            throw new IOException("The PowerShell payload does not have the required read-only tool permissions.");
    }

    private static void NormalizeChildOwners(DirectoryInfo directory, SecurityIdentifier user, CancellationToken cancellation)
    {
        foreach (var entry in directory.EnumerateFileSystemInfos())
        {
            cancellation.ThrowIfCancellationRequested();
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The PowerShell payload is redirected.");
            if (entry is DirectoryInfo child)
            {
                var security = child.GetAccessControl(AccessControlSections.Owner);
                if (LocalInstall.NormalizeOwner(security, user)) child.SetAccessControl(security);
                NormalizeChildOwners(child, user, cancellation);
            }
            else if (entry is FileInfo file)
            {
                var security = file.GetAccessControl(AccessControlSections.Owner);
                if (LocalInstall.NormalizeOwner(security, user)) file.SetAccessControl(security);
            }
        }
    }

    private static DirectorySecurity PrivatePayloadAcl(SecurityIdentifier user, FileSystemRights rights)
    {
        var security = new DirectorySecurity();
        LocalInstall.NormalizeOwner(security, user);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(user, rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    private static ManifestDirectory ReadManifest()
    {
        var manifest = new ManifestDirectory();
        using var reader = new StreamReader(typeof(PowerShellToolchain).Assembly.GetManifestResourceStream("Builder.PowerShellPayload.tsv")!);
        while (reader.ReadLine() is { } row)
        {
            var fields = row.Split('\t');
            var path = fields[2].Split('/');
            var directory = manifest;
            foreach (var name in path[..^1])
            {
                if (!directory.Directories.TryGetValue(name, out var nested)) directory.Directories.Add(name, nested = new());
                directory = nested;
            }
            directory.Files.Add(path[^1], new(long.Parse(fields[1], System.Globalization.CultureInfo.InvariantCulture), Convert.FromHexString(fields[0])));
        }
        return manifest;
    }

    private sealed record ManifestFile(long Length, byte[] Digest);
    private sealed class ManifestDirectory
    {
        internal readonly Dictionary<string, ManifestDirectory> Directories = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, ManifestFile> Files = new(StringComparer.Ordinal);
    }

    internal sealed class VerifiedPayload(string path) : IVerifiedServerTool
    {
        private readonly List<IDisposable> handles = [];
        internal PowerShellTools Tools { get; } = new(Path.Combine(path, "runtime", "pwsh.exe"),
            Path.Combine(path, "services", "PowerShellEditorServices", "Start-EditorServices.ps1"), Path.Combine(path, "services"));
        internal void Add(IDisposable handle) => handles.Add(handle);

        public ProcessStartInfo CreateStartInfo(string workingDirectory)
        {
            var start = new ProcessStartInfo(Tools.Runtime)
            {
                WorkingDirectory = workingDirectory, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive",
                "-File", Tools.Bootstrap, "-HostName", "Builder", "-HostProfileId", "Builder",
                "-HostVersion", "1.0.0", "-BundledModulesPath", Tools.BundledModules,
                "-LogLevel", "None",
                "-SessionDetailsPath", Path.Combine(workingDirectory, SessionDetailsFile),
                "-LanguageServiceOnly", "-Stdio" })
                start.ArgumentList.Add(argument);
            start.Environment["PSModulePath"] =
                Path.Combine(Path.GetDirectoryName(Tools.Runtime)!, "Modules");
            start.Environment["POWERSHELL_TELEMETRY_OPTOUT"] = "1";
            start.Environment["POWERSHELL_UPDATECHECK"] = "Off";
            return start;
        }

        public void Dispose()
        {
            for (var i = handles.Count - 1; i >= 0; i--) handles[i].Dispose();
        }
    }

    internal static Task<PowerShellTools> InstallAsync(string settings, CancellationToken cancellation, bool reinstall = false) =>
        InstallAsync(settings, Client, cancellation, reinstall);

    internal static async Task<PowerShellTools> InstallAsync(string settings, HttpClient client, CancellationToken cancellation, bool reinstall = false)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!IsSupported) throw new PlatformNotSupportedException("PowerShell Editor Services setup requires x64 Windows.");
        if (!Path.IsPathFullyQualified(settings)) throw new ArgumentException("Settings location must be absolute.", nameof(settings));
        RequireLocalNtfs(settings);
        if (!reinstall && Discover(settings, cancellation) is { } installed) return installed;
        string directory = ToolsDirectory(settings);
        foreach (var parent in new[] { settings, Path.Combine(settings, "tools"), directory })
        {
            Directory.CreateDirectory(parent);
            if (LocalFile.DirectoryIdentity(parent) is null) throw new IOException("The PowerShell tools location is redirected.");
        }
        // Pin the settings root rather than the tools directory itself: Windows needs
        // write sharing on the destination parent to publish the staged directory.
        using var pins = LocalFile.PinDirectoryPath(settings, LocalFile.DirectoryIdentity(settings)
            ?? throw new IOException("The PowerShell settings location is unavailable."));
        var installIdentity = LocalFile.DirectoryIdentity(directory)
            ?? throw new IOException("The PowerShell tools location is unavailable.");
        var staging = Path.Combine(directory, $".install-{Guid.NewGuid():N}");
        var candidate = Path.Combine(staging, VersionDirectory);
        var previous = Path.Combine(staging, "previous");
        var destination = Path.Combine(directory, VersionDirectory);
        var published = false;
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new IOException("Cannot determine the PowerShell tools owner.");
        var stagingDirectory = PrivatePayloadAcl(user, FileSystemRights.FullControl).CreateDirectory(staging);
        try
        {
            var payloadDirectory = stagingDirectory.CreateSubdirectory(VersionDirectory);
            foreach (var package in Packages)
                await DownloadAndExtractAsync(client, package, staging, candidate, cancellation).ConfigureAwait(false);
            // New entries can default to the Administrators group. Ownership is not
            // inherited with the DACL; correct it while staging still grants WRITE_OWNER.
            NormalizeChildOwners(payloadDirectory, user, cancellation);
            // Seal the fresh private tree before verification. NTFS propagates the
            // inheritable ACL; Verify reads it back at every entry and fails closed.
            // This is not a sandbox or a boundary against the Windows account that
            // owns Builder and can explicitly change its files' ACLs.
            payloadDirectory.SetAccessControl(PrivatePayloadAcl(user, SealedRights));
            using (Verify(candidate, cancellation)) { }

            using (await LocalInstall.LockPublicationAsync(Path.Combine(directory, ".install.lock"), cancellation).ConfigureAwait(false))
            {
                cancellation.ThrowIfCancellationRequested();
                if (LocalFile.DirectoryIdentity(directory) != installIdentity)
                    throw new IOException("The PowerShell tools location changed during installation.");
                if (!reinstall && Discover(settings, cancellation) is { } winner) return winner;
                var movedPrevious = Directory.Exists(destination);
                if (movedPrevious)
                {
                    if (LocalFile.DirectoryIdentity(destination) is null) throw new IOException("The old PowerShell installation is redirected.");
                    Directory.Move(destination, previous);
                }
                try
                {
                    Directory.Move(candidate, destination);
                    published = true;
                }
                catch when (movedPrevious && !Directory.Exists(destination))
                {
                    Directory.Move(previous, destination);
                    throw;
                }
            }
            return Discover(settings, cancellation) ?? throw new IOException("The installed PowerShell tools are unavailable.");
        }
        finally
        {
            // If even rollback failed, leave the previous payload recoverable rather than deleting it.
            try { if (published || !Directory.Exists(previous)) Directory.Delete(staging, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task DownloadAndExtractAsync(HttpClient client, Package package, string staging, string candidate, CancellationToken cancellation)
    {
        using var response = await client.GetAsync(package.Url, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is { } declared && declared != package.Size)
            throw new InvalidDataException("The PowerShell archive has the wrong size.");
        var zipPath = Path.Combine(staging, package.Directory + ".zip");
        await using var file = new FileStream(zipPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        await using (var source = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false))
            await LocalInstall.CopyExactlyAsync(source, file, package.Size, cancellation).ConfigureAwait(false);
        file.Position = 0;
        var actual = await SHA256.HashDataAsync(file, cancellation).ConfigureAwait(false);
        if (!actual.AsSpan().SequenceEqual(Convert.FromHexString(package.Sha256)))
            throw new InvalidDataException("The PowerShell archive did not match the pinned checksum.");
        file.Position = 0;
        using var archive = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
        foreach (var entry in archive.Entries)
        {
            cancellation.ThrowIfCancellationRequested();
            if (entry.FullName.EndsWith('/')) continue;
            var parts = entry.FullName.Split('/');
            if (parts.Any(part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
                throw new InvalidDataException("The PowerShell archive contains an invalid filename.");
            var output = Path.Combine(candidate, package.Directory, Path.Combine(parts));
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            await using var destination = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
            await using var compressed = entry.Open();
            await compressed.CopyToAsync(destination, cancellation).ConfigureAwait(false);
        }
    }
}
