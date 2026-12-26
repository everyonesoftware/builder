using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Builder.Windows.Extensions;

namespace Builder.Windows;

public partial class MainWindow
{
    private async void AnalyzeStandaloneSyntax(string path, TabItem tab, FileDocumentView view)
    {
        if (WebScriptAnalysis.GrammarFor(path) is not { } grammar || !WorkspaceAllows(WorkspaceLanguage.WebScript, path) ||
            view.AnalysisDocument is not { } document || pendingAnalysis.ContainsKey(tab)) return;
        if (document.Text.Length > TreeSitterSyntax.MaxSourceLength)
        {
            view.ShowSyntax(null, $"This file exceeds the TypeScript / JavaScript syntax analysis limit.");
            return;
        }
        var request = new CancellationTokenSource();
        pendingAnalysis.Add(tab, request);
        var cancellation = request.Token;
        try
        {
            var result = await WebScriptWorker.AnalyzeAsync(document.Text, grammar, cancellation);
            if (!cancellation.IsCancellationRequested)
                view.ShowSyntax(result, result is null ? $"TypeScript / JavaScript syntax analysis exceeded its budget." : null);
        }
        catch (Exception error) when (error is Win32Exception or IOException or JsonException or InvalidOperationException or OperationCanceledException)
        {
            if (!cancellation.IsCancellationRequested) view.ShowSyntax(null, $"TypeScript / JavaScript syntax analysis unavailable.");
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
