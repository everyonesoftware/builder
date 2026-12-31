using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Builder.Extensions.Files;
using Builder.Extensions.Lsp;
using Microsoft.Win32.SafeHandles;

namespace Builder.Extensions.Rust;

[SupportedOSPlatform("windows")]
internal static class RustToolchain
{
    internal const string Version = "2026-12-21";
    internal const string ExecutableName = "rust-analyzer.exe";
    internal const string RustupInstallUrl = "https://rustup.rs/";
    internal const string ToolchainGuidance = "Builder analyzes explicit Cargo workspaces with conventional targets and local path dependencies inside the approved folder. Registry and Git dependencies are not supported yet. You do not need to install a Rust toolchain for this analysis.";
    private const string VersionDirectory = Version + "-win-x64";
    private const string StableToolchain = "stable-x86_64-pc-windows-msvc";
    private const string PackageUrl = "https://github.com/rust-lang/rust-analyzer/releases/download/" + Version + "/rust-analyzer-x86_64-pc-windows-msvc.zip";
    private const long PackageLength = 18_325_094;
    // Official GitHub release asset digest and its independently extracted executable digest.
    private const string PackageSha256 = "7017954a289487bf62a7d72a95f122ad70278a24bbbb8914b30492bb73ab7138";
    private const long ExecutableLength = 40_404_480;
    private const string ExecutableSha256 = "d2bf9237172e372e719b4369a0dc7571f491c355d03adbeb7dabd9b47f86c726";
    private const FileSystemRights SealedRights = FileSystemRights.ReadAndExecute | FileSystemRights.Delete | FileSystemRights.Synchronize;
    private static readonly HttpClient Client = new();

    internal static bool IsSupported => OperatingSystem.IsWindows() && RuntimeInformation.OSArchitecture == Architecture.X64;
    // Pass this explicit path as rust-analyzer's cargo.sysroot for approved Cargo projects,
    // not "discover": upstream discovery can run `rustup component add rust-src`.
    internal static string TrustedSysroot => Path.Combine(UserProfile(), ".rustup", "toolchains", StableToolchain);
    internal static string TrustedCargoHome => Path.Combine(UserProfile(), ".cargo");

    internal static string? Discover(string settings)
    {
        if (!IsSupported || !LocalFile.IsLocalPath(settings)) return null;
        try { using var verified = OpenVerified(settings, default); return verified.Executable; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    internal static VerifiedPayload OpenVerified(string settings, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Verify(Path.Combine(ToolsDirectory(settings), VersionDirectory), token);
    }

    internal static Task<string> InstallAsync(string settings, CancellationToken token) => InstallAsync(settings, Client, token);

    internal static async Task<string> InstallAsync(string settings, HttpClient client, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string tools = ToolsDirectory(settings);
        if (TryDiscover() is { } installed) return installed;
        settings = Path.TrimEndingDirectorySeparator(Path.GetFullPath(settings));
        EnsureDirectories(settings);
        using var settingsPin = PinDirectory(settings);
        EnsureDirectories(tools);
        // Publishing into a directory requires write sharing on Windows. Deny deletion
        // of these directories while still allowing staging and the final atomic move.
        using var toolParentPin = PinPublicationDirectory(Path.GetDirectoryName(tools)!);
        using var toolsPin = PinPublicationDirectory(tools);
        string staging = Path.Combine(tools, $".install-{Guid.NewGuid():N}");
        string candidate = Path.Combine(staging, VersionDirectory);
        string previous = Path.Combine(staging, "previous");
        string destination = Path.Combine(tools, VersionDirectory);
        bool published = false;
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new IOException("Cannot determine the rust-analyzer installation owner.");
        PrivateAcl(user, FileSystemRights.FullControl).CreateDirectory(staging);
        try
        {
            PrivateAcl(user, FileSystemRights.FullControl).CreateDirectory(candidate);
            string executable = Path.Combine(candidate, ExecutableName);
            await DownloadAsync(client, Path.Combine(staging, "rust-analyzer.zip"), executable, token).ConfigureAwait(false);
            var executableFile = new FileInfo(executable);
            var security = executableFile.GetAccessControl(AccessControlSections.Owner);
            if (LocalInstall.NormalizeOwner(security, user)) executableFile.SetAccessControl(security);
            new DirectoryInfo(candidate).SetAccessControl(PrivateAcl(user, SealedRights));
            using (Verify(candidate, token)) { }

            using (await LocalInstall.LockPublicationAsync(Path.Combine(tools, ".install.lock"), token).ConfigureAwait(false))
            {
                if (TryDiscover() is { } winner) return winner;
                token.ThrowIfCancellationRequested();
                bool movePrevious = Directory.Exists(destination);
                if (movePrevious)
                {
                    if (LocalFile.DirectoryIdentity(destination) is null)
                        throw new IOException("The previous rust-analyzer installation is redirected.");
                    Directory.Move(destination, previous);
                }
                try
                {
                    Directory.Move(candidate, destination);
                    published = true;
                }
                catch when (movePrevious && !Directory.Exists(destination))
                {
                    Directory.Move(previous, destination);
                    throw;
                }
            }
            // Publication already won: read back the installed bytes even if cancellation just arrived.
            using var verified = Verify(destination, default);
            return verified.Executable;
        }
        finally
        {
            try { if (published || !Directory.Exists(previous)) Directory.Delete(staging, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }

        string? TryDiscover()
        {
            try { using var verified = OpenVerified(settings, token); return verified.Executable; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    private static string ToolsDirectory(string settings)
    {
        if (!IsSupported) throw new PlatformNotSupportedException("rust-analyzer requires x64 Windows.");
        if (!LocalFile.IsLocalPath(settings)) throw new ArgumentException("Settings location must be a local absolute path.", nameof(settings));
        string root = Path.GetFullPath(settings);
        if (new DriveInfo(Path.GetPathRoot(root)!) is not { DriveType: DriveType.Fixed, DriveFormat: "NTFS" })
            throw new IOException("rust-analyzer requires a local NTFS settings location.");
        return Path.Combine(root, "tools", "rust-analyzer");
    }

    private static void EnsureDirectories(string path)
    {
        var missing = new Stack<string>();
        var parent = new DirectoryInfo(path);
        while (!parent.Exists)
        {
            missing.Push(parent.FullName);
            parent = parent.Parent ?? throw new IOException("The rust-analyzer installation location is unavailable.");
        }
        using var pin = PinDirectory(parent.FullName);
        while (missing.TryPop(out var child))
        {
            Directory.CreateDirectory(child);
            if (LocalFile.DirectoryIdentity(child) is null)
                throw new IOException("The rust-analyzer installation location is redirected.");
        }
    }

    private static IDisposable PinDirectory(string directory) => LocalFile.PinDirectoryPath(directory,
        LocalFile.DirectoryIdentity(directory) ?? throw new IOException("The rust-analyzer installation location is unavailable or redirected."));

    private static SafeFileHandle PinPublicationDirectory(string directory)
    {
        var identity = LocalFile.DirectoryIdentity(directory);
        if (identity is null) throw new IOException("The rust-analyzer installation location is unavailable or redirected.");
        var handle = CreateFileW(directory, 0x81 /* LIST_DIRECTORY | READ_ATTRIBUTES */, FileShare.ReadWrite, 0, 3 /* OPEN_EXISTING */,
            0x02200000 /* BACKUP_SEMANTICS | OPEN_REPARSE_POINT */, 0);
        if (!handle.IsInvalid && LocalFile.DirectoryIdentity(directory) == identity) return handle;
        handle.Dispose();
        throw new IOException("The rust-analyzer installation location changed.");
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, nint security, uint creation,
        uint flags, nint template);

    private static VerifiedPayload Verify(string payload, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var directories = PinDirectory(payload);
        FileStream? executable = null;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var user = identity.User ?? throw new IOException("Cannot determine the rust-analyzer installation owner.");
            RequireSealed(new DirectoryInfo(payload).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner), user, directory: true);
            string path = Path.Combine(payload, ExecutableName);
            if (!Directory.EnumerateFileSystemEntries(payload).SequenceEqual([path], StringComparer.Ordinal))
                throw new IOException("The rust-analyzer installation contains unexpected or missing files.");
            executable = LocalFile.TryOpen(path, out _, ignoreCase: false, pin: true) ??
                throw new IOException("The rust-analyzer executable is unavailable or redirected.");
            RequireSealed(new FileInfo(path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner), user, directory: false);
            if (executable.Length != ExecutableLength) throw new IOException("The installed rust-analyzer has the wrong size.");
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[128 * 1024];
            int read;
            while ((read = executable.Read(buffer)) != 0)
            {
                token.ThrowIfCancellationRequested();
                hasher.AppendData(buffer.AsSpan(0, read));
            }
            if (!hasher.GetHashAndReset().AsSpan().SequenceEqual(Convert.FromHexString(ExecutableSha256)))
                throw new IOException("The installed rust-analyzer did not match the pinned checksum.");
            token.ThrowIfCancellationRequested();
            return new(path, executable, directories);
        }
        catch { executable?.Dispose(); directories.Dispose(); throw; }
    }

    private static DirectorySecurity PrivateAcl(SecurityIdentifier user, FileSystemRights rights)
    {
        var security = new DirectorySecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(user, rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    private static void RequireSealed(FileSystemSecurity security, SecurityIdentifier user, bool directory)
    {
        var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        var flags = directory ? AceFlags.ContainerInherit | AceFlags.ObjectInherit : AceFlags.Inherited;
        if (descriptor.Owner is not { } owner || !user.Equals(owner) || descriptor.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected) != directory ||
            descriptor.DiscretionaryAcl is not { Count: 1 } acl || acl[0] is not CommonAce
                { AceQualifier: AceQualifier.AccessAllowed, IsCallback: false } rule ||
            rule.AceFlags != flags || !user.Equals(rule.SecurityIdentifier) || rule.AccessMask != (int)SealedRights)
            throw new IOException("The rust-analyzer installation does not have the required read-only tool permissions.");
    }

    private static async Task DownloadAsync(HttpClient client, string archivePath, string destination, CancellationToken token)
    {
        using var response = await client.GetAsync(PackageUrl, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is { } length && length != PackageLength)
            throw new InvalidDataException("The rust-analyzer archive has the wrong size.");
        await using var archive = new FileStream(archivePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        await using (var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
            await LocalInstall.CopyExactlyAsync(source, archive, PackageLength, token).ConfigureAwait(false);
        archive.Position = 0;
        var digest = await SHA256.HashDataAsync(archive, token).ConfigureAwait(false);
        if (!digest.AsSpan().SequenceEqual(Convert.FromHexString(PackageSha256)))
            throw new InvalidDataException("The rust-analyzer archive did not match the pinned checksum.");
        archive.Position = 0;
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
        // The only runtime file is the root executable. Ignore the upstream debug symbols.
        var entry = zip.GetEntry(ExecutableName);
        if (entry is null || entry.FullName != ExecutableName || entry.Length != ExecutableLength)
            throw new InvalidDataException("The rust-analyzer archive is missing the expected executable.");
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
        await using var compressed = entry.Open();
        await LocalInstall.CopyExactlyAsync(compressed, output, ExecutableLength, token).ConfigureAwait(false);
    }

    private static string UserProfile()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!LocalFile.IsLocalPath(profile)) throw new IOException("Cannot locate the trusted Windows user profile directory.");
        return profile;
    }

    internal sealed class VerifiedPayload(string executable, FileStream filePin, IDisposable directoryPins)
        : IVerifiedServerTool
    {
        internal string Executable { get; } = executable;

        // The caller must supply an app-owned scratch directory outside the workspace and keep
        // this pin through worker exit. Workspace-aware LSP uses an explicit workspace URI.
        public ProcessStartInfo CreateStartInfo(string scratchDirectory)
        {
            if (!LocalFile.IsLocalPath(scratchDirectory) || LocalFile.DirectoryIdentity(scratchDirectory) is null)
                throw new IOException("The rust-analyzer working directory is unavailable or redirected.");
            var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var profile = UserProfile();
            if (!LocalFile.IsLocalPath(system) || !LocalFile.IsLocalPath(windows))
                throw new IOException("Cannot locate the trusted Windows system directories.");
            var cargo = scratchDirectory;
            var rustup = scratchDirectory;
            // An absolute nonexistent tool path disables rust-analyzer's fallback to a bare
            // executable name. Neither workspace nor standalone workers need project tools.
            var rustBin = scratchDirectory;
            var start = new ProcessStartInfo(Executable)
            {
                WorkingDirectory = scratchDirectory, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            // Do not carry inherited wrappers, custom toolchain locations, PATH, or arbitrary
            // process overrides into the worker. Workspace trust is still required: some Cargo
            // configuration is evaluated in the project and a Windows job is not a sandbox.
            start.Environment.Clear();
            foreach (var (key, value) in new (string, string)[]
            {
                ("SystemRoot", windows), ("windir", windows), ("ComSpec", Path.Combine(system, "cmd.exe")),
                ("USERPROFILE", profile), ("HOME", profile), ("TEMP", scratchDirectory), ("TMP", scratchDirectory),
                ("APPDATA", Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)),
                ("LOCALAPPDATA", Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)),
                ("PATH", system), ("NoDefaultCurrentDirectoryInExePath", "1"),
                ("CARGO_HOME", cargo), ("RUSTUP_HOME", rustup), ("RUSTUP_TOOLCHAIN", StableToolchain), ("RUSTUP_AUTO_INSTALL", "0"),
                ("CARGO", Path.Combine(rustBin, "cargo.exe")), ("RUSTC", Path.Combine(rustBin, "rustc.exe")),
                ("RUSTUP", Path.Combine(rustBin, "rustup.exe")), ("RUSTFMT", Path.Combine(rustBin, "rustfmt.exe")),
                ("RUSTC_WRAPPER", ""), ("RUSTC_WORKSPACE_WRAPPER", ""),
            }) start.Environment[key] = value;
            return start;
        }

        public void Dispose()
        {
            filePin.Dispose();
            directoryPins.Dispose();
        }
    }
}
