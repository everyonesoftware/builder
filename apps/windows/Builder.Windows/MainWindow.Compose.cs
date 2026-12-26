using System.Windows.Controls;
using Builder.Extensions.Api;
using Builder.Extensions.Compose;

namespace Builder.Windows;

public partial class MainWindow
{
    private static readonly ISourceAnalysisExtension composeExtension = new ComposeExtension();

    private async void AnalyzeCompose(string path, TabItem tab, FileDocumentView view)
    {
        if (!ExtensionEnabled(WorkspaceLanguage.Compose) || !composeExtension.Supports(path) || !WorkspaceAllows(WorkspaceLanguage.Compose, path) ||
            view.AnalysisDocument is not { } document || pendingAnalysis.ContainsKey(tab)) return;
        var snapshot = new ExtensionDocumentSnapshot(path, document.Text);
        if (snapshot.Text.Length > composeExtension.MaxSourceLength)
        {
            view.ShowSourceAnalysis(null, "This file exceeds the Docker Compose analysis limit.");
            return;
        }
        var request = new CancellationTokenSource();
        pendingAnalysis.Add(tab, request);
        var cancellation = request.Token;
        try
        {
            var result = await Task.Run(() => composeExtension.Analyze(snapshot, cancellation), cancellation);
            if (!cancellation.IsCancellationRequested && ReferenceEquals(view.Document, document))
                view.ShowSourceAnalysis(result, result is null ? "Docker Compose analysis exceeded its budget." : null);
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
