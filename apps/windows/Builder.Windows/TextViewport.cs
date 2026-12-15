using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using Builder.Core;
using Builder.Windows.Extensions;

namespace Builder.Windows;

// Owns document geometry and painting. WPF supplies fonts, glyph shaping and scroll chrome.
public sealed class TextViewport : FrameworkElement, IScrollInfo
{
    private const double RowHeight = 22;
    private const double Inset = 12;
    private const double FontSizeInDips = 14;
    // Stay below WPF's forced line-break threshold, even on very long unwrapped rows.
    private const int FragmentLength = 4096;
    private static readonly Typeface CodeFont = new("Cascadia Mono, Consolas, Segoe UI");
    private TextDocument? document;
    private HighlightSpan[] highlights = [];
    private readonly List<PaintRow> rows = [];
    private sealed record PaintRow(FormattedText Number, FormattedText[] Fragments, double Width);
    private int firstRow = -1;
    private double dpi;
    private double gutter;
    private Brush? color;
    private double contentWidth;

    public TextViewport() => ClipToBounds = true;

    internal void ShowDocument(TextDocument? value)
    {
        document = value;
        highlights = [];
        HorizontalOffset = VerticalOffset = contentWidth = 0;
        firstRow = -1;
        rows.Clear();
        ScrollOwner?.ScrollToTop();
        ScrollOwner?.ScrollToHorizontalOffset(0);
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

    protected override Size MeasureOverride(Size available)
    {
        ViewportWidth = double.IsFinite(available.Width) ? available.Width : 0;
        ViewportHeight = double.IsFinite(available.Height) ? available.Height : 0;
        VerticalOffset = Math.Min(VerticalOffset, Math.Max(0, ExtentHeight - ViewportHeight));
        PrepareRows();
        HorizontalOffset = Math.Min(HorizontalOffset, Math.Max(0, ExtentWidth - ViewportWidth));
        ScrollOwner?.InvalidateScrollInfo();
        return new Size(ViewportWidth, ViewportHeight);
    }

    protected override void OnRender(DrawingContext drawing)
    {
        drawing.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        PrepareRows();
        if (rows.Count == 0) return;
        var top = firstRow * RowHeight - VerticalOffset + 2;
        drawing.PushOpacity(0.55);
        foreach (var row in rows)
        {
            var number = row.Number;
            drawing.DrawText(number, new Point(gutter - Inset - number.Width, top));
            top += RowHeight;
        }
        drawing.Pop();

        top = firstRow * RowHeight - VerticalOffset + 2;
        drawing.PushClip(new RectangleGeometry(new Rect(gutter, 0, Math.Max(0, ActualWidth - gutter), ActualHeight)));
        foreach (var row in rows)
        {
            var x = gutter + Inset - HorizontalOffset;
            foreach (var fragment in row.Fragments)
            {
                if (x >= ActualWidth) break;
                var width = fragment.WidthIncludingTrailingWhitespace;
                if (x + width + FontSizeInDips >= gutter)
                    drawing.DrawText(fragment, new Point(x, top + row.Number.Baseline - fragment.Baseline));
                x += width;
            }
            top += RowHeight;
        }
        drawing.Pop();
    }

    private void PrepareRows()
    {
        if (document is null || ViewportHeight <= 0) return;
        var first = (int)(VerticalOffset / RowHeight);
        var count = Math.Min(document.LineCount - first, (int)Math.Ceiling(ViewportHeight / RowHeight) + 1);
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
            var row = (uint)previous < (uint)oldRows.Length ? oldRows[previous] : FormatRow(index);
            contentWidth = Math.Max(contentWidth, row.Width);
            rows.Add(row);
        }
        if (oldWidth != contentWidth) ScrollOwner?.InvalidateScrollInfo();
    }

    private PaintRow FormatRow(int index)
    {
        var number = Format((index + 1).ToString(CultureInfo.InvariantCulture));
        var source = document!.GetLine(index).ToString();
        var text = source.Replace("\t", "    ");
        var styles = RowHighlights(document.GetLineStart(index), source, text.Length != source.Length);
        if (text.Length == 0) return new(number, [], 0);
        if (text.Length <= FragmentLength)
        {
            var fragment = FormatFragment(0, text.Length);
            return new(number, [fragment], fragment.WidthIncludingTrailingWhitespace);
        }

        var fragments = new List<FormattedText>();
        var width = 0d;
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
        return new(number, fragments.ToArray(), width);

        FormattedText FormatFragment(int start, int end)
        {
            var fragment = Format(text[start..end]);
            if (styles is null) return fragment;
            foreach (var style in styles)
            {
                if (style.Start >= end) break;
                var from = Math.Max(start, style.Start);
                var to = Math.Min(end, style.Start + style.Length);
                if (to > from) fragment.SetForegroundBrush(TokenBrush(style.Kind), from - start, to - from);
            }
            return fragment;
        }
    }

    private List<HighlightSpan>? RowHighlights(int start, string source, bool expandTabs)
    {
        if (highlights.Length == 0 || source.Length == 0 || SystemParameters.HighContrast) return null;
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
            _ => dark ? Brushes.Plum : Brushes.DarkMagenta
        };
    }

    private FormattedText Format(string text) => new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
        CodeFont, FontSizeInDips, color ?? Brushes.Black, dpi);

    public ScrollViewer? ScrollOwner { get; set; }
    public bool CanHorizontallyScroll { get; set; }
    public bool CanVerticallyScroll { get; set; }
    public double ExtentWidth => document is null ? 0 : gutter + contentWidth + 2 * Inset;
    public double ExtentHeight => (document?.LineCount ?? 0) * RowHeight;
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
            HorizontalOffset = next;
        }
        else
        {
            var next = Math.Clamp(offset, 0, Math.Max(0, ExtentHeight - ViewportHeight));
            if (next == VerticalOffset) return;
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
    public void MouseWheelUp() => SetVerticalOffset(WheelOffset(VerticalOffset, ViewportHeight, -1));
    public void MouseWheelDown() => SetVerticalOffset(WheelOffset(VerticalOffset, ViewportHeight, 1));
    public void MouseWheelLeft() => SetHorizontalOffset(WheelOffset(HorizontalOffset, ViewportWidth, -1));
    public void MouseWheelRight() => SetHorizontalOffset(WheelOffset(HorizontalOffset, ViewportWidth, 1));
    private static double WheelOffset(double current, double page, int direction) =>
        current + direction * (SystemParameters.WheelScrollLines < 0 ? page : RowHeight * SystemParameters.WheelScrollLines);
    public Rect MakeVisible(Visual visual, Rect rectangle) => rectangle;

    protected override AutomationPeer OnCreateAutomationPeer() => new ViewportPeer(this);

    private sealed class ViewportPeer(TextViewport owner) : FrameworkElementAutomationPeer(owner), IValueProvider
    {
        protected override string GetClassNameCore() => nameof(TextViewport);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Edit;
        public override object? GetPattern(PatternInterface patternInterface) => patternInterface == PatternInterface.Value ? this : base.GetPattern(patternInterface);
        public bool IsReadOnly => true;
        public string Value => owner.document?.Text ?? "";
        public void SetValue(string value) => throw new InvalidOperationException("The document is read-only.");
    }
}
