using System.Windows;
using System.Windows.Automation;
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
    internal TextDocument? SavedDocument { get; set; }
    internal Task<bool>? PendingSave { get; set; }
    internal event Action? GoSetupRequested;
    private void RequestGoSetup(object sender, RoutedEventArgs e) => GoSetupRequested?.Invoke();

    internal void SetGoSetup(string? caption)
    {
        GoFileSetup.Content = caption;
        AutomationProperties.SetName(GoFileSetup, caption ?? "");
        GoFileSetup.Visibility = caption is null ? Visibility.Collapsed : Visibility.Visible;
    }
    internal bool IsDirty => Document is { } current && SavedDocument is { } saved && current.Text != saved.Text;
    internal string? MsBuildProject { get; set; }
    internal int? DefinitionLine { get; set; }
    internal int? CSharpDefinitionColumn { get; set; }
    internal int CSharpOffset { get => Viewport.CaretOffset; set => Viewport.PlaceCaret(value); }
    internal PowerShellDefinition[]? PowerShellDefinitions { get; private set; }
    internal bool DefinitionOnly { get; set; }
    internal bool DeferCSharpAnalysis { get; set; }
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
        SavedDocument = document;
        LoadFailed = document is null;
        Viewport.ShowDocument(document);
        RefreshFileStatus();
        Message.Text = message ?? "";
        Message.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void ShowLanguage(JsonAnalysis? analysis, string? error = null)
    {
        LanguageFailed = error is not null;
        Viewport.ShowHighlights(analysis?.Highlights ?? []);
        Viewport.ShowWarnings(analysis?.Diagnostics ?? []);
        LanguageStatus.Text = error ?? "";
        LanguageStatus.Visibility = error is null ? Visibility.Collapsed : Visibility.Visible;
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

    internal void ShowCSharp(HighlightSpan[] highlights, SourceDiagnostic[] diagnostics, string? status = null)
    {
        Viewport.ShowHighlights(highlights);
        Viewport.ShowWarnings(diagnostics);
        LanguageStatus.Text = status ?? "";
        LanguageStatus.Visibility = status is null ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void ShowPowerShell(PowerShellAnalysis? analysis, string? status = null)
    {
        PowerShellDefinitions = analysis?.Definitions;
        Viewport.ShowHighlights(analysis?.Highlights ?? []);
        Viewport.ShowWarnings(analysis?.Diagnostics ?? []);
        LanguageStatus.Text = status ?? "";
        LanguageStatus.Visibility = status is null ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void ShowSyntax(SyntaxAnalysis? analysis, string? status = null)
    {
        Viewport.ShowHighlights(analysis?.Highlights ?? []);
        Viewport.ShowWarnings(analysis?.Diagnostics ?? []);
        Viewport.ShowDocumentation(analysis?.Hovers ?? []);
        LanguageStatus.Text = status ?? "";
        LanguageStatus.Visibility = status is null ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void ShowCompose(ComposeAnalysis? analysis, string? status = null)
    {
        Viewport.ShowHighlights(analysis?.Highlights ?? []);
        Viewport.ShowWarnings(analysis?.Diagnostics ?? []);
        Viewport.ShowDocumentation(analysis?.Hovers ?? []);
        LanguageStatus.Text = status ?? "";
        LanguageStatus.Visibility = status is null ? Visibility.Collapsed : Visibility.Visible;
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
        if (CSharpDefinitionColumn is { } column)
        {
            CSharpDefinitionColumn = null;
            var offset = line >= 1 && line <= Document.LineCount && column > 0 && column <= Document.GetLine(line - 1).Length
                ? Document.GetLineStart(line - 1) + column - 1 : (int?)null;
            if (offset is { } caret) Viewport.PlaceCaret(caret);
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (!IsVisible) return;
                Viewport.RevealLine(SourceScroll, line);
                if (offset is { } position) Viewport.PlaceCaret(position);
                Viewport.Focus();
            }, System.Windows.Threading.DispatcherPriority.Loaded);
        }
        else Viewport.RevealLine(SourceScroll, line);
    }

    internal void SetCSharpProjectStatus(string? status)
    {
        projectStatus = status;
        RefreshFileStatus();
    }

    private string? projectStatus;

    internal void RefreshFileStatus()
    {
        var state = PendingSave is not null ? "Saving…" : IsDirty ? "Unsaved changes" : null;
        FileStatus.Text = Document is not { } document ? "" : string.Join("  ·  ",
            new[] { $"{document.LineCount:N0} lines", state, projectStatus }.OfType<string>());
    }

    internal void ShowEditedDocument(TextDocument document, int start, int removed, int inserted)
    {
        PowerShellDefinitions = null;
        Document = document;
        msBuildInlays = [];
        LanguageFailed = false;
        LanguageStatus.Text = "";
        LanguageStatus.Visibility = Visibility.Collapsed;
        Viewport.ShowEditedDocument(document, start, removed, inserted);
    }

    internal void ShowEditError(string? error)
    {
        EditError.Text = error ?? "";
        EditErrorPanel.Visibility = error is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void DismissEditError(object sender, RoutedEventArgs e) => ShowEditError(null);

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
