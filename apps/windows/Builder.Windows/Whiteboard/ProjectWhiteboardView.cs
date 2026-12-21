using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Builder.Windows.Extensions;

namespace Builder.Windows;

internal sealed class ProjectWhiteboardView : UserControl, IDisposable
{
    private const double CardWidth = 211, CardHeight = 79, GapX = 80, GapY = 59, MapPadding = 30;
    private readonly Canvas canvas = new() { Focusable = true, ClipToBounds = true };
    private readonly Canvas world = new();
    private readonly ScaleTransform scale = new();
    private readonly TranslateTransform translation = new();
    private readonly WrapPanel crumbs = new();
    private readonly StackPanel inspector = new() { Margin = new(14, 11, 14, 11) };
    private readonly TextBlock status = new() { Margin = new(9, 3, 9, 5), TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock zoomLabel = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new(6, 0, 6, 0) };
    private readonly TextBox filter = new() { Width = 132, Margin = new(4, 2, 5, 2), MaxLength = 160, ToolTip = "Filter cards in this view" };
    private readonly Button refresh, back, fit, zoomIn, zoomOut, resetLayout;
    private readonly FrameworkElement inspectorPane;
    private readonly Dictionary<string, (Button Card, Rect Box)> cards = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Rect> placements = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Scope, bool Focused), Dictionary<string, Point>> pins = [];
    private readonly Dictionary<string, Shape> outlines = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBlock> pinLabels = new(StringComparer.Ordinal);
    private readonly List<(MapEdge Edge, Shape[] Shapes)> lines = [];
    private readonly Stack<(string Scope, string? Selected, bool Focused, string Filter, double Zoom, double X, double Y)> trail = new();
    private CancellationTokenSource? scan, sourceRequest;
    private string? folder, selection;
    private MsBuildLocalFile.Identity? identity;
    private string scope = WhiteboardGraph.Root;
    private bool settingFilter, focused;
    private bool noMatches;
    private double fitScale = 1;
    private Point? dragStart;
    private Vector dragOrigin;
    private (string Id, Point Pointer, Point Position)? cardDrag;
    private bool movingCard;
    private string? completedCardClick;
    private bool secondCardClick;
    private Dictionary<string, MapNode[]> children = new(StringComparer.Ordinal);
    private ILookup<string, MapEdge>? incoming, outgoing;
    private MapEdge[] sceneEdges = [];

    internal WhiteboardGraph? Graph { get; private set; }
    internal string Scope => scope;
    internal event Func<MapSource, WhiteboardGraph, CancellationToken, Task>? SourceRequested;

    internal ProjectWhiteboardView()
    {
        SetResourceReference(BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
        SetResourceReference(ForegroundProperty, "TextFillColorPrimaryBrush");
        var frame = new DockPanel();
        frame.SetBinding(Panel.BackgroundProperty, new System.Windows.Data.Binding(nameof(Background)) { Source = this });
        Content = frame;
        var top = new StackPanel { Margin = new(6, 5, 6, 4) };
        DockPanel.SetDock(top, Dock.Top);
        frame.Children.Add(top);
        var tools = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        top.Children.Add(crumbs);
        top.Children.Add(tools);
        back = Tool(tools, "Up", "Return to the previous view", () => Up());
        zoomOut = Tool(tools, "−", "Zoom out", () => Zoom(.81, ZoomAnchor()));
        tools.Children.Add(zoomLabel);
        zoomIn = Tool(tools, "+", "Zoom in", () => Zoom(1.24, ZoomAnchor()));
        fit = Tool(tools, "Fit", "Fit map to viewport", Fit);
        resetLayout = Tool(tools, "Reset layout", "Reset card positions in this view", () =>
        {
            pins.Remove((scope, focused));
            Render();
        });
        refresh = Tool(tools, "Refresh", "Reindex the opened folder", BeginScan);
        DockPanel.SetDock(status, Dock.Bottom);
        frame.Children.Add(status);
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);

        var bottom = new WrapPanel { Margin = new(6, 4, 6, 2), HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(bottom, Dock.Bottom);
        frame.Children.Add(bottom);
        bottom.Children.Add(Body("Filter"));
        bottom.Children.Add(filter);
        AutomationProperties.SetName(filter, "Filter cards in this view");
        filter.TextChanged += (_, _) =>
        {
            if (settingFilter) return;
            CancelSource();
            selection = null;
            Render();
        };

        var region = new Grid();
        region.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        region.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        frame.Children.Add(region);
        region.Children.Add(canvas);
        var scroller = new ScrollViewer { Content = inspector, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var border = new Border { Child = scroller, Width = 230, BorderThickness = new(1, 0, 0, 0) };
        border.SetResourceReference(Border.BorderBrushProperty, SystemColors.ActiveBorderBrushKey);
        border.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
        border.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(border, 1);
        region.Children.Add(border);
        inspectorPane = border;
        var detailsOpen = false;
        var details = Tool(tools, "Details", "Toggle selection details", () =>
        {
            detailsOpen = !detailsOpen;
            inspectorPane.Visibility = detailsOpen ? Visibility.Visible : Visibility.Collapsed;
        });
        details.Visibility = Visibility.Collapsed;
        region.SizeChanged += (_, e) =>
        {
            var compact = e.NewSize.Width < 480;
            details.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
            inspectorPane.Visibility = !compact || detailsOpen ? Visibility.Visible : Visibility.Collapsed;
            border.Width = compact ? Math.Clamp(e.NewSize.Width - 26, 130, 230) : 230;
            Grid.SetColumn(border, compact ? 0 : 1);
        };

        var dot = new EllipseGeometry(new Point(1, 1), .75, .75);
        var dots = new DrawingBrush(new GeometryDrawing(SystemColors.ControlDarkBrush, null, dot))
        {
            TileMode = TileMode.Tile, Viewport = new(0, 0, 20, 20), ViewportUnits = BrushMappingMode.Absolute, Opacity = .42,
            Viewbox = new(0, 0, 20, 20), ViewboxUnits = BrushMappingMode.Absolute,
        };
        canvas.Background = dots;
        AutomationProperties.SetName(canvas, "Project map. Drag the background to pan, drag a card to move it, scroll to zoom, Tab to move between cards, Enter to open.");
        canvas.Children.Add(world);
        world.RenderTransform = new TransformGroup { Children = [scale, translation] };
        canvas.SizeChanged += (_, _) => Fit();
        canvas.PreviewMouseWheel += Wheel;
        canvas.MouseLeftButtonDown += BeginPan;
        canvas.MouseMove += Pan;
        canvas.PreviewMouseMove += MoveCardWithPointer;
        canvas.PreviewMouseLeftButtonUp += CompleteCardPress;
        canvas.MouseLeftButtonUp += (_, _) => EndPan();
        canvas.LostMouseCapture += (_, e) => { if (ReferenceEquals(e.OriginalSource, canvas)) { EndCardDrag(); EndPan(); } };
        PreviewKeyDown += KeyboardInput;
        Render();
    }

    internal void SetFolder(string? path, MsBuildLocalFile.Identity? directoryIdentity)
    {
        if (folder == path && identity == directoryIdentity) return;
        folder = path;
        identity = directoryIdentity;
        BeginScan();
    }

    private async void BeginScan()
    {
        Dispose();
        pins.Clear(); // Indexed symbol IDs can change when the source is rescanned.
        Graph = null;
        scope = WhiteboardGraph.Root;
        trail.Clear();
        selection = null;
        focused = false;
        SetFilter("");
        if (folder is not { } path || identity is not { } id) { Render(); return; }
        var request = scan = new CancellationTokenSource();
        var token = request.Token;
        Render();
        try
        {
            var graph = await Task.Run(() => WhiteboardIndex.Scan(new(path, id), token), token);
            if (scan != request) return;
            children = graph.Nodes.Values.Where(n => n.Parent is not null).GroupBy(n => n.Parent!)
                .ToDictionary(g => g.Key, g => Sort(g).ToArray(), StringComparer.Ordinal);
            incoming = graph.Edges.ToLookup(e => e.To, StringComparer.Ordinal);
            outgoing = graph.Edges.ToLookup(e => e.From, StringComparer.Ordinal);
            Graph = graph;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (MainWindow.IsFileError(error) || error is InvalidOperationException or BadImageFormatException)
        {
            Debug.WriteLine(error);
        }
        finally
        {
            if (scan == request)
            {
                scan = null;
                request.Dispose();
                Render();
            }
        }
    }

    public void Dispose()
    {
        CancelSource();
        var pending = scan;
        scan = null;
        pending?.Cancel();
        pending?.Dispose();
    }

    private void CancelSource()
    {
        sourceRequest?.Cancel();
        sourceRequest = null;
    }

    internal void ShowSourceError() => status.Text = "Source is no longer available. Refresh the map and try again.";

    private IEnumerable<MapNode> Children(string id) => children.TryGetValue(id, out var result) ? result : [];
    private bool HasChildren(string id) => children.ContainsKey(id);
    private static IOrderedEnumerable<MapNode> Sort(IEnumerable<MapNode> items) => items.OrderBy(n => n.Kind).ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase).ThenBy(n => n.Id, StringComparer.Ordinal);

    private void Render()
    {
        EndCardDrag(redraw: false);
        completedCardClick = null;
        world.Children.Clear();
        cards.Clear();
        outlines.Clear();
        pinLabels.Clear();
        lines.Clear();
        crumbs.Children.Clear();
        inspector.Children.Clear();
        refresh.IsEnabled = folder is not null;
        filter.IsEnabled = Graph is not null;
        zoomIn.IsEnabled = zoomOut.IsEnabled = fit.IsEnabled = Graph is not null;
        back.IsEnabled = trail.Count > 0;
        resetLayout.IsEnabled = Graph is not null && pins.ContainsKey((scope, focused));
        if (Graph is not { } graph)
        {
            zoomLabel.Text = "";
            status.Text = folder is null ? "Open a folder to map a C# project." : scan is not null ? "Indexing C# projects…" : "Couldn’t index this folder. Open a local folder or try Refresh.";
            inspector.Children.Add(Body("Project Whiteboard", heading: true));
            inspector.Children.Add(Body("Browse project structure, dependencies, and C# calls without running project code."));
            return;
        }

        foreach (var (id, i) in trail.Reverse().Select(t => t.Scope).Select((id, i) => (id, i)))
        {
            Tool(crumbs, graph.Nodes[id].Name, "Return to " + graph.Nodes[id].Name, () => JumpBack(i));
            crumbs.Children.Add(Body("›"));
        }
        crumbs.Children.Add(Body(focused ? "Connections" : graph.Nodes[scope].Name, heading: true));
        var direct = focused ? [graph.Nodes[scope]] : Children(scope).ToArray();
        // At a detail level, bring directly related types/functions/dependencies into the scene without moving them in the hierarchy.
        var directIds = direct.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var related = scope != WhiteboardGraph.Root ? direct.SelectMany(n => Connections(n.Id)).Select(e => directIds.Contains(e.From) ? e.To : e.From)
            .Concat(Connections(scope).Select(e => e.From == scope ? e.To : e.From)).Where(id => id != scope && !directIds.Contains(id))
            .Distinct(StringComparer.Ordinal).Select(id => graph.Nodes[id]).Where(n => n.Kind != MapKind.Declaration || focused).ToArray() : [];
        var query = filter.Text.Trim();
        var all = direct.Concat(Sort(related)).ToArray();
        var visible = all.Where(n => query.Length == 0 || n.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            n.Detail.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        noMatches = query.Length != 0 && visible.Length == 0;
        var fullEdges = ProjectEdges(graph, all);
        PositionCards(all, fullEdges);
        var shown = visible.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        sceneEdges = fullEdges.Where(e => shown.Contains(e.From) && shown.Contains(e.To)).ToArray();
        LayoutCards(visible, directIds);
        DrawEdges(graph);
        UpdateSelection();
        Fit();
    }

    private void PositionCards(MapNode[] nodes, MapEdge[] edges)
    {
        placements.Clear();
        if (nodes.Length == 0) return;
        var columns = nodes.Length > 24 ? (int)Math.Ceiling(Math.Sqrt(nodes.Length * .7)) : Math.Min(nodes.Length, nodes.Length > 8 ? 4 : nodes.Length > 3 ? 3 : 2);
        var boxes = WhiteboardLayout.Place(nodes, edges, columns, new(CardWidth, CardHeight), new(GapX, GapY));
        var saved = pins.GetValueOrDefault((scope, focused));
        var live = nodes.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        if (saved is not null)
            foreach (var (id, point) in saved)
                if (live.Contains(id)) placements[id] = new(point, new Size(CardWidth, CardHeight));
        var reserved = placements.Values.ToArray();
        var displaced = 0;
        var right = Math.Max(boxes.Max(box => box.Right) + MapPadding, reserved.Select(box => box.Right).DefaultIfEmpty(0).Max());
        for (var i = 0; i < nodes.Length; i++)
        {
            if (placements.ContainsKey(nodes[i].Id)) continue;
            var rect = boxes[i];
            rect.Offset(MapPadding, MapPadding);
            if (reserved.Any(pin => TooClose(pin, rect)))
            {
                rect.X = right + GapX;
                rect.Y = MapPadding + displaced % 12 * (CardHeight + GapY);
                if (++displaced % 12 == 0) right = rect.Right;
            }
            placements[nodes[i].Id] = rect;
        }
    }

    private void LayoutCards(MapNode[] visible, HashSet<string> directIds)
    {
        MeasureWorld(visible.Select(node => placements[node.Id]));
        for (var i = 0; i < visible.Length; i++)
        {
            var node = visible[i];
            var rect = placements[node.Id];
            var label = new StackPanel();
            var kind = new TextBlock { Text = Kind(node).ToUpperInvariant(), FontSize = 9.5, TextTrimming = TextTrimming.CharacterEllipsis };
            kind.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            label.Children.Add(kind);
            pinLabels[node.Id] = kind;
            if (IsPinned(node.Id)) kind.Text += " · PINNED";
            var cardTitle = node.Kind is MapKind.Function or MapKind.Api && node.Name.IndexOf('(') is > 0 and var split && node.Name.Length > 26 ? node.Name[..split] : node.Name;
            label.Children.Add(new TextBlock { Text = cardTitle, FontWeight = FontWeights.SemiBold, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new(0, 3, 0, 3) });
            label.Children.Add(new TextBlock { Text = directIds.Contains(node.Id) ? node.Detail : "Related · " + node.Detail, FontSize = 10.5, TextTrimming = TextTrimming.CharacterEllipsis });
            var card = new Button
            {
                Content = label, Width = rect.Width, Height = rect.Height, Padding = new(11, 5, 10, 5),
                HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = $"{node.Name} — {Kind(node)}\n{node.Detail}",
            };
            card.SetResourceReference(BackgroundProperty, "SolidBackgroundFillColorSecondaryBrush");
            AutomationProperties.SetName(card, $"{node.Name}, {Kind(node)}");
            card.Click += (_, _) => Select(node.Id);
            card.PreviewMouseLeftButtonDown += (_, e) =>
            {
                secondCardClick = e.ClickCount == 2 && completedCardClick == node.Id;
                completedCardClick = null;
                cardDrag = (node.Id, e.GetPosition(canvas), cards[node.Id].Box.TopLeft);
            };
            card.LostMouseCapture += (_, _) => { if (!movingCard && Mouse.Captured != canvas) cardDrag = null; };
            Panel.SetZIndex(card, 2);
            Canvas.SetLeft(card, rect.X);
            Canvas.SetTop(card, rect.Y);
            cards.Add(node.Id, (card, rect));
            if (node.ReadOnly)
            {
                var outline = new Rectangle { Width = rect.Width - 4, Height = rect.Height - 4, RadiusX = 3, RadiusY = 3,
                    StrokeThickness = 1, StrokeDashArray = [3, 3], IsHitTestVisible = false };
                outline.SetResourceReference(Shape.StrokeProperty, SystemColors.GrayTextBrushKey);
                Panel.SetZIndex(outline, 3);
                Canvas.SetLeft(outline, rect.X + 2);
                Canvas.SetTop(outline, rect.Y + 2);
                world.Children.Add(outline);
                outlines[node.Id] = outline;
            }
            world.Children.Add(card);
        }
    }

    private MapEdge[] ProjectEdges(WhiteboardGraph graph, MapNode[] visible)
    {
        var scene = new Dictionary<MapEdge, int>();
        var visibleIds = visible.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        // Project each endpoint to its nearest visible ancestor at this zoom level.
        string? ProjectToCard(string id)
        {
            for (var current = id; current != scope && graph.Nodes.TryGetValue(current, out var node); current = node.Parent!)
            {
                if (visibleIds.Contains(current)) return current;
                if (node.Parent is null) return null;
            }
            return null;
        }
        foreach (var edge in graph.Edges)
        {
            var from = ProjectToCard(edge.From);
            var to = ProjectToCard(edge.To);
            if (focused && visibleIds.Contains(scope))
            {
                if (edge.From == scope) from = scope;
                if (edge.To == scope) to = scope;
            }
            if (from is not null && to is not null && from != to && (edge.Verb != "Declared by" || from == edge.From && to == edge.To))
            {
                var projected = new MapEdge(from, to, from == edge.From && to == edge.To ? edge.Verb : "Depends on");
                scene[projected] = scene.GetValueOrDefault(projected) + edge.Count;
            }
        }
        return scene.Select(pair => pair.Key with { Count = pair.Value }).OrderBy(e => e.From, StringComparer.Ordinal).ThenBy(e => e.To, StringComparer.Ordinal)
            .ThenBy(e => e.Verb, StringComparer.Ordinal).ToArray();
    }

    private void DrawEdges(WhiteboardGraph graph)
    {
        var boxes = cards.ToDictionary(pair => pair.Key, pair => pair.Value.Box, StringComparer.Ordinal);
        var directions = sceneEdges.Select(edge => (edge.From, edge.To)).ToHashSet();
        foreach (var edge in sceneEdges.GroupBy(e => (e.From, e.To)).Select(g => g.MaxBy(e => e.Count)!)
            .OrderByDescending(e => e.From == selection || e.To == selection).ThenByDescending(e => e.Count).Take(96))
        {
            var points = WhiteboardEdgeRoute.Route(boxes, edge.From, edge.To, directions.Contains((edge.To, edge.From)));
            if (points.Length < 2) continue;
            var end = points[^1];
            var tangent = end - points[^2];
            tangent.Normalize();
            var normal = new Vector(-tangent.Y, tangent.X) * 4;
            var line = new Polyline { Points = new(points), IsHitTestVisible = false, StrokeThickness = 1.4 };
            if (graph.Nodes[edge.To].ReadOnly) line.StrokeDashArray = [4, 3];
            var arrow = new Polyline { Points = [end - tangent * 8 + normal, end, end - tangent * 8 - normal], IsHitTestVisible = false, StrokeThickness = 1.4 };
            lines.Add((edge, [line, arrow]));
            world.Children.Add(line);
            world.Children.Add(arrow);
        }
    }

    private IEnumerable<MapEdge> Connections(string id) => (outgoing?[id] ?? []).Concat(incoming?[id] ?? []).Distinct();

    private void Select(string id)
    {
        var changed = selection != id;
        if (changed) CancelSource();
        selection = id;
        if (changed && sceneEdges.Length > 96) RedrawMovedBoard();
        else UpdateSelection();
    }

    private void UpdateSelection()
    {
        var graph = Graph!;
        var related = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (edge, shapes) in lines)
        {
            var hot = selection == edge.From || selection == edge.To;
            if (hot) { related.Add(edge.From); related.Add(edge.To); }
            foreach (var shape in shapes)
            {
                shape.Opacity = selection is null || hot ? 1 : .26;
                shape.SetResourceReference(Shape.StrokeProperty, hot ? SystemColors.HighlightBrushKey : SystemColors.GrayTextBrushKey);
                shape.StrokeThickness = hot ? 2.5 : 1.4;
                Panel.SetZIndex(shape, hot ? 1 : 0);
            }
        }
        foreach (var (id, (card, _)) in cards)
        {
            card.Opacity = selection is null || selection == id || related.Contains(id) ? 1 : .65;
            if (selection == id) card.SetResourceReference(Control.BorderBrushProperty, SystemColors.HighlightBrushKey);
            else card.ClearValue(Control.BorderBrushProperty);
            AutomationProperties.SetItemStatus(card, selection == id ? "Selected" : "");
        }

        inspector.Children.Clear();
        var node = graph.Nodes[selection ?? scope];
        inspector.Children.Add(Body(selection is null ? "CURRENT VIEW" : "SELECTION"));
        inspector.Children.Add(Body(node.Name, heading: true));
        inspector.Children.Add(Body(Kind(node)));
        inspector.Children.Add(Body(node.Detail));
        if (selection is { } idSelected && HasChildren(idSelected)) Tool(inspector, "Look inside", "Open " + node.Name, () => Open(idSelected));
        if (node.Source is { } source && SourceRequested is not null)
            Tool(inspector, "Open source", "Open " + System.IO.Path.GetFileName(source.Path), () => OpenSource(source));
        if (selection is not null)
        {
            var links = Connections(node.Id).Concat(sceneEdges.Where(e => e.From == node.Id || e.To == node.Id))
                .GroupBy(e => (e.From, e.To, e.Verb)).Select(group => group.MaxBy(e => e.Count)!).ToArray();
            if (!(focused && node.Id == scope) && Connections(node.Id).Any())
                Tool(inspector, "Focus connections", $"Show {node.Name} and its connections on the map", () => Navigate(node.Id, focusConnections: true));
            if (links.Length > 0) inspector.Children.Add(Body("CONNECTIONS"));
            foreach (var edge in links.Take(30))
            {
                var target = graph.Nodes[edge.From == node.Id ? edge.To : edge.From];
                Tool(inspector, (edge.From == node.Id ? "→ " : "← ") + target.Name, edge.Verb + " · " + target.Detail, () => Follow(target));
                inspector.Children.Add(Body(edge.Count == 1 ? edge.Verb : edge.Verb == "Calls"
                    ? $"Calls · {edge.Count} call sites" : $"{edge.Verb} · {edge.Count} relationships"));
            }
            if (links.Length > 30) inspector.Children.Add(Body($"{links.Length - 30} more connections not listed."));
        }
        var hint = scope == WhiteboardGraph.Root ? "What runs" : node.Kind is MapKind.Type or MapKind.Function or MapKind.Api ? "Types & calls" : "Components & dependencies";
        status.Text = (noMatches ? "No matching cards in this view." : $"{hint} · {cards.Count:N0} cards · Drag cards to pin · Drag background to pan · Scroll to zoom") +
            (graph.Notice is { } notice ? "  |  " + notice : "");
    }

    private void Follow(MapNode target)
    {
        if (cards.TryGetValue(target.Id, out var card)) { Select(target.Id); Reveal(card.Box, readable: true); card.Card.Focus(); return; }
        if (target.Parent is not { } parent) return;
        if (parent != scope) Navigate(parent);
        if (filter.Text.Length != 0) { SetFilter(""); Render(); }
        Select(target.Id);
        if (cards.TryGetValue(target.Id, out card)) { Reveal(card.Box, readable: true); card.Card.Focus(); }
    }

    private void Reveal(Rect box, bool readable = false)
    {
        var center = box.TopLeft + new Vector(box.Width / 2, box.Height / 2);
        var view = world.TranslatePoint(center, canvas);
        if (view.X < 0 || view.Y < 0 || view.X > canvas.ActualWidth || view.Y > canvas.ActualHeight || (readable && scale.ScaleX < .5))
        {
            var zoom = readable ? Math.Max(.65, scale.ScaleX) : scale.ScaleX;
            SetZoom(zoom, canvas.ActualWidth / 2 - zoom * center.X, canvas.ActualHeight / 2 - zoom * center.Y);
        }
    }

    private void Open(string id)
    {
        if (HasChildren(id)) { selection = id; Navigate(id); }
        else if (Graph?.Nodes[id].Source is { } source) OpenSource(source);
        else Select(id);
    }

    private async void OpenSource(MapSource source)
    {
        if (Graph is not { } graph || SourceRequested is not { } request) return;
        CancelSource();
        using var pending = new CancellationTokenSource();
        sourceRequest = pending;
        try { await request(source, graph, pending.Token); }
        finally { if (sourceRequest == pending) sourceRequest = null; }
    }

    private void Navigate(string id, bool focusConnections = false)
    {
        CancelSource();
        trail.Push((scope, selection, focused, filter.Text, scale.ScaleX, translation.X, translation.Y));
        scope = id;
        focused = focusConnections;
        selection = focused ? id : null;
        SetFilter("");
        Render();
        canvas.Focus();
    }

    private void JumpBack(int keep)
    {
        while (trail.Count > keep) Up();
    }

    private void Up()
    {
        if (!trail.TryPop(out var parent)) return;
        CancelSource();
        scope = parent.Scope;
        selection = parent.Selected;
        focused = parent.Focused;
        SetFilter(parent.Filter);
        Render();
        SetZoom(parent.Zoom, parent.X, parent.Y);
        if (selection is { } previousId && cards.TryGetValue(previousId, out var card)) card.Card.Focus();
        else canvas.Focus();
    }

    private void SetFilter(string text)
    {
        settingFilter = true;
        filter.Text = text;
        settingFilter = false;
    }

    private void Fit()
    {
        if (Graph is null || canvas.ActualWidth <= 0 || canvas.ActualHeight <= 0) return;
        var bounds = CardBounds(cards.Values.Select(card => card.Box));
        fitScale = Math.Min(Math.Min(canvas.ActualWidth / bounds.Width, canvas.ActualHeight / bounds.Height), 1.15);
        SetZoom(fitScale, (canvas.ActualWidth - bounds.Width * fitScale) / 2 - bounds.X * fitScale,
            (canvas.ActualHeight - bounds.Height * fitScale) / 2 - bounds.Y * fitScale);
    }

    private Point ZoomAnchor() => selection is { } id && cards.TryGetValue(id, out var card)
        ? world.TranslatePoint(new Point(card.Box.X + card.Box.Width / 2, card.Box.Y + card.Box.Height / 2), canvas)
        : new Point(canvas.ActualWidth / 2, canvas.ActualHeight / 2);

    private void Wheel(object sender, MouseWheelEventArgs e)
    {
        if (Graph is null) return;
        e.Handled = true;
        if (movingCard) return;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) { translation.X += e.Delta * .65; return; }
        Zoom(Math.Pow(1.35, Math.Clamp(e.Delta / 120d, -2, 2)), e.GetPosition(canvas));
    }

    private void Zoom(double factor, Point anchor)
    {
        if (Graph is null || movingCard) return;
        var nextScale = scale.ScaleX * factor;
        var value = Math.Clamp(nextScale, fitScale * .65, 3.8);
        var change = value / scale.ScaleX;
        SetZoom(value, anchor.X - (anchor.X - translation.X) * change, anchor.Y - (anchor.Y - translation.Y) * change);
    }

    private void SetZoom(double value, double x, double y)
    {
        scale.ScaleX = scale.ScaleY = value;
        translation.X = x;
        translation.Y = y;
        zoomLabel.Text = $"{value:P0}";
    }

    private void BeginPan(object sender, MouseButtonEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, canvas) && !ReferenceEquals(e.OriginalSource, world)) return;
        cardDrag = null;
        completedCardClick = null;
        dragStart = e.GetPosition(canvas);
        dragOrigin = new(translation.X, translation.Y);
        canvas.Focus();
        canvas.CaptureMouse();
        e.Handled = true;
    }
    private void Pan(object sender, MouseEventArgs e)
    {
        if (dragStart is not { } start) return;
        var delta = e.GetPosition(canvas) - start;
        translation.X = dragOrigin.X + delta.X;
        translation.Y = dragOrigin.Y + delta.Y;
    }
    private void EndPan()
    {
        dragStart = null;
        if (Mouse.Captured == canvas) canvas.ReleaseMouseCapture();
    }

    private static Rect CardBounds(IEnumerable<Rect> boxes)
    {
        var bounds = Rect.Empty;
        foreach (var box in boxes) bounds.Union(box);
        if (bounds.IsEmpty) return new(0, 0, 1, 1);
        bounds.Inflate(MapPadding, MapPadding);
        return bounds;
    }

    private void MeasureWorld(IEnumerable<Rect> boxes)
    {
        var bounds = CardBounds(boxes);
        world.Width = Math.Max(1, bounds.Right);
        world.Height = Math.Max(1, bounds.Bottom);
    }

    private bool IsPinned(string id) => pins.TryGetValue((scope, focused), out var saved) && saved.ContainsKey(id);

    private static bool TooClose(Rect box, Rect candidate)
    {
        box.Inflate(16, 16);
        return box.IntersectsWith(candidate);
    }

    private void MoveCardWithPointer(object sender, MouseEventArgs e)
    {
        if (cardDrag is not { } drag) return;
        if (e.LeftButton != MouseButtonState.Pressed) { EndCardDrag(); return; }
        var delta = e.GetPosition(canvas) - drag.Pointer;
        if (!movingCard)
        {
            if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            movingCard = canvas.CaptureMouse();
            if (!movingCard) { cardDrag = null; return; }
            Select(drag.Id);
        }
        if (MoveCard(drag.Id, drag.Position + delta / scale.ScaleX, redraw: false)) DrawDragPreview(drag.Id);
        e.Handled = true;
    }

    internal bool MoveCard(string id, Point point, bool redraw = true)
    {
        if (Graph is not { } graph || !cards.TryGetValue(id, out var card) || !double.IsFinite(point.X) || !double.IsFinite(point.Y)) return false;
        var rect = new Rect(point, card.Box.Size);
        if (rect == card.Box || placements.Any(pair => pair.Key != id && TooClose(pair.Value, rect))) return false;
        if (!pins.TryGetValue((scope, focused), out var saved)) pins[(scope, focused)] = saved = new(StringComparer.Ordinal);
        saved[id] = point;
        placements[id] = rect;
        cards[id] = (card.Card, rect);
        Canvas.SetLeft(card.Card, rect.X);
        Canvas.SetTop(card.Card, rect.Y);
        if (outlines.TryGetValue(id, out var outline))
        {
            Canvas.SetLeft(outline, rect.X + 2);
            Canvas.SetTop(outline, rect.Y + 2);
        }
        pinLabels[id].Text = Kind(graph.Nodes[id]).ToUpperInvariant() + " · PINNED";
        resetLayout.IsEnabled = true;
        if (redraw) RedrawMovedBoard();
        return true;
    }

    private bool EndCardDrag(bool redraw = true)
    {
        var wasMoving = movingCard;
        cardDrag = null;
        movingCard = false;
        if (!wasMoving) return false;
        if (Mouse.Captured == canvas) canvas.ReleaseMouseCapture();
        if (redraw) RedrawMovedBoard();
        return true;
    }

    private void CompleteCardPress(object sender, MouseButtonEventArgs e)
    {
        var press = cardDrag;
        if (EndCardDrag()) { e.Handled = true; return; }
        if (press is not { } candidate || !cards.TryGetValue(candidate.Id, out var card) || !card.Box.Contains(e.GetPosition(world))) return;
        if (!secondCardClick) { completedCardClick = candidate.Id; return; }
        // Let Button finish its normal mouse-up and release capture before replacing the scene.
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (cards.TryGetValue(candidate.Id, out var current) && ReferenceEquals(current.Card, card.Card)) Open(candidate.Id);
        }, DispatcherPriority.Input);
    }

    private void RedrawMovedBoard()
    {
        if (Graph is not { } graph) return;
        MeasureWorld(cards.Values.Select(card => card.Box));
        foreach (var (_, shapes) in lines)
            foreach (var shape in shapes) world.Children.Remove(shape);
        lines.Clear();
        DrawEdges(graph);
        UpdateSelection();
    }

    private void DrawDragPreview(string id)
    {
        foreach (var (edge, shapes) in lines)
        {
            if (edge.From != id && edge.To != id) continue;
            var a = cards[edge.From].Box;
            var b = cards[edge.To].Box;
            ((Polyline)shapes[0]).Points = [a.TopLeft + new Vector(a.Width / 2, a.Height / 2), b.TopLeft + new Vector(b.Width / 2, b.Height / 2)];
            shapes[1].Opacity = 0;
        }
    }

    private void KeyboardInput(object sender, KeyEventArgs e)
    {
        if (Graph is not null && e.Key == Key.Tab && Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Shift)
        {
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (!movingCard && Keyboard.FocusedElement is Button button && cards.Values.FirstOrDefault(card => card.Card == button) is { Card: not null } target)
                    Reveal(target.Box);
            }, DispatcherPriority.Input);
            return;
        }
        if (Graph is null || Keyboard.Modifiers != ModifierKeys.None) return;
        if (e.Key == Key.Escape && filter.IsKeyboardFocusWithin && filter.Text.Length > 0) filter.Clear();
        else if (e.Key == Key.F5) BeginScan();
        else if (filter.IsKeyboardFocusWithin) return;
        else if (e.Key == Key.Escape && trail.Count > 0) Up();
        else if (e.Key is Key.Add or Key.OemPlus) Zoom(1.24, ZoomAnchor());
        else if (e.Key is Key.Subtract or Key.OemMinus) Zoom(.81, ZoomAnchor());
        else if (e.Key is Key.D0 or Key.NumPad0) Fit();
        else if (e.Key == Key.Enter && cards.FirstOrDefault(p => p.Value.Card.IsKeyboardFocusWithin).Key is { } node) Open(node);
        else return;
        e.Handled = true;
    }

    private static string Kind(MapNode node) => node.Kind switch
    {
        MapKind.Executable => "Runnable project", MapKind.Package => "NuGet · read-only", MapKind.Platform => "Platform · read-only",
        MapKind.Api => "API · read-only", MapKind.Declaration => "Declaration · read-only", MapKind.Service => "Compose service",
        MapKind.Group => "Group", _ => node.Kind.ToString(),
    };

    private static Button Tool(Panel parent, string text, string help, Action action)
    {
        var button = new Button { Content = text, ToolTip = help, Margin = new(2), Padding = new(7, 3, 7, 3), MaxWidth = 210 };
        if (parent is StackPanel) button.Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetName(button, help);
        button.Click += (_, _) => action();
        parent.Children.Add(button);
        return button;
    }

    private static TextBlock Body(string text, bool heading = false) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, FontSize = heading ? 15 : 12, VerticalAlignment = VerticalAlignment.Center,
        FontWeight = heading ? FontWeights.SemiBold : FontWeights.Normal, Margin = new(4, heading ? 4 : 3, 4, 4),
    };
}
