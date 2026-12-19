using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Builder.Windows.Extensions;
using Microsoft.Win32;

namespace Builder.Windows;

public partial class MainWindow
{
    private CSharpProject? csharpProject;
    private CancellationTokenSource? csharpProjectLoad;
    private CancellationTokenSource? csharpQuery;
    private Task<CSharpProjectResult>? csharpQueryTask;
    private string? csharpProjectPath;

    private sealed record SourceLocationItem(CSharpProjectLocation Location)
    {
        public string Label => Location.Label;
        public string DisplayPath => $"{Location.Path}:{Location.Line}:{Location.Column}";
    }

    private void InitializeCSharpProjectCommands()
    {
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

    private bool CanQueryCSharp() => csharpEnabled && DocumentTabs.SelectedItem is TabItem { Tag: string path, Content: FileDocumentView { Document: not null } }
        && CSharpAnalysis.Supports(path) && WorkspaceAllows(WorkspaceLanguage.CSharp, path);

    private void RefreshCSharpProjectCommands()
    {
        LoadCSharpProjectItem.IsEnabled = csharpEnabled && csharpProjectLoad is null;
        UnloadCSharpProjectItem.IsEnabled = csharpProject is not null || csharpProjectLoad is not null;
        var enabled = CanQueryCSharp();
        GoToCSharpDefinitionItem.IsEnabled = FindCSharpReferencesItem.IsEnabled = ShowCSharpInfoItem.IsEnabled =
            ShowCSharpDiagnosticsItem.IsEnabled = enabled;
    }

    private async void PickCSharpProject(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = "Load C# Project or Solution", Filter = "C# project or solution|*.csproj;*.sln;*.slnx",
            InitialDirectory = (csharpProjectPath is { } current ? Path.GetDirectoryName(current) : workspacePath) ?? ""
        };
        if (picker.ShowDialog(this) != true) return;
        if (MessageBox.Show(this, $"Load this trusted project or solution?\n\n{picker.FileName}\n\nBuilder uses the installed .NET SDK to evaluate this workspace and its referenced projects. Custom MSBuild tasks can run with your permissions. Builder does not request package restore. Continue only if you trust the workspace and its imports.",
                "Trust C# Project or Solution", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await LoadTrustedCSharpProjectAsync(picker.FileName);
    }

    internal async Task LoadTrustedCSharpProjectAsync(string path)
    {
        if (!csharpEnabled || csharpProjectLoad is not null) return;
        ReleaseCSharpProject();
        var token = ReplaceRequest(ref csharpProjectLoad);
        RefreshCSharpProjectCommands();
        ShowCSharpResult("Load C# Project", $"Loading {Path.GetFileName(path)}…", []);
        OpenToolTab(CSharpResultsTab);
        try
        {
            var project = await Task.Run(() => CSharpProject.OpenAsync(path, token), token);
            if (token.IsCancellationRequested) { project.Dispose(); return; }
            csharpProject = project;
            csharpProjectPath = path;
            ShowCSharpResult("C# Project", project.Warning ?? $"Loaded {Path.GetFileName(path)}. Open a source file and press F12 on a symbol.", []);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            Debug.WriteLine(error);
            if (!token.IsCancellationRequested) ShowCSharpResult("Couldn’t load C# project", error.Message, []);
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                StopRequest(ref csharpProjectLoad);
                RefreshCSharpProjectCommands();
            }
        }
    }

    private void ReleaseCSharpProject()
    {
        StopRequest(ref csharpProjectLoad);
        StopRequest(ref csharpQuery);
        var old = csharpProject;
        var query = csharpQueryTask;
        csharpProject = null;
        csharpProjectPath = null;
        csharpQueryTask = null;
        if (old is not null)
        {
            if (query is null || query.IsCompleted) old.Dispose();
            else _ = query.ContinueWith(_ => old.Dispose(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    private void UnloadCSharpProject(object sender, RoutedEventArgs e)
    {
        ReleaseCSharpProject();
        ShowCSharpResult("C# Project", "No project loaded.", []);
        RefreshCSharpProjectCommands();
    }

    private void ConfigureCSharpSource(string path, FileDocumentView view)
    {
        if (!CSharpAnalysis.Supports(path)) return;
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
            if (!csharpEnabled || view.Document is null || !WorkspaceAllows(WorkspaceLanguage.CSharp, path)) e.Handled = true;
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
        if (csharpProject is not { } project)
        {
            ShowCSharpResult(title, "Load a trusted project or solution from the Code menu first.", []);
            OpenToolTab(CSharpResultsTab);
            return;
        }
        if (csharpQuery is not null) return;
        var token = ReplaceRequest(ref csharpQuery);
        view.SetCSharpProjectStatus($"{title}…");
        try
        {
            csharpQueryTask = Task.Run(() => project.QueryAsync(path, document.Text, offset, action, token), token);
            var result = await csharpQueryTask;
            if (token.IsCancellationRequested || !ReferenceEquals(DocumentTabs.SelectedContent, view) || !ReferenceEquals(view.Document, document)) return;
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
            if (!token.IsCancellationRequested || csharpQuery is null)
                view.SetCSharpProjectStatus(null);
            if (!token.IsCancellationRequested)
            {
                csharpQueryTask = null;
                StopRequest(ref csharpQuery);
            }
        }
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
        if (csharpProject is not null && CSharpResultsList.SelectedItem is SourceLocationItem item)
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
