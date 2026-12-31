using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using Builder.Core;
using Builder.Windows.Extensions;
using ExtensionApi = Builder.Extensions.Api;

namespace Builder.Windows;

internal enum MarkdownViewMode { Source, Split, Preview }

public partial class FileDocumentView : UserControl
{
    private const int WmMouseHWheel = 0x020E;
    private readonly HwndSourceHook horizontalWheelHook;

    internal FileDocumentView()
    {
        InitializeComponent();
        horizontalWheelHook = OnHorizontalWheel;
        PresentationSource.AddSourceChangedHandler(this, HorizontalWheelSourceChanged);
    }

    private void HorizontalWheelSourceChanged(object sender, SourceChangedEventArgs e)
    {
        if (e.OldSource is HwndSource { IsDisposed: false } oldSource) oldSource.RemoveHook(horizontalWheelHook);
        if (e.NewSource is HwndSource newSource) newSource.AddHook(horizontalWheelHook);
    }

    private nint OnHorizontalWheel(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != WmMouseHWheel || Document is null || !Viewport.IsVisible || !Viewport.IsEnabled ||
            Viewport.ScrollOwner != SourceScroll || HwndSource.FromHwnd(hwnd)?.RootVisual is not UIElement root)
            return 0;

        // Native wheel coordinates are signed screen pixels, including on monitors left of or above the primary one.
        var point = new Point(unchecked((short)lParam), unchecked((short)(lParam >> 16)));
        if (root.InputHitTest(root.PointFromScreen(point)) != Viewport) return 0;

        // WM_MOUSEHWHEEL is positive to the right, opposite to Shift+vertical wheel.
        var delta = unchecked((short)(wParam >> 16));
        Viewport.ScrollWheel(-delta, horizontal: true);
        handled = true;
        return 0;
    }

    internal void SetBreadcrumb(string path, string? relativePath)
    {
        DocumentBreadcrumb.Text = relativePath?.Replace(Path.DirectorySeparatorChar.ToString(), " › ") ?? path;
        DocumentBreadcrumb.ToolTip = path;
        AutomationProperties.SetName(DocumentBreadcrumb, path);
    }

    internal bool LoadFailed { get; private set; }
    internal bool LanguageFailed { get; private set; }
    internal TextDocument? Document { get; private set; }
    internal TextDocument? AnalysisDocument => Document is { HasLongLines: false } document ? document : null;
    internal TextDocument? SavedDocument { get; set; }
    internal Task<bool>? PendingSave { get; set; }
    internal event Action? PowerShellActionRequested;
    private void RequestPowerShellAction(object sender, RoutedEventArgs e) => PowerShellActionRequested?.Invoke();

    internal void SetPowerShellAction(string? caption)
    {
        PowerShellFileAction.Content = caption;
        AutomationProperties.SetName(PowerShellFileAction, caption ?? "");
        PowerShellFileAction.Visibility = caption is null ? Visibility.Collapsed : Visibility.Visible;
    }

    internal event Action? GoSetupRequested;
    private Action? extensionAction;
    private void RequestExtensionAction(object sender, RoutedEventArgs e) => extensionAction?.Invoke();

    // The one extension that handles this file may offer an action here, such as setting up its tool.
    internal void BindExtensionAction(string extensionId, Action action)
    {
        AutomationProperties.SetAutomationId(ExtensionFileAction, extensionId + "FileAction");
        extensionAction = action;
    }

    internal void SetExtensionAction(string? caption)
    {
        ExtensionFileAction.Content = caption;
        AutomationProperties.SetName(ExtensionFileAction, caption ?? "");
        ExtensionFileAction.Visibility = caption is null ? Visibility.Collapsed : Visibility.Visible;
    }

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
        SavedDocument = document;
        LoadFailed = document is null;
        Viewport.ShowDocument(document);
        OpenFileFind.Visibility = document is { HasLongLines: true } ? Visibility.Visible : Visibility.Collapsed;
        RefreshFileStatus();
        Message.Text = message ?? "";
        Message.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowFileFindClick(object sender, RoutedEventArgs e) => ShowFileFind();

    internal void ShowFileFind()
    {
        FileFindPanel.Visibility = Visibility.Visible;
        FileFindQuery.Focus();
        FileFindQuery.SelectAll();
    }

    private void CloseFileFind(object sender, RoutedEventArgs e) => HideFileFind();

    private void HideFileFind()
    {
        FileFindPanel.Visibility = Visibility.Collapsed;
        Viewport.Focus();
    }

    private void FileFindKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) HideFileFind();
        else if (e.Key == Key.Enter && ReferenceEquals(e.OriginalSource, FileFindQuery))
            FindInFile(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
        else return;
        e.Handled = true;
    }

    private void ClearFileFindStatus(object sender, TextChangedEventArgs e) => FileFindStatus.Text = "";
    private void FindNextInFile(object sender, RoutedEventArgs e) => FindInFile(backward: false);
    private void FindPreviousInFile(object sender, RoutedEventArgs e) => FindInFile(backward: true);

    private void FindInFile(bool backward)
    {
        if (Document is not { HasLongLines: true } document || FileFindQuery.Text is not { Length: > 0 } query ||
            Viewport.CaptureNavigationPosition() is not { } selection) return;
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        var text = document.Text.AsSpan();
        var boundary = backward ? Math.Min(selection.Anchor, selection.Caret) : Math.Max(selection.Anchor, selection.Caret);
        var found = backward ? text[..boundary].LastIndexOf(query, comparison) : text[boundary..].IndexOf(query, comparison);
        if (found >= 0 && !backward) found += boundary;
        else if (found < 0) found = backward ? text.LastIndexOf(query, comparison) : text.IndexOf(query, comparison);
        if (found >= 0) Viewport.SelectSearchMatch(found, query.Length);
        var status = found < 0 ? "No matches" : "";
        if (FileFindStatus.Text == status) return;
        FileFindStatus.Text = status;
        if (AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            UIElementAutomationPeer.CreatePeerForElement(FileFindStatus)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    internal void ShowMarkdown(ExtensionApi.SourceAnalysis? analysis, string? error = null)
    {
        MarkdownPreview.Document = analysis?.Preview is { } preview ? MarkdownPreviewDocument.Create(preview) : null;
        SetMarkdownMode(Mode);
        ShowSourceAnalysis(analysis, error ?? (analysis is { Preview: null } ? "Markdown preview unavailable for this document." : null));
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

    internal void ShowSyntax(SyntaxAnalysis? analysis, string? status = null)
    {
        Viewport.ShowHighlights(analysis?.Highlights ?? []);
        Viewport.ShowWarnings(analysis?.Diagnostics ?? []);
        Viewport.ShowDocumentation(analysis?.Hovers ?? []);
        LanguageStatus.Text = status ?? "";
        LanguageStatus.Visibility = status is null ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void ShowSourceAnalysis(ExtensionApi.SourceAnalysis? analysis, string? status = null, bool usePowerShellPalette = false)
    {
        var document = Document;
        var sourceLength = document?.Text.Length ?? 0;
        LanguageFailed = status is not null;
        Viewport.ShowHighlights(analysis is null ? [] : [.. Normalize(analysis.Highlights, span => (span.Start, span.Length)).Select(span =>
            new HighlightSpan(span.Start, span.Length, span.Kind switch
            {
                // Preserve PowerShell's existing colors while sharing the annotation renderer.
                ExtensionApi.SourceHighlightKind.Keyword when usePowerShellPalette => 0,
                ExtensionApi.SourceHighlightKind.Comment when usePowerShellPalette => 2,
                ExtensionApi.SourceHighlightKind.PlainValue when usePowerShellPalette => 3,
                ExtensionApi.SourceHighlightKind.Key or ExtensionApi.SourceHighlightKind.Heading or ExtensionApi.SourceHighlightKind.Link => 0,
                ExtensionApi.SourceHighlightKind.QuotedValue or ExtensionApi.SourceHighlightKind.Emphasis => 1,
                ExtensionApi.SourceHighlightKind.PlainValue or ExtensionApi.SourceHighlightKind.Code => 2,
                ExtensionApi.SourceHighlightKind.Alias or ExtensionApi.SourceHighlightKind.Markup or ExtensionApi.SourceHighlightKind.Keyword => 3,
                ExtensionApi.SourceHighlightKind.Comment => 4,
                _ => 2,
            }))]);
        Viewport.ShowWarnings(analysis is null ? [] : [.. Normalize(analysis.Diagnostics, item => (item.Start, item.Length), allowInsertion: true).Select(item =>
        {
            // Diagnostics that start on a nonpainting separator need a row-end insertion marker.
            if (document is not null && item.Length > 0)
            {
                var (row, column) = document.GetPosition(item.Start);
                if (row + 1 < document.LineCount && column == document.GetLine(row).Length &&
                    item.Length <= document.GetLineStart(row + 1) - item.Start)
                    return new SourceDiagnostic(document.GetLineStart(row) + column, 0, item.Message, item.IsError);
            }
            return new SourceDiagnostic(item.Start, item.Length, item.Message, item.IsError);
        })]);
        Viewport.ShowDocumentation(analysis is null ? [] : [.. Normalize(analysis.Hovers, hover => (hover.Start, hover.Length)).Select(hover =>
        {
            var doc = hover.Documentation;
            var link = doc.Link.IsAbsoluteUri && doc.Link.Scheme == Uri.UriSchemeHttps ? doc.Link : null;
            return new DocumentationSpan(hover.Start, hover.Length, new(doc.Name, doc.Description, link, LinkLabel: doc.LinkLabel));
        })]);
        LanguageStatus.Text = status ?? "";
        LanguageStatus.Visibility = status is null ? Visibility.Collapsed : Visibility.Visible;

        IEnumerable<T> Normalize<T>(IReadOnlyList<T> items, Func<T, (int Start, int Length)> range, bool allowInsertion = false)
        {
            var end = 0;
            foreach (var (item, (start, length)) in items.Select(item => (Item: item, Range: range(item))).OrderBy(item => item.Range.Start))
            {
                if (start < 0 || start > sourceLength || length < 0 || length > sourceLength - start) continue;
                if (length == 0)
                {
                    if (allowInsertion) yield return item;
                    continue;
                }
                if (start < end) continue;
                end = start + length;
                yield return item;
            }
        }
    }

    internal void SetMsBuildInlayVisibility(bool visible)
    {
        if (visible == MsBuildInlaysVisible) return;
        MsBuildInlaysVisible = visible;
        Viewport.ShowInlays(visible ? msBuildInlays : []);
    }

    internal void RevealDefinition()
    {
        if (Document is not { } snapshot || DefinitionLine is not { } line) return;
        DefinitionLine = null;
        if (CSharpDefinitionColumn is { } column)
        {
            CSharpDefinitionColumn = null;
            var offset = line >= 1 && line <= snapshot.LineCount && column > 0 && column <= snapshot.GetLine(line - 1).Length
                ? snapshot.GetLineStart(line - 1) + column - 1 : (int?)null;
            if (offset is { } caret) Viewport.PlaceCaret(caret);
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (!IsVisible || !ReferenceEquals(Document, snapshot)) return;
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
    private Action? openLanguages;

    internal void SetLanguage(string name, Action open)
    {
        openLanguages = open;
        LanguageSelector.Content = name;
        AutomationProperties.SetName(LanguageSelector, "Language: " + name);
        LanguageSelector.Visibility = Visibility.Visible;
    }

    private void OpenLanguageSelector(object sender, RoutedEventArgs e) => openLanguages?.Invoke();

    internal void RefreshFileStatus()
    {
        var state = Document is { HasLongLines: true } ? "Read-only · Long lines" :
            PendingSave is not null ? "Saving…" : IsDirty ? "Unsaved changes" : null;
        FileStatus.Text = Document is not { } document ? "" : string.Join("  ·  ",
            new[] { $"{document.LineCount:N0} lines", state, projectStatus }.OfType<string>());
    }

    internal void ShowEditedDocument(TextDocument document, int start, int removed, int inserted)
    {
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