using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Builder.Windows.Extensions;
using FilePath = System.IO.Path;
using IconPath = System.Windows.Shapes.Path;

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
    private WorkspaceLanguageInfo? popupLanguage;
    private Button? workspaceExtensionAnchor;
    private string workspaceExtensionLayoutFile = "";
    private string workspaceExtensionApprovalDirectory = "";
    private string? appliedWorkspaceExtensionRoot;
    private ExplorerFolder? appliedWorkspaceExtensionFolder;
    private MsBuildLocalFile.Identity? appliedWorkspaceExtensionIdentity;
    private GoApproval? workspaceGoApproval;
    private bool useIndividualExtensionButtons;
    private bool syncingWorkspaceSwitch;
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
        workspaceExtensionLayoutFile = FilePath.Combine(settingsDirectory, "individual-extension-buttons.enabled");
        workspaceExtensionApprovalDirectory = FilePath.Combine(settingsDirectory, "workspace-extension-approvals");
        useIndividualExtensionButtons = File.Exists(workspaceExtensionLayoutFile);
        WorkspaceExtensionLayout.SelectedIndex = useIndividualExtensionButtons ? 1 : 0;
        WorkspaceExtensionLayout.SelectionChanged += ChangeWorkspaceExtensionLayout;
        WorkspaceExtensionSwitch.Checked += ToggleWorkspaceExtension;
        WorkspaceExtensionSwitch.Unchecked += ToggleWorkspaceExtension;
        PreviewMouseDown += (_, _) =>
        {
            if (WorkspaceExtensionFlyoutOpen && !WorkspaceExtensionPopup.IsMouseOver && !WorkspaceExtensionButtons.IsMouseOver)
                CloseWorkspaceExtensionPopup();
        };
        Deactivated += (_, _) => CloseWorkspaceExtensionPopup();
        SizeChanged += (_, _) => PositionWorkspaceExtensionPopup();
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
        RenderWorkspaceExtensionButtons();
    }

    private void ChangeWorkspaceExtensionLayout(object sender, SelectionChangedEventArgs e)
    {
        var individual = WorkspaceExtensionLayout.SelectedIndex == 1;
        if (useIndividualExtensionButtons == individual) return;
        try { StoreExtensionSetting(workspaceExtensionLayoutFile, !individual); }
        catch (Exception error) when (IsFileError(error))
        {
            WorkspaceExtensionLayout.SelectedIndex = useIndividualExtensionButtons ? 1 : 0;
            ExtensionSettingsError.Text = "Couldn’t save the workspace extension button layout.";
            return;
        }
        useIndividualExtensionButtons = individual;
        ExtensionSettingsError.Text = "";
        CloseWorkspaceExtensionPopup();
        RenderWorkspaceExtensionButtons();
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
        WorkspaceExtensionButtons.Children.Clear();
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
        Dictionary<WorkspaceLanguage, LanguageMatches> matches;
        try { matches = await Task.Run(() => ScanWorkspaceExtensionNames(root, token), token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        if (token.IsCancellationRequested || !string.Equals(workspacePath, root, StringComparison.Ordinal)) return;
        workspaceExtensionMatches = matches;
        RenderWorkspaceExtensionButtons();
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

    private void RenderWorkspaceExtensionButtons()
    {
        var extensions = VisibleWorkspaceExtensions();
        WorkspaceExtensionBar.Visibility = extensions.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (WorkspaceExtensionFlyoutOpen)
        {
            UpdateWorkspaceExtensionButtonNames();
            return;
        }
        WorkspaceExtensionButtons.Children.Clear();
        if (extensions.Length == 0) return;
        if (useIndividualExtensionButtons)
        {
            foreach (var extension in extensions) WorkspaceExtensionButtons.Children.Add(CreateWorkspaceExtensionButton(extension));
        }
        else WorkspaceExtensionButtons.Children.Add(CreateWorkspaceExtensionButton(null));
    }

    private void UpdateWorkspaceExtensionButtonNames()
    {
        foreach (var button in WorkspaceExtensionButtons.Children.OfType<Button>().Concat(WorkspaceExtensionChoices.Children.OfType<Button>()))
            SetWorkspaceExtensionButtonState(button, (WorkspaceLanguageInfo?)button.Tag);
    }

    private Button CreateWorkspaceExtensionButton(WorkspaceLanguageInfo? extension)
    {
        var icon = WorkspaceExtensionIcon(extension);
        var badge = new Ellipse { Width = 7, Height = 7, Fill = new SolidColorBrush(Color.FromRgb(242, 188, 105)),
            Stroke = new SolidColorBrush(Color.FromRgb(155, 100, 28)), StrokeThickness = 1,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 0, 0) };
        if (SystemParameters.HighContrast) badge.SetResourceReference(Shape.FillProperty, SystemColors.HighlightBrushKey);
        var content = new Grid { Width = 34, Height = 23 };
        content.Children.Add(icon);
        content.Children.Add(badge);
        var button = new Button { Width = 44, Height = 29, Padding = new Thickness(0), Tag = extension,
            Style = (Style)FindResource("WorkspaceExtensionButtonStyle"),
            Content = content, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAutomationId(button, extension is null ? "WorkspaceExtensionsLauncher" : $"WorkspaceExtension{extension.Language}");
        SetWorkspaceExtensionButtonState(button, extension);
        button.Click += (_, _) =>
        {
            if (ReferenceEquals(button.Parent, WorkspaceExtensionChoices))
            {
                if (extension is not null) ShowWorkspaceExtensionDetails(extension);
                return;
            }
            if (WorkspaceExtensionFlyoutOpen && workspaceExtensionAnchor == button) { CloseWorkspaceExtensionPopup(returnFocus: true); return; }
            workspaceExtensionAnchor = button;
            if (extension is null) ShowWorkspaceExtensionPicker();
            else ShowWorkspaceExtensionDetails(extension);
        };
        return button;
    }

    private static FrameworkElement WorkspaceExtensionIcon(WorkspaceLanguageInfo? extension)
    {
        if (extension?.Artwork is Image image)
            return new Image { Source = image.Source, Width = 18, Height = 18, IsHitTestVisible = false };

        // Clone only the presentation, not the artwork. Give the outline its own theme reference
        // so it resolves in either the status bar or the grouped picker without a Window binding.
        var path = new IconPath
        {
            Data = extension is null ? Geometry.Parse("M4 4 h5.5 a2.5 2.5 0 1 1 5 0 H20 v5.5 a2.5 2.5 0 1 1 0 5 V20 h-5.5 a2.5 2.5 0 1 0-5 0 H4 v-5.5 a2.5 2.5 0 1 0 0-5 Z")
                : ((IconPath)extension.Artwork).Data,
            Width = extension?.Language == WorkspaceLanguage.Go ? 26 : 23, Height = 17, Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false,
        };
        if (extension is null)
        {
            path.StrokeThickness = 1.3;
            path.SetResourceReference(Shape.StrokeProperty, "TextFillColorPrimaryBrush");
        }
        else path.SetResourceReference(Shape.FillProperty, "TextFillColorPrimaryBrush");
        return path;
    }

    private void SetWorkspaceExtensionButtonState(Button button, WorkspaceLanguageInfo? extension)
    {
        var states = appliedWorkspaceExtensionRoot is { } root ? workspaceExtensionStates[root] : null;
        var pending = extension is null ? VisibleWorkspaceExtensions().Count(entry => states?.ContainsKey(entry.Language) != true)
            : states?.ContainsKey(extension.Language) != true ? 1 : 0;
        var label = extension?.Name ?? "Workspace extensions";
        if (pending > 0) label += extension is null ? $", {pending} need{(pending == 1 ? "s" : "")} attention" : ", needs attention";
        else if (extension is not null) label += states?.GetValueOrDefault(extension.Language) == true ? ", enabled for this folder" : ", disabled for this folder";
        AutomationProperties.SetName(button, label);
        button.ToolTip = label;
        ((Grid)button.Content).Children[1].Visibility = pending > 0 ? Visibility.Visible : Visibility.Hidden;
    }

    private void ShowWorkspaceExtensionPicker(WorkspaceLanguageInfo? returnTo = null)
    {
        popupLanguage = null;
        WorkspaceExtensionPicker.Visibility = Visibility.Visible;
        WorkspaceExtensionDetails.Visibility = Visibility.Collapsed;
        WorkspaceExtensionChoices.Children.Clear();
        foreach (var extension in VisibleWorkspaceExtensions()) WorkspaceExtensionChoices.Children.Add(CreateWorkspaceExtensionButton(extension));
        OpenWorkspaceExtensionPopup();
        QueueWorkspaceExtensionFocus(WorkspaceExtensionChoices.Children.OfType<Button>()
            .FirstOrDefault(button => ReferenceEquals(button.Tag, returnTo)) ?? WorkspaceExtensionChoices.Children.OfType<Button>().FirstOrDefault());
    }

    private void BackToWorkspaceExtensions(object sender, RoutedEventArgs e) => ShowWorkspaceExtensionPicker(popupLanguage);

    private void ShowWorkspaceExtensionDetails(WorkspaceLanguageInfo extension)
    {
        if (appliedWorkspaceExtensionRoot is not { } root || !VisibleWorkspaceExtensions().Contains(extension)) return;
        workspaceExtensionMatches.TryGetValue(extension.Language, out var match);
        popupLanguage = extension;
        var states = workspaceExtensionStates[root];
        states.TryAdd(extension.Language, false);
        WorkspaceExtensionTitle.Text = extension.Name;
        WorkspaceExtensionMatch.Text = match is null ? "Approval is saved for this folder." :
            $"Builder found {match.Count} {string.Join(", ", match.Suffixes)} {(match.Count == 1 ? "file" : "files")} compatible with this extension.";
        WorkspaceExtensionBack.Visibility = useIndividualExtensionButtons ? Visibility.Collapsed : Visibility.Visible;
        WorkspaceExtensionNote.Text = extension.Language == WorkspaceLanguage.Go
            ? "Enabling starts gopls and remembers your approval for this folder. gopls reads the workspace and invokes your Go toolchain. Enable only if you trust this folder." : "";
        WorkspaceExtensionNote.Visibility = WorkspaceExtensionNote.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetHelpText(WorkspaceExtensionSwitch, WorkspaceExtensionNote.Text);
        WorkspaceExtensionError.Visibility = Visibility.Collapsed;
        if (extension.Language == WorkspaceLanguage.Go && workspaceGoError is { } error)
            ShowWorkspaceExtensionError(error);
        AutomationProperties.SetName(WorkspaceExtensionSwitch, $"{extension.Name} for this folder");
        SetWorkspaceSwitch(states[extension.Language]);
        WorkspaceExtensionPicker.Visibility = Visibility.Collapsed;
        WorkspaceExtensionDetails.Visibility = Visibility.Visible;
        OpenWorkspaceExtensionPopup();
        UpdateWorkspaceExtensionButtonNames();
        QueueWorkspaceExtensionFocus(WorkspaceExtensionSwitch);
    }

    private void SetWorkspaceSwitch(bool value)
    {
        syncingWorkspaceSwitch = true;
        try { WorkspaceExtensionSwitch.IsChecked = value; }
        finally { syncingWorkspaceSwitch = false; }
    }

    private void ToggleWorkspaceExtension(object sender, RoutedEventArgs e)
    {
        if (syncingWorkspaceSwitch || !WorkspaceExtensionFlyoutOpen || popupLanguage is not { } extension ||
            appliedWorkspaceExtensionRoot is not { } root) return;
        var enabled = WorkspaceExtensionSwitch.IsChecked == true;
        var states = workspaceExtensionStates[root];
        if (enabled && (!extension.Available() || !workspaceExtensionMatches.ContainsKey(extension.Language)))
        {
            SetWorkspaceSwitch(states[extension.Language]);
            return;
        }
        WorkspaceExtensionError.Visibility = Visibility.Collapsed;
        var identity = appliedWorkspaceExtensionIdentity;
        if (enabled && ((identity is not null && MsBuildLocalFile.DirectoryIdentity(root) != identity) ||
            (identity is null && extension.Language == WorkspaceLanguage.Go)))
        {
            SetWorkspaceSwitch(states[extension.Language]);
            ShowWorkspaceExtensionError("Builder couldn’t verify this folder. Reopen it before enabling the extension.");
            return;
        }
        try
        {
            if (identity is { } id) SaveWorkspaceExtensionApproval(root, id, extension.Language, enabled);
        }
        catch (Exception error) when (IsFileError(error))
        {
            SetWorkspaceSwitch(states[extension.Language]);
            ShowWorkspaceExtensionError("Couldn’t save the extension setting for this folder.");
            return;
        }
        states[extension.Language] = enabled;
        if (extension.Language == WorkspaceLanguage.Go)
        {
            workspaceGoApproval = null;
            workspaceGoError = null;
            StopGoWorkspace(root);
            if (enabled) RestoreWorkspaceGo();
        }
        if (!VisibleWorkspaceExtensions().Contains(extension))
        {
            CloseWorkspaceExtensionPopup();
            RenderWorkspaceExtensionButtons();
        }
        else UpdateWorkspaceExtensionButtonNames();
        RefreshWorkspaceExtensionDocuments(extension, root);
    }

    private void ShowWorkspaceExtensionError(string message)
    {
        WorkspaceExtensionError.Text = message;
        WorkspaceExtensionError.Visibility = Visibility.Visible;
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

    private void OpenWorkspaceExtensionPopup()
    {
        WorkspaceExtensionPopup.Visibility = Visibility.Visible;
        PositionWorkspaceExtensionPopup();
    }

    private void PositionWorkspaceExtensionPopup()
    {
        if (!WorkspaceExtensionFlyoutOpen || workspaceExtensionAnchor is not { } anchor) return;
        var index = WorkspaceExtensionButtons.Children.IndexOf(anchor);
        var ideal = 6 + (WorkspaceExtensionButtons.Children.Count - 1 - index) * anchor.Width;
        var width = (popupLanguage is null ? WorkspaceExtensionPicker.Width : WorkspaceExtensionDetails.Width) + 30;
        WorkspaceExtensionPopup.Margin = new Thickness(0, 0, Math.Clamp(ideal, 6, Math.Max(6, ActualWidth - width - 6)), 41);
    }

    private void CloseWorkspaceExtensionPopup(bool returnFocus = false)
    {
        var anchor = workspaceExtensionAnchor;
        WorkspaceExtensionPopup.Visibility = Visibility.Collapsed;
        popupLanguage = null;
        workspaceExtensionAnchor = null;
        if (returnFocus) anchor?.Focus();
    }
}
