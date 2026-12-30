using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Builder.Windows;

public partial class MainWindow
{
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
