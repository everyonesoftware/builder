using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using Builder.Extensions.Api;
using Builder.Extensions.Lsp;

namespace Builder.Extensions.Go;

/// <summary>The Go extension, as the host registers it.</summary>
[SupportedOSPlatform("windows")]
public sealed class GoExtension : ISnapshotLanguageExtension, IGuidedServerTool
{
    private const string ConfiguredGoFile = "go-executable.txt";

    // Replaced by tests, which must not depend on what this computer has installed.
    internal static Func<string?, (string? Go, string? Gopls)> DiscoverTools { get; set; } =
        GoToolchain.Discover;

    public string Id => "Go";
    public string Name => "Go";
    public string Summary => "Highlighting, diagnostics, and hover documentation from gopls.";
    public string ModeKey => "go";
    public string ApprovalKey => "Go";
    public string TrustHint => "Go runs your Go toolchain. Only enable it in folders you trust.";
    public string FileConsentDetail =>
        "gopls reads this folder and invokes your Go toolchain. Enable only if you trust this folder.";
    public int MaxSourceLength => GoLanguageServer.MaxSourceLength;
    public string StagedFileName => "buffer.go";
    public bool AllowsChildProcesses => true;
    public bool StopsWhenUnused => true;
    public bool ProvidesDefinitions => false;

    // The Go project's go-logo-white.svg, in the theme's text color.
    public ExtensionIcon Icon { get; } = new(
    [
        new("M16.2 24.1c-.4 0-.5-.2-.3-.5l2.1-2.7c.2-.3.7-.5 1.1-.5h35.7c.4 0 .5.3.3.6l-1.7 2.6c-.2.3-.7.6-1 .6z M1.1 33.3c-.4 0-.5-.2-.3-.5l2.1-2.7c.2-.3.7-.5 1.1-.5h45.6c.4 0 .6.3.5.6l-.8 2.4c-.1.4-.5.6-.9.6z M25.3 42.5c-.4 0-.5-.3-.3-.6l1.4-2.5c.2-.3.6-.6 1-.6h20c.4 0 .6.3.6.7l-.2 2.4c0 .4-.4.7-.7.7z"),
        new("m129.1 22.3c-6.3 1.6-10.6 2.8-16.8 4.4-1.5.4-1.6.5-2.9-1-1.5-1.7-2.6-2.8-4.7-3.8-6.3-3.1-12.4-2.2-18.1 1.5-6.8 4.4-10.3 10.9-10.2 19 .1 8 5.6 14.6 13.5 15.7 6.8.9 12.5-1.5 17-6.6.9-1.1 1.7-2.3 2.7-3.7-3.6 0-8.1 0-19.3 0-2.1 0-2.6-1.3-1.9-3 1.3-3.1 3.7-8.3 5.1-10.9.3-.6 1-1.6 2.5-1.6h36.4c-.2 2.7-.2 5.4-.6 8.1-1.1 7.2-3.8 13.8-8.2 19.6-7.2 9.5-16.6 15.4-28.5 17-9.8 1.3-18.9-.6-26.9-6.6-7.4-5.6-11.6-13-12.7-22.2-1.3-10.9 1.9-20.7 8.5-29.3 7.1-9.3 16.5-15.2 28-17.3 9.4-1.7 18.4-.6 26.5 4.9 5.3 3.5 9.1 8.3 11.6 14.1.6.9.2 1.4-1 1.7z"),
        new("m162.2 77.6c-9.1-.2-17.4-2.8-24.4-8.8-5.9-5.1-9.6-11.6-10.8-19.3-1.8-11.3 1.3-21.3 8.1-30.2 7.3-9.6 16.1-14.6 28-16.7 10.2-1.8 19.8-.8 28.5 5.1 7.9 5.4 12.8 12.7 14.1 22.3 1.7 13.5-2.2 24.5-11.5 33.9-6.6 6.7-14.7 10.9-24 12.8-2.7.5-5.4.6-8 .9zm23.8-40.4c-.1-1.3-.1-2.3-.3-3.3-1.8-9.9-10.9-15.5-20.4-13.3-9.3 2.1-15.3 8-17.5 17.4-1.8 7.8 2 15.7 9.2 18.9 5.5 2.4 11 2.1 16.3-.6 7.9-4.1 12.2-10.5 12.7-19.1z"),
    ]);

    public bool Supports(string filePath) =>
        Path.GetExtension(filePath).Equals(".go", StringComparison.OrdinalIgnoreCase);
    public bool MatchesFolder(string filePath) => Supports(filePath);

    // gopls needs the module, so a file on its own is served with the module or workspace around it.
    public string? StandaloneRoot(string filePath)
    {
        var containing = Path.GetDirectoryName(filePath)!;
        string? module = null;
        for (var folder = new DirectoryInfo(containing); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "go.work"))) return folder.FullName;
            if (File.Exists(Path.Combine(folder.FullName, "go.mod"))) module ??= folder.FullName;
        }
        return module ?? containing;
    }

    public ISnapshotServerPlan PlanFolder(string root, CancellationToken cancellation) => new Plan(root);

    public ISnapshotServerPlan PlanFile(string filePath, string stagedPath) =>
        throw new NotSupportedException("Go serves folders.");

    private sealed class Plan(string root) : ISnapshotServerPlan
    {
        public void Configure(ProcessStartInfo start)
        {
            var workFile = Path.Combine(root, "go.work");
            start.Environment["GOWORK"] = File.Exists(workFile) ? workFile : "off";
        }

        public ISnapshotLanguageServer CreateServer(SnapshotServerLauncher launch) =>
            new GoLanguageServer(root, launch);
    }

    public ISnapshotServerTool Tool => this;
    string ISnapshotServerTool.Name => "gopls";
    string ISnapshotServerTool.SetupGuidance => "";
    bool ISnapshotServerTool.IsSupported => true;

    private static string? ConfiguredGo(string settings)
    {
        try
        {
            var path = File.ReadAllText(Path.Combine(settings, ConfiguredGoFile)).Trim();
            return path.Length == 0 ? null : path;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    bool ISnapshotServerTool.IsInstalled(string settings) =>
        DiscoverTools(ConfiguredGo(settings)) is ({ }, { });

    async Task ISnapshotServerTool.InstallAsync(string settings, CancellationToken cancellation)
    {
        var (go, _) = DiscoverTools(ConfiguredGo(settings));
        await GoToolchain.InstallGoplsAsync(go ??
            throw new InvalidOperationException("Install the Go SDK first."), cancellation)
            .ConfigureAwait(false);
    }

    IVerifiedServerTool ISnapshotServerTool.Open(string settings, CancellationToken cancellation) =>
        DiscoverTools(ConfiguredGo(settings)) is ({ } go, { } gopls)
            ? new Installation(go, gopls)
            : throw new IOException("The Go SDK or gopls wasn't found.");

    ExistingProgram? IGuidedServerTool.Existing =>
        new("Use existing Go…", "Select go.exe", "Go SDK (go.exe)|go.exe");

    void IGuidedServerTool.UseExisting(string settings, string path)
    {
        if (!Path.GetFileName(path).Equals("go.exe", StringComparison.OrdinalIgnoreCase))
            throw new ExtensionRejectedException("Choose the Go SDK’s go.exe executable.");
        try
        {
            Directory.CreateDirectory(settings);
            File.WriteAllText(Path.Combine(settings, ConfiguredGoFile), path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new ExtensionRejectedException("Couldn’t save the Go executable location.");
        }
    }

    GuidedSetupState IGuidedServerTool.Inspect(string settings)
    {
        var (go, gopls) = DiscoverTools(ConfiguredGo(settings));
        ToolComponent[] components =
            [new("Go SDK", go, "Not found"), new("gopls", gopls, "Not installed")];
        if (go is null)
            return new(components,
                "Install the Go SDK and gopls to enable Go features. You can keep editing without them.",
                InstallSdk());
        if (gopls is null)
            return new(components, "The Go SDK is available. Install gopls to enable language features.",
                InstallGopls(go));
        return new(components, "The Go SDK and gopls are available. Go analysis follows your extension " +
            "mode and standalone file approvals.", null);
    }

    private static GuidedSetupStep InstallSdk() => new("Install Go SDK…", "Install Go SDK",
        "Download the official Windows Go SDK installer from go.dev, verify its checksum, and open it? " +
            "Windows will ask you to approve installation.",
        Warn: false,
        async (report, cancellation) =>
        {
            report("Downloading and verifying the Go SDK installer…");
            var installer = await GoToolchain.DownloadSdkAsync(cancellation);
            report("Waiting for the Windows installer to finish…");
            await GoToolchain.InstallSdkAsync(installer, cancellation);
        },
        "Go SDK setup didn’t finish. Try again or choose an existing Go SDK.",
        "Go was not detected. Choose Use existing Go… to locate go.exe.");

    private static GuidedSetupStep InstallGopls(string go) => new("Install gopls", "Install gopls",
        $"Run this Go executable to download and build gopls?\n\n{go}\n\n" +
            "Continue only if you trust this Go SDK.",
        Warn: true,
        async (report, cancellation) =>
        {
            report("Downloading and building gopls with the Go SDK…");
            await GoToolchain.InstallGoplsAsync(go, cancellation);
        },
        "Couldn’t install gopls. Check that your Go SDK is current and that the Go module service is " +
            "reachable, then retry.",
        "gopls was not detected after installation.");

    private sealed class Installation(string go, string gopls) : IVerifiedServerTool
    {
        public ProcessStartInfo CreateStartInfo(string workingDirectory)
        {
            var start = new ProcessStartInfo(gopls)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                WorkingDirectory = Environment.SystemDirectory,
            };
            start.ArgumentList.Add("serve");
            // Do not inherit user Go overrides, auth helpers, compiler wrappers, proxies, VCS config,
            // tool paths, or roaming telemetry configuration. This is defense in depth, not a sandbox.
            start.Environment.Clear();
            foreach (var key in new[] { "SystemRoot", "SystemDrive", "WINDIR", "USERPROFILE",
                "LOCALAPPDATA", "HOMEDRIVE", "HOMEPATH", "TEMP", "TMP" })
                if (Environment.GetEnvironmentVariable(key) is { } value) start.Environment[key] = value;
            start.Environment["PATH"] = Path.GetDirectoryName(go)!;
            start.Environment["PATHEXT"] = ".EXE";
            start.Environment["NoDefaultCurrentDirectoryInExePath"] = "1";
            start.Environment["GOPROXY"] = "off";
            start.Environment["GOTOOLCHAIN"] = "local";
            start.Environment["GOSUMDB"] = "off";
            start.Environment["GOENV"] = "off";
            start.Environment["GOPACKAGESDRIVER"] = "off";
            start.Environment["GOVCS"] = "*:off";
            start.Environment["GOAUTH"] = "off";
            start.Environment["CGO_ENABLED"] = "0";
            start.Environment["GOFLAGS"] = "-buildvcs=false -mod=readonly";
            return start;
        }

        public void Dispose() { }
    }
}
