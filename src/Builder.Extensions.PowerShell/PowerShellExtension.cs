using System.Diagnostics;
using System.Runtime.Versioning;
using Builder.Extensions.Api;
using Builder.Extensions.Lsp;

namespace Builder.Extensions.PowerShell;

/// <summary>The PowerShell extension, as the host registers it.</summary>
[SupportedOSPlatform("windows")]
public sealed class PowerShellExtension : ISnapshotLanguageExtension, IRepairableServerTool
{
    public string Id => "PowerShell";
    public string Name => "PowerShell";
    public string Summary => "Microsoft PowerShell Editor Services for diagnostics, semantic colors, " +
        "and definition navigation.";
    public string ModeKey => "powershell-editor-services";
    public string ApprovalKey => "PowerShellEditorServices";
    public string TrustHint => "PowerShell Editor Services can load modules while analyzing scripts. " +
        "Only enable it in folders you trust.";
    public string FileConsentDetail => TrustHint;
    public int MaxSourceLength => PowerShellLanguageServer.MaxSourceLength;
    public string StagedFileName => "buffer.ps1";
    public bool AllowsChildProcesses => true;
    public bool UsesScriptColors => true;
    public string? NoResultNotice =>
        "PowerShell cannot analyze this file while an open path differs only by case.";

    public ExtensionIcon Icon { get; } = new(
    [
        new(IconShape.RoundedRectangle(0, 0, 48, 48, 11), Fill: "#233954"),
        new(IconShape.RoundedRectangle(7, 11, 34, 26, 5), Stroke: "#96BCE7", StrokeWidth: 2.3),
        new("m14 20 5 5-5 5m10 0h9", Stroke: "#E0EFFF", StrokeWidth: 2.8),
    ]);

    public bool Supports(string filePath) => PowerShellLanguageServer.Supports(filePath);
    public bool MatchesFolder(string filePath) => Supports(filePath);

    public ISnapshotServerPlan PlanFolder(string root, CancellationToken cancellation) =>
        new Plan(root, workspace: true);

    public ISnapshotServerPlan PlanFile(string filePath, string stagedPath) =>
        new Plan(Path.GetDirectoryName(filePath)!, workspace: false);

    private sealed class Plan(string root, bool workspace) : ISnapshotServerPlan
    {
        public IReadOnlyList<string> SessionFiles => [PowerShellToolchain.SessionDetailsFile];

        public void Configure(ProcessStartInfo start)
        {
            if (workspace) start.WorkingDirectory = root;
        }

        public ISnapshotLanguageServer CreateServer(SnapshotServerLauncher launch) =>
            new PowerShellLanguageServer(root, workspace, launch);
    }

    public ISnapshotServerTool Tool => this;
    string ISnapshotServerTool.Name => "PowerShell Editor Services";
    string ISnapshotServerTool.SetupGuidance => "";
    bool ISnapshotServerTool.IsSupported => PowerShellToolchain.IsSupported;
    bool ISnapshotServerTool.IsInstalled(string settings) =>
        PowerShellToolchain.Discover(settings) is not null;
    Task ISnapshotServerTool.InstallAsync(string settings, CancellationToken cancellation) =>
        PowerShellToolchain.InstallAsync(settings, cancellation);
    IVerifiedServerTool ISnapshotServerTool.Open(string settings, CancellationToken cancellation) =>
        PowerShellToolchain.VerifyInstalled(settings, cancellation) ??
        throw new IOException("The installed PowerShell payload could not be verified.");

    string IRepairableServerTool.Source => "GitHub";
    string IRepairableServerTool.Package =>
        $"PowerShell Editor Services {PowerShellToolchain.ServerVersion} and " +
        $"PowerShell {PowerShellToolchain.RuntimeVersion}";
    string IRepairableServerTool.Requirements =>
        "Install downloads the official archives from GitHub (about 136 MB).";
    bool IRepairableServerTool.HasInstallation(string settings) =>
        PowerShellToolchain.HasInstallationDirectory(settings);
    string? IRepairableServerTool.Verify(string settings, CancellationToken cancellation) =>
        PowerShellToolchain.Discover(settings, cancellation)?.Runtime;
    async Task<string> IRepairableServerTool.InstallAsync(string settings, bool reinstall,
        CancellationToken cancellation) =>
        (await PowerShellToolchain.InstallAsync(settings, cancellation, reinstall)
            .ConfigureAwait(false)).Runtime;
}
