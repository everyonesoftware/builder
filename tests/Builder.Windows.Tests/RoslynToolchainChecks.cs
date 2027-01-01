using Builder.Extensions.CSharp;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using Builder.Windows.Extensions;

internal static class RoslynToolchainChecks
{
    private const string ExecutableName = "Microsoft.CodeAnalysis.LanguageServer.exe";
    private const string Payload = "tools/net10.0/win-x64/";

    internal static async Task RunAsync()
    {
        await VerifyInstallAndRediscoveryAsync();
        await RejectSameSizeUnverifiedBytesAsync();
        await CancelStreamingDownloadAsync();
        Console.WriteLine("PASS Roslyn verified app-local installation, rediscovery, checksum rejection and canceled-download cleanup");
    }

    private static async Task VerifyInstallAndRediscoveryAsync()
    {
        var root = Directory.CreateTempSubdirectory("builder-roslyn-");
        try
        {
            var package = Package();
            using var response = new PackageResponse(package);
            using var client = new HttpClient(response, disposeHandler: false);
            var expected = Path.Combine(root.FullName, "tools", "roslyn", "5.13.0-1.26514.10", "win-x64", ExecutableName);
            Require(RoslynToolchain.Discover(root.FullName) is null, "Empty settings must not discover Roslyn.");
            var path = await RoslynToolchain.InstallAsync(root.FullName, client, package.Length,
                Convert.ToHexString(SHA256.HashData(package)), CancellationToken.None);
            Require(path == expected && File.ReadAllText(path) == "fixture server", "Install did not publish the exact verified payload path.");
            Require(RoslynToolchain.Discover(root.FullName) == path, "Discovery must find the app-managed installation.");
            var reused = await RoslynToolchain.InstallAsync(root.FullName, client, package.Length,
                Convert.ToHexString(SHA256.HashData(package)), CancellationToken.None);
            Require(reused == path && response.RequestCount == 1, "A complete app-managed install must be reused without another download.");
            File.WriteAllText(path, "truncated");
            Require(RoslynToolchain.Discover(root.FullName) is null, "Truncated payload files must invalidate discovery.");
            var repaired = await RoslynToolchain.InstallAsync(root.FullName, client, package.Length,
                Convert.ToHexString(SHA256.HashData(package)), CancellationToken.None);
            Require(repaired == expected && File.ReadAllText(repaired) == "fixture server" && response.RequestCount == 2,
                "An invalid installation must be replaceable by another verified installation.");
            File.WriteAllText(path, "corrupt server");
            Require(RoslynToolchain.Discover(root.FullName) == expected, "A same-length corruption is not detected by structural discovery.");
            var reinstalled = await RoslynToolchain.InstallAsync(root.FullName, client, package.Length,
                Convert.ToHexString(SHA256.HashData(package)), CancellationToken.None, reinstall: true);
            Require(reinstalled == expected && File.ReadAllText(reinstalled) == "fixture server" && response.RequestCount == 3,
                "Reinstall must download and replace a same-length corrupted executable.");
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task RejectSameSizeUnverifiedBytesAsync()
    {
        var root = Directory.CreateTempSubdirectory("builder-roslyn-reject-");
        try
        {
            var package = Package();
            var expectedHash = Convert.ToHexString(SHA256.HashData(package));
            // Damage the end-of-central-directory signature without changing length. A
            // ZIP error here would show unverified bytes reached the archive parser.
            package[^22] ^= 1;
            using var client = new HttpClient(new PackageResponse(package));
            try
            {
                await RoslynToolchain.InstallAsync(root.FullName, client, package.Length, expectedHash, CancellationToken.None);
                throw new InvalidOperationException("Installation accepted a package with a mismatched checksum.");
            }
            catch (InvalidDataException error) when (error.Message.Contains("pinned checksum", StringComparison.Ordinal)) { }
            RequireUnpublished(root);
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task CancelStreamingDownloadAsync()
    {
        var root = Directory.CreateTempSubdirectory("builder-roslyn-cancel-");
        using var cancellation = new CancellationTokenSource();
        try
        {
            var package = Package();
            var source = new PendingStream(package);
            using var client = new HttpClient(new PackageResponse(new StreamContent(source)));
            var installing = RoslynToolchain.InstallAsync(root.FullName, client, package.Length,
                Convert.ToHexString(SHA256.HashData(package)), cancellation.Token);
            await source.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            try
            {
                await installing;
                throw new InvalidOperationException("A canceled download must not report a completed install.");
            }
            catch (OperationCanceledException) { }
            RequireUnpublished(root);
        }
        finally
        {
            cancellation.Cancel();
            root.Delete(recursive: true);
        }
    }

    private static void RequireUnpublished(DirectoryInfo root)
    {
        Require(RoslynToolchain.Discover(root.FullName) is null, "A failed install must not turn up in discovery.");
        Require(!Directory.EnumerateFileSystemEntries(Path.Combine(root.FullName, "tools", "roslyn")).Any(),
            "No version directory or temporary files may remain after a rejected install.");
    }

    private static byte[] Package()
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add(Payload + ExecutableName, "fixture server");
            Add(Payload + "Microsoft.CodeAnalysis.LanguageServer.dll", "fixture DLL");
            Add(Payload + "Microsoft.CodeAnalysis.LanguageServer.deps.json", "{}");
            Add(Payload + "Microsoft.CodeAnalysis.LanguageServer.runtimeconfig.json", "{}");
            Add("ThirdPartyNotices.rtf", "fixture notice");

            void Add(string path, string contents)
            {
                using var writer = new StreamWriter(zip.CreateEntry(path).Open());
                writer.Write(contents);
            }
        }
        return stream.ToArray();
    }

    private sealed class PendingStream(byte[] package) : MemoryStream(package)
    {
        internal TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == 0) return await base.ReadAsync(buffer[..1], cancellationToken);
            Waiting.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private sealed class PackageResponse(Func<HttpContent> content) : HttpMessageHandler
    {
        internal PackageResponse(byte[] package) : this(() => new ByteArrayContent(package)) { }
        internal PackageResponse(HttpContent content) : this(() => content) { }
        internal int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            RequestCount++;
            Require(request.RequestUri?.AbsoluteUri == "https://api.nuget.org/v3-flatcontainer/roslyn-language-server.win-x64/5.13.0-1.26514.10/roslyn-language-server.win-x64.5.13.0-1.26514.10.nupkg",
                "Download must target the exact pinned NuGet package.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content() });
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
