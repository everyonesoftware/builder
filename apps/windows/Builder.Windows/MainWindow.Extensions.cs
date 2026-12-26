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
    private bool jsonEnabled => ExtensionEnabled(WorkspaceLanguage.Json);

    private static bool IsJson(string path) => Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase);

    private async void AnalyzeJson(string path, TabItem tab, FileDocumentView view)
    {
        if (!jsonEnabled || !IsJson(path) || !WorkspaceAllows(WorkspaceLanguage.Json, path) || view.AnalysisDocument is not { } document || pendingAnalysis.ContainsKey(tab)) return;
        var request = new CancellationTokenSource();
        pendingAnalysis.Add(tab, request);
        var cancellation = request.Token;
        JsonExtensionClient? client = null;
        try
        {
            client = jsonExtension ??= new JsonExtensionClient();
            var result = await client.AnalyzeAsync(new ExtensionDocumentSnapshot(path, document.Text), cancellation);
            if (!cancellation.IsCancellationRequested) view.ShowSourceAnalysis(result);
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
            if (!cancellation.IsCancellationRequested) view.ShowSourceAnalysis(null, "JSON extension unavailable.");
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
