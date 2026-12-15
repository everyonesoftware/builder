using System.Windows;
using System.Windows.Controls;
using Builder.Core;
using Builder.Windows.Extensions;

namespace Builder.Windows;

internal enum MarkdownViewMode { Source, Split, Preview }

public partial class FileDocumentView : UserControl
{
    internal FileDocumentView() => InitializeComponent();

    internal bool LoadFailed { get; private set; }
    internal bool LanguageFailed { get; private set; }
    internal TextDocument? Document { get; private set; }
    internal string? MsBuildProject { get; set; }
    internal int? DefinitionLine { get; set; }
    internal bool DefinitionOnly { get; set; }
    private MsBuildInlay[] msBuildInlays = [];
    internal bool HasMsBuildInlays => msBuildInlays.Length != 0;
    internal bool MsBuildInlaysVisible { get; private set; } = true;
    internal bool HasMarkdownPreview => MarkdownPreview.Document is not null;
    internal MarkdownViewMode Mode { get; private set; } = MarkdownViewMode.Split;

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

    internal void ShowMarkdown(MarkdownAnalysis? analysis, string? error = null)
    {
        Viewport.ShowHighlights(analysis?.Highlights ?? []);
        Viewport.ShowWarnings(analysis?.Warnings ?? []);
        MarkdownPreview.Document = analysis?.Preview is { } preview ? MarkdownPreviewDocument.Create(preview) : null;
        SetMarkdownMode(Mode);
        var message = error ?? (analysis is { Preview: null } ? "Markdown preview unavailable for this document." : null);
        LanguageStatus.Text = message ?? "";
        LanguageStatus.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void ShowMsBuild(MsBuildAnalysis? analysis)
    {
        Viewport.ShowHighlights(analysis?.Highlights ?? []);
        Viewport.ShowDocumentation(analysis?.Hovers ?? []);
        msBuildInlays = analysis?.Inlays ?? [];
        Viewport.ShowInlays(MsBuildInlaysVisible ? msBuildInlays : []);
    }

    internal void SetMsBuildInlayVisibility(bool visible)
    {
        if (visible == MsBuildInlaysVisible) return;
        MsBuildInlaysVisible = visible;
        Viewport.ShowInlays(visible ? msBuildInlays : []);
    }

    internal void RevealDefinition()
    {
        if (Document is null || DefinitionLine is not { } line) return;
        DefinitionLine = null;
        Viewport.RevealLine(SourceScroll, line);
    }

    internal void SetMarkdownMode(MarkdownViewMode mode)
    {
        Mode = mode;
        var source = !HasMarkdownPreview || mode != MarkdownViewMode.Preview;
        var preview = HasMarkdownPreview && mode != MarkdownViewMode.Source;
        SourceScroll.Visibility = source ? Visibility.Visible : Visibility.Collapsed;
        MarkdownPreview.Visibility = preview ? Visibility.Visible : Visibility.Collapsed;
        SourceColumn.Width = source ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        PreviewColumn.Width = preview ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        PreviewBorder.BorderThickness = source && preview ? new Thickness(1, 0, 0, 0) : new Thickness(0);
    }
}
