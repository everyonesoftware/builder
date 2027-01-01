using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Builder.Extensions.Api;
using Builder.Extensions.Files;
using Builder.Windows.Extensions;
using Microsoft.Win32;

namespace Builder.Windows;

public partial class MainWindow
{
    private enum ProjectAction { Definition, References, Info, Diagnostics }
    private enum ProjectLoadResult { Loaded, Failed, Locked }
    private sealed record ProjectResult(string? Message, ProjectLocation[] Locations);
    private sealed record ProjectLocation(string Path, int Line, int Column, string Label);
    private CancellationTokenSource? projectLoad;
    private CancellationTokenSource? projectQuery;
    private FileDocumentView? projectQueryView;
    private string? projectPath;
    private string? selectedProject;
    private bool projectReloading;
    private int projectSelectionRevision, projectRefreshRetries;
    private static readonly TimeSpan ProjectRefreshDelay = TimeSpan.FromMilliseconds(500);
    private readonly DispatcherTimer projectRefresh = new(DispatcherPriority.Background) { Interval = ProjectRefreshDelay };
    internal Func<string, CancellationToken, Task>? BeforeProjectLoad { get; set; }

    private sealed record SourceLocationItem(ProjectLocation Location)
    {
        public string Label => Location.Label;
        public string DisplayPath => $"{Location.Path}:{Location.Line}:{Location.Column}";
    }

    private static string ProjectTitle => $"{projectExtension.LanguageName} Project";
    private static string DiagnosticsTitle =>
        $"{projectExtension.LanguageName} File Diagnostics";

    private void InitializeProjectCommands()
    {
        LoadProjectItem.Header = $"Load {ProjectTitle} or Solution…";
        UnloadProjectItem.Header = $"Unload {ProjectTitle}";
        ShowProjectDiagnosticsItem.Header = DiagnosticsTitle;
        ProjectResultsTab.Header = ProjectTitle;
        AutomationProperties.SetName(ProjectResultsTab, $"{ProjectTitle} Results");
        projectRefresh.Tick += RefreshProjectOnTick;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.F12 || Keyboard.Modifiers is not (ModifierKeys.None or ModifierKeys.Shift) ||
                !CanQueryProject()) return;
            e.Handled = true;
            if (!e.IsRepeat) _ = QueryProjectAsync(Keyboard.Modifiers == ModifierKeys.Shift
                ? ProjectAction.References : ProjectAction.Definition);
        };
        RefreshProjectCommands();
    }

    private bool CanQueryProject() => DocumentTabs.SelectedItem is TabItem { Tag: string path, Content: FileDocumentView { AnalysisDocument: not null } }
        && projectExtension.Supports(path) && ProjectServerFor(path) is not null;

    private void RefreshProjectCommands()
    {
        LoadProjectItem.IsEnabled = projectServerEnabled && projectLoad is null &&
            appliedWorkspaceExtensionRoot is { } root && projectServerExecutable is not null && ProjectAllowed(root);
        UnloadProjectItem.IsEnabled = projectServer is not null || projectReloading;
        var enabled = CanQueryProject();
        GoToProjectDefinitionItem.IsEnabled = FindProjectReferencesItem.IsEnabled = ShowProjectInfoItem.IsEnabled =
            ShowProjectDiagnosticsItem.IsEnabled = enabled;
        RefreshWhiteboardScope();
    }

    private async void PickProject(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = $"Load {ProjectTitle} or Solution",
            Filter = $"{projectExtension.LanguageName} project or solution|" +
                string.Join(';', projectExtension.ProjectFilePatterns),
            InitialDirectory = (projectPath is { } current ? Path.GetDirectoryName(current) : workspacePath) ?? ""
        };
        if (picker.ShowDialog(this) != true) return;
        await LoadTrustedProjectAsync(picker.FileName);
    }

    internal async Task LoadTrustedProjectAsync(string path)
    {
        if (ProjectServerFolderFor(path) is not { } root || !ProjectAllowed(root))
        {
            ShowProjectResult(ProjectTitle, "Choose a project or solution inside the approved folder.", []);
            OpenToolTab(ProjectResultsTab);
            return;
        }
        projectManuallyUnloaded = false;
        projectSelectionRevision++;
        selectedProject = path;
        await StartProjectLoadAsync(path, explicitLoad: true);
    }

    private Task<ProjectLoadResult> StartProjectLoadAsync(string path, bool explicitLoad)
    {
        // A picker choice wins over a refresh that may have started behind the dialog.
        // Choosing the same entry intentionally reloads its on-disk project membership.
        if (explicitLoad) projectRefresh.Stop();
        else if (projectPath == path) projectReloading = true;
        if (projectPath is not null || projectLoad is not null)
            ReleaseProject(preserveSelection: true, automaticReload: !explicitLoad);
        else if (explicitLoad) EndProjectReload();
        RestoreProjectFolder(documentDemand: true, retry: true, autoProject: false);
        return projectServer is { } server ? LoadProjectAsync(server, path, explicitLoad, refreshing: !explicitLoad) : Task.FromResult(ProjectLoadResult.Failed);
    }

    private void QueueProjectRefresh()
    {
        if ((projectServer is null && selectedProject is null) || projectManuallyUnloaded) return;
        projectRefreshRetries = 2;
        projectRefresh.Stop();
        projectRefresh.Interval = ProjectRefreshDelay;
        projectRefresh.Start();
    }

    private async void RefreshProjectOnTick(object? sender, EventArgs e)
    {
        projectRefresh.Stop();
        if (projectManuallyUnloaded || !projectServerEnabled) return;
        if (projectLoad is not null)
        {
            projectRefresh.Start();
            return;
        }
        if (selectedProject is not { } path)
        {
            if (projectServer is { } server) TryLoadDefaultProject(server);
            return;
        }
        if (ProjectServerFolderFor(path) is not { } root || !ProjectAllowed(root))
        {
            EndProjectReload();
            return;
        }
        var revision = projectSelectionRevision;
        var result = await StartProjectLoadAsync(path, explicitLoad: false);
        if (result == ProjectLoadResult.Loaded || revision != projectSelectionRevision || projectRefresh.IsEnabled) return;
        if (result != ProjectLoadResult.Locked && projectRefreshRetries-- <= 0)
        {
            EndProjectReload();
            return;
        }
        // Closing a read-only handle does not have to produce another watcher notification.
        projectRefresh.Interval = TimeSpan.FromMilliseconds(Math.Min(8000, projectRefresh.Interval.TotalMilliseconds * 2));
        projectRefresh.Start();
    }

    private async Task<ProjectLoadResult> LoadProjectAsync(ILanguageServer server, string path, bool explicitLoad, bool refreshing = false)
    {
        if (projectLoad is not null || ProjectServerFolderFor(path) is not { } root || !ProjectAllowed(root) ||
            string.Equals(projectPath, path, StringComparison.Ordinal)) return ProjectLoadResult.Failed;
        EndProjectQuery();
        var token = ReplaceRequest(ref projectLoad);
        RefreshProjectCommands();
        if (explicitLoad)
        {
            ShowProjectResult($"Load {ProjectTitle}", $"Loading {Path.GetFileName(path)}…", []);
            OpenToolTab(ProjectResultsTab);
        }
        try
        {
            if (BeforeProjectLoad is { } beforeLoad) await beforeLoad(path, token);
            await server.OpenProjectAsync(path, token);
            if (token.IsCancellationRequested || !ReferenceEquals(server, projectServer)) return ProjectLoadResult.Failed;
            projectPath = path;
            var message = $"Loaded {Path.GetFileName(path)}. Open a source file and press F12 on a symbol.";
            if (refreshing && ProjectResultsList.Items.Count > 0) ProjectResultsMessage.Text = message;
            else ShowProjectResult(ProjectTitle, message, []);
            RefreshProjectServerDocuments(preserveAnnotations: true);
            return ProjectLoadResult.Loaded;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            Debug.WriteLine(error);
            if (!token.IsCancellationRequested)
            {
                if (refreshing && ProjectResultsList.Items.Count > 0) ProjectResultsMessage.Text = $"Couldn’t reload {projectExtension.LanguageName} project: {error.Message}";
                else ShowProjectResult($"Couldn’t load {projectExtension.LanguageName} project", error.Message, []);
                if (error is LocalFile.SharingViolationException) return ProjectLoadResult.Locked;
            }
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                StopRequest(ref projectLoad);
                if (projectReloading && projectPath == path) projectReloading = false;
                RefreshProjectCommands();
            }
        }
        return ProjectLoadResult.Failed;
    }

    private void EndProjectReload()
    {
        if (!projectReloading) return;
        projectReloading = false;
        RefreshProjectCommands();
    }

    private void ReleaseProject(bool preserveSelection = false, bool automaticReload = false)
    {
        if (!automaticReload) projectReloading = false;
        lock (goLaunchPolicyLock) projectServerGrant = null;
        projectServerIdle.Stop();
        projectRefresh.Stop();
        var old = projectServer;
        projectServer = null;
        StopRequest(ref projectLoad);
        EndProjectQuery();
        projectPath = null;
        if (!preserveSelection)
        {
            selectedProject = null;
            projectSelectionRevision++;
        }
        automaticProjectAttempted = false;
        old?.Dispose();
        RefreshProjectCommands();
    }

    private void UnloadProject(object sender, RoutedEventArgs e)
    {
        projectManuallyUnloaded = true;
        ReleaseProject();
        ShowProjectResult(ProjectTitle, "No project loaded.", []);
        RefreshProjectServerDocuments();
    }

    private void ConfigureProjectSource(string path, FileDocumentView view)
    {
        if (!projectExtension.Supports(path)) return;
        var viewport = view.Viewport;
        int? contextOffset = null;
        OpenContext("Go to Definition", ProjectAction.Definition, "F12");
        OpenContext("Find All References", ProjectAction.References, "Shift+F12");
        OpenContext("Symbol Info", ProjectAction.Info);
        OpenContext(DiagnosticsTitle, ProjectAction.Diagnostics);
        viewport.PreviewMouseDown += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Right) contextOffset = viewport.SourceOffsetAt(e.GetPosition(viewport));
        };
        viewport.ContextMenuOpening += (_, e) =>
        {
            if (view.AnalysisDocument is null || ProjectServerFor(path) is null) e.Handled = true;
        };
        viewport.ContextMenuClosing += (_, _) => contextOffset = null;
        return;

        void OpenContext(string header, ProjectAction action, string gesture = "")
        {
            viewport.ContextMenu ??= new();
            var item = new MenuItem { Header = header, InputGestureText = gesture };
            item.Click += async (_, _) => await QueryProjectAsync(action, contextOffset);
            viewport.ContextMenu.Items.Add(item);
        }
    }

    private async void GoToProjectDefinition(object sender, RoutedEventArgs e) => await QueryProjectAsync(ProjectAction.Definition);
    private async void FindProjectReferences(object sender, RoutedEventArgs e) => await QueryProjectAsync(ProjectAction.References);
    private async void ShowProjectInfo(object sender, RoutedEventArgs e) => await QueryProjectAsync(ProjectAction.Info);
    private async void ShowProjectDiagnostics(object sender, RoutedEventArgs e) => await QueryProjectAsync(ProjectAction.Diagnostics);

    private void EndProjectQuery()
    {
        var view = projectQueryView;
        projectQueryView = null;
        StopRequest(ref projectQuery);
        view?.SetProjectStatus(null);
    }

    private async Task QueryProjectAsync(ProjectAction action, int? contextOffset = null)
    {
        if (!CanQueryProject() || DocumentTabs.SelectedItem is not TabItem { Tag: string path, Content: FileDocumentView { Document: { } document } view }) return;
        var title = action switch
        {
            ProjectAction.Definition => "Go to Definition",
            ProjectAction.References => "Find All References",
            ProjectAction.Info => "Symbol Info",
            _ => DiagnosticsTitle
        };
        var offset = contextOffset ?? view.CaretOffset;
        if (ProjectServerFor(path) is not { } server) return;
        if (projectQuery is not null) return;
        var token = ReplaceRequest(ref projectQuery);
        projectQueryView = view;
        view.SetProjectStatus($"{title}…");
        try
        {
            var result = await QueryServerAsync(server, path, document.Text, offset, action, token);
            if (token.IsCancellationRequested || !ReferenceEquals(projectServer, server) ||
                !ReferenceEquals(DocumentTabs.SelectedContent, view) || !ReferenceEquals(view.Document, document)) return;
            if (action == ProjectAction.Definition && result.Locations is [var target])
                await OpenProjectLocationAsync(target);
            else
            {
                ShowProjectResult(title, result.Message, result.Locations);
                OpenToolTab(ProjectResultsTab);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            Debug.WriteLine(error);
            if (!token.IsCancellationRequested && ReferenceEquals(DocumentTabs.SelectedContent, view))
            {
                ShowProjectResult(title, error.Message, []);
                OpenToolTab(ProjectResultsTab);
            }
        }
        finally
        {
            if (!token.IsCancellationRequested) EndProjectQuery();
        }
    }

    private async Task<ProjectResult> QueryServerAsync(ILanguageServer server, string path, string text, int offset,
        ProjectAction action, CancellationToken token)
    {
        // A command can arrive before debounced paint analysis publishes the open/edit.
        if (action != ProjectAction.Diagnostics) await server.AnalyzeAsync(path, text, ++projectServerVersion, token);
        if (action == ProjectAction.Info)
        {
            var hover = (await server.HoverAsync(path, text, offset, token)).ToViewport()?.Documentation;
            return new(hover is null ? "No symbol information at the caret." :
                string.Join("\n", new[] { hover.Signature, hover.Description }.Where(value => !string.IsNullOrWhiteSpace(value))), []);
        }
        if (action == ProjectAction.Diagnostics)
        {
            var diagnostics = await server.DiagnosticsAsync(path, text, ++projectServerVersion, token);
            return new(diagnostics.Length == 0 ? "No diagnostics for this file." : string.Join("\n", diagnostics.Select(d => d.Message).Distinct()), []);
        }
        var locations = action == ProjectAction.Definition ? await server.DefinitionAsync(path, text, offset, token)
            : await server.ReferencesAsync(path, text, offset, token);
        return new(locations.Length == 0 ? "No source locations found in this folder." : null,
            locations.Select(location => new ProjectLocation(location.Path, location.Line, location.Column,
                Path.GetFileName(location.Path))).ToArray());
    }

    private void ShowProjectResult(string title, string? message, ProjectLocation[] locations)
    {
        ProjectResultsHeading.Text = title;
        ProjectResultsMessage.Text = message ?? "";
        ProjectResultsList.ItemsSource = locations.Select(location => new SourceLocationItem(location)).ToArray();
        ProjectResultsList.SelectedIndex = locations.Length == 0 ? -1 : 0;
    }

    private Task OpenProjectLocationAsync(ProjectLocation location) =>
        OpenFileAsync(location.Path, sourceLine: location.Line, sourceColumn: location.Column);

    private async Task OpenSelectedProjectLocationAsync()
    {
        if (projectServer is not null && ProjectResultsList.SelectedItem is SourceLocationItem item && ProjectServerFolderFor(item.Location.Path) is { } root && ProjectAllowed(root))
            await OpenProjectLocationAsync(item.Location);
    }

    private async void OpenProjectResultItemClick(object sender, RoutedEventArgs e) => await OpenSelectedProjectLocationAsync();
    private async void ProjectResultDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject hit && ItemsControl.ContainerFromElement(ProjectResultsList, hit) is ListBoxItem)
            await OpenSelectedProjectLocationAsync();
    }
    private async void ProjectResultKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await OpenSelectedProjectLocationAsync();
    }
    private void ProjectResultSelectionChanged(object sender, SelectionChangedEventArgs e)
        => OpenProjectResultItem.IsEnabled = ProjectResultsList.SelectedItem is not null;
}
