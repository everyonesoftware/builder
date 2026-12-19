using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Builder.Windows.Extensions;
using FilePath = System.IO.Path;

namespace Builder.Windows;

public partial class MainWindow
{
    private enum WorkspaceLanguage { Json, Markdown, MsBuild, CSharp, PowerShell, WebScript, Go, Compose }
    private sealed record WorkspaceLanguageInfo(WorkspaceLanguage Language, string Name, FrameworkElement Artwork,
        Func<string, bool> Matches, Func<bool> Available, Action<string, TabItem, FileDocumentView> Analyze,
        Action<FileDocumentView> Clear);
    private sealed class LanguageMatches
    {
        internal int Count;
        internal SortedSet<string> Suffixes { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly Dictionary<string, Dictionary<WorkspaceLanguage, bool>> workspaceExtensionStates = new(StringComparer.Ordinal);
    private WorkspaceLanguageInfo[] workspaceLanguages = [];
    private Dictionary<WorkspaceLanguage, LanguageMatches> workspaceExtensionMatches = [];
    private CancellationTokenSource? workspaceExtensionDiscovery;
    private readonly Dictionary<WorkspaceLanguage, (Border Row, CheckBox Toggle, TextBlock Match)> workspaceExtensionRows = [];
    private string workspaceExtensionApprovalDirectory = "";
    private string? appliedWorkspaceExtensionRoot;
    private ExplorerFolder? appliedWorkspaceExtensionFolder;
    private MsBuildLocalFile.Identity? appliedWorkspaceExtensionIdentity;
    private GoApproval? workspaceGoApproval;
    private bool scanningWorkspaceExtensions;
    private bool syncingWorkspaceSwitches;
    private bool confirmingWorkspaceGo;
    private string? workspaceExtensionWriteError;
    internal Func<string, bool>? ConfirmWorkspaceGo { get; set; }
    internal Func<CancellationToken, Task>? BeforeWorkspaceExtensionScan { get; set; }
    private bool WorkspaceExtensionFlyoutOpen => WorkspaceExtensionPopup.Visibility == Visibility.Visible;

    private void InitializeWorkspaceExtensions(string settingsDirectory)
    {
        workspaceLanguages =
        [
            new(WorkspaceLanguage.Json, "JSON", JsonExtensionIcon, IsJson, () => jsonEnabled, AnalyzeJson, view => view.ShowLanguage(null)),
            new(WorkspaceLanguage.Markdown, "Markdown", MarkdownIconGeometry, IsMarkdown, () => markdownEnabled, AnalyzeMarkdown, view => view.ShowMarkdown(null)),
            new(WorkspaceLanguage.MsBuild, "MSBuild", MsBuildExtensionIcon, MsBuildAnalysis.Supports, () => msBuildEnabled, AnalyzeMsBuild, view => view.ShowMsBuild(null)),
            new(WorkspaceLanguage.CSharp, "C#/.NET", CSharpExtensionIcon, CSharpAnalysis.Supports, () => csharpEnabled, AnalyzeCSharp, view => view.ShowCSharp(null)),
            new(WorkspaceLanguage.PowerShell, "PowerShell", PowerShellExtensionIcon, PowerShellAnalysis.Supports, () => powerShellEnabled, AnalyzePowerShell, view => view.ShowPowerShell(null)),
            new(WorkspaceLanguage.WebScript, "TypeScript / JavaScript", WebScriptExtensionIcon, path => WebScriptAnalysis.GrammarFor(path) is not null,
                () => WebScriptExtensionEnabled.IsChecked == true, AnalyzeStandaloneSyntax, view => view.ShowSyntax(null)),
            new(WorkspaceLanguage.Go, "Go", GoExtensionIcon, IsGo, () => goEnabled, AnalyzeGo, ClearGoView),
            new(WorkspaceLanguage.Compose, "Docker Compose", ComposeExtensionIcon, ComposeAnalysis.Supports, () => composeEnabled, AnalyzeCompose, view => view.ShowCompose(null)),
        ];
        workspaceExtensionApprovalDirectory = FilePath.Combine(settingsDirectory, "workspace-extension-approvals");
        WorkspaceExtensionMaster.Checked += ToggleAllWorkspaceExtensions;
        WorkspaceExtensionMaster.Unchecked += ToggleAllWorkspaceExtensions;
        PreviewMouseDown += (_, _) =>
        {
            if (WorkspaceExtensionFlyoutOpen && !WorkspaceExtensionPopup.IsMouseOver && !WorkspaceExtensionButtons.IsMouseOver)
                CloseWorkspaceExtensionPopup();
        };
        Deactivated += (_, _) => { if (!confirmingWorkspaceGo) CloseWorkspaceExtensionPopup(); };
        ((FrameworkElement)Content).SizeChanged += (_, _) => PositionWorkspaceExtensionPopup();
        foreach (var toggle in new[] { JsonExtensionEnabled, MarkdownExtensionEnabled, MsBuildExtensionEnabled, CSharpExtensionEnabled,
                     PowerShellExtensionEnabled, WebScriptExtensionEnabled, GoExtensionEnabled, ComposeExtensionEnabled })
        {
            toggle.Checked += GlobalExtensionAvailabilityChanged;
            toggle.Unchecked += GlobalExtensionAvailabilityChanged;
        }
    }

    private void GlobalExtensionAvailabilityChanged(object sender, RoutedEventArgs e)
    {
        CloseWorkspaceExtensionPopup();
        RenderWorkspaceExtensions();
    }

    internal static bool IsInExtensionFolder(string root, string path)
    {
        if (path.Length <= root.Length ||
            (!FilePath.EndsInDirectorySeparator(root) && path[root.Length] != FilePath.DirectorySeparatorChar)) return false;
        if (path.StartsWith(root, StringComparison.Ordinal)) return true;
        return path.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
            MsBuildLocalFile.DirectoryIdentity(root) is { } identity && MsBuildLocalFile.DirectoryIdentity(path[..root.Length]) == identity;
    }

    private string? ExtensionFolderFor(string path) => appliedWorkspaceExtensionRoot is { } active &&
        IsInExtensionFolder(active, path) ? active : workspaceExtensionStates.Keys.Where(root => IsInExtensionFolder(root, path)).MaxBy(root => root.Length);

    private bool WorkspaceAllows(WorkspaceLanguage language, string path) => ExtensionFolderFor(path) is not { } folder ||
        workspaceExtensionStates[folder].GetValueOrDefault(language);

    private void ResetWorkspaceExtensionDiscovery()
    {
        StopRequest(ref workspaceExtensionDiscovery);
        workspaceGoApprovalMonitor.Stop();
        CloseWorkspaceExtensionPopup();
        workspaceExtensionMatches = [];
        SetWorkspaceExtensionScanning(false);
        WorkspaceExtensionBar.Visibility = Visibility.Collapsed;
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
        appliedWorkspaceExtensionIdentity = openedPath is null ? null : MsBuildLocalFile.DirectoryIdentity(openedPath);
        if (root is not null)
        {
            workspaceExtensionStates.TryAdd(root, []);
            StopStandaloneGoForWorkspace(root);
            LoadWorkspaceExtensionApprovals(root);
            RestoreWorkspaceGo();
            if (appliedWorkspaceExtensionIdentity is not null) workspaceGoApprovalMonitor.Start();
        }
        foreach (var language in workspaceLanguages)
        {
            if (root is not null) RefreshWorkspaceExtensionDocuments(language, root);
            if (previous is not null && !string.Equals(previous, root, StringComparison.Ordinal))
                RefreshWorkspaceExtensionDocuments(language, previous, except: root);
        }
        if (openedPath is not null) _ = DiscoverWorkspaceExtensionsAsync(openedPath);
    }

    private string WorkspaceExtensionApprovalPath(MsBuildLocalFile.Identity id, WorkspaceLanguage language) =>
        FilePath.Combine(workspaceExtensionApprovalDirectory, $"{id.Volume:x16}-{id.High:x16}-{id.Low:x16}.{language}");

    private void LoadWorkspaceExtensionApprovals(string root)
    {
        var states = workspaceExtensionStates[root];
        foreach (var entry in workspaceLanguages)
        {
            var approved = HasWorkspaceExtensionApproval(root, entry.Language);
            if (approved || states.ContainsKey(entry.Language)) states[entry.Language] = approved;
        }
    }

    private bool HasWorkspaceExtensionApproval(string root, WorkspaceLanguage language)
    {
        if (appliedWorkspaceExtensionIdentity is not { } id) return false;
        return HasWorkspaceExtensionApproval(root, WorkspaceExtensionApprovalPath(id, language));
    }

    private static bool HasWorkspaceExtensionApproval(string root, string path)
    {
        try
        {
            // Use the directory ID before comparing casing so distinct folders never share approval.
            return File.Exists(path) && string.Equals(File.ReadAllText(path), root, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (IsFileError(error)) { return false; }
    }

    private void SaveWorkspaceExtensionApproval(string root, MsBuildLocalFile.Identity id, WorkspaceLanguage language, bool enabled)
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
        if (candidates.Length == 0 || MsBuildLocalFile.DirectoryIdentity(path) is not { } actual) return path;
        return candidates.FirstOrDefault(root => MsBuildLocalFile.DirectoryIdentity(root) == actual) ?? path;
    }

    private async Task DiscoverWorkspaceExtensionsAsync(string root)
    {
        var token = ReplaceRequest(ref workspaceExtensionDiscovery);
        SetWorkspaceExtensionScanning(true);
        RenderWorkspaceExtensions();
        Dictionary<WorkspaceLanguage, LanguageMatches> matches;
        try
        {
            if (BeforeWorkspaceExtensionScan is { } beforeScan) await beforeScan(token);
            matches = await Task.Run(() => ScanWorkspaceExtensionNames(root, token), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        if (token.IsCancellationRequested || !string.Equals(workspacePath, root, StringComparison.Ordinal)) return;
        workspaceExtensionMatches = matches;
        SetWorkspaceExtensionScanning(false);
        RenderWorkspaceExtensions();
        AnnounceWorkspaceExtensionUpdate(WorkspaceExtensionStatus.Visibility == Visibility.Visible ? WorkspaceExtensionStatus : WorkspaceExtensionCount);
    }

    private Dictionary<WorkspaceLanguage, LanguageMatches> ScanWorkspaceExtensionNames(string root, CancellationToken token)
    {
        const int maxEntries = 100_000;
        var matches = new Dictionary<WorkspaceLanguage, LanguageMatches>();
        if (!IsLocalExtensionDirectory(root)) return matches;
        var pending = new Stack<string>();
        pending.Push(root);
        var entries = 0;
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        while (pending.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory, "*", options))
                {
                    token.ThrowIfCancellationRequested();
                    if (++entries > maxEntries) return matches;
                    try
                    {
                        var attributes = File.GetAttributes(entry);
                        if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if ((attributes & FileAttributes.Directory) != 0)
                        {
                            if (!string.Equals(FilePath.GetFileName(entry), ".git", StringComparison.OrdinalIgnoreCase)) pending.Push(entry);
                            continue;
                        }
                        var suffix = FilePath.GetExtension(entry);
                        if (suffix.Length == 0) continue;
                        foreach (var language in workspaceLanguages)
                        {
                            if (!language.Matches(entry)) continue;
                            if (!matches.TryGetValue(language.Language, out var match)) matches.Add(language.Language, match = new());
                            match.Count++;
                            match.Suffixes.Add(suffix.ToLowerInvariant());
                        }
                    }
                    catch (Exception error) when (IsFileError(error)) { }
                }
            }
            catch (Exception error) when (IsFileError(error)) { }
        }
        return matches;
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
        .Where(language => WorkspaceExtensionApproved(language.Language) ||
            language.Available() && workspaceExtensionMatches.ContainsKey(language.Language)).ToArray();

    private bool WorkspaceExtensionApproved(WorkspaceLanguage language) => appliedWorkspaceExtensionRoot is { } root &&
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
        var hasFolder = appliedWorkspaceExtensionRoot is not null && workspaceFolder == appliedWorkspaceExtensionFolder;
        var extensions = hasFolder && !scanningWorkspaceExtensions ? VisibleWorkspaceExtensions() : [];
        WorkspaceExtensionBar.Visibility = hasFolder ? Visibility.Visible : Visibility.Collapsed;
        WorkspaceExtensionMasterControls.Visibility = extensions.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        WorkspaceExtensionStatus.Text = scanningWorkspaceExtensions ? "Scanning for extensions…" :
            extensions.Length == 0 ? "No matching extensions for this folder." : "";
        WorkspaceExtensionStatus.Visibility = WorkspaceExtensionStatus.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        var enabled = extensions.Count(entry => WorkspaceExtensionApproved(entry.Language));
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
                row.Match.Text = workspaceExtensionMatches.TryGetValue(extension.Language, out var match)
                    ? $"{match.Count} {string.Join(", ", match.Suffixes)} {(match.Count == 1 ? "file" : "files")}"
                    : "Approval saved for this folder";
            }
            WorkspaceExtensionCount.Text = $"{enabled} of {extensions.Length}";
            AutomationProperties.SetName(WorkspaceExtensionCount, $"{WorkspaceExtensionCount.Text} extensions enabled for this folder");
            AutomationProperties.SetHelpText(WorkspaceExtensionMaster, $"{WorkspaceExtensionCount.Text} enabled for this folder");
            WorkspaceExtensionMaster.IsChecked = enabled == 0 ? false : enabled == extensions.Length ? true : null;
        }
        finally { syncingWorkspaceSwitches = false; }

        RenderWorkspaceExtensionError();
        if (WorkspaceExtensionFlyoutOpen && Keyboard.FocusedElement is FrameworkElement focused &&
            (ReferenceEquals(focused, WorkspaceExtensionMaster) || workspaceExtensionRows.Values.Any(row => ReferenceEquals(row.Toggle, focused))) && !focused.IsVisible)
            WorkspaceExtensionClose.Focus();
    }

    private (Border Row, CheckBox Toggle, TextBlock Match) CreateWorkspaceExtensionRow(WorkspaceLanguageInfo extension)
    {
        var toggle = new CheckBox { Style = (Style)FindResource("ExtensionSwitch"), Margin = new Thickness(8, 0, 0, 0) };
        AutomationProperties.SetName(toggle, $"{extension.Name} for this folder");
        AutomationProperties.SetAutomationId(toggle, $"WorkspaceExtension{extension.Language}Switch");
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

    private void ToggleAllWorkspaceExtensions(object sender, RoutedEventArgs e) =>
        ApplyWorkspaceExtensions(VisibleWorkspaceExtensions(), WorkspaceExtensionMaster.IsChecked == true);

    private void ApplyWorkspaceExtensions(WorkspaceLanguageInfo[] extensions, bool enabled)
    {
        if (syncingWorkspaceSwitches || confirmingWorkspaceGo || scanningWorkspaceExtensions || !WorkspaceExtensionFlyoutOpen ||
            appliedWorkspaceExtensionRoot is not { } root || workspaceFolder != appliedWorkspaceExtensionFolder) return;
        workspaceExtensionWriteError = null;
        var folder = appliedWorkspaceExtensionFolder;
        var identity = appliedWorkspaceExtensionIdentity;
        var states = workspaceExtensionStates[root];
        var changes = extensions.Where(entry => states.GetValueOrDefault(entry.Language) != enabled).ToArray();
        // Restore the displayed state before an approval dialog enters its nested message loop.
        RenderWorkspaceExtensions();
        var enablesGo = enabled && changes.Any(entry => entry.Language == WorkspaceLanguage.Go);
        if (enablesGo)
        {
            if (identity is null || MsBuildLocalFile.DirectoryIdentity(root) != identity)
            {
                workspaceExtensionWriteError = "Builder couldn’t verify this folder. Reopen it before enabling Go.";
                RenderWorkspaceExtensionError();
                return;
            }
            confirmingWorkspaceGo = true;
            try
            {
                var confirmed = ConfirmWorkspaceGo?.Invoke(root) ??
                    MessageBox.Show(this, $"Enable Go language features for this folder?\n\n{root}\n\ngopls reads this folder and invokes your Go toolchain. Enable only if you trust this folder.",
                        "Go workspace", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
                if (!confirmed) return;
            }
            finally { confirmingWorkspaceGo = false; }
        }
        if (!WorkspaceExtensionFlyoutOpen || scanningWorkspaceExtensions || root != appliedWorkspaceExtensionRoot ||
            folder != workspaceFolder || identity != appliedWorkspaceExtensionIdentity) return;
        if (enabled && identity is not null && MsBuildLocalFile.DirectoryIdentity(root) != identity)
        {
            workspaceExtensionWriteError = "Builder couldn’t verify this folder. Reopen it before enabling extensions.";
            RenderWorkspaceExtensionError();
            return;
        }
        List<string> failures = [];
        foreach (var extension in changes)
        {
            if (enabled && (!extension.Available() || !workspaceExtensionMatches.ContainsKey(extension.Language))) continue;
            try
            {
                if (identity is { } id) SaveWorkspaceExtensionApproval(root, id, extension.Language, enabled);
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
            RefreshWorkspaceExtensionDocuments(extension, root);
        }
        if (failures.Count > 0) workspaceExtensionWriteError = $"Couldn’t save changes for {string.Join(", ", failures)}.";
        RenderWorkspaceExtensions();
    }

    private void RenderWorkspaceExtensionError()
    {
        var error = workspaceExtensionWriteError ?? (WorkspaceExtensionApproved(WorkspaceLanguage.Go) ? workspaceGoError : null);
        var message = !scanningWorkspaceExtensions ? error ?? "" : "";
        var changed = WorkspaceExtensionError.Text != message;
        WorkspaceExtensionError.Text = message;
        WorkspaceExtensionError.Visibility = WorkspaceExtensionError.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (changed) AnnounceWorkspaceExtensionUpdate(WorkspaceExtensionError);
    }

    private static void AnnounceWorkspaceExtensionUpdate(TextBlock text)
    {
        if (text.IsVisible && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            UIElementAutomationPeer.CreatePeerForElement(text)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void RefreshWorkspaceExtensionDocuments(WorkspaceLanguageInfo extension, string scope, string? except = null)
    {
        foreach (var (path, tab) in fileTabs.ToArray())
        {
            if (!extension.Matches(path) || !IsInExtensionFolder(scope, path) || except is not null && IsInExtensionFolder(except, path) ||
                tab.Content is not FileDocumentView { Document: not null } view) continue;
            CancelAnalysis(tab);
            CancelEditAnalysis(tab);
            if (extension.Language == WorkspaceLanguage.Go && !WorkspaceAllows(WorkspaceLanguage.Go, path)) CloseGoFile(path);
            extension.Clear(view);
            if (extension.Available()) extension.Analyze(path, tab, view);
        }
        if (extension.Language == WorkspaceLanguage.Markdown) RefreshMarkdownModes();
        if (extension.Language == WorkspaceLanguage.MsBuild) RefreshMsBuildInlayModes();
        if (extension.Language == WorkspaceLanguage.PowerShell) RefreshPowerShellCommands();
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
        if (WorkspaceExtensionBar.Visibility != Visibility.Visible) return;
        workspaceExtensionWriteError = null;
        RenderWorkspaceExtensions();
        WorkspaceExtensionPopup.Visibility = Visibility.Visible;
        PositionWorkspaceExtensionPopup();
        AnnounceWorkspaceExtensionUpdate(WorkspaceExtensionStatus);
        QueueWorkspaceExtensionFocus(WorkspaceExtensionMasterControls.Visibility == Visibility.Visible ? WorkspaceExtensionMaster : WorkspaceExtensionClose);
    }

    private void DismissWorkspaceExtensionPopup(object sender, RoutedEventArgs e) => CloseWorkspaceExtensionPopup(returnFocus: true);

    private void PositionWorkspaceExtensionPopup()
    {
        if (Content is FrameworkElement { ActualHeight: > 0 } surface)
            WorkspaceExtensionPopup.MaxHeight = Math.Max(1, surface.ActualHeight - 90);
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
