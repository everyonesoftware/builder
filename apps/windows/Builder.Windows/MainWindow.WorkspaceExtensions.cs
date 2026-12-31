using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Builder.Extensions.Files;
using Builder.Extensions.PowerShell;
using Builder.Windows.Extensions;
using FilePath = System.IO.Path;

namespace Builder.Windows;

public partial class MainWindow
{
    private const string WorkspaceGoTrustHint = "Go runs your Go toolchain. Only enable it in folders you trust.";
    // Identifiers of the extensions the app names itself. The rest arrive in BuiltInExtensions.
    private static class WorkspaceLanguage
    {
        internal const string Json = "Json", MsBuild = "MsBuild",
            CSharp = Builder.Extensions.CSharp.CSharpExtension.ExtensionId, PowerShell = "PowerShell",
            WebScript = "WebScript", Go = "Go";
    }
    private enum ExtensionScanStatus { Complete, Incomplete, Capped }
    private sealed record WorkspaceLanguageInfo(string Language, string Name, FrameworkElement Artwork,
        Func<string, bool> Matches, Action<string, TabItem, FileDocumentView> Analyze,
        Action<FileDocumentView> Clear);
    private sealed class LanguageMatches
    {
        internal int Count;
        internal string? FirstPath;
        internal SortedSet<string> Suffixes { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly Dictionary<string, Dictionary<string, bool>> workspaceExtensionStates = new(StringComparer.Ordinal);
    private WorkspaceLanguageInfo[] workspaceLanguages = [];
    private Dictionary<string, LanguageMatches> workspaceExtensionMatches = [];
    private readonly Dictionary<string, string> workspaceExtensionPreviews = [];
    private CancellationTokenSource? workspaceExtensionDiscovery;
    private readonly Dictionary<string, (Border Row, CheckBox Toggle, TextBlock Match)> workspaceExtensionRows = [];
    private string workspaceExtensionApprovalDirectory = "";
    private string? appliedWorkspaceExtensionRoot;
    private ExplorerFolder? appliedWorkspaceExtensionFolder;
    private LocalFile.Identity? appliedWorkspaceExtensionIdentity;
    private volatile GoApproval? workspaceGoApproval;
    private bool workspaceHasGo;
    private readonly DispatcherTimer workspaceExtensionRefresh = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
    private long workspaceExtensionRevision = -1;
    private long activeWorkspaceExtensionRevision = -1;
    private long workspaceGoPresenceRevision = -1;
    private ExtensionScanStatus workspaceExtensionScanStatus;
    private bool workspaceGoAbsenceVerified;
    private bool scanningWorkspaceExtensions;
    private bool syncingWorkspaceSwitches;
    private string? workspaceExtensionWriteError;
    internal Func<CancellationToken, Task>? BeforeWorkspaceExtensionScan { get; set; }
    internal Action<string, CancellationToken>? AfterFirstWorkspaceExtensionMatch { get; set; }
    internal int WorkspaceExtensionScanLimit { get; set; } = 100_000;
    private bool WorkspaceExtensionFlyoutOpen => WorkspaceExtensionPopup.Visibility == Visibility.Visible;

    private void InitializeWorkspaceExtensions(string settingsDirectory)
    {
        CSharpExtensionName.Text = csharp.Name;
        CSharpExtensionSummary.Text = csharp.Summary;
        CSharpExtensionSummary.ToolTip = csharp.Summary;
        workspaceLanguages =
        [
            .. BuiltInExtensions.Documents.Select(extension => new WorkspaceLanguageInfo(extension.Id, extension.Name,
                AddExtensionPageRow(extension), extension.Supports,
                (path, tab, view) => AnalyzeDocument(extension, path, tab, view), view => ClearDocumentAnalysis(extension, view))),
            new(WorkspaceLanguage.MsBuild, "MSBuild", MsBuildExtensionIcon, MsBuildAnalysis.Supports, AnalyzeMsBuild, view => view.ShowMsBuild(null)),
            new(csharp.Id, csharp.Name, CSharpExtensionIcon, csharp.MatchesFolder, AnalyzeCSharp, ClearCSharp),
            new(WorkspaceLanguage.PowerShell, "PowerShell", PowerShellExtensionIcon, PowerShellLanguageServer.Supports, AnalyzePowerShell, ClearPowerShellView),
            new(WorkspaceLanguage.WebScript, "TypeScript / JavaScript", WebScriptExtensionIcon, path => WebScriptAnalysis.GrammarFor(path) is not null,
                AnalyzeStandaloneSyntax, view => view.ShowSyntax(null)),
            new(WorkspaceLanguage.Go, "Go", GoExtensionIcon, IsGo, AnalyzeGo, ClearGoView),
            .. snapshotLanguages.Select(language => new WorkspaceLanguageInfo(language.Id, language.Name,
                AddSnapshotLanguageControls(language), language.Extension.MatchesFolder, AnalyzeSnapshot,
                ClearSnapshotView)),
        ];
        workspaceExtensionApprovalDirectory = FilePath.Combine(settingsDirectory, "workspace-extension-approvals");
        workspaceExtensionRefresh.Tick += (_, _) =>
        {
            workspaceExtensionRefresh.Stop();
            if (appliedWorkspaceExtensionRoot is { } root && appliedWorkspaceExtensionFolder is { } folder)
                _ = DiscoverWorkspaceExtensionsAsync(root, folder);
        };
        WorkspaceExtensionMaster.Checked += ToggleAllWorkspaceExtensions;
        WorkspaceExtensionMaster.Unchecked += ToggleAllWorkspaceExtensions;
        PreviewMouseDown += (_, _) =>
        {
            if (WorkspaceExtensionFlyoutOpen && !WorkspaceExtensionPopup.IsMouseOver && !WorkspaceExtensionButtons.IsMouseOver)
                CloseWorkspaceExtensionPopup();
        };
        Deactivated += (_, _) => CloseWorkspaceExtensionPopup();
        ((FrameworkElement)Content).SizeChanged += (_, _) => PositionWorkspaceExtensionPopup();
        InitializeTitleBar();
    }

    internal static bool IsInExtensionFolder(string root, string path)
    {
        if (path.Length <= root.Length ||
            (!FilePath.EndsInDirectorySeparator(root) && path[root.Length] != FilePath.DirectorySeparatorChar)) return false;
        if (path.StartsWith(root, StringComparison.Ordinal)) return true;
        return path.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
            LocalFile.DirectoryIdentity(root) is { } identity && LocalFile.DirectoryIdentity(path[..root.Length]) == identity;
    }

    private string? ExtensionFolderFor(string path) => appliedWorkspaceExtensionRoot is { } active &&
        IsInExtensionFolder(active, path) ? active : workspaceExtensionStates.Keys.Where(root => IsInExtensionFolder(root, path)).MaxBy(root => root.Length);

    private bool WorkspaceAllows(string language, string path) => ModeFor(language) switch
    {
        ExtensionMode.Disabled => false,
        ExtensionMode.AlwaysEnabled => true,
        // The legacy approval boundary applies to opened workspaces. Outside them, offline
        // analysis is still available and Go still has its independent standalone consent.
        _ => ExtensionFolderFor(path) is not { } folder || workspaceExtensionStates[folder].GetValueOrDefault(language)
    };

    private void ResetWorkspaceExtensionDiscovery()
    {
        workspaceExtensionRefresh.Stop();
        workspaceGoIdle.Stop();
        workspaceExtensionRevision = -1;
        activeWorkspaceExtensionRevision = -1;
        workspaceGoPresenceRevision = -1;
        workspaceGoAbsenceVerified = false;
        StopRequest(ref workspaceExtensionDiscovery);
        workspaceGoApprovalMonitor.Stop();
        CloseWorkspaceExtensionPopup();
        workspaceExtensionMatches = [];
        workspaceExtensionPreviews.Clear();
        workspaceHasGo = false;
        SetWorkspaceExtensionScanning(false);
        // Keep the previous root for document refresh, but make it ineligible before
        // refreshing Go views; Always enabled must not restart the folder we are leaving.
        appliedWorkspaceExtensionFolder = null;
        StopPowerShellServers(resetConsent: true);
        ClearPowerShellDocuments();
        StopSnapshotServers();
        ClearSnapshotDocuments();
        ResetCSharpFolder();
        if (workspaceGoApproval is { } approved)
        {
            workspaceGoApproval = null;
            workspaceGoError = null;
            StopGoWorkspace(approved.Root);
            RefreshWorkspaceExtensionDocuments(workspaceLanguages.Single(entry => entry.Language == WorkspaceLanguage.Go), approved.Root);
        }
    }

    private void ApplyWorkspaceExtensionScope(string? openedPath)
    {
        var previous = appliedWorkspaceExtensionRoot;
        var root = openedPath is null ? null : KnownWorkspaceExtensionRoot(openedPath);
        appliedWorkspaceExtensionRoot = root;
        appliedWorkspaceExtensionFolder = root is null ? null : workspaceFolder;
        appliedWorkspaceExtensionIdentity = openedPath is null ? null : LocalFile.DirectoryIdentity(openedPath);
        if (root is not null)
        {
            workspaceExtensionStates.TryAdd(root, []);
            StopStandaloneGoForWorkspace(root);
            LoadWorkspaceExtensionApprovals(root);
            // Explorer already read the top level. Don't wait for the recursive flyout scan
            // to tell us about a Go file it has already found.
            var topLevelGo = appliedWorkspaceExtensionFolder?.Children.Select(node => node.Entry).FirstOrDefault(entry =>
                entry is { IsFolder: false } && IsGo(entry.Path) && IsRegularExtensionFile(entry.Path));
            workspaceHasGo = topLevelGo is not null && IsLocalExtensionDirectory(root);
            RestoreWorkspaceGo(workspaceHasGo && appliedWorkspaceExtensionFolder is { } sourceFolder && topLevelGo is { } source
                ? new GoWarmupEvidence(sourceFolder, source.Path, sourceFolder.InventoryRevision) : null);
            RestoreCSharpFolder();
            RestorePowerShellFolder();
            RestoreSnapshotFolders();
            if (appliedWorkspaceExtensionIdentity is not null) workspaceGoApprovalMonitor.Start();
        }
        foreach (var language in workspaceLanguages)
        {
            if (language.Language == WorkspaceLanguage.PowerShell || SnapshotLanguageNamed(language.Language) is not null)
            {
                RefreshWorkspaceExtensionDocuments(language);
                continue;
            }
            if (root is not null) RefreshWorkspaceExtensionDocuments(language, root);
            if (previous is not null && !string.Equals(previous, root, StringComparison.Ordinal))
                RefreshWorkspaceExtensionDocuments(language, previous, except: root);
        }
        if (root is not null && appliedWorkspaceExtensionFolder is { } folder)
        {
            SetWorkspaceExtensionScanning(true);
            RenderWorkspaceExtensions();
            _ = DiscoverWorkspaceExtensionsAsync(root, folder);
        }
    }

    private string WorkspaceExtensionApprovalPath(LocalFile.Identity id, string language) =>
        FilePath.Combine(workspaceExtensionApprovalDirectory,
            $"{id.Volume:x16}-{id.High:x16}-{id.Low:x16}.{ApprovalKind(language)}");

    private static string ApprovalKind(string language) => language switch
    {
        WorkspaceLanguage.CSharp => BuiltInExtensions.CSharp.ApprovalKey,
        WorkspaceLanguage.PowerShell => "PowerShellEditorServices",
        _ => BuiltInExtensions.SnapshotServers.FirstOrDefault(extension => extension.Id == language)
            ?.ApprovalKey ?? language
    };

    private void LoadWorkspaceExtensionApprovals(string root)
    {
        var states = workspaceExtensionStates[root];
        foreach (var entry in workspaceLanguages)
        {
            var approved = HasWorkspaceExtensionApproval(root, entry.Language);
            if (approved || states.ContainsKey(entry.Language)) states[entry.Language] = approved;
        }
    }

    private bool HasWorkspaceExtensionApproval(string root, string language)
    {
        if (appliedWorkspaceExtensionIdentity is not { } id) return false;
        return HasApprovalFile(root, WorkspaceExtensionApprovalPath(id, language));
    }

    private static bool HasApprovalFile(string root, string path)
    {
        try
        {
            // Use the directory ID before comparing casing so distinct folders never share approval.
            return File.Exists(path) && string.Equals(File.ReadAllText(path), root, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (IsFileError(error)) { return false; }
    }

    private void SaveWorkspaceExtensionApproval(string root, LocalFile.Identity id, string language, bool enabled)
    {
        var path = WorkspaceExtensionApprovalPath(id, language);
        if (!enabled)
        {
            try { File.Delete(path); }
            catch (DirectoryNotFoundException) { }
            return;
        }
        Directory.CreateDirectory(workspaceExtensionApprovalDirectory);
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, root);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (IsFileError(error)) { }
        }
    }

    private string KnownWorkspaceExtensionRoot(string path)
    {
        if (workspaceExtensionStates.ContainsKey(path)) return path;
        var candidates = workspaceExtensionStates.Keys.Where(root => root.Equals(path, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (candidates.Length == 0 || LocalFile.DirectoryIdentity(path) is not { } actual) return path;
        return candidates.FirstOrDefault(root => LocalFile.DirectoryIdentity(root) == actual) ?? path;
    }

    private void QueueWorkspaceExtensionRefresh(ExplorerFolder folder)
    {
        var revision = folder.InventoryRevision;
        if (folder != appliedWorkspaceExtensionFolder || revision == workspaceExtensionRevision || revision == activeWorkspaceExtensionRevision) return;
        ClearWorkspaceExtensionPreviews();
        workspaceGoIdle.Stop();
        workspaceExtensionRefresh.Stop();
        workspaceExtensionRefresh.Start();
    }

    private async Task DiscoverWorkspaceExtensionsAsync(string root, ExplorerFolder folder)
    {
        var revision = folder.InventoryRevision;
        if (revision == workspaceExtensionRevision || revision == activeWorkspaceExtensionRevision) return;
        var token = ReplaceRequest(ref workspaceExtensionDiscovery);
        activeWorkspaceExtensionRevision = revision;
        ClearWorkspaceExtensionPreviews();
        var identity = appliedWorkspaceExtensionIdentity;
        var initial = scanningWorkspaceExtensions;
        var limit = WorkspaceExtensionScanLimit;
        Dictionary<string, LanguageMatches> matches;
        ExtensionScanStatus status;
        string? goFile;
        var published = false;
        try
        {
            if (BeforeWorkspaceExtensionScan is { } beforeScan) await beforeScan(token);
            (matches, status, goFile) = await Task.Run(() => ScanWorkspaceExtensionNames(root, token, limit, (language, path, suffix) =>
            {
                _ = Dispatcher.InvokeAsync(() =>
                {
                    if (published || !IsCurrentScan()) return;
                    var preview = !workspaceExtensionMatches.ContainsKey(language) && (initial || !WorkspaceExtensionApproved(language));
                    var warmupGo = initial && language == WorkspaceLanguage.Go;
                    var warmupPowerShell = initial && language == WorkspaceLanguage.PowerShell &&
                        ModeFor(language) == ExtensionMode.AlwaysEnabled;
                    var warmupSnapshot = initial && ModeFor(language) == ExtensionMode.AlwaysEnabled
                        ? SnapshotLanguageNamed(language) : null;
                    if (!preview && !warmupGo && !warmupPowerShell && warmupSnapshot is null) return;
                    if (identity is { } id && LocalFile.DirectoryIdentity(root) != id || !IsCurrentScan()) return;
                    if (preview)
                    {
                        workspaceExtensionPreviews.Add(language, suffix);
                        if (ModeFor(language) == ExtensionMode.FolderApproval)
                        {
                            RenderWorkspaceExtensions();
                            AnnounceWorkspaceExtensionUpdate(WorkspaceExtensionCount);
                        }
                    }
                    if (warmupGo && scanningWorkspaceExtensions && IsRegularExtensionFile(path) &&
                        IsLocalExtensionDirectory(FilePath.GetDirectoryName(path)!) && IsCurrentScan())
                        FoundWorkspaceGo(new GoWarmupEvidence(folder, path, revision));
                    if (warmupPowerShell && IsCurrentScan()) RestorePowerShellFolder(path);
                    if (warmupSnapshot is not null && IsCurrentScan()) RestoreSnapshotFolder(warmupSnapshot, path);
                });
            }), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        if (!IsCurrentScan()) return;
        if (identity is { } id && LocalFile.DirectoryIdentity(root) != id)
            (matches, status, goFile) = ([], ExtensionScanStatus.Incomplete, null);
        var changed = scanningWorkspaceExtensions || workspaceExtensionPreviews.Count != 0 ||
            matches.Count != workspaceExtensionMatches.Count || matches.Any(pair =>
            !workspaceExtensionMatches.TryGetValue(pair.Key, out var old) || old.Count != pair.Value.Count || !old.Suffixes.SetEquals(pair.Value.Suffixes));
        if (!IsCurrentScan()) return;
        published = true;
        activeWorkspaceExtensionRevision = -1;
        workspaceExtensionPreviews.Clear();
        workspaceExtensionMatches = matches;
        workspaceExtensionRevision = revision;
        workspaceExtensionScanStatus = status;
        SetWorkspaceExtensionScanning(false);
        workspaceHasGo = goFile is not null;
        workspaceGoAbsenceVerified = !workspaceHasGo && status == ExtensionScanStatus.Complete;
        if (initial && goFile is not null && IsCurrentScan()) FoundWorkspaceGo(new GoWarmupEvidence(folder, goFile, revision));
        if (initial && IsCurrentScan()) RestoreCSharpFolder(useInventory: true);
        if (initial && IsCurrentScan()) RestorePowerShellFolder();
        if (initial && IsCurrentScan()) RestoreSnapshotFolders();
        UpdateWorkspaceGoIdle();
        UpdateCSharpIdle();
        if (changed)
        {
            RenderWorkspaceExtensions();
            AnnounceWorkspaceExtensionUpdate(WorkspaceExtensionStatus.Visibility == Visibility.Visible ? WorkspaceExtensionStatus : WorkspaceExtensionCount);
        }

        bool IsCurrentScan() => !token.IsCancellationRequested && workspaceFolder == folder &&
            revision == folder.InventoryRevision;
    }

    private void ClearWorkspaceExtensionPreviews()
    {
        if (workspaceExtensionPreviews.Count == 0) return;
        workspaceExtensionPreviews.Clear();
        RenderWorkspaceExtensions();
    }

    private void EnsureWorkspaceGoPresence()
    {
        if (workspaceExtensionScanStatus != ExtensionScanStatus.Capped || workspaceHasGo || workspaceGoAbsenceVerified ||
            appliedWorkspaceExtensionFolder is not { } folder || workspaceFolder != folder ||
            appliedWorkspaceExtensionRoot is not { } root || !goServers.ContainsKey(root) ||
            appliedWorkspaceExtensionIdentity is not { } identity || workspaceExtensionDiscovery is not { } request) return;
        var revision = workspaceExtensionRevision;
        if (revision < 0 || revision == workspaceGoPresenceRevision || revision != folder.InventoryRevision) return;
        workspaceGoPresenceRevision = revision;
        _ = VerifyWorkspaceGoPresenceAsync(root, folder, identity, revision, request.Token);
    }

    private async Task VerifyWorkspaceGoPresenceAsync(string root, ExplorerFolder folder, LocalFile.Identity identity,
        long revision, CancellationToken token)
    {
        // The cap limits the flyout inventory, not the evidence needed to retire
        // a live worker. Check only Go, short-circuit on a match, and never infer
        // absence from a read failure or a superseded workspace revision.
        try
        {
            var presence = await Task.Run(() => ScanWorkspaceExtensionNames(root, token, maxEntries: null, foundMatch: null), token);
            if (token.IsCancellationRequested || workspaceFolder != folder || LocalFile.DirectoryIdentity(root) != identity ||
                revision != folder.InventoryRevision) return;
            workspaceHasGo = presence.GoFile is not null;
            workspaceGoAbsenceVerified = !workspaceHasGo && presence.Status == ExtensionScanStatus.Complete;
            UpdateWorkspaceGoIdle();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void FoundWorkspaceGo(GoWarmupEvidence evidence)
    {
        workspaceHasGo = true;
        if (ModeFor(WorkspaceLanguage.Go) != ExtensionMode.AlwaysEnabled || workspaceGoApproval is not null) return;
        RestoreWorkspaceGo(evidence);
        if (workspaceGoApproval is { } approval) RefreshGoDocuments(approval.Root);
    }

    private static bool IsRegularExtensionFile(string path)
    {
        try { return (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0; }
        catch (Exception error) when (IsFileError(error)) { return false; }
    }

    private (Dictionary<string, LanguageMatches> Matches, ExtensionScanStatus Status, string? GoFile) ScanWorkspaceExtensionNames(
        string root, CancellationToken token, int? maxEntries, Action<string, string, string>? foundMatch)
    {
        var matches = new Dictionary<string, LanguageMatches>();
        if (!IsLocalExtensionDirectory(root)) return (matches, ExtensionScanStatus.Incomplete, null);
        var pending = new Stack<string>();
        pending.Push(root);
        var entries = 0;
        var complete = true;
        string? goFile = null;
        var options = new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint };
        while (pending.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory, "*", options))
                {
                    token.ThrowIfCancellationRequested();
                    if (maxEntries is { } limit && ++entries > limit) return (matches, ExtensionScanStatus.Capped, goFile);
                    try
                    {
                        var attributes = File.GetAttributes(entry);
                        if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if ((attributes & FileAttributes.Directory) != 0)
                        {
                            if (!string.Equals(FilePath.GetFileName(entry), ".git", StringComparison.OrdinalIgnoreCase)) pending.Push(entry);
                            continue;
                        }
                        if (maxEntries is null)
                        {
                            if (!IsGo(entry)) continue;
                            return (matches, ExtensionScanStatus.Complete, entry);
                        }
                        var suffix = FilePath.GetExtension(entry).ToLowerInvariant();
                        if (suffix.Length == 0) continue;
                        foreach (var language in workspaceLanguages)
                        {
                            if (!language.Matches(entry)) continue;
                            var matchType = SnapshotLanguageNamed(language.Language)?.Extension.MatchLabel(entry) ?? suffix;
                            if (!matches.TryGetValue(language.Language, out var match))
                            {
                                matches.Add(language.Language, match = new() { FirstPath = entry });
                                if (language.Language == WorkspaceLanguage.Go) goFile = entry;
                                // Report only the first hit per language. Final counts stay on the worker until the scan finishes.
                                foundMatch?.Invoke(language.Language, entry, matchType);
                                AfterFirstWorkspaceExtensionMatch?.Invoke(entry, token);
                            }
                            match.Count++;
                            match.Suffixes.Add(matchType);
                        }
                    }
                    catch (Exception error) when (IsFileError(error)) { complete = false; }
                }
            }
            catch (Exception error) when (IsFileError(error)) { complete = false; }
        }
        return (matches, complete ? ExtensionScanStatus.Complete : ExtensionScanStatus.Incomplete, goFile);
    }

    private static bool IsLocalExtensionDirectory(string path)
    {
        try
        {
            for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
            {
                var attributes = File.GetAttributes(directory.FullName);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory) return false;
            }
            return true;
        }
        catch (Exception error) when (IsFileError(error)) { return false; }
    }

    private WorkspaceLanguageInfo[] VisibleWorkspaceExtensions() => workspaceLanguages
        .Where(language => ModeFor(language.Language) != ExtensionMode.AlwaysEnabled &&
            (!scanningWorkspaceExtensions && WorkspaceExtensionApproved(language.Language) ||
             ExtensionEnabled(language.Language) && (workspaceExtensionMatches.ContainsKey(language.Language) ||
                 workspaceExtensionPreviews.ContainsKey(language.Language)))).ToArray();

    private bool WorkspaceExtensionApproved(string language) => appliedWorkspaceExtensionRoot is { } root &&
        workspaceExtensionStates[root].GetValueOrDefault(language);

    private void SetWorkspaceExtensionScanning(bool scanning)
    {
        scanningWorkspaceExtensions = scanning;
        WorkspaceExtensionScanBadge.Visibility = scanning ? Visibility.Visible : Visibility.Collapsed;
        var rotation = (RotateTransform)WorkspaceExtensionScanArc.RenderTransform;
        rotation.BeginAnimation(RotateTransform.AngleProperty, scanning && SystemParameters.ClientAreaAnimation
            ? new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(800)) { RepeatBehavior = RepeatBehavior.Forever }
            : null);
        const string status = "Scanning for extensions…";
        WorkspaceExtensionsLauncher.ToolTip = scanning ? status : "Workspace extensions";
        AutomationProperties.SetItemStatus(WorkspaceExtensionsLauncher, scanning ? status : "");
    }

    private void RenderWorkspaceExtensions()
    {
        RefreshWhiteboardScope();
        var hasFolder = appliedWorkspaceExtensionRoot is not null && workspaceFolder == appliedWorkspaceExtensionFolder;
        var extensions = hasFolder ? VisibleWorkspaceExtensions() : [];
        var stillDiscovering = scanningWorkspaceExtensions || extensions.Any(entry => workspaceExtensionPreviews.ContainsKey(entry.Language));
        WorkspaceExtensionMasterControls.Visibility = extensions.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        WorkspaceExtensionMaster.IsEnabled = !stillDiscovering;
        WorkspaceExtensionStatus.Text = !hasFolder ? "Open a folder to see its extensions." :
            stillDiscovering ? "Scanning for extensions…" :
            extensions.Length == 0 ? "No matching extensions for this folder." : "";
        WorkspaceExtensionStatus.Visibility = WorkspaceExtensionStatus.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        var enabled = extensions.Count(entry => WorkspaceExtensionApproved(entry.Language));
        var masterAction = enabled == extensions.Length ? "Disable all extensions" : "Enable all extensions";
        if (extensions.Any(entry => entry.Language == WorkspaceLanguage.Go) && !WorkspaceExtensionApproved(WorkspaceLanguage.Go))
            masterAction += $". {WorkspaceGoTrustHint}";
        if (extensions.Any(entry => entry.Language == WorkspaceLanguage.CSharp) && !WorkspaceExtensionApproved(WorkspaceLanguage.CSharp))
            masterAction += $". {csharp.TrustHint}";
        if (extensions.Any(entry => entry.Language == WorkspaceLanguage.PowerShell) && !WorkspaceExtensionApproved(WorkspaceLanguage.PowerShell))
            masterAction += $". {WorkspacePowerShellTrustHint}";
        foreach (var language in snapshotLanguages)
            if (extensions.Any(entry => entry.Language == language.Id) && !WorkspaceExtensionApproved(language.Id))
                masterAction += $". {language.Extension.TrustHint}";
        WorkspaceExtensionMaster.ToolTip = masterAction;
        syncingWorkspaceSwitches = true;
        try
        {
            foreach (var extension in workspaceLanguages)
            {
                if (!workspaceExtensionRows.TryGetValue(extension.Language, out var row))
                    workspaceExtensionRows.Add(extension.Language, row = CreateWorkspaceExtensionRow(extension));
                row.Row.Visibility = extensions.Contains(extension) ? Visibility.Visible : Visibility.Collapsed;
                row.Row.BorderThickness = extensions.Length > 0 && extension != extensions[0] ? new Thickness(0, 1, 0, 0) : new Thickness(0);
                row.Toggle.IsChecked = WorkspaceExtensionApproved(extension.Language);
                row.Toggle.IsEnabled = !scanningWorkspaceExtensions && !workspaceExtensionPreviews.ContainsKey(extension.Language);
                row.Match.Text = workspaceExtensionMatches.TryGetValue(extension.Language, out var match)
                    ? $"{match.Count} {string.Join(", ", match.Suffixes)} {(match.Count == 1 ? "file" : "files")}"
                    : workspaceExtensionPreviews.TryGetValue(extension.Language, out var suffix) ? $"Found a {suffix} file"
                    : "Approval saved for this folder";
            }
            WorkspaceExtensionCount.Text = $"{enabled} of {extensions.Length}";
            AutomationProperties.SetName(WorkspaceExtensionCount, $"{WorkspaceExtensionCount.Text} extensions enabled for this folder");
            AutomationProperties.SetHelpText(WorkspaceExtensionMaster, $"{WorkspaceExtensionCount.Text} enabled for this folder. {masterAction}");
            WorkspaceExtensionMaster.IsChecked = enabled == 0 ? false : enabled == extensions.Length ? true : null;
        }
        finally { syncingWorkspaceSwitches = false; }

        RefreshLanguageButtons();
        RenderWorkspaceExtensionError();
        if (WorkspaceExtensionFlyoutOpen && Keyboard.FocusedElement is FrameworkElement focused &&
            (ReferenceEquals(focused, WorkspaceExtensionMaster) || workspaceExtensionRows.Values.Any(row => ReferenceEquals(row.Toggle, focused))) &&
            (!focused.IsVisible || !focused.IsEnabled))
            WorkspaceExtensionClose.Focus();
    }

    private (Border Row, CheckBox Toggle, TextBlock Match) CreateWorkspaceExtensionRow(WorkspaceLanguageInfo extension)
    {
        var toggle = new CheckBox { Style = (Style)FindResource("ExtensionSwitch"), Margin = new Thickness(8, 0, 0, 0) };
        AutomationProperties.SetName(toggle, $"{extension.Name} for this folder");
        AutomationProperties.SetAutomationId(toggle, $"WorkspaceExtension{extension.Language}Switch");
        var trust = extension.Language switch
        {
            WorkspaceLanguage.Go => WorkspaceGoTrustHint,
            WorkspaceLanguage.CSharp => csharp.TrustHint,
            WorkspaceLanguage.PowerShell => WorkspacePowerShellTrustHint,
            _ => SnapshotLanguageNamed(extension.Language)?.Extension.TrustHint
        };
        if (trust is not null)
        {
            toggle.ToolTip = trust;
            AutomationProperties.SetHelpText(toggle, trust);
        }
        toggle.Checked += (_, _) => ApplyWorkspaceExtensions([extension], enabled: true);
        toggle.Unchecked += (_, _) => ApplyWorkspaceExtensions([extension], enabled: false);
        var art = extension.Artwork is Image image
            ? (FrameworkElement)new Image { Source = image.Source, Width = 20, Height = 20 }
            : new System.Windows.Shapes.Path { Data = ((System.Windows.Shapes.Path)extension.Artwork).Data,
                Width = 23, Height = 20, Stretch = Stretch.Uniform };
        if (art is System.Windows.Shapes.Path path) path.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "TextFillColorPrimaryBrush");
        art.IsHitTestVisible = false;
        var artSlot = new Grid { Width = 24, Margin = new Thickness(0, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center };
        artSlot.Children.Add(art);
        var match = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        match.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        var copy = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        copy.Children.Add(new TextBlock { Text = extension.Name, FontWeight = FontWeights.SemiBold, FontSize = 14 });
        copy.Children.Add(match);
        var content = new DockPanel();
        DockPanel.SetDock(toggle, Dock.Right);
        content.Children.Add(toggle);
        content.Children.Add(artSlot);
        content.Children.Add(copy);
        var row = new Border { Child = content, MinHeight = 47, Padding = new Thickness(3, 4, 2, 4) };
        row.SetResourceReference(Border.BorderBrushProperty, "ControlStrokeColorDefaultBrush");
        WorkspaceExtensionRows.Children.Add(row);
        return (row, toggle, match);
    }

    private void ToggleAllWorkspaceExtensions(object sender, RoutedEventArgs e)
    {
        if (WorkspaceExtensionMaster.IsEnabled)
            ApplyWorkspaceExtensions(VisibleWorkspaceExtensions(), WorkspaceExtensionMaster.IsChecked == true);
    }

    private void ApplyWorkspaceExtensions(WorkspaceLanguageInfo[] extensions, bool enabled)
    {
        if (syncingWorkspaceSwitches || scanningWorkspaceExtensions || !WorkspaceExtensionFlyoutOpen ||
            appliedWorkspaceExtensionRoot is not { } root || workspaceFolder != appliedWorkspaceExtensionFolder) return;
        workspaceExtensionWriteError = null;
        var identity = appliedWorkspaceExtensionIdentity;
        var states = workspaceExtensionStates[root];
        var changes = extensions.Where(entry => states.GetValueOrDefault(entry.Language) != enabled).ToArray();
        // The switch grants approval for this folder only. Go requires a verified directory identity.
        if (enabled && (identity is { } idToVerify ? LocalFile.DirectoryIdentity(root) != idToVerify :
                changes.Any(entry => entry.Language is WorkspaceLanguage.Go or WorkspaceLanguage.CSharp or
                    WorkspaceLanguage.PowerShell || SnapshotLanguageNamed(entry.Language) is not null)))
        {
            workspaceExtensionWriteError = "Builder couldn’t verify this folder. Reopen it before enabling extensions.";
            RenderWorkspaceExtensions();
            return;
        }
        List<string> failures = [];
        foreach (var extension in changes)
        {
            if (enabled && (ModeFor(extension.Language) != ExtensionMode.FolderApproval || !workspaceExtensionMatches.ContainsKey(extension.Language))) continue;
            try
            {
                if (identity is { } id)
                {
                    if (extension.Language == WorkspaceLanguage.CSharp)
                    {
                        lock (goLaunchPolicyLock)
                        {
                            using var transaction = LockExtensionModeStore();
                            if (enabled && DurableCSharpMode() != ExtensionMode.FolderApproval)
                                throw new IOException("C#/.NET mode changed before approval.");
                            SaveWorkspaceExtensionApproval(root, id, extension.Language, enabled);
                            if (!enabled) csharpGrant = null;
                        }
                    }
                    else if (extension.Language == WorkspaceLanguage.PowerShell ||
                        SnapshotLanguageNamed(extension.Language) is not null)
                    {
                        lock (goLaunchPolicyLock)
                        {
                            using var transaction = LockExtensionModeStore();
                            if (enabled && (DurableExtensionMode(extension.Language) != ExtensionMode.FolderApproval ||
                                SnapshotLanguageNamed(extension.Language) is not null &&
                                    LocalFile.DirectoryIdentity(root) != id))
                                throw new IOException($"{extension.Name} mode or folder changed before approval.");
                            SaveWorkspaceExtensionApproval(root, id, extension.Language, enabled);
                        }
                    }
                    else SaveWorkspaceExtensionApproval(root, id, extension.Language, enabled);
                }
            }
            catch (Exception error) when (IsFileError(error))
            {
                failures.Add(extension.Name);
                continue;
            }
            states[extension.Language] = enabled;
            if (extension.Language == WorkspaceLanguage.Go)
            {
                workspaceGoApproval = null;
                workspaceGoError = null;
                StopGoWorkspace(root);
                if (enabled) RestoreWorkspaceGo();
            }
            if (extension.Language == WorkspaceLanguage.CSharp)
            {
                ResetCSharpFolder();
                if (enabled) RestoreCSharpFolder();
            }
            if (extension.Language == WorkspaceLanguage.PowerShell)
            {
                StopPowerShellWorkspace(root);
                if (enabled) RestorePowerShellFolder();
            }
            if (SnapshotLanguageNamed(extension.Language) is { } snapshot)
            {
                ResetSnapshotWorkspace(snapshot);
                if (enabled) RestoreSnapshotFolder(snapshot);
            }
            RefreshWorkspaceExtensionDocuments(extension, root);
        }
        if (failures.Count > 0) workspaceExtensionWriteError = $"Couldn’t save changes for {string.Join(", ", failures)}.";
        RenderWorkspaceExtensions();
    }

    private void RenderWorkspaceExtensionError()
    {
        var goProblem = !scanningWorkspaceExtensions && appliedWorkspaceExtensionRoot is not null &&
            workspaceFolder == appliedWorkspaceExtensionFolder && WorkspaceGoErrorAllowed() ? workspaceGoError : null;
        var error = workspaceExtensionWriteError;
        if (csharpServerProblem is { } csharpProblem) error = error is null ? csharpProblem : $"{error}\n{csharpProblem}";
        if (goProblem is not null) error = error is null ? goProblem.Message : $"{error}\n{goProblem.Message}";
        var problems = snapshotLanguages.Select(language => (Language: language,
            Problem: !scanningWorkspaceExtensions && SnapshotWorkspaceScope(language) is { } scope &&
                DurableSnapshotAllowed(language, scope) ? language.WorkspaceProblem : null)).ToArray();
        foreach (var (_, problem) in problems)
            if (problem is not null) error = error is null ? problem.Message : $"{error}\n{problem.Message}";
        var message = scanningWorkspaceExtensions ? "" : error ?? "";
        var changed = WorkspaceExtensionError.Text != message;
        WorkspaceExtensionError.Text = message;
        WorkspaceExtensionError.Visibility = WorkspaceExtensionError.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        RetryWorkspaceGo.Visibility = goProblem?.Action == GoWorkspaceAction.Retry ? Visibility.Visible : Visibility.Collapsed;
        foreach (var (language, problem) in problems)
        {
            language.Retry.Content = problem?.Setup == true ? $"Set up {language.Name}…" : $"Retry {language.Name}";
            language.Retry.Visibility = problem is not null ? Visibility.Visible : Visibility.Collapsed;
        }
        if (changed) AnnounceWorkspaceExtensionUpdate(WorkspaceExtensionError);
    }

    private bool WorkspaceGoErrorAllowed() => ModeFor(WorkspaceLanguage.Go) switch
    {
        ExtensionMode.AlwaysEnabled => true,
        ExtensionMode.FolderApproval => WorkspaceExtensionApproved(WorkspaceLanguage.Go),
        _ => false
    };

    private void RetryWorkspaceGoClick(object sender, RoutedEventArgs e)
    {
        if (!WorkspaceExtensionFlyoutOpen) return;
        if (RetryWorkspaceGo.IsKeyboardFocused) WorkspaceExtensionClose.Focus();
        RetryWorkspaceGoSession();
    }

    private static void AnnounceWorkspaceExtensionUpdate(TextBlock text)
    {
        if (text.IsVisible && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            UIElementAutomationPeer.CreatePeerForElement(text)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void RefreshWorkspaceExtensionDocuments(WorkspaceLanguageInfo extension, string? scope = null, string? except = null,
        bool preserveCSharpAnnotations = false)
    {
        foreach (var (path, tab) in fileTabs.ToArray())
        {
            if (!(extension.Language switch {
                WorkspaceLanguage.CSharp => csharp.Supports(path),
                _ => SnapshotLanguageNamed(extension.Language) is { } snapshot
                    ? snapshot.Extension.Supports(path) : extension.Matches(path) }) ||
                scope is not null && !IsInExtensionFolder(scope, path) || except is not null && IsInExtensionFolder(except, path) ||
                tab.Content is not FileDocumentView { AnalysisDocument: not null } view) continue;
            CancelAnalysis(tab);
            CancelEditAnalysis(tab);
            if (extension.Language == WorkspaceLanguage.Go && !WorkspaceAllows(WorkspaceLanguage.Go, path)) CloseGoFile(path);
            // Refreshes in the same active Roslyn session are not deactivation.
            if (!preserveCSharpAnnotations || extension.Language != WorkspaceLanguage.CSharp || CSharpServerFor(path) is null)
                extension.Clear(view);
            if (WorkspaceAllows(extension.Language, path)) extension.Analyze(path, tab, view);
        }
        if (BuiltInExtensions.Documents.Any(entry => entry.Id == extension.Language && entry.HasPreview)) RefreshMarkdownModes();
        if (extension.Language == WorkspaceLanguage.MsBuild) RefreshMsBuildInlayModes();
        if (extension.Language == WorkspaceLanguage.PowerShell) RefreshPowerShellCommands();
        if (SnapshotLanguageNamed(extension.Language) is not null) RefreshSnapshotCommands();
        if (extension.Language == WorkspaceLanguage.CSharp) RefreshCSharpProjectCommands();
    }

    private void QueueWorkspaceExtensionFocus(IInputElement? element)
    {
        if (element is null) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (WorkspaceExtensionFlyoutOpen && element is UIElement { IsVisible: true }) Keyboard.Focus(element);
        }, DispatcherPriority.Input);
    }

    private void WorkspaceExtensionPopupKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        CloseWorkspaceExtensionPopup(returnFocus: true);
    }

    private void ToggleWorkspaceExtensionPopup(object sender, RoutedEventArgs e)
    {
        if (WorkspaceExtensionFlyoutOpen) { CloseWorkspaceExtensionPopup(returnFocus: true); return; }
        workspaceExtensionWriteError = null;
        RenderWorkspaceExtensions();
        WorkspaceExtensionPopup.Visibility = Visibility.Visible;
        PositionWorkspaceExtensionPopup();
        AnnounceWorkspaceExtensionUpdate(WorkspaceExtensionStatus);
        QueueWorkspaceExtensionFocus(WorkspaceExtensionMasterControls.Visibility == Visibility.Visible && WorkspaceExtensionMaster.IsEnabled
            ? WorkspaceExtensionMaster : WorkspaceExtensionClose);
    }

    private void DismissWorkspaceExtensionPopup(object sender, RoutedEventArgs e) => CloseWorkspaceExtensionPopup(returnFocus: true);

    private void PositionWorkspaceExtensionPopup()
    {
        if (Content is FrameworkElement { ActualHeight: > 0 } surface)
            WorkspaceExtensionPopup.MaxHeight = Math.Max(1, surface.ActualHeight - 58);
    }

    private void CloseWorkspaceExtensionPopup(bool returnFocus = false)
    {
        WorkspaceExtensionPopup.Visibility = Visibility.Collapsed;
        if (returnFocus) WorkspaceExtensionsLauncher.Focus();
    }
}

public sealed class WorkspaceExtensionMasterSwitch : CheckBox
{
    protected override void OnToggle() => SetCurrentValue(IsCheckedProperty, IsChecked != true);
}