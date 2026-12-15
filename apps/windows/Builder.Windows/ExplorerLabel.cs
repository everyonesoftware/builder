using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Builder.Windows;

internal sealed class ExplorerLabel : Decorator
{
    private const double GutterGap = 4;
    private double visibleWidth = double.PositiveInfinity;
    private double naturalWidth;

    public ExplorerLabel() => LayoutUpdated += UpdateVisibleWidth;

    protected override Size MeasureOverride(Size constraint)
    {
        if (Child is not { } label) return default;

        // Report the full name to the virtualizing panel so horizontal scrolling can still reach its end.
        label.Measure(new Size(double.PositiveInfinity, constraint.Height));
        var natural = label.DesiredSize;
        naturalWidth = natural.Width;
        if (visibleWidth < naturalWidth) label.Measure(new Size(visibleWidth, constraint.Height));
        return natural;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Child?.Arrange(new Rect(0, 0, Math.Min(finalSize.Width, visibleWidth), finalSize.Height));
        return finalSize;
    }

    private void UpdateVisibleWidth(object? sender, EventArgs e)
    {
        if (!IsArrangeValid || Child is null) return;
        for (var parent = VisualTreeHelper.GetParent(this); parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is not ScrollContentPresenter viewport) continue;
            var left = TranslatePoint(new Point(), viewport).X;
            var width = Math.Min(naturalWidth, Math.Max(0, viewport.ActualWidth - left - GutterGap));
            if (Math.Abs(Math.Min(visibleWidth, naturalWidth) - width) > 0.5)
            {
                // Use the laid-out position: nesting, resizing and the horizontal offset all move the row.
                visibleWidth = width;
                InvalidateMeasure();
            }
            return;
        }
    }
}
