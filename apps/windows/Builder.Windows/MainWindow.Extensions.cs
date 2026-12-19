using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Builder.Windows.Extensions;

namespace Builder.Windows;

public partial class MainWindow
{
    private readonly Dictionary<TabItem, CancellationTokenSource> pendingAnalysis = [];
    private JsonExtensionClient? jsonExtension;
    private string jsonDisabledFile = "";
    private bool jsonEnabled;

    private void InitializeExtensions(string settingsDirectory)
    {
        jsonDisabledFile = Path.Combine(settingsDirectory, "json-extension.disabled");
        jsonEnabled = !File.Exists(jsonDisabledFile);
        JsonExtensionEnabled.IsChecked = jsonEnabled;
        JsonExtensionEnabled.Checked += ChangeJsonExtension;
        JsonExtensionEnabled.Unchecked += ChangeJsonExtension;
    }

    private void ChangeJsonExtension(object sender, RoutedEventArgs e)
    {
        var enable = JsonExtensionEnabled.IsChecked == true;
        if (enable == jsonEnabled) return;
        try
        {
            StoreExtensionSetting(jsonDisabledFile, enable);
        }
        catch (Exception error) when (IsFileError(error))
        {
            JsonExtensionEnabled.IsChecked = jsonEnabled;
            ExtensionSettingsError.Text = "Couldn’t save the JSON extension setting.";
            return;
        }

        jsonEnabled = enable;
        ExtensionSettingsError.Text = "";
        if (!enable)
        {
            foreach (var (path, tab) in fileTabs)
                if (IsJson(path)) CancelAnalysis(tab);
            StopJsonWorker();
        }
        foreach (var (path, tab) in fileTabs)
        {
            if (!IsJson(path) || tab.Content is not FileDocumentView view) continue;
            if (enable) AnalyzeJson(path, tab, view);
            else view.ShowLanguage(null);
        }
    }

    private static bool IsJson(string path) => Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase);

    private static void StoreExtensionSetting(string path, bool enable)
    {
        if (enable) File.Delete(path);
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var marker = File.Open(path, FileMode.OpenOrCreate, FileAccess.Write);
        }
    }

    private async void AnalyzeJson(string path, TabItem tab, FileDocumentView view)
    {
        if (!jsonEnabled || !IsJson(path) || !WorkspaceAllows(WorkspaceLanguage.Json, path) || view.Document is not { } document || pendingAnalysis.ContainsKey(tab)) return;
        var request = new CancellationTokenSource();
        pendingAnalysis.Add(tab, request);
        var cancellation = request.Token;
        JsonExtensionClient? client = null;
        try
        {
            client = jsonExtension ??= new JsonExtensionClient();
            var result = await client.AnalyzeAsync(path, document, cancellation);
            if (!cancellation.IsCancellationRequested) view.ShowLanguage(result);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or InvalidDataException or Win32Exception or JsonException or
            InvalidOperationException or OperationCanceledException or FormatException or KeyNotFoundException or ArgumentException)
        {
            Debug.WriteLine(error);
            if (client is not null && ReferenceEquals(client, jsonExtension))
            {
                jsonExtension = null;
                client.Dispose();
            }
            if (!cancellation.IsCancellationRequested) view.ShowLanguage(null, "JSON extension unavailable.");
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

    private void CancelAnalysis(TabItem tab)
    {
        if (!pendingAnalysis.Remove(tab, out var request)) return;
        request.Cancel();
        request.Dispose();
    }

    private void StopExtensions()
    {
        foreach (var tab in pendingAnalysis.Keys.ToArray()) CancelAnalysis(tab);
        StopJsonWorker();
    }

    private void StopJsonWorker()
    {
        jsonExtension?.Dispose();
        jsonExtension = null;
    }
}
