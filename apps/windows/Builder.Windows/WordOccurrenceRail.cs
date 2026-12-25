using System.Windows;
using System.Windows.Media;

namespace Builder.Windows;

// The shared scrollbar uses this only when a source editor supplies its overview.
public sealed class WordOccurrenceOverview
{
    internal static readonly WordOccurrenceOverview Empty = new(0, []);

    internal WordOccurrenceOverview(int lineCount, int[] lines) => (LineCount, Lines) = (lineCount, lines);

    internal int LineCount { get; }
    internal int[] Lines { get; }
}

public sealed class WordOccurrenceRail : FrameworkElement
{
    internal static readonly Brush Accent = (Brush)new SolidColorBrush(Color.FromRgb(96, 205, 255)).GetAsFrozen();

    public static readonly DependencyProperty OverviewProperty = DependencyProperty.RegisterAttached("Overview",
        typeof(WordOccurrenceOverview), typeof(WordOccurrenceRail), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static WordOccurrenceOverview? GetOverview(DependencyObject element) => (WordOccurrenceOverview?)element.GetValue(OverviewProperty);
    public static void SetOverview(DependencyObject element, WordOccurrenceOverview? value) => element.SetValue(OverviewProperty, value);

    protected override void OnRender(DrawingContext drawing)
    {
        if (GetOverview(this) is not { LineCount: > 0, Lines: { Length: > 0 } lines } overview ||
            ActualWidth <= 4 || ActualHeight < 2) return;

        // Sample the track in two-DIP bands. Dense results need not paint millions of overlapping ticks.
        var brush = SystemParameters.HighContrast ? SystemColors.HighlightBrush : Accent;
        var rowScale = ActualHeight / overview.LineCount;
        var index = 0;
        drawing.PushOpacity(SystemParameters.HighContrast ? 1 : 0.72);
        while (index < lines.Length)
        {
            var top = Math.Min(ActualHeight - 2, 2 * Math.Floor((lines[index] + 0.5) * rowScale / 2));
            drawing.DrawRectangle(brush, null, new Rect(2, top, ActualWidth - 4, 2));
            var limit = (int)Math.Ceiling((top + 2) / rowScale - 0.5);
            if (top + 2 >= ActualHeight || limit >= overview.LineCount) break;
            if (++index >= lines.Length || lines[index] >= limit) continue;
            index = Array.BinarySearch(lines, index, lines.Length - index, limit);
            if (index < 0) index = ~index;
        }
        drawing.Pop();
    }
}
