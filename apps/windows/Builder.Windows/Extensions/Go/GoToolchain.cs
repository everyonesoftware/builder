using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Builder.Windows.Extensions;

internal static class GoToolchain
{
    private const string GoplsModule = "golang.org/x/tools/gopls";
    private const string GoplsVersion = "v0.25.0"; // Requires Go 1.27.0 or newer.
    private const string Releases = "https://go.dev/dl/?mode=json";
    private const string Downloads = "https://dl.google.com/go/";
    private const long MaxInstallerSize = 512L * 1024 * 1024;
    private static readonly ConcurrentDictionary<string, Installer> VerifiedDownloads = new(StringComparer.Ordinal);
    private static readonly SemaphoreSlim SdkInstallGate = new(1);

    internal static (string? Go, string? Gopls) Discover(string? configuredGo = null)
    {
        var path = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator);
        var currentDirectory = Path.TrimEndingDirectorySeparator(Environment.CurrentDirectory);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var tools = ToolsDirectory;

        var go = ExistingExecutable(configuredGo, "go.exe")
            ?? InDirectory(programFiles, "Go", "bin", "go.exe")
            ?? InDirectory(programFilesX86, "Go", "bin", "go.exe")
            ?? OnPath("go.exe");
        var gopls = InDirectory(tools, "bin", "gopls.exe")
            ?? InDirectory(home, "go", "bin", "gopls.exe")
            ?? OnPath("gopls.exe");
        return (go, gopls);

        string? OnPath(string name)
        {
            foreach (var entry in path)
            {
                var directory = LocalAbsolutePath(entry.Trim().Trim('"'));
                if (directory is null) continue;
                var relative = Path.GetRelativePath(currentDirectory, directory);
                // Never resolve an implicit PATH entry from the current directory or its subtree.
                // If Builder starts at the drive root, only the root itself is excluded.
                if (relative == "." || (currentDirectory != Path.GetPathRoot(currentDirectory)
                    && !Path.IsPathFullyQualified(relative) && relative != ".." && !relative.StartsWith("..\\", StringComparison.Ordinal)))
                    continue;
                if (InDirectory(directory, name) is { } found) return found;
            }
            return null;
        }
    }

    internal static Task<string> DownloadSdkAsync(CancellationToken cancellationToken) =>
        DownloadSdkAsync(RequiredToolsDirectory(), cancellationToken);

    private static async Task<string> DownloadSdkAsync(string tools, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var architecture = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "amd64",
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "386",
            _ => throw new PlatformNotSupportedException("No Go SDK installer is available for this architecture.")
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false })
        {
            MaxResponseContentBufferSize = 1024 * 1024,
            Timeout = Timeout.InfiniteTimeSpan
        };
        var token = timeout.Token;
        using var releases = JsonDocument.Parse(await http.GetByteArrayAsync(Releases, token).ConfigureAwait(false));
        var installer = SelectInstaller(releases.RootElement, architecture);
        var directory = CreateOperationDirectory(tools, "sdk");
        var path = Path.Combine(directory, installer.Filename);
        try
        {
            // The official download endpoint redirects these names to dl.google.com/go.
            using var response = await http.GetAsync(Downloads + installer.Filename, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using (var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                while (true)
                {
                    var count = await input.ReadAsync(buffer, token).ConfigureAwait(false);
                    if (count == 0) break;
                    if (output.Position + count > installer.Size) throw new InvalidDataException("The Go SDK download exceeded its published size.");
                    await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                }
                await VerifyAsync(output, installer, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            VerifiedDownloads[path] = installer;
            return path;
        }
        catch
        {
            TryDeleteDirectory(directory);
            throw;
        }
    }

    internal static async Task InstallSdkAsync(string verifiedPath, CancellationToken cancellationToken)
    {
        await SdkInstallGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!VerifiedDownloads.TryGetValue(verifiedPath, out var installer))
                throw new InvalidOperationException("Download and verify the Go SDK in Builder before installing it.");

            // Deny writes and deletion from re-verification through Windows Installer's exit.
            CheckDirectory(Path.GetDirectoryName(verifiedPath)!);
            await using (var file = new FileStream(verifiedPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
            {
                if ((File.GetAttributes(verifiedPath) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("The verified Go SDK installer has been replaced.");
                await VerifyAsync(file, installer, cancellationToken).ConfigureAwait(false);
                var system = Environment.SystemDirectory;
                var start = new ProcessStartInfo(Path.Combine(system, "msiexec.exe"))
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    WorkingDirectory = system,
                    Arguments = $"/i \"{verifiedPath}\" /norestart"
                };
                cancellationToken.ThrowIfCancellationRequested();
                using var process = StartInstaller(start);
                // Once launched, only Windows Installer's own UI can cancel the transaction.
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                switch (process.ExitCode)
                {
                    case 0: case 3010: break; // Success; 3010 requires a reboot, which we do not launch.
                    case 1602: throw new InvalidOperationException("The Go SDK installation was canceled.");
                    default: throw new InvalidOperationException($"Windows Installer could not install Go (exit code {process.ExitCode}).");
                }
            }
            VerifiedDownloads.TryRemove(verifiedPath, out _);
            TryDeleteInstaller(verifiedPath);
        }
        finally { SdkInstallGate.Release(); }
    }

    internal static Task InstallGoplsAsync(string go, CancellationToken cancellationToken) =>
        InstallGoplsAsync(go, RequiredToolsDirectory(), cancellationToken);

    private static async Task InstallGoplsAsync(string go, string tools, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var executable = ExistingExecutable(go, "go.exe")
            ?? throw new InvalidOperationException("Select an absolute path to an installed Go executable first.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(20));
        var token = timeout.Token;
        var operation = CreateOperationDirectory(tools, "gopls");
        try
        {
            var bin = Directory.CreateDirectory(Path.Combine(operation, "bin")).FullName;
            var installed = Path.Combine(bin, "gopls.exe");
            await RunGoAsync(executable, operation, ["install", $"{GoplsModule}@{GoplsVersion}"], "install gopls", token).ConfigureAwait(false);
            if (!File.Exists(installed)) throw new InvalidOperationException("Go did not produce a gopls executable.");
            var build = await RunGoAsync(executable, operation, ["version", "-m", installed], "verify gopls", token).ConfigureAwait(false);
            if (!HasPinnedBuildInfo(build))
                throw new InvalidDataException("The built gopls executable did not report the pinned module and version.");

            var destination = CreateCheckedDirectory(Path.Combine(tools, "bin"));
            token.ThrowIfCancellationRequested();
            var published = Path.Combine(destination, "gopls.exe");
            File.Move(installed, published, overwrite: true);
            if (ExistingExecutable(published, "gopls.exe") is null)
                throw new InvalidOperationException("The installed gopls executable could not be found in Builder's tools directory.");
        }
        finally { TryDeleteDirectory(operation); }
    }

    private sealed record Installer(string Filename, long Size, byte[] Sha256);

    private static Installer SelectInstaller(JsonElement releases, string architecture)
    {
        JsonElement latest = default;
        Version? latestVersion = null;
        string? releaseName = null;
        foreach (var release in releases.EnumerateArray())
        {
            if (!release.GetProperty("stable").GetBoolean()) continue;
            var name = release.GetProperty("version").GetString();
            if (name is null || !Regex.IsMatch(name, @"\Ago[0-9]+\.[0-9]+\.[0-9]+\z") ||
                !Version.TryParse(name.AsSpan(2), out var version) || (latestVersion is not null && version <= latestVersion)) continue;
            (latest, latestVersion, releaseName) = (release, version, name);
        }
        if (releaseName is null) throw new InvalidDataException("The official Go release feed did not contain a stable release.");

        var expectedName = $"{releaseName}.windows-{architecture}.msi";
        Installer? result = null;
        foreach (var file in latest.GetProperty("files").EnumerateArray())
        {
            if (file.GetProperty("os").GetString() != "windows" || file.GetProperty("arch").GetString() != architecture ||
                file.GetProperty("kind").GetString() != "installer") continue;
            if (result is not null || file.GetProperty("filename").GetString() != expectedName ||
                file.GetProperty("version").GetString() != releaseName || !file.GetProperty("size").TryGetInt64(out var size) ||
                size is <= 0 or > MaxInstallerSize || file.GetProperty("sha256").GetString() is not { Length: 64 } sha256 ||
                !Regex.IsMatch(sha256, @"\A[0-9a-fA-F]{64}\z"))
                throw new InvalidDataException("The official Go release feed contained invalid installer metadata.");
            result = new Installer(expectedName, size, Convert.FromHexString(sha256));
        }
        return result ?? throw new InvalidDataException("The stable Go release did not list a Windows installer for this architecture.");
    }

    private static async Task VerifyAsync(FileStream file, Installer installer, CancellationToken cancellationToken)
    {
        if (file.Length != installer.Size) throw new InvalidDataException("The Go SDK installer did not match its published size.");
        file.Position = 0;
        var digest = await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false);
        if (!CryptographicOperations.FixedTimeEquals(digest, installer.Sha256))
            throw new InvalidDataException("The Go SDK installer did not match its published SHA-256.");
    }

    private static Process StartInstaller(ProcessStartInfo start)
    {
        try { return Process.Start(start) ?? throw new InvalidOperationException("Windows Installer did not start."); }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            throw new InvalidOperationException("Windows Installer approval was canceled.");
        }
    }

    private static async Task<string> RunGoAsync(string go, string operation, string[] arguments, string action, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(go)
        {
            WorkingDirectory = operation,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        // Use only the selected SDK and official, public Go endpoints. In particular, never run
        // VCS helpers or inherit proxy credentials, custom Go flags, workspaces, or toolchain overrides.
        var environment = start.Environment;
        environment.Clear();
        var system = Environment.SystemDirectory;
        environment["SystemRoot"] = Path.GetDirectoryName(system)!;
        environment["WINDIR"] = environment["SystemRoot"];
        environment["PATH"] = system;
        foreach (var key in new[] { "HOME", "USERPROFILE", "LOCALAPPDATA", "APPDATA", "TEMP", "TMP" }) environment[key] = operation;
        environment["GOPATH"] = Path.Combine(operation, "go");
        environment["GOCACHE"] = Path.Combine(operation, "cache");
        environment["GOBIN"] = Path.Combine(operation, "bin");
        environment["GOENV"] = "off";
        environment["GOFLAGS"] = "-modcacherw"; // Make the disposable module cache removable on Windows.
        environment["GOWORK"] = "off";
        environment["GOTOOLCHAIN"] = "local";
        environment["GO111MODULE"] = "on";
        environment["GOPROXY"] = "https://proxy.golang.org";
        environment["GOSUMDB"] = "sum.golang.org";
        environment["GOAUTH"] = "off";
        environment["GOVCS"] = "*:off";
        environment["CGO_ENABLED"] = "0";

        cancellationToken.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Go did not start.");
        process.StandardInput.Close();
        var output = ReadBoundedAsync(process.StandardOutput, cancellationToken);
        var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            await Task.WhenAll(output, errors).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
            throw;
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Go could not {action} (exit code {process.ExitCode}). gopls {GoplsVersion} requires Go 1.27 or newer.");
        return await output.ConfigureAwait(false);
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        const int limit = 4096;
        var result = new System.Text.StringBuilder(limit);
        var buffer = new char[1024];
        int count;
        while ((count = await reader.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            result.Append(buffer, 0, Math.Min(count, limit - result.Length));
        return result.ToString();
    }

    private static bool HasPinnedBuildInfo(string build)
    {
        var path = false;
        var module = false;
        foreach (var line in build.Split('\n'))
        {
            var fields = line.Trim().Split('\t');
            path |= fields is ["path", GoplsModule];
            module |= fields is ["mod", GoplsModule, GoplsVersion, ..];
        }
        return path && module;
    }

    private static string? LocalAbsolutePath(string? path)
    {
        // Reject relative (including drive-relative), UNC, device paths, and alternate data streams.
        if (path is null || path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
            !Path.IsPathFullyQualified(path) || path.AsSpan(2).Contains(':')) return null;
        try { return Path.GetFullPath(path); }
        catch (ArgumentException) { return null; }
        catch (IOException) { return null; }
    }

    private static string? ExistingExecutable(string? candidate, string name) =>
        LocalAbsolutePath(candidate) is { } path && Path.GetFileName(path).Equals(name, StringComparison.OrdinalIgnoreCase) && File.Exists(path)
            ? path : null;

    private static string? InDirectory(string? directory, params string[] segments) =>
        LocalAbsolutePath(directory) is { } root ? ExistingExecutable(Path.Combine(root, Path.Combine(segments)), segments[^1]) : null;

    private static string? ToolsDirectory => LocalAbsolutePath(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)) is { } root
        ? Path.Combine(root, "Everyone Software", "Builder", "Tools", "Go") : null;

    private static string RequiredToolsDirectory() => ToolsDirectory ?? throw new IOException("Builder's local tools directory is unavailable.");

    private static string CreateOperationDirectory(string tools, string purpose) =>
        CreateCheckedDirectory(Path.Combine(tools, $"{purpose}-{Guid.NewGuid():N}"));

    private static string CreateCheckedDirectory(string directory)
    {
        if (Directory.Exists(directory)) { CheckDirectory(directory); return directory; }
        var parent = Path.GetDirectoryName(directory) ?? throw new IOException("Builder's local tools directory is unavailable.");
        CreateCheckedDirectory(parent);
        Directory.CreateDirectory(directory);
        CheckDirectory(directory);
        return directory;
    }

    private static void CheckDirectory(string directory)
    {
        for (var current = new DirectoryInfo(directory); current is not null; current = current.Parent)
            if ((current.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new IOException("Builder's local tools directory is unavailable or redirected.");
    }

    private static void TryDeleteInstaller(string path)
    {
        try { File.Delete(path); Directory.Delete(Path.GetDirectoryName(path)!); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            // Go's module zip extractor can leave read-only files even with a writable cache directory.
            CheckDirectory(path);
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var file in new DirectoryInfo(path).EnumerateFiles("*", options))
                if ((file.Attributes & FileAttributes.ReadOnly) != 0) file.Attributes &= ~FileAttributes.ReadOnly;
            Directory.Delete(path, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
