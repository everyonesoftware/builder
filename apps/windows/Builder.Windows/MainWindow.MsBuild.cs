using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Builder.Windows.Extensions;

namespace Builder.Windows;

public partial class MainWindow
{
    private string msBuildDisabledFile = "";
    private bool msBuildEnabled;

    private void InitializeMsBuild(string settingsDirectory)
    {
        msBuildDisabledFile = Path.Combine(settingsDirectory, "msbuild-extension.disabled");
        msBuildEnabled = !File.Exists(msBuildDisabledFile);
        MsBuildExtensionEnabled.IsChecked = msBuildEnabled;
        MsBuildExtensionEnabled.Checked += ChangeMsBuildExtension;
        MsBuildExtensionEnabled.Unchecked += ChangeMsBuildExtension;
    }

    private void ChangeMsBuildExtension(object sender, RoutedEventArgs e)
    {
        var enable = MsBuildExtensionEnabled.IsChecked == true;
        if (enable == msBuildEnabled) return;
        try { StoreExtensionSetting(msBuildDisabledFile, enable); }
        catch (Exception error) when (IsFileError(error))
        {
            MsBuildExtensionEnabled.IsChecked = msBuildEnabled;
            ExtensionSettingsError.Text = "Couldn’t save the MSBuild extension setting.";
            return;
        }
        msBuildEnabled = enable;
        ExtensionSettingsError.Text = "";
        foreach (var (path, tab) in fileTabs)
        {
            if (!MsBuildAnalysis.Supports(path) || tab.Content is not FileDocumentView view) continue;
            if (enable) AnalyzeMsBuild(path, tab, view);
            else
            {
                CancelAnalysis(tab);
                view.ShowMsBuild(null);
            }
        }
        RefreshMsBuildInlayModes();
    }

    private async void AnalyzeMsBuild(string path, TabItem tab, FileDocumentView view)
    {
        if (!msBuildEnabled || !MsBuildAnalysis.Supports(path) || !WorkspaceAllows(WorkspaceLanguage.MsBuild, path) || view.Document is not { } document || pendingAnalysis.ContainsKey(tab)) return;
        var request = new CancellationTokenSource();
        pendingAnalysis.Add(tab, request);
        var cancellation = request.Token;
        var project = view.MsBuildProject;
        string[] openProjects = MsBuildAnalysis.IsProject(path) ? [] : fileTabs.Keys.Where(MsBuildAnalysis.IsProject).ToArray();
        try
        {
            var analysis = await Task.Run(() =>
            {
                var trace = new MsBuildPropertyGraph(path, document, cancellation).Trace(project, openProjects);
                return MsBuildAnalysis.Parse(document.Text, cancellation, trace, path);
            }, cancellation);
            if (!cancellation.IsCancellationRequested)
            {
                view.ShowMsBuild(analysis);
                if (tab.IsSelected) RefreshMsBuildInlayModes();
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            if (pendingAnalysis.TryGetValue(tab, out var current) && ReferenceEquals(current, request))
            {
                pendingAnalysis.Remove(tab);
                request.Dispose();
            }
        }
    }

    private void RefreshSharedMsBuild(TabItem? tab)
    {
        if (!msBuildEnabled || tab is not { Tag: string path, Content: FileDocumentView { Document: not null } view } ||
            !MsBuildAnalysis.Supports(path) || MsBuildAnalysis.IsProject(path)) return;
        CancelAnalysis(tab);
        view.ShowMsBuild(null);
        AnalyzeMsBuild(path, tab, view);
    }

    private void RefreshMsBuildInlayModes()
    {
        var template = DocumentTabs.Template;
        if (template?.FindName("MsBuildInlayModes", DocumentTabs) is not FrameworkElement modes) return;
        var view = DocumentTabs.SelectedContent as FileDocumentView;
        modes.Visibility = view is { HasMsBuildInlays: true } ? Visibility.Visible : Visibility.Collapsed;
        if (template.FindName("MsBuildSourceOnly", DocumentTabs) is ToggleButton source)
            source.IsChecked = view is { MsBuildInlaysVisible: false };
        if (template.FindName("MsBuildInlays", DocumentTabs) is ToggleButton hints)
            hints.IsChecked = view is { MsBuildInlaysVisible: true };
    }

    private void ChangeMsBuildInlayView(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton button && DocumentTabs.SelectedContent is FileDocumentView view)
            view.SetMsBuildInlayVisibility(button.Name == "MsBuildInlays");
        RefreshMsBuildInlayModes();
    }
}
