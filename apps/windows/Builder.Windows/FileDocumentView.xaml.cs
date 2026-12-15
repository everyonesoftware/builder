using System.Windows;
using System.Windows.Controls;
using Builder.Core;
using Builder.Windows.Extensions;

namespace Builder.Windows;

public partial class FileDocumentView : UserControl
{
    internal FileDocumentView() => InitializeComponent();

    internal bool LoadFailed { get; private set; }
    internal bool LanguageFailed { get; private set; }
    internal TextDocument? Document { get; private set; }

    internal void ShowLoading()
    {
        LoadFailed = false;
        Message.Text = "Opening file…";
        Message.Visibility = Visibility.Visible;
    }

    internal void ShowResult(TextDocument? document, string? message)
    {
        Document = document;
        LoadFailed = document is null;
        Viewport.ShowDocument(document);
        FileStatus.Text = document is null ? "Read only" : $"{document.LineCount:N0} lines  ·  Read only";
        Message.Text = message ?? "";
        Message.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void ShowLanguage(JsonAnalysis? analysis, string? error = null)
    {
        LanguageFailed = error is not null;
        Viewport.ShowHighlights(analysis?.Highlights ?? []);
        var status = analysis?.Diagnostic ?? error;
        LanguageStatus.Text = status ?? "";
        LanguageStatus.Visibility = status is null ? Visibility.Collapsed : Visibility.Visible;
    }
}
