using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Xml;
using Builder.Extensions.Api;
using Builder.Windows.Extensions;

namespace Builder.Windows;

public partial class MainWindow
{
    private string extensionSettings = "";
    private readonly Dictionary<TabItem, CancellationTokenSource> pendingAnalysis = [];
    private readonly Dictionary<IDocumentExtension, IAsyncSourceAnalysisExtension> analyzers = [];

    // JSON indentation is still the editor's own, so the app needs to know which files are JSON.
    private static bool IsJson(string path) => Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase);
    private bool jsonEnabled => ExtensionEnabled("Json");

    private static IDocumentExtension? DocumentExtensionFor(string path) =>
        BuiltInExtensions.Documents.FirstOrDefault(extension => extension.Supports(path));

    private void AnalyzeWithDocumentExtension(string path, TabItem tab, FileDocumentView view)
    {
        if (DocumentExtensionFor(path) is { } extension) AnalyzeDocument(extension, path, tab, view);
    }

    private async void AnalyzeDocument(IDocumentExtension extension, string path, TabItem tab, FileDocumentView view)
    {
        if (!ExtensionEnabled(extension.Id) || !extension.Supports(path) || !WorkspaceAllows(extension.Id, path) ||
            view.AnalysisDocument is not { } document || pendingAnalysis.ContainsKey(tab)) return;
        var snapshot = new ExtensionDocumentSnapshot(path, document.Text)
            { Project = view.Project, OpenFiles = [.. fileTabs.Keys] };
        if (snapshot.Text.Length > extension.MaxSourceLength)
        {
            Show(null, $"This file exceeds the {extension.Name} analysis limit.");
            return;
        }
        var request = new CancellationTokenSource();
        pendingAnalysis.Add(tab, request);
        var cancellation = request.Token;
        IAsyncSourceAnalysisExtension? analyzer = null;
        try
        {
            if (!analyzers.TryGetValue(extension, out analyzer))
                analyzers.Add(extension, analyzer = extension.CreateAnalyzer(new ExtensionHost(extensionSettings)));
            var result = await analyzer.AnalyzeAsync(snapshot, cancellation);
            if (!cancellation.IsCancellationRequested && ReferenceEquals(view.Document, document))
                Show(result, result is null ? extension.NoResultNotice : null);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or InvalidDataException or Win32Exception or JsonException or XmlException or
            InvalidOperationException or OperationCanceledException or FormatException or KeyNotFoundException or ArgumentException)
        {
            Debug.WriteLine(error);
            if (analyzer is not null && analyzers.GetValueOrDefault(extension) == analyzer) StopAnalyzer(extension);
            if (!cancellation.IsCancellationRequested && ReferenceEquals(view.Document, document)) Show(null, extension.FailureNotice);
        }
        finally
        {
            if (pendingAnalysis.TryGetValue(tab, out var current) && ReferenceEquals(current, request))
            {
                pendingAnalysis.Remove(tab);
                request.Dispose();
            }
            if (!cancellation.IsCancellationRequested && tab.IsSelected)
            {
                if (extension.HasPreview) RefreshMarkdownModes();
                RefreshInlayModes();
            }
        }

        void Show(SourceAnalysis? analysis, string? notice)
        {
            if (extension.HasPreview) view.ShowMarkdown(analysis, notice);
            else view.ShowSourceAnalysis(analysis, notice);
        }
    }

    // The files that are open may have changed since this one was last analyzed.
    private void RefreshSharedAnalysis(TabItem? tab)
    {
        if (tab is not { Tag: string path, Content: FileDocumentView { AnalysisDocument: not null } view } ||
            DocumentExtensionFor(path) is not { } extension || !extension.ReadsOtherFiles(path) ||
            !ExtensionEnabled(extension.Id)) return;
        CancelAnalysis(tab);
        ClearDocumentAnalysis(extension, view);
        AnalyzeDocument(extension, path, tab, view);
    }

    private void RefreshInlayModes()
    {
        var template = DocumentTabs.Template;
        if (template?.FindName("InlayModes", DocumentTabs) is not FrameworkElement modes) return;
        var view = DocumentTabs.SelectedContent as FileDocumentView;
        modes.Visibility = view is { HasInlays: true } ? Visibility.Visible : Visibility.Collapsed;
        if (template.FindName("SourceOnly", DocumentTabs) is ToggleButton source)
            source.IsChecked = view is { InlaysVisible: false };
        if (template.FindName("InlayHints", DocumentTabs) is ToggleButton hints)
            hints.IsChecked = view is { InlaysVisible: true };
    }

    private void ChangeInlayView(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton button && DocumentTabs.SelectedContent is FileDocumentView view)
            view.SetInlayVisibility(button.Name == "InlayHints");
        RefreshInlayModes();
    }

    private static void ClearDocumentAnalysis(IDocumentExtension extension, FileDocumentView view)
    {
        if (extension.HasPreview) view.ShowMarkdown(null);
        else view.ShowSourceAnalysis(null);
    }

    private void CancelAnalysis(TabItem tab)
    {
        if (!pendingAnalysis.Remove(tab, out var request)) return;
        request.Cancel();
        request.Dispose();
    }

    private void StopExtensions()
    {
        foreach (var tab in pendingAnalysis.Keys.ToArray()) CancelAnalysis(tab);
        foreach (var extension in analyzers.Keys.ToArray()) StopAnalyzer(extension);
    }

    private void StopAnalyzer(IDocumentExtension extension)
    {
        if (analyzers.Remove(extension, out var analyzer)) (analyzer as IDisposable)?.Dispose();
    }

    private void ShowDocumentToolSetup(IDocumentExtension extension)
    {
        var setup = CreateDocumentToolSetupDialog(extension);
        if (IsLoaded) setup.Owner = this;
        setup.ShowDialog();
    }

    internal ToolSetupDialog CreateDocumentToolSetupDialog(IDocumentExtension extension)
    {
        var tool = extension.Tool!;
        var settings = extensionSettings;
        return new(new ToolSetup(extension.Name, tool.Name, tool.Source, tool.Package, tool.Requirements,
                tool.InstallTerms, tool.IsSupported) { Installed = tool.Discover(settings) },
            _ =>
            {
                StopAnalyzer(extension);
                if (workspaceLanguages.FirstOrDefault(entry => entry.Language == extension.Id) is { } entry)
                    RefreshWorkspaceExtensionDocuments(entry);
            },
            token => tool.InstallAsync(settings, token));
    }

    private sealed class ExtensionHost(string settingsDirectory) : IExtensionHost
    {
        public string SettingsDirectory => settingsDirectory;

        public IExtensionWorker StartWorker(string workerArgument) => new ExtensionProcess(workerArgument);
    }
}
