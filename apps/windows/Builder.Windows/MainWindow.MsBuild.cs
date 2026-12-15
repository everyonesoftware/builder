using System.IO;
using System.Windows;
using System.Windows.Controls;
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
    }

    private async void AnalyzeMsBuild(string path, TabItem tab, FileDocumentView view)
    {
        if (!msBuildEnabled || !MsBuildAnalysis.Supports(path) || view.Document is not { } document || pendingAnalysis.ContainsKey(tab)) return;
        var request = new CancellationTokenSource();
        pendingAnalysis.Add(tab, request);
        var cancellation = request.Token;
        try
        {
            var analysis = await Task.Run(() => MsBuildAnalysis.Parse(document.Text, cancellation), cancellation);
            if (!cancellation.IsCancellationRequested) view.ShowMsBuild(analysis);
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
}
