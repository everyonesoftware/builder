using System.IO;
using System.Windows;
using System.Windows.Controls;
using Builder.Windows.Extensions;

namespace Builder.Windows;

public partial class MainWindow
{
    private bool composeEnabled => ExtensionEnabled(WorkspaceLanguage.Compose);

    private async void AnalyzeCompose(string path, TabItem tab, FileDocumentView view)
    {
        if (!composeEnabled || !ComposeAnalysis.Supports(path) || !WorkspaceAllows(WorkspaceLanguage.Compose, path) || view.Document is not { } document || pendingAnalysis.ContainsKey(tab)) return;
        if (document.Text.Length > ComposeAnalysis.MaxSourceLength)
        {
            view.ShowCompose(null, "This file exceeds the Docker Compose analysis limit.");
            return;
        }
        var request = new CancellationTokenSource();
        pendingAnalysis.Add(tab, request);
        var cancellation = request.Token;
        try
        {
            var result = await Task.Run(() => ComposeAnalysis.Parse(document.Text, cancellation), cancellation);
            if (!cancellation.IsCancellationRequested)
                view.ShowCompose(result, result is null ? "Docker Compose analysis exceeded its budget." : null);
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
