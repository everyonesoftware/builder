using System.IO;
using System.Windows;
using System.Windows.Controls;
using Builder.Windows.Extensions;

namespace Builder.Windows;

public partial class MainWindow
{
    private string csharpDisabledFile = "";
    private bool csharpEnabled;

    private void InitializeCSharp(string settingsDirectory)
    {
        csharpDisabledFile = Path.Combine(settingsDirectory, "csharp-extension.disabled");
        csharpEnabled = !File.Exists(csharpDisabledFile);
        CSharpExtensionEnabled.IsChecked = csharpEnabled;
        CSharpExtensionEnabled.Checked += ChangeCSharpExtension;
        CSharpExtensionEnabled.Unchecked += ChangeCSharpExtension;
    }

    private void ChangeCSharpExtension(object sender, RoutedEventArgs e)
    {
        var enable = CSharpExtensionEnabled.IsChecked == true;
        if (enable == csharpEnabled) return;
        try { StoreExtensionSetting(csharpDisabledFile, enable); }
        catch (Exception error) when (IsFileError(error))
        {
            CSharpExtensionEnabled.IsChecked = csharpEnabled;
            ExtensionSettingsError.Text = "Couldn’t save the C#/.NET extension setting.";
            return;
        }
        csharpEnabled = enable;
        if (!enable)
        {
            ReleaseCSharpProject();
            ShowCSharpResult("C# Project", "C#/.NET is disabled.", []);
        }
        RefreshCSharpProjectCommands();
        ExtensionSettingsError.Text = "";
        foreach (var (path, tab) in fileTabs)
        {
            if (!CSharpAnalysis.Supports(path) || tab.Content is not FileDocumentView view) continue;
            if (enable) AnalyzeCSharp(path, tab, view);
            else
            {
                CancelAnalysis(tab);
                view.ShowCSharp(null);
            }
        }
    }

    private async void AnalyzeCSharp(string path, TabItem tab, FileDocumentView view)
    {
        if (!csharpEnabled || !CSharpAnalysis.Supports(path) || !WorkspaceAllows(WorkspaceLanguage.CSharp, path) || view.Document is not { } document || pendingAnalysis.ContainsKey(tab)) return;
        if (document.Text.Length > CSharpAnalysis.MaxSourceLength)
        {
            view.ShowCSharp(null, "This file exceeds the C# syntax analysis limit.");
            return;
        }

        var request = new CancellationTokenSource();
        pendingAnalysis.Add(tab, request);
        var cancellation = request.Token;
        try
        {
            var analysis = await Task.Run(() => CSharpAnalysis.Parse(document.Text, cancellation), cancellation);
            if (!cancellation.IsCancellationRequested) view.ShowCSharp(analysis);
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
