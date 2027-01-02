using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SourceDefinition = Builder.Extensions.Api.SourceDefinition;
using Builder.Core;
using Builder.Windows.Extensions;

namespace Builder.Windows;

// Owns document geometry and painting. WPF supplies fonts, glyph shaping and scroll chrome.
public sealed partial class TextViewport : FrameworkElement, IScrollInfo
{
    private const double RowHeight = 22;
    private const double Inset = 12;
    private const double FontSizeInDips = 14;
    // Stay below WPF's forced line-break threshold, even on very long unwrapped rows.
    private const int FragmentLength = 4096;
    private static readonly Typeface CodeFont = new("Cascadia Mono, Consolas, Segoe UI");
    private TextDocument? document;
    private HighlightSpan[] highlights = [];
    private HighlightSpan[] warningSpans = [];
    private SourceDiagnostic[] warnings = [];
    private readonly Dictionary<int, int> lineEndWarnings = [];
    private readonly DispatcherTimer warningHoverTimer;
    private readonly ToolTip warningTooltip;
    private int? hoveredWarning;
    private DocumentationSpan[] documentation = [];
    private HighlightSpan[] documentationSpans = [];
    private DocumentationHover? documentationHover;
    internal Func<int, CancellationToken, Task<DocumentationSpan?>>? RequestHover { get; private set; }

    internal void SetHoverProvider(Func<int, CancellationToken, Task<DocumentationSpan?>>? provider)
    {
        if (ReferenceEquals(RequestHover, provider)) return;
        documentationHover?.Clear();
        RequestHover = provider;
        EnsureDocumentationHover();
    }
    internal event Action<Uri>? DocumentationRequested;
    internal event Action<SourceDefinition, string?>? DefinitionRequested;
    internal void RequestDefinition(SourceDefinition source, string? project) => DefinitionRequested?.Invoke(source, project);

    internal void RevealLine(ScrollViewer scroll, int line)
    {
        if (document is null || line < 1 || line > document.LineCount) return;
        ClearHovers();
        scroll.ScrollToHorizontalOffset(0);
        scroll.ScrollToVerticalOffset(VisualRowForLine(line - 1) * RowHeight);
    }
    private readonly List<PaintRow> rows = [];
    private sealed record PaintRow(FormattedText? Number, FormattedText[] Fragments, double Width,
        List<AnnotationRange>? Warnings, List<AnnotationRange>? Documentation, Inlay? Hint = null,
        int SourceLine = -1, int[]? Tabs = null, LongRow? Long = null);
    private readonly record struct AnnotationRange(double Left, double Right, int Index);
    private int firstRow = -1;
    private double dpi;
    private double gutter;
    private Brush? color;
    private double contentWidth;

    public TextViewport()
    {
        ClipToBounds = true;
        Focusable = true;
        warningTooltip = new ToolTip { Placement = PlacementMode.MousePoint, PlacementTarget = this, IsHitTestVisible = false };
        warningHoverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        warningHoverTimer.Tick += (_, _) =>
        {
            warningHoverTimer.Stop();
            if (IsVisible && IsMouseOver && warningTooltip.Content is not null) warningTooltip.IsOpen = true;
        };
        IsVisibleChanged += (_, _) => { if (!IsVisible) { EndSelectionDrag(); ClearHovers(); } };
        Loaded += (_, _) => { UpdateWordOccurrences(); RefreshEditingLayers(); };
        Unloaded += (_, _) => { EndSelectionDrag(); ClearHovers(); ClearWordOccurrences(); RefreshEditingLayers(); };
    }

    internal void ShowDocument(TextDocument? value)
    {
        ResetEditing();
        HorizontalOffset = VerticalOffset = contentWidth = 0;
        SetDisplayedDocument(value);
        UpdateWordOccurrences();
        ScrollOwner?.ScrollToTop();
        ScrollOwner?.ScrollToHorizontalOffset(0);
    }

    internal void ShowEditedDocument(TextDocument value, int start, int removed, int inserted)
    {
        // Keep the current viewport coordinates while dropping geometry for the superseded source.
        contentWidth = HorizontalOffset == 0 ? 0 : Math.Max(0, HorizontalOffset + ViewportWidth - gutter - 2 * Inset);
        if (inlays.Length != 0)
        {
            var row = (int)(VerticalOffset / RowHeight);
            VerticalOffset -= inlays.Count(entry => entry.VisualIndex < row) * RowHeight;
        }
        VerticalOffset = Math.Min(VerticalOffset, Math.Max(0, value.LineCount * RowHeight - ViewportHeight));
        SetDisplayedDocument(value, ShiftHighlights(start, removed, inserted));
    }

    // Retain color only for source that survived the edit. The analysis response will
    // replace these provisional spans; diagnostic and hover geometry must not survive.
    private HighlightSpan[] ShiftHighlights(int start, int removed, int inserted)
    {
        if (highlights.Length == 0) return highlights;
        var end = start + removed;
        var delta = inserted - removed;
        var prefix = FirstSpanStartingAfter(start, useEnd: true);
        var suffix = FirstSpanStartingAfter(end - 1, useEnd: false);
        if (prefix == highlights.Length || (prefix == suffix && delta == 0)) return highlights;

        var result = new HighlightSpan[prefix + (highlights.Length - suffix)];
        Array.Copy(highlights, result, prefix);
        if (delta == 0) Array.Copy(highlights, suffix, result, prefix, highlights.Length - suffix);
        else for (int source = suffix, destination = prefix; source < highlights.Length; source++, destination++)
        {
            var span = highlights[source];
            result[destination] = span with { Start = span.Start + delta };
        }
        return result;

        int FirstSpanStartingAfter(int offset, bool useEnd)
        {
            int low = 0, high = highlights.Length;
            while (low < high)
            {
                var middle = low + (high - low) / 2;
                var span = highlights[middle];
                if (span.Start + (useEnd ? span.Length : 0) <= offset) low = middle + 1;
                else high = middle;
            }
            return low;
        }
    }

    private void SetDisplayedDocument(TextDocument? value, HighlightSpan[]? retainedHighlights = null)
    {
        ClearWordOccurrences();
        document = value;
        graphemeLine = -1;
        highlights = retainedHighlights ?? [];
        warnings = [];
        warningSpans = [];
        lineEndWarnings.Clear();
        documentation = [];
        documentationSpans = [];
        inlays = [];
        ClearHovers();
        firstRow = -1;
        rows.Clear();
        ScrollOwner?.InvalidateScrollInfo();
        InvalidateMeasure();
        InvalidateVisual();
    }

    internal void ShowHighlights(HighlightSpan[] value)
    {
        if (highlights == value) return;
        highlights = value;
        firstRow = -1;
        rows.Clear();
        InvalidateVisual();
    }

    internal void ShowWarnings(SourceDiagnostic[] value)
    {
        warnings = value;
        lineEndWarnings.Clear();
        var spans = new List<HighlightSpan>(value.Length);
        for (var index = 0; index < value.Length; index++)
        {
            var warning = value[index];
            if (warning.Length == 0) lineEndWarnings.TryAdd(warning.Start, index);
            else spans.Add(new(warning.Start, warning.Length, index));
        }
        warningSpans = spans.ToArray();
        ClearWarningHover();
        firstRow = -1;
        rows.Clear();
        InvalidateVisual();
    }

    internal void ShowDocumentation(DocumentationSpan[] value)
    {
        documentationHover?.Clear();
        documentation = value;
        documentationSpans = value.Select((entry, index) => new HighlightSpan(entry.Start, entry.Length, index)).ToArray();
        EnsureDocumentationHover();
        firstRow = -1;
        rows.Clear();
        InvalidateVisual();
    }

    private void EnsureDocumentationHover()
    {
        if (documentation.Length != 0 || inlays.Length != 0 || RequestHover is not null)
            documentationHover ??= new(this, uri => DocumentationRequested?.Invoke(uri));
    }

    protected override Size MeasureOverride(Size available)
    {
        ViewportWidth = double.IsFinite(available.Width) ? available.Width : 0;
        ViewportHeight = double.IsFinite(available.Height) ? available.Height : 0;
        VerticalOffset = Math.Min(VerticalOffset, Math.Max(0, ExtentHeight - ViewportHeight));
        PrepareRows();
        HorizontalOffset = Math.Min(HorizontalOffset, Math.Max(0, ExtentWidth - ViewportWidth));
        if (revealAfterMeasure && ViewportHeight > 0 && ViewportWidth > 0) RevealCaret(revealMatchAfterMeasure);
        ScrollOwner?.InvalidateScrollInfo();
        return new Size(ViewportWidth, ViewportHeight);
    }

    protected override void OnRender(DrawingContext drawing)
    {
        drawing.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        PrepareRows();
        if (rows.Count == 0) return;
        RefreshEditingLayers();
        var top = firstRow * RowHeight - VerticalOffset + 2;
        drawing.PushOpacity(0.55);
        foreach (var row in rows)
        {
            if (row.Number is { } number) drawing.DrawText(number, new Point(gutter - Inset - number.Width, top));
            top += RowHeight;
        }
        drawing.Pop();

        top = firstRow * RowHeight - VerticalOffset + 2;
        drawing.PushClip(new RectangleGeometry(new Rect(gutter, 0, Math.Max(0, ActualWidth - gutter), ActualHeight)));
        drawing.DrawDrawing(wordOccurrenceLayer);
        drawing.DrawDrawing(selectionLayer);
        foreach (var row in rows)
        {
            var origin = gutter + Inset - HorizontalOffset;
            if (row.Hint is not null)
            {
                DrawInlay(drawing, row, origin, top);
                top += RowHeight;
                continue;
            }
            if (row.Long is { } longRow) DrawLongRow(drawing, row, longRow, origin, top);
            var x = origin;
            foreach (var fragment in row.Fragments)
            {
                if (x >= ActualWidth) break;
                var width = fragment.WidthIncludingTrailingWhitespace;
                if (x + width + FontSizeInDips >= gutter)
                    drawing.DrawText(fragment, new Point(x, top + row.Number!.Baseline - fragment.Baseline));
                x += width;
            }
            if (row.Warnings is { } marks) DrawWarnings(drawing, marks, origin, top + RowHeight - 5);
            top += RowHeight;
        }
        drawing.DrawDrawing(caretLayer);
        drawing.Pop();
    }

    private void DrawWarnings(DrawingContext drawing, List<AnnotationRange> ranges, double origin, double y)
    {
        var highContrast = SystemParameters.HighContrast;
        var warningPen = new Pen(highContrast ? SystemColors.WindowTextBrush : Brushes.DarkOrange, 1);
        var errorPen = new Pen(highContrast ? SystemColors.WindowTextBrush : Brushes.Red, 1);
        foreach (var range in ranges)
        {
            var left = Math.Max(gutter, origin + range.Left);
            var right = Math.Min(ActualWidth, origin + range.Right);
            if (right <= left) continue;
            var wave = new StreamGeometry();
            using (var path = wave.Open())
            {
                path.BeginFigure(new Point(left, y), false, false);
                for (var x = left + 2; x < right; x += 4)
                {
                    path.LineTo(new Point(x, y + 1.5), true, false);
                    path.LineTo(new Point(Math.Min(right, x + 2), y), true, false);
                }
            }
            drawing.DrawGeometry(null, warnings[range.Index].IsError ? errorPen : warningPen, wave);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var point = e.GetPosition(this);
        if (IsMouseCaptured)
        {
            UpdateSelectionDrag(point);
            return;
        }
        if (documentation.Length != 0 || inlays.Length != 0 || RequestHover is not null) documentationHover?.Move(point);
        UpdateWarningHover(point);
    }

    internal void UpdateWarningHover(Point point)
    {
        var index = AnnotationAt(point, forDocumentation: false);
        if (index == hoveredWarning) return;
        ClearWarningHover();
        if (index is not { } warning) return;
        hoveredWarning = warning;
        warningTooltip.Content = warnings[warning].Message;
        warningHoverTimer.Start();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        plainClickStart = null;
        completedPlainClick = false;
        documentationHover?.Leave();
        ClearWarningHover();
    }

    private void ClearHovers()
    {
        ClearWarningHover();
        documentationHover?.Clear();
    }

    private void ClearWarningHover()
    {
        hoveredWarning = null;
        warningHoverTimer.Stop();
        warningTooltip.IsOpen = false;
        warningTooltip.Content = null;
    }

    internal string? WarningAt(Point point) => AnnotationAt(point, forDocumentation: false) is { } index ? warnings[index].Message : null;

    internal DocumentationSpan? DocumentationAt(Point point) => InlayDocumentationAt(point) ??
        (AnnotationAt(point, forDocumentation: true) is { } index ? documentation[index] : null);

    private int VisualRowAt(Point point) => point.X >= gutter && point.X < ActualWidth && point.Y >= 0 && point.Y < ActualHeight
        ? (int)Math.Floor((point.Y + VerticalOffset - 2) / RowHeight) : -1;

    private int? AnnotationAt(Point point, bool forDocumentation)
    {
        var indexOnScreen = VisualRowAt(point);
        var row = indexOnScreen - firstRow;
        if (indexOnScreen >= 0 && (uint)row < (uint)rows.Count)
        {
            var x = point.X - (gutter + Inset - HorizontalOffset);
            var ranges = forDocumentation ? rows[row].Documentation : rows[row].Warnings;
            if (ranges is not null) foreach (var range in ranges)
                if (x >= range.Left && x < range.Right) return range.Index;
        }
        return null;
    }

    private void PrepareRows()
    {
        if (document is null || ViewportHeight <= 0) return;
        var first = (int)(VerticalOffset / RowHeight);
        var count = Math.Min(document.LineCount + inlays.Length - first, (int)Math.Ceiling(ViewportHeight / RowHeight) + 1);
        var newDpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var newColor = TextElement.GetForeground(this);
        var sameStyle = dpi == newDpi && color == newColor;
        if (firstRow == first && rows.Count == count && sameStyle) return;
        var oldRows = sameStyle ? rows.ToArray() : [];
        var oldFirst = firstRow;
        dpi = newDpi;
        color = newColor;
        gutter = Format(document.LineCount.ToString(CultureInfo.InvariantCulture)).Width + 2 * Inset;
        var oldWidth = contentWidth;
        rows.Clear();
        firstRow = first;
        for (var index = first; index < first + count; index++)
        {
            var previous = index - oldFirst;
            var row = (uint)previous < (uint)oldRows.Length ? oldRows[previous] : FormatVisualRow(index);
            contentWidth = Math.Max(contentWidth, row.Width);
            rows.Add(row);
        }
        if (oldWidth != contentWidth) ScrollOwner?.InvalidateScrollInfo();
    }

    private PaintRow FormatRow(int index)
    {
        var number = Format((index + 1).ToString(CultureInfo.InvariantCulture));
        if (document!.GetLongLineBlocks(index) is { } blocks)
        {
            var pitch = Format(" ").WidthIncludingTrailingWhitespace;
            var last = blocks[^1];
            return new(number, [], (last.Cell + last.Cells) * pitch, null, null,
                SourceLine: index, Long: new(blocks, pitch));
        }
        var source = document.GetLine(index).ToString();
        var text = source.Replace("\t", "    ");
        List<int>? tabs = null;
        for (var tab = source.IndexOf('\t'); tab >= 0; tab = source.IndexOf('\t', tab + 1))
            (tabs ??= []).Add(tab);
        var tabColumns = tabs?.ToArray();
        var lineStart = document.GetLineStart(index);
        var styles = SystemParameters.HighContrast ? null : RowHighlights(highlights, lineStart, source, text.Length != source.Length);
        var flags = RowHighlights(warningSpans, lineStart, source, text.Length != source.Length);
        var docs = RowHighlights(documentationSpans, lineStart, source, text.Length != source.Length);
        List<AnnotationRange>? warningRanges = flags is null ? null : [];
        List<AnnotationRange>? documentationRanges = docs is null ? null : [];
        var width = 0d;
        if (text.Length == 0)
        {
            AddLineEndWarning(0);
            return new(number, [], 0, warningRanges, null, SourceLine: index);
        }
        if (text.Length <= FragmentLength)
        {
            var fragment = FormatFragment(0, text.Length);
            width = fragment.WidthIncludingTrailingWhitespace;
            AddLineEndWarning(width);
            return new(number, [fragment], width, warningRanges, documentationRanges,
                SourceLine: index, Tabs: tabColumns);
        }

        var fragments = new List<FormattedText>();
        var start = 0;
        var boundary = 0;
        while (start < text.Length)
        {
            var limit = Math.Min(start + FragmentLength, text.Length);
            var end = start;
            while (boundary <= limit)
            {
                end = boundary;
                if (boundary == text.Length) break;
                boundary += StringInfo.GetNextTextElementLength(text.AsSpan(boundary));
            }
            if (end <= start)
            {
                // A pathological single grapheme can exceed the fragment bound.
                end = char.IsLowSurrogate(text[limit]) ? limit - 1 : limit;
            }
            var fragment = FormatFragment(start, end);
            fragments.Add(fragment);
            width += fragment.WidthIncludingTrailingWhitespace;
            start = end;
        }
        AddLineEndWarning(width);
        return new(number, fragments.ToArray(), width, warningRanges, documentationRanges,
            SourceLine: index, Tabs: tabColumns);

        void AddLineEndWarning(double x)
        {
            if (lineEndWarnings.TryGetValue(lineStart + source.Length, out var warning))
                (warningRanges ??= []).Add(new(x, x + 8, warning));
        }

        FormattedText FormatFragment(int start, int end)
        {
            var fragment = Format(text[start..end]);
            if (styles is not null) foreach (var style in styles)
            {
                if (style.Start >= end) break;
                var from = Math.Max(start, style.Start);
                var to = Math.Min(end, style.Start + style.Length);
                if (to > from) fragment.SetForegroundBrush(TokenBrush(style.Kind), from - start, to - from);
            }
            AddRanges(fragment, start, end, flags, warningRanges);
            AddRanges(fragment, start, end, docs, documentationRanges);
            return fragment;
        }

        void AddRanges(FormattedText fragment, int start, int end, List<HighlightSpan>? spans, List<AnnotationRange>? ranges)
        {
            if (spans is null || ranges is null) return;
            foreach (var flag in spans)
            {
                if (flag.Start >= end) break;
                var from = Math.Max(start, flag.Start);
                var to = Math.Min(end, flag.Start + flag.Length);
                if (to > from && fragment.BuildHighlightGeometry(new Point(width, 0), from - start, to - from) is { Bounds: var bounds })
                    ranges.Add(new(bounds.Left, bounds.Right, flag.Kind));
            }
        }
    }

    private static List<HighlightSpan>? RowHighlights(HighlightSpan[] highlights, int start, string source, bool expandTabs)
    {
        if (highlights.Length == 0 || source.Length == 0) return null;
        int low = 0, high = highlights.Length;
        while (low < high)
        {
            var mid = low + (high - low) / 2;
            if (highlights[mid].Start + highlights[mid].Length <= start) low = mid + 1;
            else high = mid;
        }
        var end = start + source.Length;
        if (low == highlights.Length || highlights[low].Start >= end) return null;
        var styles = new List<HighlightSpan>();
        int scanned = 0, extra = 0;
        for (var index = low; index < highlights.Length && highlights[index].Start < end; index++)
        {
            var span = highlights[index];
            var from = DisplayColumn(Math.Max(start, span.Start) - start);
            var to = DisplayColumn(Math.Min(end, span.Start + span.Length) - start);
            styles.Add(new(from, to - from, span.Kind));
        }
        return styles;

        int DisplayColumn(int position)
        {
            if (!expandTabs) return position;
            while (scanned < position)
                if (source[scanned++] == '\t') extra += 3;
            return position + extra;
        }
    }

    private Brush TokenBrush(int kind)
    {
        var dark = color is SolidColorBrush brush && (brush.Color.R + brush.Color.G + brush.Color.B) >= 480;
        return kind switch
        {
            0 => dark ? Brushes.LightSkyBlue : Brushes.DarkBlue,
            1 => dark ? Brushes.LightSalmon : Brushes.Maroon,
            2 => dark ? Brushes.PaleGreen : Brushes.DarkGreen,
            4 => dark ? Brushes.LightGray : Brushes.DimGray,
            _ => dark ? Brushes.Plum : Brushes.DarkMagenta
        };
    }

    private FormattedText Format(string text) => new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
        CodeFont, FontSizeInDips, color ?? Brushes.Black, dpi);

    public ScrollViewer? ScrollOwner { get; set; }
    public bool CanHorizontallyScroll { get; set; }
    public bool CanVerticallyScroll { get; set; }
    public double ExtentWidth => document is null ? 0 : gutter + contentWidth + 2 * Inset;
    public double ExtentHeight => ((document?.LineCount ?? 0) + inlays.Length) * RowHeight;
    public double ViewportWidth { get; private set; }
    public double ViewportHeight { get; private set; }
    public double HorizontalOffset { get; private set; }
    public double VerticalOffset { get; private set; }

    public void SetHorizontalOffset(double offset) => SetOffset(offset, horizontal: true);
    public void SetVerticalOffset(double offset) => SetOffset(offset, horizontal: false);

    private void SetOffset(double offset, bool horizontal)
    {
        if (double.IsNaN(offset)) return;
        if (horizontal)
        {
            var next = Math.Clamp(offset, 0, Math.Max(0, ExtentWidth - ViewportWidth));
            if (next == HorizontalOffset) return;
            ClearHovers();
            HorizontalOffset = next;
        }
        else
        {
            var next = Math.Clamp(offset, 0, Math.Max(0, ExtentHeight - ViewportHeight));
            if (next == VerticalOffset) return;
            ClearHovers();
            VerticalOffset = next;
            PrepareRows();
        }
        ScrollOwner?.InvalidateScrollInfo();
        InvalidateVisual();
    }

    public void LineUp() => SetVerticalOffset(VerticalOffset - RowHeight);
    public void LineDown() => SetVerticalOffset(VerticalOffset + RowHeight);
    public void LineLeft() => SetHorizontalOffset(HorizontalOffset - RowHeight);
    public void LineRight() => SetHorizontalOffset(HorizontalOffset + RowHeight);
    public void PageUp() => SetVerticalOffset(VerticalOffset - ViewportHeight);
    public void PageDown() => SetVerticalOffset(VerticalOffset + ViewportHeight);
    public void PageLeft() => SetHorizontalOffset(HorizontalOffset - ViewportWidth);
    public void PageRight() => SetHorizontalOffset(HorizontalOffset + ViewportWidth);
    public void MouseWheelUp() => ScrollWheel(Mouse.MouseWheelDeltaForOneLine, horizontal: false);
    public void MouseWheelDown() => ScrollWheel(-Mouse.MouseWheelDeltaForOneLine, horizontal: false);
    public void MouseWheelLeft() => ScrollWheel(Mouse.MouseWheelDeltaForOneLine, horizontal: true);
    public void MouseWheelRight() => ScrollWheel(-Mouse.MouseWheelDeltaForOneLine, horizontal: true);

    internal void ScrollWheel(int delta, bool horizontal)
    {
        var lines = SystemParameters.WheelScrollLines;
        var distance = lines < 0 ? (horizontal ? ViewportWidth : ViewportHeight) : RowHeight * lines;
        var offset = horizontal ? HorizontalOffset : VerticalOffset;
        SetOffset(offset - distance * delta / Mouse.MouseWheelDeltaForOneLine, horizontal);
    }
    public Rect MakeVisible(Visual visual, Rect rectangle) => rectangle;

    protected override AutomationPeer OnCreateAutomationPeer() => new ViewportPeer(this);

    private sealed class ViewportPeer(TextViewport owner) : FrameworkElementAutomationPeer(owner), IValueProvider
    {
        protected override string GetClassNameCore() => nameof(TextViewport);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Edit;
        public override object? GetPattern(PatternInterface patternInterface) => patternInterface == PatternInterface.Value ? this : base.GetPattern(patternInterface);
        public bool IsReadOnly => owner.document is null || owner.ReplaceText is null;
        public string Value => owner.document?.Text ?? "";
        public void SetValue(string value)
        {
            ArgumentNullException.ThrowIfNull(value);
            if (IsReadOnly) throw new InvalidOperationException("The document is read-only.");
            if (!owner.IsEnabled) throw new ElementNotEnabledException();
            if (!owner.ApplyEdit(0, Value.Length, value)) throw new InvalidOperationException("The text was rejected.");
        }
    }
}
