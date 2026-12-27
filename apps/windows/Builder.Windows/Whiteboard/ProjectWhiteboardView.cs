using System.Collections.Immutable;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Builder.Extensions.Lsp;
using Builder.Windows.Extensions;

namespace Builder.Windows;

internal sealed class ProjectWhiteboardView : UserControl, IDisposable
{
    private const double CardWidth = 211, CardHeight = 79, ProjectCardHeight = 50, GapX = 80, GapY = 59, MapPadding = 30, DropGap = 16;
    private readonly OverviewCanvas canvas = new() { Focusable = true, ClipToBounds = true };
    private readonly Canvas world = new();
    private readonly ScaleTransform scale = new();
    private readonly TranslateTransform translation = new();
    private readonly WrapPanel crumbs = new();
    private readonly TextBlock status = new() { Margin = new(9, 3, 9, 5), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    private readonly TextBlock zoomLabel = new() { Width = 37, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button refresh, back, fit, zoomIn, zoomOut, resetLayout;
    private readonly Dictionary<string, (Button Card, Rect Box)> cards = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Rect> placements = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, (Point Point, bool Pinned)>> savedLayouts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBlock> pinLabels = new(StringComparer.Ordinal);
    private readonly List<(string From, string To, EdgeEnd End, bool Reciprocal, Shape[] Shapes)> lines = [];
    private ImmutableStack<Scene> trail = ImmutableStack<Scene>.Empty;
    private NavigationState? pendingNavigationState;
    private NavigationState? reloadNavigationState;
    private bool suspendedForReload;
    private CancellationTokenSource? scan, sourceRequest, diskRefresh;
    private WhiteboardIndex.Overview? overview;
    private readonly List<(string Id, WhiteboardGraph Graph, bool Current)> recentProjects = [];
    private string? indexingProject, failedProject;
    private string? folder, selection, languageServerBlock;
    private MsBuildLocalFile.Identity? identity;
    private string scope = WhiteboardGraph.Root;
    private Size overviewViewport = Size.Empty;
    private (string[] Ids, MapEdge[] Edges, Rect[] Boxes)? overviewLayout;
    private bool awaitingOverviewArrange;
    private double fitScale = 1;
    private int scanRevision;
    private Point? dragStart;
    private bool panning;
    private Vector dragOrigin;
    private (string Id, Point Pointer, Point Position)? cardDrag;
    private bool movingCard;
    private DispatcherTimer? settling;
    private Button? settlingCard;
    private readonly Dictionary<string, Vector> settlingOffsets = new(StringComparer.Ordinal);
    private string? completedCardClick;
    private bool secondCardClick;
    private Dictionary<string, MapNode[]> children = new(StringComparer.Ordinal);
    private MapEdge[] sceneEdges = [];
    private Rect connectorBounds = Rect.Empty;
    private readonly Dictionary<string, Point> loopCenters = new(StringComparer.Ordinal);

    internal WhiteboardGraph? Graph { get; private set; }
    internal string Scope => scope;
    internal FrameworkElement TabActions { get; }
    internal event Func<MapSource, WhiteboardGraph, CancellationToken, Task>? SourceRequested;
    internal Func<string, CancellationToken, Task<(LspDocumentSymbol[] Symbols, string? LiveText)?>>? DocumentSymbols { get; set; }
    private CancellationTokenSource? symbolRequest;
    private string? projectedSymbolFile;
    private string? symbolNotice;
    private const string NoSymbolsNotice = "The language server could not provide symbols for this file yet. Reopen the file card to retry.";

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
        top.Children.Add(crumbs);
        top.Children.Add(status);
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var tools = new WrapPanel { Margin = new(4, 0, 2, 0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(tools, Dock.Right);
        TabActions = tools;
        tools.PreviewKeyDown += KeyboardInput;
        Button ActionButton(string text, string help, Action action)
        {
            var button = Tool(tools, text, help, action);
            button.MinWidth = 0;
            button.Width = 25;
            button.Height = 28;
            button.Margin = new(.5, 1, .5, 1);
            button.Padding = new(0);
            return button;
        }
        back = ActionButton("Up", "Return to the previous view", Up);
        zoomOut = ActionButton("−", "Zoom out", () => Zoom(.81, ZoomAnchor()));
        tools.Children.Add(zoomLabel);
        zoomIn = ActionButton("+", "Zoom in", () => Zoom(1.24, ZoomAnchor()));
        fit = ActionButton("Fit", "Fit map to viewport", Fit);
        resetLayout = ActionButton("↶", "Reset card positions in this view", () =>
        {
            savedLayouts.Remove(scope);
            if (scope == WhiteboardGraph.Root)
            {
                overviewViewport = Size.Empty;
                overviewLayout = null;
            }
            Render();
        });
        refresh = ActionButton("↻", "Reindex the opened folder", BeginScan);

        frame.Children.Add(canvas);
        frame.SizeChanged += (_, e) =>
        {
            // Preserve the tab viewport when the window or Explorer splitter narrows the document area.
            DockPanel.SetDock(tools, e.NewSize.Width < 390 ? Dock.Bottom : Dock.Right);
        };

        var dot = new EllipseGeometry(new Point(1, 1), .75, .75);
        var dots = new DrawingBrush(new GeometryDrawing(SystemColors.ControlDarkBrush, null, dot))
        {
            TileMode = TileMode.Tile, Viewport = new(0, 0, 20, 20), ViewportUnits = BrushMappingMode.Absolute, Opacity = .42,
            Viewbox = new(0, 0, 20, 20), ViewboxUnits = BrushMappingMode.Absolute,
        };
        canvas.Background = dots;
        AutomationProperties.SetName(canvas, "Project map. Click the background to clear selection, drag it to pan, drag a card to move it, scroll to zoom, Tab to move between cards, Enter to open.");
        canvas.Children.Add(world);
        world.RenderTransform = new TransformGroup { Children = [scale, translation] };
        canvas.SizeChanged += (_, _) => Fit();
        canvas.LayoutUpdated += (_, _) =>
        {
            if (!awaitingOverviewArrange || !canvas.Arranged || scope != WhiteboardGraph.Root ||
                canvas.ActualWidth <= 0 || canvas.ActualHeight <= 0) return;
            // LayoutUpdated is dispatcher-wide. Wait for this canvas to actually be arranged.
            overviewViewport = new(canvas.ActualWidth, canvas.ActualHeight);
            Render();
        };
        canvas.PreviewMouseWheel += Wheel;
        canvas.MouseLeftButtonDown += BeginPan;
        canvas.MouseMove += Pan;
        canvas.PreviewMouseMove += MoveCardWithPointer;
        canvas.PreviewMouseLeftButtonUp += CompleteCardPress;
        canvas.MouseLeftButtonUp += CompleteBackgroundPress;
        canvas.LostMouseCapture += (_, e) => { if (ReferenceEquals(e.OriginalSource, canvas)) { EndCardDrag(); EndPan(); } };
        PreviewKeyDown += KeyboardInput;
        Render();
    }

    internal bool SetFolder(string? path, MsBuildLocalFile.Identity? directoryIdentity, string? blocked, bool automaticReload = false)
    {
        if (folder == path && identity == directoryIdentity)
        {
            if (automaticReload && blocked is not null)
            {
                if (!suspendedForReload)
                {
                    // Retain navigation and saved card positions only, never the old symbol graph.
                    var state = CaptureNavigationState();
                    Dispose();
                    ClearGraph();
                    reloadNavigationState = state;
                    suspendedForReload = true;
                    languageServerBlock = blocked;
                    Render();
                }
                return false;
            }
            if (automaticReload && suspendedForReload)
            {
                suspendedForReload = false;
                languageServerBlock = null;
                RefreshFromDisk();
                Render();
                return false;
            }
            if (!suspendedForReload && languageServerBlock == blocked) return false;
        }
        folder = path;
        identity = directoryIdentity;
        languageServerBlock = blocked;
        BeginScan();
        return true;
    }

    private async void BeginScan()
    {
        scanRevision++;
        Dispose();
        savedLayouts.Clear(); // Indexed symbol IDs can change when the source is rescanned.
        overviewViewport = Size.Empty;
        overviewLayout = null;
        ClearGraph();
        if (folder is not { } path || identity is not { } id || languageServerBlock is not null) { Render(); return; }
        var request = scan = new CancellationTokenSource();
        var token = request.Token;
        Render();
        try
        {
            var discovered = await Task.Run(() => WhiteboardIndex.ScanProjects(new(path, id), token), token);
            if (scan != request) return;
            overview = discovered;
            SetGraph(discovered.Graph);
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

    private async void BeginSourceIndex(string id)
    {
        if (overview is not { } map || indexingProject == id) return;
        CancelScan();
        failedProject = null;
        var previous = recentProjects.Find(project => project.Id == id);
        if (previous.Current)
        {
            RememberProject(id, previous.Graph);
            SetGraph(previous.Graph);
            RetryLockedInputs(previous.Graph);
            return;
        }
        SetGraph(map.Graph);
        indexingProject = id;
        var request = scan = new CancellationTokenSource();
        var token = request.Token;
        try
        {
            var graph = await Task.Run(() => map.IndexProject(id, token), token);
            if (scan != request) return;
            RememberProject(id, graph);
            SetGraph(graph);
            RetryLockedInputs(graph);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (MainWindow.IsFileError(error) || error is InvalidOperationException or BadImageFormatException)
        {
            if (scan == request) failedProject = id;
            Debug.WriteLine(error);
        }
        finally
        {
            if (scan == request)
            {
                scan = null;
                indexingProject = null;
                request.Dispose();
                if (pendingNavigationState is { } state)
                {
                    pendingNavigationState = null;
                    // The user may have moved focus outside the board during indexing.
                    RestoreIndexedScene(state, focus: false);
                }
                else if (scope == id) Render();
            }
        }
    }

    private void RememberProject(string id, WhiteboardGraph graph)
    {
        recentProjects.RemoveAll(project => project.Id == id);
        recentProjects.Add((id, graph, true));
        if (recentProjects.Count > 8) recentProjects.RemoveAt(0);
    }

    private void RetryLockedInputs(WhiteboardGraph graph)
    {
        if (graph.LockedPaths.Count != 0 && diskRefresh is null) RefreshFromDisk();
    }

    internal async void RefreshFromDisk()
    {
        if (folder is not { } path || identity is not { } id || languageServerBlock is not null) return;
        diskRefresh?.Cancel();
        using var request = new CancellationTokenSource();
        diskRefresh = request;
        var token = request.Token;
        try
        {
            var retrySeconds = 1;
            while (await TryRefreshFromDisk(path, id, token))
            {
                await Task.Delay(TimeSpan.FromSeconds(retrySeconds), token);
                retrySeconds = Math.Min(retrySeconds * 2, 30);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (MainWindow.IsFileError(error) || error is InvalidOperationException or BadImageFormatException)
        {
            Debug.WriteLine(error);
            if (!token.IsCancellationRequested)
            {
                // In particular, a removed or replaced workspace must not keep exposing old cards.
                CancelScan();
                CancelSource();
                CancelSymbols();
                recentProjects.Clear();
                overview = null;
                reloadNavigationState = null;
                savedLayouts.Clear();
                ClearGraph();
                if (diskRefresh == request) diskRefresh = null;
                Render();
            }
        }
        finally
        {
            if (diskRefresh == request) diskRefresh = null;
        }
    }

    private async Task<bool> TryRefreshFromDisk(string path, MsBuildLocalFile.Identity identity, CancellationToken token)
    {
        var previousOverview = overview;
        var discovered = await Task.Run(() => WhiteboardIndex.ScanProjects(new(path, identity), token, previousOverview), token);
        // Keep the settled map usable while scanning. Follow the latest scene if the user
        // navigates while a project is indexing, rather than restoring an obsolete scene.
        string? indexed = null;
        var graph = discovered.Graph;
        string? queriedFile = null;
        WhiteboardGraph? symbolGraph = null;
        while (!token.IsCancellationRequested)
        {
            var state = CaptureNavigationState();
            var project = state is null ? null : FindProjectScene(discovered.Graph, state).Scope;
            if (project is not null && project != indexed)
            {
                graph = await Task.Run(() => discovered.IndexProject(project, token), token);
                indexed = project;
                queriedFile = null;
                symbolGraph = null;
                continue;
            }

            var projectGraph = project is null ? discovered.Graph : graph;
            var file = state is null ? null : FindFileScene(projectGraph, state);
            // A sharing-locked file is neither a deletion nor a verified source card.
            var lockedNavigation = state is not null && project is not null && projectGraph.LockedPaths.Any(path =>
            {
                var id = WhiteboardIndex.FileId(project, path);
                return state.Trail.Prepend(state.Scene).Any(scene => scene.Scope == id || scene.Selected == id);
            });
            if (lockedNavigation && Graph is not null) return true;
            if (file is not null && file.Id != queriedFile)
            {
                // Do not publish a symbol-free file as the parent of a still-valid type.
                symbolGraph = await QuerySymbolGraphAsync(projectGraph, file, token);
                queriedFile = file.Id;
                continue;
            }

            var next = file is not null ? symbolGraph ?? projectGraph : projectGraph;
            CancelScan();
            CancelSource();
            CancelSymbols();
            // After a server reload there is no settled graph to keep. Publish the
            // verified cards now, but keep the intended scene until the file unlocks.
            reloadNavigationState = lockedNavigation ? state : null;
            failedProject = null;
            // Keep the last readable inputs for surviving projects, but never serve stale
            // source graphs directly after the manifest snapshot has changed.
            recentProjects.RemoveAll(cached => !discovered.Graph.Nodes.ContainsKey(cached.Id));
            for (var i = 0; i < recentProjects.Count; i++)
            {
                var cached = recentProjects[i];
                recentProjects[i] = (cached.Id, cached.Graph, false);
            }
            if (indexed is not null) RememberProject(indexed, graph);
            overview = discovered;
            SetGraph(next, file is not null && symbolGraph is not null ? file.Id : null);
            if (file is not null && symbolGraph is null) symbolNotice = NoSymbolsNotice;
            if (state is null) Render();
            else ApplyNavigationState(state, focus: false);
            if (lockedNavigation) ShowStatus("A source file is in use. Whiteboard will retry when it becomes available.");
            return next.LockedPaths.Count != 0; // Releasing a sharing lock may emit no event.
        }
        return false;
    }

    private void SetGraph(WhiteboardGraph graph, string? symbolFile = null)
    {
        children = graph.Nodes.Values.Where(n => n.Parent is not null).GroupBy(n => n.Parent!)
            .ToDictionary(g => g.Key, g => Sort(g).ToArray(), StringComparer.Ordinal);
        Graph = graph;
        projectedSymbolFile = symbolFile;
    }

    private void ClearGraph()
    {
        Graph = null;
        projectedSymbolFile = null;
        children.Clear();
        placements.Clear();
        loopCenters.Clear();
        sceneEdges = [];
        connectorBounds = Rect.Empty;
        scope = WhiteboardGraph.Root;
        trail = trail.Clear();
        selection = null;
        EndPan();
    }

    public void Dispose()
    {
        suspendedForReload = false;
        reloadNavigationState = null;
        CancelSymbols();
        diskRefresh?.Cancel();
        diskRefresh = null;
        EndCardDrag(redraw: false);
        FinishSettling(redraw: false);
        CancelSource();
        overview = null;
        recentProjects.Clear();
        failedProject = null;
        CancelScan();
    }

    private void CancelScan()
    {
        pendingNavigationState = null;
        indexingProject = null;
        var pending = scan;
        scan = null;
        pending?.Cancel();
        pending?.Dispose();
    }

    internal void CancelSource()
    {
        sourceRequest?.Cancel();
        sourceRequest = null;
    }

    internal void ShowSourceError() => ShowStatus("Source is no longer available. Refresh the map and try again.");

    private void ShowStatus(string? message)
    {
        status.Text = message ?? "";
        status.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private MapNode[] Children(string id) => children.TryGetValue(id, out var result) ? result : [];
    private bool CanLookInside(string id) => Graph?.Nodes[id].Kind is MapKind.Project or MapKind.File || Children(id).Length != 0;
    private static IOrderedEnumerable<MapNode> Sort(IEnumerable<MapNode> items) => items.OrderBy(n => n.Kind).ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase).ThenBy(n => n.Id, StringComparer.Ordinal);

    private void Render()
    {
        awaitingOverviewArrange = false;
        EndCardDrag(redraw: false);
        FinishSettling(redraw: false);
        completedCardClick = null;
        world.Children.Clear();
        cards.Clear();
        pinLabels.Clear();
        lines.Clear();
        crumbs.Children.Clear();
        canvas.ContextMenu = null;
        refresh.IsEnabled = folder is not null && languageServerBlock is null;
        zoomIn.IsEnabled = zoomOut.IsEnabled = fit.IsEnabled = Graph is not null;
        back.IsEnabled = !trail.IsEmpty;
        resetLayout.IsEnabled = Graph is not null && savedLayouts.ContainsKey(scope);
        if (Graph is not { } graph)
        {
            zoomLabel.Text = "";
            ShowStatus(languageServerBlock ?? (folder is null ? "Open a folder to map a C# project." : scan is not null || diskRefresh is not null ? "Finding C# projects…" : "Couldn’t index this folder. Open a local folder or try Refresh."));
            return;
        }

        foreach (var (id, i) in trail.Reverse().Select(t => t.Scope).Select((id, i) => (id, i)))
        {
            Tool(crumbs, graph.Nodes[id].Name, "Return to " + graph.Nodes[id].Name, () => JumpBack(i));
            crumbs.Children.Add(Body("›"));
        }
        var current = graph.Nodes[scope];
        crumbs.Children.Add(Body(current.Name, heading: true));
        if (current.Source is { } source && SourceRequested is not null)
        {
            var menu = new ContextMenu();
            AddOpenSourceItem(menu, source, () => ReferenceEquals(canvas.ContextMenu, menu));
            canvas.ContextMenu = menu;
        }
        var visible = Children(scope);
        sceneEdges = ProjectEdges(graph, visible);
        PositionCards(visible, sceneEdges.Where(edge => edge.From != edge.To).ToArray());
        LayoutCards(visible);
        DrawEdges();
        UpdateSelection();
        if (scope == WhiteboardGraph.Root && overviewViewport.IsEmpty && WhiteboardLayout.CanOptimizeOverview(visible.Length, sceneEdges))
        {
            awaitingOverviewArrange = true;
            canvas.RequireArrange();
        }
        Fit();
    }

    private sealed class OverviewCanvas : Canvas
    {
        internal bool Arranged { get; private set; }

        internal void RequireArrange()
        {
            Arranged = false;
            InvalidateArrange();
        }

        protected override Size ArrangeOverride(Size arrangeSize)
        {
            var size = base.ArrangeOverride(arrangeSize);
            Arranged = true;
            return size;
        }
    }

    private void PositionCards(MapNode[] nodes, MapEdge[] edges)
    {
        placements.Clear();
        if (nodes.Length == 0) return;
        var saved = savedLayouts.GetValueOrDefault(scope);
        var columns = nodes.Length > 24 ? (int)Math.Ceiling(Math.Sqrt(nodes.Length * .7)) : Math.Min(nodes.Length, nodes.Length > 8 ? 4 : nodes.Length > 3 ? 3 : 2);
        var size = new Size(CardWidth, scope == WhiteboardGraph.Root ? ProjectCardHeight : CardHeight);
        var gaps = new Vector(GapX, GapY);
        // Keep the default positions stable when returning with a saved camera. Fit and resize
        // only move the camera; resetting the overview can choose a new arrangement.
        Rect[] boxes;
        if (scope != WhiteboardGraph.Root)
            boxes = WhiteboardLayout.Place(nodes, edges, columns, size, gaps);
        else if (overviewViewport.IsEmpty)
            boxes = WhiteboardLayout.PlaceOverview(nodes, edges, columns, size, gaps, Size.Empty, MapPadding);
        else
        {
            var ids = nodes.Select(node => node.Id).ToArray();
            if (overviewLayout is { } cached && ids.SequenceEqual(cached.Ids) && edges.SequenceEqual(cached.Edges))
                boxes = cached.Boxes;
            else
            {
                boxes = WhiteboardLayout.PlaceOverview(nodes, edges, columns, size, gaps, overviewViewport, MapPadding);
                overviewLayout = (ids, edges, boxes);
            }
        }
        for (var i = 0; i < nodes.Length; i++)
        {
            var rect = boxes[i];
            rect.Offset(MapPadding, MapPadding);
            if (saved is not null && saved.TryGetValue(nodes[i].Id, out var position)) rect.Location = position.Point;
            placements[nodes[i].Id] = rect;
        }
    }

    private void LayoutCards(MapNode[] visible)
    {
        for (var i = 0; i < visible.Length; i++)
        {
            var node = visible[i];
            var rect = placements[node.Id];
            var card = new Button
            {
                Content = CardContent(node), Width = rect.Width, Height = rect.Height, Padding = new(11, 5, 10, 5),
                HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = $"{node.Name} — {Kind(node)}\n{node.Detail}",
            };
            if (scope == WhiteboardGraph.Root)
            {
                card.SetResourceReference(TagProperty, "SolidBackgroundFillColorSecondaryBrush");
                card.SetBinding(BackgroundProperty, new Binding(nameof(Tag)) { Source = card, Converter = OverviewCardFill.Instance });
            }
            else card.SetResourceReference(BackgroundProperty, "SolidBackgroundFillColorSecondaryBrush");
            AutomationProperties.SetName(card, $"{node.Name}, {Kind(node)}");
            if (node.Kind == MapKind.Project) SetProjectCardDetails(card, node);
            var menu = new ContextMenu();
            menu.Opened += (_, _) => PopulateCardMenu(menu, card, node);
            card.ContextMenu = menu;
            card.Click += (_, _) => Select(node.Id);
            card.PreviewMouseLeftButtonDown += (_, e) =>
            {
                secondCardClick = e.ClickCount == 2 && completedCardClick == node.Id;
                completedCardClick = null;
                cardDrag = (node.Id, e.GetPosition(canvas), card.RenderTransform.Transform(cards[node.Id].Box.TopLeft));
            };
            card.LostMouseCapture += (_, _) => { if (!movingCard && Mouse.Captured != canvas) cardDrag = null; };
            Panel.SetZIndex(card, 2);
            Canvas.SetLeft(card, rect.X);
            Canvas.SetTop(card, rect.Y);
            cards.Add(node.Id, (card, rect));
            world.Children.Add(card);
        }
    }

    private sealed class OverviewCardFill : IValueConverter
    {
        internal static readonly OverviewCardFill Instance = new();

        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        {
            if (value is not Brush brush) return DependencyProperty.UnsetValue;
            var fill = brush.CloneCurrentValue();
            fill.Opacity *= .82;
            fill.Freeze();
            return fill;
        }

        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            throw new NotSupportedException();
    }

    private Panel CardContent(MapNode node)
    {
        var name = new TextBlock { Text = node.Name, FontWeight = FontWeights.SemiBold, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis };
        if (node.Kind == MapKind.Project)
        {
            var row = new DockPanel();
            var icon = new Image { Source = WhiteboardProjectIcons.For(node), Width = 16, Height = 16, Margin = new(0, 4, 4, 4), IsHitTestVisible = false };
            DockPanel.SetDock(icon, Dock.Left);
            row.Children.Add(icon);
            name.FontSize = 12.5;
            name.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(name);
            return row;
        }

        var label = new StackPanel();
        var kind = new TextBlock { Text = Kind(node).ToUpperInvariant(), FontSize = 9.5, TextTrimming = TextTrimming.CharacterEllipsis };
        kind.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        label.Children.Add(kind);
        pinLabels[node.Id] = kind;
        if (IsPinned(node.Id)) kind.Text += " · PINNED";
        name.Margin = new(0, 3, 0, 3);
        label.Children.Add(name);
        label.Children.Add(new TextBlock { Text = node.Detail, FontSize = 10.5, TextTrimming = TextTrimming.CharacterEllipsis });
        return label;
    }

    private void SetProjectCardDetails(Button card, MapNode node)
    {
        var type = node.IsTestProject ? "C# test project" : "C# project";
        if (IsPinned(node.Id)) type += " · Pinned";
        card.ToolTip = $"{node.Name} — {type}\n{node.Detail}";
        AutomationProperties.SetHelpText(card, type);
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
            if (scope == WhiteboardGraph.Root && edge.Verb != "References") continue;
            var from = ProjectToCard(edge.From);
            var to = ProjectToCard(edge.To);
            if (from is not null && to is not null)
            {
                // Keep actual storage loops at the declaring type only, not folded file/project edges.
                if (from == to && (edge.Verb != MapEdge.HasField || edge.From != from || edge.To != to)) continue;
                // Fields still contribute their ordinary type references to the file view.
                // The diamond only describes a relationship between actual type cards.
                if (edge.Verb == MapEdge.HasField && !BetweenTypes(from, to)) continue;
                var projected = new MapEdge(from, to, edge.Verb);
                scene[projected] = scene.GetValueOrDefault(projected) + edge.Count;
            }
        }
        var specific = scene.Keys.Where(e => TypeEnd(e.Verb) != EdgeEnd.Arrow && BetweenTypes(e.From, e.To))
            .Select(e => (e.From, e.To)).ToHashSet();
        return scene.Where(pair => pair.Key.Verb != "Uses type" || !specific.Contains((pair.Key.From, pair.Key.To)))
            .Select(pair => pair.Key with { Count = pair.Value }).OrderBy(e => e.From, StringComparer.Ordinal).ThenBy(e => e.To, StringComparer.Ordinal)
            .ThenBy(e => e.Verb, StringComparer.Ordinal).ToArray();

        bool BetweenTypes(string from, string to) => graph.Nodes[from].Kind == MapKind.Type && graph.Nodes[to].Kind == MapKind.Type;
    }

    private enum EdgeEnd { Arrow, Diamond, Circle, Triangle }

    private static EdgeEnd TypeEnd(string verb) => verb switch
    {
        "Inherits" => EdgeEnd.Triangle,
        "Implements" => EdgeEnd.Circle,
        MapEdge.HasField => EdgeEnd.Diamond,
        _ => EdgeEnd.Arrow,
    };

    private void DrawEdges()
    {
        var boxes = cards.ToDictionary(pair => pair.Key, pair => pair.Value.Box, StringComparer.Ordinal);
        var directions = sceneEdges.Select(edge => (edge.From, edge.To)).ToHashSet();
        var occupiedPorts = new Dictionary<string, List<Point>>(StringComparer.Ordinal);
        var routingBudget = 96;
        connectorBounds = Rect.Empty;
        loopCenters.Clear();
        // One line per direction. Additional relationships still appear separately in Details.
        var connectors = sceneEdges.GroupBy(e => (e.From, e.To)).Select(g => (g.Key.From, g.Key.To,
            Count: g.Sum(e => (long)e.Count),
            End: Graph!.Nodes[g.Key.From].Kind == MapKind.Type && Graph.Nodes[g.Key.To].Kind == MapKind.Type
                ? g.Max(e => TypeEnd(e.Verb)) : EdgeEnd.Arrow)).ToArray();
        var straight = scope == WhiteboardGraph.Root;
        foreach (var edge in connectors.OrderBy(e => e.From == e.To).ThenByDescending(e => e.From == selection || e.To == selection)
            .ThenByDescending(e => e.Count))
        {
            var reciprocal = directions.Contains((edge.To, edge.From));
            var source = boxes[edge.From];
            var target = boxes[edge.To];
            var self = edge.From == edge.To;
            // Reserve space for the marker's full half-width plus the selected stroke, not just the stem.
            var points = self
                ? WhiteboardEdgeRoute.Loop(boxes, edge.From, occupiedPorts.GetValueOrDefault(edge.From) ?? [])
                : straight ? WhiteboardEdgeRoute.Direct(source, target, reciprocal)
                : routingBudget-- > 0 ? WhiteboardEdgeRoute.Route(boxes, edge.From, edge.To, reciprocal,
                    clearance: edge.End == EdgeEnd.Arrow ? 6 : 10) : [];
            var fallback = points.Length < 2;
            if (self && fallback) continue;
            if (fallback) points = WhiteboardEdgeRoute.Direct(source, target, reciprocal);
            foreach (var point in points) connectorBounds.Union(point);
            if (self)
            {
                loopCenters[edge.From] = source.TopLeft + new Vector(source.Width / 2, source.Height / 2);
            }
            else
            {
                RememberPort(edge.From, points[0]);
                RememberPort(edge.To, points[^1]);
            }
            var markerRoom = fallback ? MarkerRoom(boxes, edge.From, edge.To,
                edge.End is EdgeEnd.Circle or EdgeEnd.Diamond ? points[0] : points[^1]) : double.PositiveInfinity;
            var shapes = CreateEdgeShapes(edge.End);
            SetEdgeGeometry(edge.End, shapes, points, source, target, markerRoom);
            lines.Add((edge.From, edge.To, edge.End, reciprocal, shapes));
            foreach (var shape in shapes) world.Children.Add(shape);
        }
        var bounds = SceneBounds();
        world.Width = Math.Max(1, bounds.Right);
        world.Height = Math.Max(1, bounds.Bottom);

        void RememberPort(string id, Point port)
        {
            if (!directions.Contains((id, id))) return;
            if (!occupiedPorts.TryGetValue(id, out var ports)) occupiedPorts[id] = ports = [];
            ports.Add(port);
        }
    }

    private static double MarkerRoom(Dictionary<string, Rect> boxes, string from, string to, Point port)
    {
        var room = double.PositiveInfinity;
        foreach (var (id, box) in boxes)
        {
            if (id == from || id == to) continue;
            var x = port.X - Math.Clamp(port.X, box.Left, box.Right);
            var y = port.Y - Math.Clamp(port.Y, box.Top, box.Bottom);
            room = Math.Min(room, x * x + y * y);
        }
        return Math.Max(0, Math.Sqrt(room) - 1.25);
    }

    private static Shape[] CreateEdgeShapes(EdgeEnd kind)
    {
        var stem = new Polyline { IsHitTestVisible = false };
        Shape marker = kind switch
        {
            EdgeEnd.Triangle or EdgeEnd.Diamond => new Polygon(),
            EdgeEnd.Circle => new Path(),
            _ => new Polyline(),
        };
        if (kind == EdgeEnd.Diamond)
            marker.SetBinding(Shape.FillProperty, new System.Windows.Data.Binding(nameof(Shape.Stroke)) { Source = marker });
        marker.IsHitTestVisible = false;
        marker.StrokeLineJoin = PenLineJoin.Round;
        return kind == EdgeEnd.Arrow ? [stem, marker] : [stem, marker, new Line { IsHitTestVisible = false }];
    }

    private static void SetEdgeGeometry(EdgeEnd kind, Shape[] shapes, Point[] route, Rect source, Rect target, double markerRoom,
        bool moving = false)
    {
        var atSource = kind is EdgeEnd.Circle or EdgeEnd.Diamond;
        var tip = atSource ? route[0] : route[^1];
        var inward = (atSource ? route[1] : route[^2]) - tip;
        var length = inward.Length;
        inward.Normalize();
        var normal = new Vector(-inward.Y, inward.X);
        // Stop the stem at the marker so hollow shapes don't have a line through them.
        // Short endpoint segments proportionally shrink the marker rather than passing its bend.
        var size = kind == EdgeEnd.Diamond ? WhiteboardEdgeRoute.DiamondLength : kind == EdgeEnd.Arrow ? 8 : 16;
        var width = kind == EdgeEnd.Diamond ? WhiteboardEdgeRoute.DiamondHalfWidth : kind == EdgeEnd.Arrow ? 4 : 8;
        var ratio = Math.Min(1, length / size);
        var lead = 0.0;
        var stem = (Polyline)shapes[0];
        var marker = shapes[1];
        if (kind != EdgeEnd.Arrow)
            (ratio, lead) = MarkerClearance(kind, atSource ? source : target, tip, inward, length, size);
        else if (moving)
        {
            // A diagonal chevron can cross a card face even when its stem clears both cards.
            // Leave space for the stroke as well, thinning it only when the gap is too tight.
            marker.StrokeThickness = Math.Clamp(Math.Min(FaceGap(source), FaceGap(target)), 0, stem.StrokeThickness);
            var padding = marker.StrokeThickness / 2;
            var along = inward * size;
            var across = normal * width;
            ratio = Math.Min(ratio, Math.Min(ArrowRoom(source), ArrowRoom(target)));

            double FaceGap(Rect box) => Math.Max(Math.Max(box.Left - tip.X, tip.X - box.Right),
                Math.Max(box.Top - tip.Y, tip.Y - box.Bottom));

            double ArrowRoom(Rect box) => Math.Max(
                Math.Max(Fit(box.Left - tip.X, along.X + Math.Abs(across.X)), Fit(tip.X - box.Right, -along.X + Math.Abs(across.X))),
                Math.Max(Fit(box.Top - tip.Y, along.Y + Math.Abs(across.Y)), Fit(tip.Y - box.Bottom, -along.Y + Math.Abs(across.Y))));

            double Fit(double gap, double projection) => gap <= padding ? 0 : projection <= 0 ? 1 : (gap - padding) / projection;
        }
        // The routing-budget fallback can cut across cards. Fit the endpoint within a
        // conservative clear radius around its port, even when the rest of the stem takes a shortcut.
        var reach = new Vector(lead + size * ratio, width * ratio).Length;
        var fit = reach > 0 ? Math.Min(1, markerRoom / reach) : 1;
        ratio *= fit;
        lead *= fit;
        if (kind != EdgeEnd.Arrow)
        {
            var stub = (Line)shapes[2];
            stub.Visibility = lead > .01 ? Visibility.Visible : Visibility.Collapsed;
            if (lead > .01)
            {
                stub.X1 = tip.X;
                stub.Y1 = tip.Y;
                tip += inward * lead;
                stub.X2 = tip.X;
                stub.Y2 = tip.Y;
            }
        }
        var join = tip + inward * (size * ratio);
        var halfWidth = normal * (width * ratio);
        marker.Visibility = Visibility.Visible;
        switch (kind)
        {
            case EdgeEnd.Triangle:
                route[^1] = join;
                ((Polygon)marker).Points = [join + halfWidth, tip, join - halfWidth];
                break;
            case EdgeEnd.Circle:
                route[0] = join;
                var radius = 8 * ratio;
                ((Path)marker).Data = new EllipseGeometry(tip + inward * radius, radius, radius);
                break;
            case EdgeEnd.Diamond:
                route[0] = join;
                var center = tip + inward * (size * ratio / 2);
                ((Polygon)marker).Points = [tip, center + halfWidth, join, center - halfWidth];
                break;
            default:
                ((Polyline)marker).Points = [join + halfWidth, tip, join - halfWidth];
                break;
        }
        stem.Points = new(route);
        stem.Visibility = Visibility.Visible;
    }

    private static (double Scale, double Lead) MarkerClearance(EdgeEnd kind, Rect card, Point port, Vector inward, double length, double size)
    {
        var bestScale = 0.0;
        var bestLead = 0.0;
        Consider(port.X - card.Right, inward.X);
        Consider(card.Left - port.X, -inward.X);
        Consider(port.Y - card.Bottom, inward.Y);
        Consider(card.Top - port.Y, -inward.Y);
        return bestScale > 0 ? (bestScale, bestLead) : (Math.Min(1, length / size), 0);

        void Consider(double clearance, double perpendicular)
        {
            if (clearance < 0 || perpendicular < 0) return;
            // Project the marker's widest point onto the outward normal of this card face.
            // Leave room for the selected stroke, without bending the connector away from its route.
            clearance = Math.Max(0, clearance - 1.25);
            var sideways = Math.Sqrt(Math.Max(0, 1 - perpendicular * perpendicular));
            var overhang = kind switch
            {
                EdgeEnd.Circle => 8 * (1 - perpendicular),
                EdgeEnd.Diamond => WhiteboardEdgeRoute.DiamondHalfWidth * sideways - size / 2 * perpendicular,
                _ => 8 * sideways - 16 * perpendicular,
            };
            var scale = Math.Min(1, length / size);
            if (overhang > 0) scale = Math.Min(scale, (clearance + perpendicular * length) / (overhang + perpendicular * size));
            var lead = perpendicular > 0 ? Math.Max(0, (scale * overhang - clearance) / perpendicular) : 0;
            if (scale > bestScale || scale == bestScale && lead < bestLead) (bestScale, bestLead) = (scale, lead);
        }
    }

    private void Select(string? id)
    {
        var changed = selection != id;
        if (changed)
        {
            reloadNavigationState = null;
            CancelSource();
        }
        selection = id;
        if (changed && sceneEdges.Length > 96 && settling is null) RedrawMovedBoard();
        else UpdateSelection();
    }

    private void UpdateSelection()
    {
        var graph = Graph!;
        var related = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (from, to, _, _, shapes) in lines)
        {
            var hot = selection == from || selection == to;
            if (hot) { related.Add(from); related.Add(to); }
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

        if (scope == indexingProject || scope == failedProject)
        {
            ShowStatus(scope == failedProject ? "Couldn’t list source files. Go up and reopen the project, or try Refresh." : "Finding project source files…");
            return;
        }
        if (graph.Nodes[scope].Kind == MapKind.File && symbolNotice is not null)
        {
            ShowStatus(symbolNotice);
            return;
        }
        var notice = scope == WhiteboardGraph.Root ? overview?.Graph.Notice : graph.Notice;
        var empty = cards.Count == 0 && graph.Nodes[scope].Kind == MapKind.Project
            ? "No source files found in this project." : cards.Count == 0 && graph.Nodes[scope].Kind == MapKind.File
            ? "The language server returned no symbols for this file." : null;
        ShowStatus(empty is not null && notice is not null ? $"{empty} {notice}" : empty ?? notice);
    }

    private void PopulateCardMenu(ContextMenu menu, Button card, MapNode node)
    {
        menu.Items.Clear();
        bool IsCurrentCard() => cards.TryGetValue(node.Id, out var current) && ReferenceEquals(current.Card, card);
        if (Graph is not { } graph || !IsCurrentCard()) return;

        if (CanLookInside(node.Id))
            AddMenuAction(menu, "Look inside", "Open " + node.Name, () => { if (IsCurrentCard()) Open(node.Id); });
        if (node.Source is { } source && SourceRequested is not null)
            AddOpenSourceItem(menu, source, IsCurrentCard);
        var links = sceneEdges.Where(edge => edge.From == node.Id || edge.To == node.Id).Take(31).ToArray();
        if (links.Length == 0) return;
        var connections = new MenuItem { Header = "Connections" };
        menu.Items.Add(connections);
        foreach (var edge in links.Take(30))
        {
            var outgoing = edge.From == node.Id;
            var target = graph.Nodes[outgoing ? edge.To : edge.From];
            var relation = edge.Count == 1 ? edge.Verb : edge.Verb == "Calls"
                ? $"Calls · {edge.Count} call sites" : $"{edge.Verb} · {edge.Count} relationships";
            // Keep underscores in filenames and symbols literal instead of treating them as access keys.
            AddMenuAction(connections, new TextBlock { Text = $"{(outgoing ? "→" : "←")} {target.Name} — {relation}" },
                $"{relation} · {target.Detail}", () => { if (IsCurrentCard()) Follow(target); });
        }
        if (links.Length > 30) connections.Items.Add(new MenuItem { Header = "More connections on the canvas", IsEnabled = false });
    }

    private void AddOpenSourceItem(ContextMenu menu, MapSource source, Func<bool> isCurrent) =>
        AddMenuAction(menu, "Open source", "Open source: " + System.IO.Path.GetFileName(source.Path),
            () => { if (isCurrent()) OpenSource(source); });

    private static void AddMenuAction(ItemsControl parent, object header, string name, Action action)
    {
        var item = new MenuItem { Header = header };
        AutomationProperties.SetName(item, name);
        item.Click += (_, _) => action();
        parent.Items.Add(item);
    }

    private void Follow(MapNode target)
    {
        if (!cards.TryGetValue(target.Id, out var card)) return;
        BeginNavigation();
        Select(target.Id);
        Reveal(card.Box, readable: true);
        card.Card.Focus();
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
        if (CanLookInside(id))
        {
            BeginNavigation();
            if (Graph!.Nodes[id].Kind == MapKind.Project) BeginSourceIndex(id);
            selection = id;
            trail = trail.Push(CaptureScene());
            scope = id;
            selection = null;
            Render();
            if (Graph.Nodes[id].Kind == MapKind.File) RefreshFileSymbols();
            canvas.Focus();
        }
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

    internal event Action? Navigating;

    private void BeginNavigation()
    {
        Navigating?.Invoke();
        reloadNavigationState = null;
        pendingNavigationState = null;
        CancelSource();
        CancelSymbols();
    }

    private void CancelSymbols()
    {
        symbolRequest?.Cancel();
        symbolRequest = null;
        symbolNotice = null;
    }

    internal async void RefreshFileSymbols(string? changedPath = null)
    {
        if (Graph is not { } graph || CaptureNavigationState() is not { } initial || FindFileScene(graph, initial) is not { } file ||
            file.Source is not { } source || (changedPath is not null && changedPath != source.Path) || DocumentSymbols is null) return;
        CancelSymbols();
        using var request = new CancellationTokenSource();
        symbolRequest = request;
        symbolNotice = "Loading symbols from the language server…";
        if (scope == file.Id)
        {
            var visible = CaptureScene();
            ShowStatus(symbolNotice);
            UpdateLayout();
            SetZoom(visible.Zoom, visible.X, visible.Y);
        }
        try
        {
            var result = await QuerySymbolGraphAsync(graph, file, request.Token);
            if (symbolRequest != request || Graph != graph || CaptureNavigationState() is not { } state) return;
            pendingNavigationState = null;
            symbolNotice = result is null ? NoSymbolsNotice : null;
            if (result is not null) SetGraph(result, file.Id);
            ApplyNavigationState(state, focus: false);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            if (symbolRequest == request) symbolRequest = null;
        }
    }

    private async Task<WhiteboardGraph?> QuerySymbolGraphAsync(WhiteboardGraph graph, MapNode file, CancellationToken token)
    {
        if (file.Source is not { } source || DocumentSymbols is not { } query) return null;
        (LspDocumentSymbol[] Symbols, string? LiveText)? result;
        try { result = await query(source.Path, token); }
        catch (Exception error) when (MainWindow.IsFileError(error) || error is InvalidOperationException or TimeoutException)
        {
            Debug.WriteLine(error);
            return null;
        }
        token.ThrowIfCancellationRequested();
        if (result is not { } symbols) return null;

        // Keep only one document's live symbols in the active graph. The recent-project
        // cache and navigation history carry no live document text or symbol subtrees.
        var nodes = graph.Nodes.Values.Where(node => !node.Id.Contains('\0')).ToDictionary(node => node.Id, StringComparer.Ordinal);
        AddSymbols(file.Id, symbols.Symbols);
        return graph with { Nodes = nodes };

        void AddSymbols(string parent, IReadOnlyList<LspDocumentSymbol> entries)
        {
            var occurrences = new Dictionary<(int Kind, string Name, string Detail), int>();
            foreach (var item in entries)
            {
                if (item.Line == int.MaxValue || item.Character == int.MaxValue) continue;
                var detail = item.Detail ?? "";
                var key = (item.Kind, item.Name, detail);
                var occurrence = occurrences.GetValueOrDefault(key);
                occurrences[key] = occurrence + 1;
                // Position and server order can change when unrelated declarations are edited.
                var id = $"{parent}\0{item.Kind}:{item.Name.Length}:{item.Name}{detail.Length}:{detail}:{occurrence}";
                var kind = item.Kind is 6 or 9 or 12 ? MapKind.Function : MapKind.Type;
                nodes.Add(id, new(id, parent, item.Name, kind, detail,
                    new(source.Path, item.Line + 1, item.Character + 1, symbols.LiveText)));
                AddSymbols(id, item.Children);
            }
        }
    }

    private void JumpBack(int keep)
    {
        if (trail.IsEmpty) return;
        BeginNavigation();
        for (var remaining = trail.Count() - 1; remaining > keep; remaining--) trail = trail.Pop();
        var parent = trail.Peek();
        trail = trail.Pop();
        ShowScene(parent);
    }

    private void Up()
    {
        if (!trail.IsEmpty) JumpBack(trail.Count() - 1);
    }

    private void ShowScene(Scene scene, bool focus = true, string? notice = null)
    {
        EndPan();
        scope = scene.Scope;
        selection = scene.Selected is { } selected && Graph?.Nodes.TryGetValue(selected, out var node) == true &&
            node.Parent == scope ? selected : null;
        Render();
        if (notice is not null) ShowStatus(notice);
        // Let the breadcrumb and status resize the canvas before restoring the saved camera.
        UpdateLayout();
        SetZoom(scene.Zoom, scene.X, scene.Y);
        if (focus && IsVisible)
        {
            if (selection is { } previousId && cards.TryGetValue(previousId, out var card)) card.Card.Focus();
            else canvas.Focus();
        }
    }

    private void Fit()
    {
        if (Graph is null || movingCard || canvas.ActualWidth <= 0 || canvas.ActualHeight <= 0) return;
        var bounds = SceneBounds();
        var maxFit = scope == WhiteboardGraph.Root && cards.Count > 1 ? 3.8 : 1.15;
        fitScale = Math.Min(Math.Min(canvas.ActualWidth / bounds.Width, canvas.ActualHeight / bounds.Height), maxFit);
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

    internal readonly record struct Scene(string Scope, string? Selected, double Zoom, double X, double Y);
    internal sealed record NavigationState(int ScanRevision, Scene Scene, ImmutableStack<Scene> Trail);

    private Scene CaptureScene() => new(scope, selection, scale.ScaleX, translation.X, translation.Y);
    internal NavigationState? CaptureNavigationState() => reloadNavigationState ?? pendingNavigationState ??
        (Graph is null ? null : new(scanRevision, CaptureScene(), trail));

    internal bool CanRestoreNavigationState(NavigationState state) =>
        (Graph is not null || suspendedForReload || reloadNavigationState is not null) && scanRevision == state.ScanRevision;

    private static Scene FindProjectScene(WhiteboardGraph graph, NavigationState state) =>
        state.Trail.Prepend(state.Scene).FirstOrDefault(scene =>
            graph.Nodes.TryGetValue(scene.Scope, out var node) && node.Kind == MapKind.Project);

    private static MapNode? FindFileScene(WhiteboardGraph graph, NavigationState state) =>
        state.Trail.Prepend(state.Scene).Select(scene => graph.Nodes.GetValueOrDefault(scene.Scope))
            .FirstOrDefault(node => node?.Kind == MapKind.File);

    internal void RestoreNavigationState(NavigationState state)
    {
        if (Graph is null && (suspendedForReload || reloadNavigationState is not null))
        {
            // History is still usable while waiting, but only the latest destination is replayed.
            reloadNavigationState = state;
            return;
        }
        CancelSource();
        CancelSymbols();
        pendingNavigationState = null;
        // The active graph only has source for one project. Reuse its cached graph or replay
        // the desired scene when the existing indexer finishes, without retaining graphs in history.
        var project = overview is null ? default : FindProjectScene(overview.Graph, state);
        if (project.Scope is not null && (scope != state.Scene.Scope || indexingProject == project.Scope))
        {
            BeginSourceIndex(project.Scope);
            if (indexingProject == project.Scope)
            {
                pendingNavigationState = state;
                trail = ImmutableStack<Scene>.Empty;
                foreach (var parent in state.Trail.Reverse().TakeWhile(parent => parent.Scope != project.Scope)) trail = trail.Push(parent);
                ShowScene(project with { Selected = null });
                return;
            }
        }
        RestoreIndexedScene(state, focus: true);
    }

    private void RestoreIndexedScene(NavigationState state, bool focus)
    {
        if (Graph is { } graph && DocumentSymbols is not null && FindFileScene(graph, state) is { Source: not null } file &&
            file.Id != projectedSymbolFile)
        {
            // Show a valid breadcrumb while awaiting the query, without shortening the
            // history entry. A fresh navigation cancels the pending restore.
            var fileState = state;
            while (fileState.Scene.Scope != file.Id)
                fileState = fileState with { Scene = fileState.Trail.Peek(), Trail = fileState.Trail.Pop() };
            ApplyNavigationState(fileState, focus);
            pendingNavigationState = state;
            RefreshFileSymbols();
            return;
        }
        ApplyNavigationState(state, focus);
    }

    private void ApplyNavigationState(NavigationState state, bool focus)
    {
        if (Graph is not { } graph) return;
        var scene = state.Scene;
        trail = state.Trail;
        // The source may have changed since this scene was visited. Fall back to the nearest
        // surviving breadcrumb and explain the fallback rather than showing an empty scene.
        while (!graph.Nodes.ContainsKey(scene.Scope) && !trail.IsEmpty)
        {
            scene = trail.Peek();
            trail = trail.Pop();
        }
        ShowScene(scene, focus, scene.Scope == state.Scene.Scope ? null :
            "The previous Whiteboard view is no longer available. Showing its parent instead.");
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
        panning = false;
        canvas.Focus();
        canvas.CaptureMouse();
        e.Handled = true;
    }
    private void Pan(object sender, MouseEventArgs e)
    {
        if (dragStart is not { } start) return;
        var delta = e.GetPosition(canvas) - start;
        if (!panning && !ExceedsDragThreshold(delta)) return;
        panning = true;
        translation.X = dragOrigin.X + delta.X;
        translation.Y = dragOrigin.Y + delta.Y;
    }

    private void CompleteBackgroundPress(object sender, MouseButtonEventArgs e)
    {
        var release = e.GetPosition(canvas);
        var clicked = dragStart is { } start && !panning && !ExceedsDragThreshold(release - start) && CanDropAt(release);
        EndPan();
        if (clicked && selection is not null) Select(null);
    }

    private static bool ExceedsDragThreshold(Vector delta) =>
        Math.Abs(delta.X) >= SystemParameters.MinimumHorizontalDragDistance || Math.Abs(delta.Y) >= SystemParameters.MinimumVerticalDragDistance;

    private void EndPan()
    {
        dragStart = null;
        if (Mouse.Captured == canvas) canvas.ReleaseMouseCapture();
    }

    private Rect SceneBounds()
    {
        var bounds = connectorBounds;
        foreach (var (_, box) in cards.Values) bounds.Union(box);
        if (bounds.IsEmpty) return new(0, 0, 1, 1);
        bounds.Inflate(MapPadding, MapPadding);
        return bounds;
    }

    private bool IsPinned(string id) => savedLayouts.TryGetValue(scope, out var saved) && saved.GetValueOrDefault(id).Pinned;

    private void MoveCardWithPointer(object sender, MouseEventArgs e)
    {
        if (cardDrag is not { } drag) return;
        if (e.LeftButton != MouseButtonState.Pressed) { EndCardDrag(); return; }
        var delta = e.GetPosition(canvas) - drag.Pointer;
        if (!movingCard)
        {
            if (!ExceedsDragThreshold(delta)) return;
            movingCard = canvas.CaptureMouse();
            if (!movingCard) { cardDrag = null; return; }
            FinishSettling();
            Select(drag.Id);
            Panel.SetZIndex(cards[drag.Id].Card, 3);
        }
        PreviewCard(drag.Id, drag.Position + delta / scale.ScaleX);
        e.Handled = true;
    }

    private void PreviewCard(string id, Point point)
    {
        SetCardVisual(cards[id].Card, point);
        DrawMovingEdges((id, point));
    }

    internal bool MoveCard(string id, Point point)
    {
        if (Graph is not { } graph || !cards.TryGetValue(id, out var card) || !double.IsFinite(point.X) || !double.IsFinite(point.Y)) return false;
        FinishSettling();
        var drop = new Rect(point, card.Box.Size);
        if (drop == card.Box) return false;
        var displaced = WhiteboardLayout.MakeRoom(placements, id, drop, DropGap);
        if (!savedLayouts.TryGetValue(scope, out var saved))
            savedLayouts[scope] = saved = new(StringComparer.Ordinal);
        foreach (var (other, rect) in displaced)
        {
            if (cards.ContainsKey(other)) settlingOffsets.Add(other, placements[other].TopLeft - rect.TopLeft);
            Place(other, rect, IsPinned(other));
        }
        Place(id, drop, pinned: true);
        var node = graph.Nodes[id];
        if (node.Kind == MapKind.Project) SetProjectCardDetails(card.Card, node);
        else pinLabels[id].Text = Kind(node).ToUpperInvariant() + " · PINNED";
        resetLayout.IsEnabled = true;
        if (settlingOffsets.Count != 0 && SystemParameters.ClientAreaAnimation) AnimateSettle((id, point));
        else { settlingOffsets.Clear(); RedrawMovedBoard(); }
        return true;

        void Place(string key, Rect rect, bool pinned)
        {
            saved[key] = (rect.TopLeft, pinned);
            placements[key] = rect;
            if (!cards.TryGetValue(key, out var existing)) return;
            cards[key] = (existing.Card, rect);
            SetCardVisual(existing.Card, rect.TopLeft);
        }
    }

    private static void SetCardVisual(Button card, Point point)
    {
        Canvas.SetLeft(card, point.X);
        Canvas.SetTop(card, point.Y);
    }

    private void AnimateSettle((string Id, Point Point) dropped)
    {
        const double durationMs = 185;
        settlingCard = cards[dropped.Id].Card;
        Panel.SetZIndex(settlingCard, 3);
        foreach (var id in settlingOffsets.Keys) cards[id].Card.RenderTransform = new TranslateTransform();
        var watch = Stopwatch.StartNew();
        settling = new DispatcherTimer(DispatcherPriority.Render, Dispatcher) { Interval = TimeSpan.FromMilliseconds(16) };
        settling.Tick += (_, _) =>
        {
            // Leave a pressed card under the pointer. A click resumes settling; a
            // drag takes over from the exact displayed origin recorded on press.
            if (cardDrag is { } press && settlingOffsets.ContainsKey(press.Id))
            {
                watch.Stop();
                return;
            }
            watch.Start();
            var fraction = watch.Elapsed.TotalMilliseconds / durationMs;
            if (fraction >= 1) FinishSettling();
            else Frame(1 - Math.Pow(1 - fraction, 3));
        };
        Frame(0);
        settling.Start();

        void Frame(double progress)
        {
            foreach (var (id, offset) in settlingOffsets)
            {
                var transform = (TranslateTransform)cards[id].Card.RenderTransform;
                transform.X = offset.X * (1 - progress);
                transform.Y = offset.Y * (1 - progress);
            }
            DrawMovingEdges(dropped);
        }
    }

    private void FinishSettling(bool redraw = true)
    {
        if (settling is null) return;
        settling.Stop();
        settling = null;
        Panel.SetZIndex(settlingCard!, 2);
        settlingCard = null;
        foreach (var id in settlingOffsets.Keys) cards[id].Card.ClearValue(RenderTransformProperty);
        settlingOffsets.Clear();
        if (redraw) RedrawMovedBoard();
    }

    private bool EndCardDrag(bool redraw = true)
    {
        var wasMoving = movingCard;
        if (wasMoving && cardDrag is { } drag && cards.TryGetValue(drag.Id, out var card))
        {
            SetCardVisual(card.Card, card.Box.TopLeft);
            Panel.SetZIndex(card.Card, 2);
        }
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
        var release = e.GetPosition(canvas);
        if (EndCardDrag(redraw: false))
        {
            if (press is not { } drag || !CanDropAt(release) ||
                !MoveCard(drag.Id, drag.Position + (release - drag.Pointer) / scale.ScaleX)) RedrawMovedBoard();
            e.Handled = true;
            return;
        }
        if (press is not { } candidate || !cards.TryGetValue(candidate.Id, out var card) ||
            !new Rect(card.Card.RenderSize).Contains(e.GetPosition(card.Card))) return;
        if (!secondCardClick) { completedCardClick = candidate.Id; return; }
        // Let Button finish its normal mouse-up and release capture before replacing the scene.
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (cards.TryGetValue(candidate.Id, out var current) && ReferenceEquals(current.Card, card.Card)) Open(candidate.Id);
        }, DispatcherPriority.Input);
    }

    internal bool CanDropAt(Point point) => new Rect(canvas.RenderSize).Contains(point);

    private void RedrawMovedBoard()
    {
        if (Graph is null) return;
        foreach (var (_, _, _, _, shapes) in lines)
            foreach (var shape in shapes) world.Children.Remove(shape);
        lines.Clear();
        DrawEdges();
        UpdateSelection();
    }

    private void DrawMovingEdges((string Id, Point Point)? preview = null)
    {
        foreach (var (from, to, end, reciprocal, shapes) in lines)
        {
            if (from != preview?.Id && to != preview?.Id && !settlingOffsets.ContainsKey(from) && !settlingOffsets.ContainsKey(to)) continue;
            var source = DisplayedBox(from);
            if (from == to)
            {
                var offset = Center(source) - loopCenters[from];
                if (shapes[0].RenderTransform is not TranslateTransform transform)
                {
                    transform = new TranslateTransform();
                    foreach (var shape in shapes) shape.RenderTransform = transform;
                }
                transform.X = offset.X;
                transform.Y = offset.Y;
                continue;
            }
            var target = DisplayedBox(to);
            // Keep motion cheap: clip a straight connector without rerouting around other cards.
            if (!source.IntersectsWith(target))
            {
                var points = WhiteboardEdgeRoute.Direct(source, target, reciprocal);
                if (Vector.Multiply(points[1] - points[0], Center(target) - Center(source)) > 0)
                {
                    SetEdgeGeometry(end, shapes, points, source, target, double.PositiveInfinity, moving: true);
                    continue;
                }
            }
            foreach (var shape in shapes) shape.Visibility = Visibility.Collapsed;
        }

        static Point Center(Rect box) => box.TopLeft + new Vector(box.Width / 2, box.Height / 2);

        Rect DisplayedBox(string id)
        {
            var card = cards[id];
            var origin = preview is { } moving && moving.Id == id ? moving.Point : card.Card.RenderTransform.Transform(card.Box.TopLeft);
            return new(origin, card.Box.Size);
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
        if (e.Key == Key.Escape && movingCard) EndCardDrag();
        else if (e.Key == Key.F5) BeginScan();
        else if (e.Key == Key.Escape && !trail.IsEmpty) Up();
        else if (e.Key is Key.Add or Key.OemPlus) Zoom(1.24, ZoomAnchor());
        else if (e.Key is Key.Subtract or Key.OemMinus) Zoom(.81, ZoomAnchor());
        else if (e.Key is Key.D0 or Key.NumPad0) Fit();
        else if (e.Key == Key.Enter && cards.FirstOrDefault(p => p.Value.Card.IsKeyboardFocusWithin).Key is { } node) Open(node);
        else return;
        e.Handled = true;
    }

    private static string Kind(MapNode node) => node.Kind.ToString();

    private static Button Tool(Panel parent, string text, string help, Action action)
    {
        var button = new Button { Content = text, ToolTip = help, Margin = new(2), Padding = new(7, 3, 7, 3), MaxWidth = 210 };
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
