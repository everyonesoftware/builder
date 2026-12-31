using System.Runtime.Versioning;
using Builder.Extensions.Api;
using Builder.Extensions.Files;
using Builder.Extensions.Lsp;

namespace Builder.Extensions.Rust;

/// <summary>The Rust extension, as the host registers it.</summary>
[SupportedOSPlatform("windows")]
public sealed class RustExtension : ISnapshotLanguageExtension, ISnapshotServerTool
{
    private const string CargoManifest = "Cargo.toml";

    public string Id => "Rust";
    public string Name => "Rust";
    public string Summary => "Highlighting, diagnostics, hover, and definitions from rust-analyzer.";
    public string ModeKey => "rust";
    public string ApprovalKey => "Rust";
    public string TrustHint => "Rust runs rust-analyzer on source in approved folders. Builder does not run " +
        "Cargo or build scripts for analysis. This is not a filesystem sandbox. Only enable Rust in folders " +
        "you trust.";
    public string FileConsentDetail => "Builder sends its text to rust-analyzer from a private session " +
        "directory, without loading its Cargo project. This is not a sandbox.";
    public int MaxSourceLength => RustLanguageServer.MaxSourceLength;
    public string StagedFileName => "buffer.rs";

    public ExtensionIcon Icon { get; } = new(
    [
        new("M 18,0 L 32,6 36,18 30,31 18,36 5,30 0,18 5,6 Z M 18,3 L 7,8 3,18 8,28 18,33 28,29 33,18 " +
            "30,8 Z M 10,9 L 21,9 Q 27,9 27,15 Q 27,19 23,21 L 28,27 23,27 18,21 14,21 14,27 10,27 Z " +
            "M 14,13 L 14,17 20,17 Q 23,17 23,15 Q 23,13 20,13 Z"),
    ], EvenOdd: true);

    public bool Supports(string filePath) => RustLanguageServer.Supports(filePath);
    public bool MatchesFolder(string filePath) => Supports(filePath) || IsManifest(filePath);
    public string MatchLabel(string filePath) =>
        IsManifest(filePath) ? CargoManifest : Path.GetExtension(filePath).ToLowerInvariant();

    private static bool IsManifest(string path) =>
        Path.GetFileName(path).Equals(CargoManifest, StringComparison.Ordinal);

    public ISnapshotServerPlan PlanFolder(string root, CancellationToken cancellation)
    {
        var identity = LocalFile.DirectoryIdentity(root) ??
            throw new IOException("The approved folder is unavailable.");
        var graph = RustWorkspaceGraphBuilder.Build(root, identity, cancellation);
        var project = graph.ToJson();
        return new Plan(launch => new RustLanguageServer(graph.RootDirectory, workspace: true,
            launch.Invoke, workspaceProject: project));
    }

    public ISnapshotServerPlan PlanFile(string filePath, string stagedPath) => new Plan(launch =>
        new RustLanguageServer(filePath, workspace: false, launch.Invoke, standaloneServerPath: stagedPath));

    private sealed class Plan(Func<SnapshotServerLauncher, ISnapshotLanguageServer> create) : ISnapshotServerPlan
    {
        public ISnapshotLanguageServer CreateServer(SnapshotServerLauncher launch) => create(launch);
    }

    public ISnapshotServerTool Tool => this;
    string ISnapshotServerTool.Name => "rust-analyzer";
    string ISnapshotServerTool.SetupGuidance => RustToolchain.ToolchainGuidance;
    bool ISnapshotServerTool.IsSupported => RustToolchain.IsSupported;
    bool ISnapshotServerTool.IsInstalled(string settings) => RustToolchain.Discover(settings) is not null;
    Task ISnapshotServerTool.InstallAsync(string settings, CancellationToken cancellation) =>
        RustToolchain.InstallAsync(settings, cancellation);
    IVerifiedServerTool ISnapshotServerTool.Open(string settings, CancellationToken cancellation) =>
        RustToolchain.OpenVerified(settings, cancellation);
}
