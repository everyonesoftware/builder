using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Builder.Windows.Extensions;

namespace Builder.Windows;

public partial class MainWindow
{
    private readonly List<StandaloneSyntaxExtension> standaloneSyntaxExtensions = [];

    private sealed record StandaloneSyntaxExtension(string Name, Func<string, bool> Supports,
        Func<string, string, CancellationToken, Task<SyntaxAnalysis?>> Analyze)
    {
        internal bool Enabled { get; set; }
    }

    private void InitializeStandaloneSyntax(string settingsDirectory)
    {
        Register(WebScriptExtensionEnabled, "web-script", "TypeScript and JavaScript",
            path => WebScriptAnalysis.GrammarFor(path) is not null,
            (path, source, cancellation) => WebScriptWorker.AnalyzeAsync(source, WebScriptAnalysis.GrammarFor(path)!.Value, cancellation));
        Register(GoExtensionEnabled, "go", "Go", GoWorker.Supports,
            (_, source, cancellation) => GoWorker.AnalyzeAsync(source, cancellation));

        void Register(CheckBox toggle, string id, string name, Func<string, bool> supports,
            Func<string, string, CancellationToken, Task<SyntaxAnalysis?>> analyze)
        {
            var disabledFile = Path.Combine(settingsDirectory, $"{id}-extension.disabled");
            var extension = new StandaloneSyntaxExtension(name, supports, analyze) { Enabled = !File.Exists(disabledFile) };
            standaloneSyntaxExtensions.Add(extension);
            toggle.IsChecked = extension.Enabled;
            toggle.Checked += Change;
            toggle.Unchecked += Change;

            void Change(object sender, RoutedEventArgs e)
            {
                var enable = toggle.IsChecked == true;
                if (enable == extension.Enabled) return;
                try { StoreExtensionSetting(disabledFile, enable); }
                catch (Exception error) when (IsFileError(error))
                {
                    toggle.IsChecked = extension.Enabled;
                    ExtensionSettingsError.Text = $"Couldn’t save the {extension.Name} extension setting.";
                    return;
                }
                extension.Enabled = enable;
                ExtensionSettingsError.Text = "";
                foreach (var (path, tab) in fileTabs)
                {
                    if (!extension.Supports(path) || tab.Content is not FileDocumentView view) continue;
                    if (enable) AnalyzeStandaloneSyntax(path, tab, view);
                    else
                    {
                        CancelAnalysis(tab);
                        view.ShowSyntax(null);
                    }
                }
            }
        }
    }

    private StandaloneSyntaxExtension? StandaloneSyntaxFor(string path) =>
        standaloneSyntaxExtensions.Find(extension => extension.Supports(path));

    private async void AnalyzeStandaloneSyntax(string path, TabItem tab, FileDocumentView view)
    {
        if (StandaloneSyntaxFor(path) is not { Enabled: true } extension ||
            view.Document is not { } document || pendingAnalysis.ContainsKey(tab)) return;
        if (document.Text.Length > TreeSitterSyntax.MaxSourceLength)
        {
            view.ShowSyntax(null, $"This file exceeds the {extension.Name} syntax analysis limit.");
            return;
        }
        var request = new CancellationTokenSource();
        pendingAnalysis.Add(tab, request);
        var cancellation = request.Token;
        try
        {
            var result = await extension.Analyze(path, document.Text, cancellation);
            if (!cancellation.IsCancellationRequested)
                view.ShowSyntax(result, result is null ? $"{extension.Name} syntax analysis exceeded its budget." : null);
        }
        catch (Exception error) when (error is Win32Exception or IOException or JsonException or InvalidOperationException or OperationCanceledException)
        {
            if (!cancellation.IsCancellationRequested) view.ShowSyntax(null, $"{extension.Name} syntax analysis unavailable.");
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
