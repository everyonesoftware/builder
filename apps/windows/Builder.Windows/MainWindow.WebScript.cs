using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Builder.Windows.Extensions;

namespace Builder.Windows;

public partial class MainWindow
{
    private string webScriptDisabledFile = "";
    private bool webScriptEnabled;

    private void InitializeWebScript(string settingsDirectory)
    {
        webScriptDisabledFile = Path.Combine(settingsDirectory, "web-script-extension.disabled");
        webScriptEnabled = !File.Exists(webScriptDisabledFile);
        WebScriptExtensionEnabled.IsChecked = webScriptEnabled;
        WebScriptExtensionEnabled.Checked += ChangeWebScriptExtension;
        WebScriptExtensionEnabled.Unchecked += ChangeWebScriptExtension;
    }

    private void ChangeWebScriptExtension(object sender, RoutedEventArgs e)
    {
        var enable = WebScriptExtensionEnabled.IsChecked == true;
        if (enable == webScriptEnabled) return;
        try { StoreExtensionSetting(webScriptDisabledFile, enable); }
        catch (Exception error) when (IsFileError(error))
        {
            WebScriptExtensionEnabled.IsChecked = webScriptEnabled;
            ExtensionSettingsError.Text = "Couldn’t save the TypeScript and JavaScript extension setting.";
            return;
        }
        webScriptEnabled = enable;
        ExtensionSettingsError.Text = "";
        foreach (var (path, tab) in fileTabs)
        {
            if (WebScriptAnalysis.GrammarFor(path) is null || tab.Content is not FileDocumentView view) continue;
            if (enable) AnalyzeWebScript(path, tab, view);
            else
            {
                CancelAnalysis(tab);
                view.ShowWebScript(null);
            }
        }
    }

    private async void AnalyzeWebScript(string path, TabItem tab, FileDocumentView view)
    {
        if (!webScriptEnabled || WebScriptAnalysis.GrammarFor(path) is not { } grammar ||
            view.Document is not { } document || pendingAnalysis.ContainsKey(tab)) return;
        if (document.Text.Length > WebScriptAnalysis.MaxSourceLength)
        {
            view.ShowWebScript(null, "This file exceeds the TypeScript and JavaScript syntax analysis limit.");
            return;
        }
        var request = new CancellationTokenSource();
        pendingAnalysis.Add(tab, request);
        var cancellation = request.Token;
        try
        {
            var result = await WebScriptWorker.AnalyzeAsync(document.Text, grammar, cancellation);
            if (!cancellation.IsCancellationRequested)
                view.ShowWebScript(result, result is null ? "TypeScript and JavaScript syntax analysis exceeded its budget." : null);
        }
        catch (Exception error) when (error is Win32Exception or IOException or JsonException or InvalidOperationException or OperationCanceledException)
        {
            if (!cancellation.IsCancellationRequested) view.ShowWebScript(null, "TypeScript and JavaScript syntax analysis unavailable.");
        }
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
