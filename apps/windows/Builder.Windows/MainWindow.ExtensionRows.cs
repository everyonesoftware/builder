using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using Builder.Extensions.Api;
using Builder.Extensions.Lsp;
using ShapePath = System.Windows.Shapes.Path;

namespace Builder.Windows;

// Draws the Extensions page row for an extension from what it says about itself.
public partial class MainWindow
{
    // Returns the icon, which the folder's Extensions menu shares.
    private FrameworkElement AddExtensionPageRow(IDocumentExtension extension)
    {
        var icon = AddExtensionPageRow(extension, extension.Icon, before: MsBuildExtensionRow);
        if (extension.Tool is not null)
        {
            var actions = AddExtensionActionsButton(extension, $"Set up {extension.Name}…",
                $"Set up {extension.Name}");
            actions.Click += (_, _) => ShowDocumentToolSetup(extension);
        }
        return icon;
    }

    // A row with a menu of the server's actions, listed before TypeScript / JavaScript.
    private FrameworkElement AddProjectServerPageRow()
    {
        var extension = BuiltInExtensions.ProjectServer;
        var icon = AddExtensionPageRow(extension, extension.Icon, before: WebScriptExtensionRow);
        var actions = AddExtensionActionsButton(extension, $"More {extension.Name} actions",
            $"More {extension.Name} actions");
        var menu = new ContextMenu { Placement = PlacementMode.Bottom };
        Add($"Set up {extension.Name}…", ShowProjectServerSetup);
        Add($"Retry {extension.Name}", RetryProjectServer);
        actions.ContextMenu = menu;
        actions.Click += (_, _) =>
        {
            menu.PlacementTarget = actions;
            menu.IsOpen = true;
        };
        return icon;

        void Add(string header, RoutedEventHandler click)
        {
            var item = new MenuItem { Header = header };
            item.Click += click;
            menu.Items.Add(item);
        }
    }

    // A row listed last, with a "Set up" button, or a menu for a tool the user may already have.
    private FrameworkElement AddSnapshotPageRow(SnapshotLanguage language)
    {
        var extension = language.Extension;
        var icon = AddExtensionPageRow(extension, extension.Icon, before: null);
        if ((extension.Tool as IGuidedServerTool)?.Existing is not { } existing)
        {
            var button = AddExtensionActionsButton(extension, $"Set up {extension.Name}…",
                $"Set up {extension.Name}");
            button.Click += (_, _) => ShowSnapshotSetup(language);
            return icon;
        }

        var actions = AddExtensionActionsButton(extension, $"More {extension.Name} actions",
            $"More {extension.Name} actions");
        var menu = new ContextMenu { Placement = PlacementMode.Bottom };
        Add($"Set up {extension.Name}…", chooseExisting: false);
        Add(existing.Action, chooseExisting: true);
        actions.ContextMenu = menu;
        actions.Click += (_, _) =>
        {
            menu.PlacementTarget = actions;
            menu.IsOpen = true;
        };
        return icon;

        void Add(string header, bool chooseExisting)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) =>
            {
                ShowSnapshotSetup(language, chooseExisting);
                actions.Focus();
            };
            menu.Items.Add(item);
        }
    }

    // The "…" button at the end of an extension's row.
    private Button AddExtensionActionsButton(IExtension extension, string toolTip, string name)
    {
        var dots = new ShapePath { Data = Geometry.Parse("M4,9 L4.1,9 M9,9 L9.1,9 M14,9 L14.1,9"),
            StrokeThickness = 3, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
        dots.SetBinding(System.Windows.Shapes.Shape.StrokeProperty, new Binding(nameof(Button.Foreground))
            { RelativeSource = new(RelativeSourceMode.FindAncestor, typeof(Button), 1) });
        var glyph = new Grid { Width = 18, Height = 18, IsHitTestVisible = false };
        glyph.Children.Add(dots);
        var actions = new Button { Content = glyph,
            Style = (Style)MsBuildExtensionRow.FindResource("ExtensionModeAction"), ToolTip = toolTip };
        AutomationProperties.SetName(actions, name);
        Grid.SetColumn(actions, 2);
        var row = (Border)FindName(extension.Id + "ExtensionRow");
        ((Grid)row.Child).Children.Add(actions);
        RegisterName(extension.Id + "ExtensionActions", actions);
        return actions;
    }

    private FrameworkElement AddExtensionPageRow(IExtension extension, ExtensionIcon description,
        FrameworkElement? before)
    {
        var icon = CreateExtensionIcon(description);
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
        rows.Children.Insert(before is null ? rows.Children.Count : rows.Children.IndexOf(before), row);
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

        return new Image
            { Source = ExtensionArtwork.Draw(icon), Style = (Style)FindResource("ExtensionIcon") };
    }
}
