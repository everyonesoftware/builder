using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.AccessControl;
using System.Security.Principal;
using Builder.Extensions.Rust;
using Builder.Windows.Extensions;

internal static class RustToolchainChecks
{
    internal static async Task RunAsync(string officialArchive)
    {
        var fixture = Directory.CreateTempSubdirectory("builder-rust-tools-");
        try
        {
            var settings = Path.Combine(fixture.FullName, "settings");
            var scratch = fixture.CreateSubdirectory("scratch").FullName;
            var shadow = fixture.CreateSubdirectory("path-shadow").FullName;
            File.WriteAllText(Path.Combine(shadow, "rust-analyzer.exe"), "not Builder's verified executable");
            var oldPath = Environment.GetEnvironmentVariable("PATH");
            try
            {
                Environment.SetEnvironmentVariable("PATH", shadow);
                Require(RustToolchain.Discover(settings) is null, "Rust discovery accepted a PATH candidate.");
            }
            finally { Environment.SetEnvironmentVariable("PATH", oldPath); }

            using (var rejected = new HttpClient(new ArchiveHandler(officialArchive, corrupt: true)))
                await ExpectAsync<InvalidDataException>(() => RustToolchain.InstallAsync(settings, rejected, default));
            Require(RustToolchain.Discover(settings) is null, "Corrupt download was published.");

            using var handler = new ArchiveHandler(officialArchive);
            using var client = new HttpClient(handler);
            string executable = await RustToolchain.InstallAsync(settings, client, default);
            Require(executable == RustToolchain.Discover(settings), "Verified installation was not discovered.");
            Require(executable == await RustToolchain.InstallAsync(settings, client, default) && handler.Requests == 1,
                "Install should reuse the verified payload without a download.");
            Require(Directory.GetFileSystemEntries(Path.GetDirectoryName(executable)!).SequenceEqual([executable]),
                "Published unexpected rust-analyzer files.");
            using (var pin = RustToolchain.OpenVerified(settings, default))
            {
                Require(pin.Executable == executable, "Launch pin changed the verified path.");
                Expect<UnauthorizedAccessException>(() => OpenForWrite(executable));
                Expect<IOException>(() => MoveExecutable(executable));
                var pinnedDirectory = Path.GetDirectoryName(executable)!;
                Expect<IOException>(() => Directory.Move(pinnedDirectory, pinnedDirectory + ".moved"));
                Expect<UnauthorizedAccessException>(() => File.WriteAllText(Path.Combine(Path.GetDirectoryName(executable)!, "unexpected.dll"), "inert"));

                var oldRustc = Environment.GetEnvironmentVariable("RUSTC");
                var oldCargoHome = Environment.GetEnvironmentVariable("CARGO_HOME");
                try
                {
                    Environment.SetEnvironmentVariable("PATH", $";.;{shadow}");
                    Environment.SetEnvironmentVariable("RUSTC", Path.Combine(shadow, "rustc.exe"));
                    Environment.SetEnvironmentVariable("CARGO_HOME", shadow);
                    var start = pin.CreateStartInfo(scratch);
                    Require(start.FileName == executable && start.WorkingDirectory == scratch && !start.UseShellExecute,
                        "Launcher did not use the verified executable and supplied scratch directory.");
                    Require(!start.Environment["PATH"]!.Contains(shadow, StringComparison.OrdinalIgnoreCase) &&
                        (!start.Environment.TryGetValue("RUSTC", out var rustc) || rustc != Path.Combine(shadow, "rustc.exe")) &&
                        (!start.Environment.TryGetValue("CARGO_HOME", out var cargoHome) || cargoHome != shadow) &&
                        start.Environment["RUSTUP_AUTO_INSTALL"] == "0" && start.Environment["RUSTC_WRAPPER"] == "",
                        "Launch environment retained an inherited tool override or allowed rustup installs.");
                    Require(start.Environment["CARGO_HOME"] == scratch && start.Environment["CARGO"] == Path.Combine(scratch, "cargo.exe"),
                        "Rust analysis must not expose the user's Cargo tools to rust-analyzer discovery.");
                    start.ArgumentList.Add("--version");
                    using var process = Process.Start(start) ?? throw new IOException("Could not start verified rust-analyzer.");
                    var version = await process.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(15));
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
                    Require(process.ExitCode == 0 && version.Contains("rust-analyzer", StringComparison.Ordinal),
                        $"The actual verified server did not run: {version}");
                }
                finally
                {
                    Environment.SetEnvironmentVariable("PATH", oldPath);
                    Environment.SetEnvironmentVariable("RUSTC", oldRustc);
                    Environment.SetEnvironmentVariable("CARGO_HOME", oldCargoHome);
                }
            }

            // Move the real file after releasing the pin. A same-length replacement is not enough.
            var length = new FileInfo(executable).Length;
            var payload = Path.GetDirectoryName(executable)!;
            Directory.Move(payload, payload + ".old");
            var copiedPermissions = new DirectoryInfo(payload + ".old").GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            using (var identity = WindowsIdentity.GetCurrent())
            {
                var user = identity.User ?? throw new InvalidOperationException("Test could not identify the current Windows user.");
                Directory.CreateDirectory(payload);
                using (var fake = File.Create(executable)) fake.SetLength(length);
                var fakeFile = new FileInfo(executable);
                var fileOwner = fakeFile.GetAccessControl(AccessControlSections.Owner);
                fileOwner.SetOwner(user);
                fakeFile.SetAccessControl(fileOwner);
                var seal = new DirectorySecurity();
                seal.SetSecurityDescriptorBinaryForm(copiedPermissions.GetSecurityDescriptorBinaryForm(), AccessControlSections.Owner | AccessControlSections.Access);
                new DirectoryInfo(payload).SetAccessControl(seal);
            }
            Require(RustToolchain.Discover(settings) is null, "Discovery accepted a same-length replacement.");
            Require(Expect<IOException>(() => RustToolchain.OpenVerified(settings, default).Dispose()).Message.Contains("checksum", StringComparison.Ordinal),
                "The independently sealed replacement did not reach the executable digest check.");
            Require(await RustToolchain.InstallAsync(settings, client, default) == executable && handler.Requests == 2,
                "Installation could not repair the rejected payload.");
        }
        finally { fixture.Delete(recursive: true); }
        Console.WriteLine("PASS Rust installer, launch pin, and environment (official Windows x64 asset)");
    }

    private static void OpenForWrite(string path)
    {
        using var file = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
    }

    private static void MoveExecutable(string path) => File.Move(path, path + ".moved");

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static T Expect<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T error) { return error; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private sealed class ArchiveHandler(string path, bool corrupt = false) : HttpMessageHandler
    {
        internal int Requests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            Require(request.RequestUri?.AbsoluteUri == "https://github.com/rust-lang/rust-analyzer/releases/download/2026-12-21/rust-analyzer-x86_64-pc-windows-msvc.zip",
                "Download did not use the pinned upstream asset.");
            if (!corrupt) return new(HttpStatusCode.OK) { Content = new StreamContent(File.OpenRead(path)) };
            var bytes = await File.ReadAllBytesAsync(path, token);
            bytes[0] ^= 1;
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        }
    }
}
