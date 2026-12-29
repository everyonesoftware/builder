using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Builder.Extensions.CSharp;
using Builder.Windows.Extensions;
using Microsoft.Win32;

namespace Builder.Windows;

public partial class MainWindow
{
    private enum CSharpProjectAction { Definition, References, Info, Diagnostics }
    private enum CSharpProjectLoadResult { Loaded, Failed, Locked }
    private sealed record CSharpProjectResult(string? Message, CSharpProjectLocation[] Locations);
    private sealed record CSharpProjectLocation(string Path, int Line, int Column, string Label);
    private CancellationTokenSource? csharpProjectLoad;
    private CancellationTokenSource? csharpQuery;
    private FileDocumentView? csharpQueryView;
    private string? csharpProjectPath;
    private string? csharpSelectedProject;
    private bool csharpProjectReloading;
    private int csharpSelectionRevision, csharpRefreshRetries;
    private static readonly TimeSpan CSharpRefreshDelay = TimeSpan.FromMilliseconds(500);
    private readonly DispatcherTimer csharpProjectRefresh = new(DispatcherPriority.Background) { Interval = CSharpRefreshDelay };
    internal Func<string, CancellationToken, Task>? BeforeCSharpProjectLoad { get; set; }

    private sealed record SourceLocationItem(CSharpProjectLocation Location)
    {
        public string Label => Location.Label;
        public string DisplayPath => $"{Location.Path}:{Location.Line}:{Location.Column}";
    }

    private void InitializeCSharpProjectCommands()
    {
        csharpProjectRefresh.Tick += RefreshCSharpProjectOnTick;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.F12 || Keyboard.Modifiers is not (ModifierKeys.None or ModifierKeys.Shift) ||
                !CanQueryCSharp()) return;
            e.Handled = true;
            if (!e.IsRepeat) _ = QueryCSharpAsync(Keyboard.Modifiers == ModifierKeys.Shift
                ? CSharpProjectAction.References : CSharpProjectAction.Definition);
        };
        RefreshCSharpProjectCommands();
    }

    private bool CanQueryCSharp() => DocumentTabs.SelectedItem is TabItem { Tag: string path, Content: FileDocumentView { AnalysisDocument: not null } }
        && IsCSharp(path) && CSharpServerFor(path) is not null;

    private void RefreshCSharpProjectCommands(bool resumeWhiteboardReload = false)
    {
        LoadCSharpProjectItem.IsEnabled = csharpEnabled && csharpProjectLoad is null &&
            appliedWorkspaceExtensionRoot is { } root && roslynExecutable is not null && CSharpProjectAllowed(root);
        UnloadCSharpProjectItem.IsEnabled = csharpServer is not null || csharpProjectReloading;
        var enabled = CanQueryCSharp();
        GoToCSharpDefinitionItem.IsEnabled = FindCSharpReferencesItem.IsEnabled = ShowCSharpInfoItem.IsEnabled =
            ShowCSharpDiagnosticsItem.IsEnabled = enabled;
        RefreshWhiteboardScope(resumeWhiteboardReload);
    }

    private async void PickCSharpProject(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = "Load C# Project or Solution", Filter = "C# project or solution|*.csproj;*.sln;*.slnx",
            InitialDirectory = (csharpProjectPath is { } current ? Path.GetDirectoryName(current) : workspacePath) ?? ""
        };
        if (picker.ShowDialog(this) != true) return;
        await LoadTrustedCSharpProjectAsync(picker.FileName);
    }

    internal async Task LoadTrustedCSharpProjectAsync(string path)
    {
        if (CSharpFolderFor(path) is not { } root || !CSharpProjectAllowed(root))
        {
            ShowCSharpResult("C# Project", "Choose a project or solution inside the approved folder.", []);
            OpenToolTab(CSharpResultsTab);
            return;
        }
        csharpManuallyUnloaded = false;
        csharpSelectionRevision++;
        csharpSelectedProject = path;
        await StartCSharpProjectLoadAsync(path, explicitLoad: true);
    }

    private Task<CSharpProjectLoadResult> StartCSharpProjectLoadAsync(string path, bool explicitLoad)
    {
        // A picker choice wins over a refresh that may have started behind the dialog.
        // Choosing the same entry intentionally reloads its on-disk project membership.
        if (explicitLoad) csharpProjectRefresh.Stop();
        else if (csharpProjectPath == path)
        {
            // Release publishes command and board state synchronously. Block the old board
            // first, without treating a watcher reload of this project as a new selection.
            csharpProjectReloading = true;
            RefreshWhiteboardScope();
        }
        if (csharpProjectPath is not null || csharpProjectLoad is not null)
            ReleaseCSharpProject(preserveSelection: true, automaticReload: !explicitLoad);
        else if (explicitLoad) EndCSharpProjectReload();
        RestoreCSharpFolder(documentDemand: true, retry: true, autoProject: false);
        return csharpServer is { } server ? LoadRoslynProjectAsync(server, path, explicitLoad, refreshing: !explicitLoad) : Task.FromResult(CSharpProjectLoadResult.Failed);
    }

    private void QueueCSharpProjectRefresh()
    {
        if ((csharpServer is null && csharpSelectedProject is null) || csharpManuallyUnloaded) return;
        csharpRefreshRetries = 2;
        csharpProjectRefresh.Stop();
        csharpProjectRefresh.Interval = CSharpRefreshDelay;
        csharpProjectRefresh.Start();
    }

    private async void RefreshCSharpProjectOnTick(object? sender, EventArgs e)
    {
        csharpProjectRefresh.Stop();
        if (csharpManuallyUnloaded || !csharpEnabled) return;
        if (csharpProjectLoad is not null)
        {
            csharpProjectRefresh.Start();
            return;
        }
        if (csharpSelectedProject is not { } path)
        {
            if (csharpServer is { } server) TryLoadDefaultCSharpProject(server);
            return;
        }
        if (CSharpFolderFor(path) is not { } root || !CSharpProjectAllowed(root))
        {
            EndCSharpProjectReload();
            return;
        }
        var revision = csharpSelectionRevision;
        var result = await StartCSharpProjectLoadAsync(path, explicitLoad: false);
        if (result == CSharpProjectLoadResult.Loaded || revision != csharpSelectionRevision || csharpProjectRefresh.IsEnabled) return;
        if (result != CSharpProjectLoadResult.Locked && csharpRefreshRetries-- <= 0)
        {
            EndCSharpProjectReload();
            return;
        }
        // Closing a read-only handle does not have to produce another watcher notification.
        csharpProjectRefresh.Interval = TimeSpan.FromMilliseconds(Math.Min(8000, csharpProjectRefresh.Interval.TotalMilliseconds * 2));
        csharpProjectRefresh.Start();
    }

    private async Task<CSharpProjectLoadResult> LoadRoslynProjectAsync(CSharpLanguageServer server, string path, bool explicitLoad, bool refreshing = false)
    {
        if (csharpProjectLoad is not null || CSharpFolderFor(path) is not { } root || !CSharpProjectAllowed(root) ||
            string.Equals(csharpProjectPath, path, StringComparison.Ordinal)) return CSharpProjectLoadResult.Failed;
        EndCSharpQuery();
        var token = ReplaceRequest(ref csharpProjectLoad);
        RefreshCSharpProjectCommands();
        if (explicitLoad)
        {
            ShowCSharpResult("Load C# Project", $"Loading {Path.GetFileName(path)}…", []);
            OpenToolTab(CSharpResultsTab);
        }
        try
        {
            if (BeforeCSharpProjectLoad is { } beforeLoad) await beforeLoad(path, token);
            await server.OpenProjectAsync(path, token);
            if (token.IsCancellationRequested || !ReferenceEquals(server, csharpServer)) return CSharpProjectLoadResult.Failed;
            csharpProjectPath = path;
            var message = $"Loaded {Path.GetFileName(path)}. Open a source file and press F12 on a symbol.";
            if (refreshing && CSharpResultsList.Items.Count > 0) CSharpResultsMessage.Text = message;
            else ShowCSharpResult("C# Project", message, []);
            RefreshCSharpServerDocuments(preserveAnnotations: true);
            return CSharpProjectLoadResult.Loaded;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            Debug.WriteLine(error);
            if (!token.IsCancellationRequested)
            {
                if (refreshing && CSharpResultsList.Items.Count > 0) CSharpResultsMessage.Text = "Couldn’t reload C# project: " + error.Message;
                else ShowCSharpResult("Couldn’t load C# project", error.Message, []);
                if (error is MsBuildLocalFile.SharingViolationException) return CSharpProjectLoadResult.Locked;
            }
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                StopRequest(ref csharpProjectLoad);
                var resumeWhiteboardReload = csharpProjectReloading && csharpProjectPath == path;
                if (resumeWhiteboardReload) csharpProjectReloading = false;
                RefreshCSharpProjectCommands(resumeWhiteboardReload);
            }
        }
        return CSharpProjectLoadResult.Failed;
    }

    private void EndCSharpProjectReload()
    {
        if (!csharpProjectReloading) return;
        csharpProjectReloading = false;
        RefreshCSharpProjectCommands();
    }

    private void ReleaseCSharpProject(bool preserveSelection = false, bool automaticReload = false)
    {
        if (!automaticReload) csharpProjectReloading = false;
        lock (goLaunchPolicyLock) csharpGrant = null;
        csharpIdle.Stop();
        csharpProjectRefresh.Stop();
        var old = csharpServer;
        csharpServer = null;
        StopRequest(ref csharpProjectLoad);
        EndCSharpQuery();
        csharpProjectPath = null;
        if (!preserveSelection)
        {
            csharpSelectedProject = null;
            csharpSelectionRevision++;
        }
        csharpAutomaticProjectAttempted = false;
        old?.Dispose();
        RefreshCSharpProjectCommands();
    }

    private void UnloadCSharpProject(object sender, RoutedEventArgs e)
    {
        csharpManuallyUnloaded = true;
        ReleaseCSharpProject();
        ShowCSharpResult("C# Project", "No project loaded.", []);
        RefreshCSharpServerDocuments();
    }

    private void ConfigureCSharpSource(string path, FileDocumentView view)
    {
        if (!IsCSharp(path)) return;
        var viewport = view.Viewport;
        int? contextOffset = null;
        OpenContext("Go to Definition", CSharpProjectAction.Definition, "F12");
        OpenContext("Find All References", CSharpProjectAction.References, "Shift+F12");
        OpenContext("Symbol Info", CSharpProjectAction.Info);
        OpenContext("C# File Diagnostics", CSharpProjectAction.Diagnostics);
        viewport.PreviewMouseDown += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Right) contextOffset = viewport.CSharpSourceOffsetAt(e.GetPosition(viewport));
        };
        viewport.ContextMenuOpening += (_, e) =>
        {
            if (view.AnalysisDocument is null || CSharpServerFor(path) is null) e.Handled = true;
        };
        viewport.ContextMenuClosing += (_, _) => contextOffset = null;
        return;

        void OpenContext(string header, CSharpProjectAction action, string gesture = "")
        {
            viewport.ContextMenu ??= new();
            var item = new MenuItem { Header = header, InputGestureText = gesture };
            item.Click += async (_, _) => await QueryCSharpAsync(action, contextOffset);
            viewport.ContextMenu.Items.Add(item);
        }
    }

    private async void GoToCSharpDefinition(object sender, RoutedEventArgs e) => await QueryCSharpAsync(CSharpProjectAction.Definition);
    private async void FindCSharpReferences(object sender, RoutedEventArgs e) => await QueryCSharpAsync(CSharpProjectAction.References);
    private async void ShowCSharpInfo(object sender, RoutedEventArgs e) => await QueryCSharpAsync(CSharpProjectAction.Info);
    private async void ShowCSharpDiagnostics(object sender, RoutedEventArgs e) => await QueryCSharpAsync(CSharpProjectAction.Diagnostics);

    private void EndCSharpQuery()
    {
        var view = csharpQueryView;
        csharpQueryView = null;
        StopRequest(ref csharpQuery);
        view?.SetCSharpProjectStatus(null);
    }

    private async Task QueryCSharpAsync(CSharpProjectAction action, int? contextOffset = null)
    {
        if (!CanQueryCSharp() || DocumentTabs.SelectedItem is not TabItem { Tag: string path, Content: FileDocumentView { Document: { } document } view }) return;
        var title = action switch
        {
            CSharpProjectAction.Definition => "Go to Definition",
            CSharpProjectAction.References => "Find All References",
            CSharpProjectAction.Info => "Symbol Info",
            _ => "C# File Diagnostics"
        };
        var offset = contextOffset ?? view.CSharpOffset;
        if (CSharpServerFor(path) is not { } server) return;
        if (csharpQuery is not null) return;
        var token = ReplaceRequest(ref csharpQuery);
        csharpQueryView = view;
        view.SetCSharpProjectStatus($"{title}…");
        try
        {
            var result = await QueryRoslynAsync(server, path, document.Text, offset, action, token);
            if (token.IsCancellationRequested || !ReferenceEquals(csharpServer, server) ||
                !ReferenceEquals(DocumentTabs.SelectedContent, view) || !ReferenceEquals(view.Document, document)) return;
            if (action == CSharpProjectAction.Definition && result.Locations is [var target])
                await OpenCSharpLocationAsync(target);
            else
            {
                ShowCSharpResult(title, result.Message, result.Locations);
                OpenToolTab(CSharpResultsTab);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            Debug.WriteLine(error);
            if (!token.IsCancellationRequested && ReferenceEquals(DocumentTabs.SelectedContent, view))
            {
                ShowCSharpResult(title, error.Message, []);
                OpenToolTab(CSharpResultsTab);
            }
        }
        finally
        {
            if (!token.IsCancellationRequested) EndCSharpQuery();
        }
    }

    private async Task<CSharpProjectResult> QueryRoslynAsync(CSharpLanguageServer server, string path, string text, int offset,
        CSharpProjectAction action, CancellationToken token)
    {
        // A command can arrive before debounced paint analysis publishes the open/edit.
        if (action != CSharpProjectAction.Diagnostics) await server.AnalyzeAsync(path, text, ++csharpVersion, token);
        if (action == CSharpProjectAction.Info)
        {
            var hover = (await server.HoverAsync(path, text, offset, token)).ToViewport()?.Documentation;
            return new(hover is null ? "No symbol information at the caret." :
                string.Join("\n", new[] { hover.Signature, hover.Description }.Where(value => !string.IsNullOrWhiteSpace(value))), []);
        }
        if (action == CSharpProjectAction.Diagnostics)
        {
            var diagnostics = await server.DiagnosticsAsync(path, text, ++csharpVersion, token);
            return new(diagnostics.Length == 0 ? "No diagnostics for this file." : string.Join("\n", diagnostics.Select(d => d.Message).Distinct()), []);
        }
        var locations = action == CSharpProjectAction.Definition ? await server.DefinitionAsync(path, text, offset, token)
            : await server.ReferencesAsync(path, text, offset, token);
        return new(locations.Length == 0 ? "No source locations found in this folder." : null,
            locations.Select(location => new CSharpProjectLocation(location.Path, location.Line + 1, location.Column + 1,
                Path.GetFileName(location.Path))).ToArray());
    }

    private void ShowCSharpResult(string title, string? message, CSharpProjectLocation[] locations)
    {
        CSharpResultsHeading.Text = title;
        CSharpResultsMessage.Text = message ?? "";
        CSharpResultsList.ItemsSource = locations.Select(location => new SourceLocationItem(location)).ToArray();
        CSharpResultsList.SelectedIndex = locations.Length == 0 ? -1 : 0;
    }

    private Task OpenCSharpLocationAsync(CSharpProjectLocation location) =>
        OpenFileAsync(location.Path, sourceLine: location.Line, sourceColumn: location.Column);

    private async Task OpenSelectedCSharpLocationAsync()
    {
        if (csharpServer is not null && CSharpResultsList.SelectedItem is SourceLocationItem item && CSharpFolderFor(item.Location.Path) is { } root && CSharpProjectAllowed(root))
            await OpenCSharpLocationAsync(item.Location);
    }

    private async void OpenCSharpResultItemClick(object sender, RoutedEventArgs e) => await OpenSelectedCSharpLocationAsync();
    private async void CSharpResultDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject hit && ItemsControl.ContainerFromElement(CSharpResultsList, hit) is ListBoxItem)
            await OpenSelectedCSharpLocationAsync();
    }
    private async void CSharpResultKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await OpenSelectedCSharpLocationAsync();
    }
    private void CSharpResultSelectionChanged(object sender, SelectionChangedEventArgs e)
        => OpenCSharpResultItem.IsEnabled = CSharpResultsList.SelectedItem is not null;
}
