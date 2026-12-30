using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Builder.Extensions.Api;
using ShapePath = System.Windows.Shapes.Path;

namespace Builder.Windows;

// Draws the Extensions page row for an extension from what it says about itself.
public partial class MainWindow
{
    // Returns the icon, which the folder's Extensions menu shares.
    private FrameworkElement AddExtensionPageRow(IDocumentExtension extension)
    {
        var icon = CreateExtensionIcon(extension.Icon);
        DockPanel.SetDock(icon, Dock.Left);

        var name = new TextBlock { Text = extension.Name, FontSize = 14, FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetHeadingLevel(name, AutomationHeadingLevel.Level2);
        TrimWithToolTip(name);
        var badge = new TextBlock { Text = "Built in", FontSize = 11 };
        var chip = new Border { Child = badge, CornerRadius = new(4), Padding = new(5, 1, 5, 1), Margin = new(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center };
        chip.SetResourceReference(Border.BackgroundProperty, "ControlFillColorSecondaryBrush");
        var title = new WrapPanel { ClipToBounds = true };
        title.Children.Add(name);
        title.Children.Add(chip);

        var summary = new TextBlock { Text = extension.Summary, FontSize = 12, Margin = new(0, 2, 0, 0) };
        summary.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        TrimWithToolTip(summary);
        var copy = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        copy.Children.Add(title);
        copy.Children.Add(summary);
        name.SetBinding(MaxWidthProperty, new Binding(nameof(ActualWidth)) { Source = copy });

        var about = new DockPanel { Margin = new(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        about.Children.Add(icon);
        about.Children.Add(copy);
        var mode = new ComboBox { MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(mode, extension.Name + " mode");
        Grid.SetColumn(mode, 1);
        var grid = new Grid();
        foreach (var width in new[] { new GridLength(1, GridUnitType.Star), new GridLength(132), new GridLength(34) })
            grid.ColumnDefinitions.Add(new() { Width = width });
        grid.Children.Add(about);
        grid.Children.Add(mode);

        var row = new Border { Child = grid, Style = MsBuildExtensionRow.Style };
        var rows = (Panel)MsBuildExtensionRow.Parent;
        rows.Children.Insert(rows.Children.IndexOf(MsBuildExtensionRow), row);
        RegisterName(extension.Id + "ExtensionRow", row);
        RegisterName(extension.Id + "ExtensionIcon", icon);
        RegisterName(extension.Id + "ExtensionName", name);
        RegisterName(extension.Id + "ExtensionBadge", badge);
        RegisterName(extension.Id + "ExtensionMode", mode);
        return icon;

        static void TrimWithToolTip(TextBlock text)
        {
            text.TextTrimming = TextTrimming.CharacterEllipsis;
            text.ToolTip = text.Text;
        }
    }

    private FrameworkElement CreateExtensionIcon(ExtensionIcon icon)
    {
        if (icon.Shapes.All(shape => shape.Fill is null && shape.Stroke is null))
        {
            var outline = new GeometryGroup { FillRule = icon.EvenOdd ? FillRule.EvenOdd : FillRule.Nonzero };
            foreach (var shape in icon.Shapes) outline.Children.Add(Geometry.Parse(shape.Path));
            outline.Freeze();
            var mark = new ShapePath { Data = outline, Width = 36, Height = 36, Margin = new(0, 0, 12, 0),
                Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center };
            mark.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "TextFillColorPrimaryBrush");
            return mark;
        }

        var drawing = new DrawingGroup();
        foreach (var shape in icon.Shapes)
        {
            var pen = shape.Stroke is null ? null : new Pen(Brush(shape.Stroke), shape.StrokeWidth)
                { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
            drawing.Children.Add(new GeometryDrawing(shape.Fill is null ? null : Brush(shape.Fill), pen, Geometry.Parse(shape.Path)));
        }
        var image = new DrawingImage(drawing);
        image.Freeze();
        return new Image { Source = image, Style = (Style)FindResource("ExtensionIcon") };

        static SolidColorBrush Brush(string color) => new((Color)ColorConverter.ConvertFromString(color));
    }
}
