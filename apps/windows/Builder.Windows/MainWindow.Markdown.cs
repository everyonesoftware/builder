using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Xml;
using System.Xml.Linq;
using Builder.Windows.Extensions;

namespace Builder.Windows;

public partial class MainWindow
{
    private bool markdownEnabled => ExtensionEnabled(WorkspaceLanguage.Markdown);

    private void InitializeMarkdown()
    {
        // Read only the bundled geometry; never load SVG from a document or the network.
        using var asset = Application.GetResourceStream(new Uri("/Builder;component/Extensions/Markdown/markdown-mark.svg", UriKind.Relative)).Stream;
        var outline = new GeometryGroup { FillRule = FillRule.EvenOdd };
        foreach (var path in XElement.Load(asset).Descendants().Where(node => node.Name.LocalName == "path"))
            outline.Children.Add(Geometry.Parse((string)path.Attribute("d")!));
        outline.Freeze();
        MarkdownIconGeometry.Data = outline;
    }

    private static bool IsMarkdown(string path) => Path.GetExtension(path).ToLowerInvariant() is ".md" or ".markdown";

    private async void AnalyzeMarkdown(string path, TabItem tab, FileDocumentView view)
    {
        if (!markdownEnabled || !IsMarkdown(path) || !WorkspaceAllows(WorkspaceLanguage.Markdown, path) || view.Document is not { } document || pendingAnalysis.ContainsKey(tab)) return;
        var request = new CancellationTokenSource();
        pendingAnalysis.Add(tab, request);
        var cancellation = request.Token;
        try
        {
            var analysis = await Task.Run(() => MarkdownAnalysis.Parse(document.Text, cancellation), cancellation);
            if (cancellation.IsCancellationRequested) return;
            view.ShowMarkdown(analysis);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is XmlException or ArgumentException or InvalidOperationException)
        {
            Debug.WriteLine(error);
            if (!cancellation.IsCancellationRequested) view.ShowMarkdown(null, "Markdown preview unavailable.");
        }
        finally
        {
            if (pendingAnalysis.TryGetValue(tab, out var current) && ReferenceEquals(current, request))
            {
                pendingAnalysis.Remove(tab);
                request.Dispose();
            }
            if (!cancellation.IsCancellationRequested && tab.IsSelected) RefreshMarkdownModes();
        }
    }

    private void RefreshMarkdownModes()
    {
        DocumentTabs.ApplyTemplate();
        if (DocumentTabs.Template?.FindName("MarkdownModes", DocumentTabs) is not FrameworkElement controls) return;
        var view = DocumentTabs.SelectedContent as FileDocumentView;
        controls.Visibility = view is { HasMarkdownPreview: true } ? Visibility.Visible : Visibility.Collapsed;
        foreach (var mode in Enum.GetValues<MarkdownViewMode>())
        {
            var name = mode == MarkdownViewMode.Preview ? "MarkdownRendered" : $"Markdown{mode}";
            if (DocumentTabs.Template.FindName(name, DocumentTabs) is ToggleButton option)
                option.IsChecked = view is { HasMarkdownPreview: true } && view.Mode == mode;
        }
    }

    private void ChangeMarkdownView(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton { Tag: string mode } && Enum.TryParse<MarkdownViewMode>(mode, out var value) &&
            DocumentTabs.SelectedContent is FileDocumentView { HasMarkdownPreview: true } view)
        {
            view.SetMarkdownMode(value);
            RefreshMarkdownModes();
        }
    }
}
