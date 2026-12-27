using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Builder.Extensions.Lsp;
using Builder.Windows;
using Builder.Windows.Extensions;

internal static class WhiteboardChecks
{
    internal static void CheckLanguageServerApproval(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "Whiteboard approval fixture")).FullName;
        File.WriteAllText(Path.Combine(folder, "Sample.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"/>");
        File.WriteAllText(Path.Combine(folder, "Sample.cs"), "class Sample { }");
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            try
            {
                var window = new MainWindow(Path.Combine(root, "whiteboard-approval-settings")) { ConfirmAlwaysEnabledCSharp = () => true };
                try
                {
                    var open = typeof(MainWindow).GetMethod("OpenFolderAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    var opening = (Task)open.Invoke(window, [folder, true, null])!;
                    PumpUntil(() => opening.IsCompleted, "unapproved workspace opens");
                    opening.GetAwaiter().GetResult();
                    var item = (MenuItem)window.FindName("ProjectWhiteboardItem");
                    item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
                    var tabs = (TabControl)window.FindName("DocumentTabs");
                    var board = (ProjectWhiteboardView)((TabItem)tabs.SelectedItem).Content;
                    board.Measure(new(900, 650));
                    board.Arrange(new(0, 0, 900, 650));
                    board.UpdateLayout();
                    PumpUntil(() => board.Graph is not null || Descendants(board).OfType<TextBlock>()
                        .Any(t => t.Text.Contains("approve C#/.NET", StringComparison.Ordinal)), "approval guidance or an unexpected graph");
                    Require(board.Graph is null, "Whiteboard must not expose project or file cards without an approved server");
                    Require(Descendants(board).OfType<TextBlock>().Any(t => t.Text.Contains("approve C#/.NET", StringComparison.Ordinal)),
                        "Whiteboard directs the user to approve C#/.NET");
                    var mode = (ComboBox)window.FindName("CSharpExtensionMode");
                    mode.SelectedIndex = 2;
                    PumpUntil(() => Descendants(board).OfType<TextBlock>().Any(t => t.Text.Contains("Set up C#/.NET", StringComparison.Ordinal)),
                        "Whiteboard explains missing setup after approval changes");
                    Require(board.Graph is null, "Whiteboard must not expose cards when Roslyn is missing");
                }
                finally { window.Close(); }
            }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
        Console.WriteLine("PASS Whiteboard hides all cards and shows guidance before C# approval and setup");
    }

    internal static void CheckRendering(string root)
    {
        CheckLayoutGeometry();
        var workspace = Directory.CreateDirectory(Path.Combine(root, "Map"));
        void Write(string path, string text)
        {
            var file = Path.Combine(workspace.FullName, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
        }
        Write("App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework></PropertyGroup>
            <ItemGroup><ProjectReference Include="../Lib/Lib.csproj"/><PackageReference Include="Example.Package" Version="1.2.3"/></ItemGroup>
            <Import Project="not-present.targets"/><Target Name="ShouldNotRun" BeforeTargets="Build"><Error Text="Do not evaluate or build this project"/></Target></Project>
            """);
        Write("Lib/Lib.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"/>");
        Write("Empty/Empty.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>");
        Write("Not.Tests/Not.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><IsTestProject>false</IsTestProject></PropertyGroup></Project>");
        Write("Tools.Tests/Tools.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"/>");
        Write("App/Entry.cs", "// This comment keeps the declaration at a nonzero offset.\nclass Entry { void Run() { } }");
        Write("App/Parts/Feature.cs", "partial class Feature { }");
        Write("App/Other/Feature.cs", "partial class Feature { }");
        Write("App/NoTypes.cs", "// No declarations");
        Write("App/bin/NotSource.cs", "class MustNotAppear { }");
        const string externalText = "// External declaration follows.\nclass External { }";
        Write("Lib/External.cs", externalText);
        Write("App/NestedProject/NestedProject.csproj", "<Project />");
        Write("App/NestedProject/OwnedByNested.cs", "class OwnedByNested { }");
        Write("App/BrokenNested/BrokenNested.csproj", "<Project>");
        Write("App/BrokenNested/OwnedByBroken.cs", "class OwnedByBroken { }");
        var entryPath = Path.Combine(workspace.FullName, "App", "Entry.cs");
        var symbolQueries = new List<string>();
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            try
            {
                var window = new MainWindow(Path.Combine(root, "map-settings"));
                try
                {
                    var item = window.FindName("ProjectWhiteboardItem") as MenuItem;
                    Require(item is not null, "View exposes Project Whiteboard");
                    using var lockedSource = File.Open(entryPath, FileMode.Open, FileAccess.Read, FileShare.None);
                    item!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
                    var tabs = (TabControl)window.FindName("DocumentTabs");
                    PumpUntil(() => tabs.SelectedItem is TabItem { Header: "Project Whiteboard" }, "whiteboard tab opens");
                    var board = (ProjectWhiteboardView)((TabItem)tabs.SelectedItem).Content;
                    // Mount the real view in the shell, but supply readiness and symbols here, not by
                    // approving a workspace or launching a server. The approval and live fixtures cover that wiring.
                    board.DocumentSymbols = (path, token) =>
                    {
                        token.ThrowIfCancellationRequested();
                        symbolQueries.Add(path);
                        LspDocumentSymbol[] symbols = Path.GetFileName(path) switch
                        {
                            "Entry.cs" => [new("Entry", null, 5, 1, 6, [new("Run()", null, 6, 1, 19, [])])],
                            "External.cs" => [new("External", null, 5, 1, 6, [])],
                            _ => [],
                        };
                        return Task.FromResult<(LspDocumentSymbol[], string?)?>((symbols, null));
                    };
                    board.SetFolder(workspace.FullName, MsBuildLocalFile.DirectoryIdentity(workspace.FullName), blocked: null);
                    double layoutWidth = 625;
                    var shell = (FrameworkElement)window.Content;
                    void LayoutShell(double width)
                    {
                        shell.Measure(new(width, 650));
                        shell.Arrange(new(0, 0, width, 650));
                        shell.UpdateLayout();
                    }
                    Matrix Camera() => Descendants(board).OfType<Canvas>().Single(c => c.RenderTransform is TransformGroup).RenderTransform.Value;
                    PumpUntil(() => board.Graph is not null, "whiteboard discovers project manifests");
                    CheckTabStrip(1100, sameRow: true);
                    CheckTabStrip(600, sameRow: false);
                    var columns = ((Grid)VisualTreeHelper.GetParent(tabs)).ColumnDefinitions;
                    var explorerWidth = columns[0].Width;
                    columns[0].Width = new(890);
                    CheckTabStrip(1135, sameRow: false);
                    var narrowTab = (TabItem)tabs.SelectedItem;
                    var tabScroller = Descendants(tabs).OfType<ScrollViewer>().Single(s => Descendants(s).Contains(narrowTab));
                    var close = Descendants(narrowTab).OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Close Project Whiteboard");
                    var closeAt = close.TranslatePoint(new(close.ActualWidth, close.ActualHeight / 2), tabScroller);
                    Require(tabScroller.ViewportWidth >= 140 && closeAt.X <= tabScroller.ViewportWidth && closeAt.X > close.ActualWidth,
                        $"the selected tab and its close button remain reachable with Explorer widened (viewport: {tabScroller.ViewportWidth})");
                    columns[0].Width = explorerWidth;

                    void CheckTabStrip(double width, bool sameRow)
                    {
                        LayoutShell(width);
                        var zoom = Descendants(tabs).OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Zoom in");
                        var up = Descendants(tabs).OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Return to the previous view");
                        var header = (TabItem)tabs.SelectedItem;
                        var actions = Descendants(board.TabActions).OfType<Button>().Where(b => b.Visibility == Visibility.Visible).ToArray();
                        var toolbarRight = actions.Max(b => b.TranslatePoint(new(b.ActualWidth, 0), tabs).X);
                        var toolbarBottom = actions.Max(b => b.TranslatePoint(new(0, b.ActualHeight), tabs).Y);
                        var tabCenter = header.TranslatePoint(new(0, header.ActualHeight / 2), tabs);
                        var zoomCenter = zoom.TranslatePoint(new(0, zoom.ActualHeight / 2), tabs);
                        var canvas = Descendants(board).OfType<Canvas>().Single(c => c.ClipToBounds);
                        var upLeft = up.TranslatePoint(default, tabs).X;
                        Require(!Descendants(board).Contains(zoom) && upLeft >= 0 && toolbarRight <= tabs.ActualWidth && tabs.ActualWidth - toolbarRight < 8 &&
                            toolbarBottom <= board.TranslatePoint(default, tabs).Y &&
                            (sameRow ? Math.Abs(zoomCenter.Y - tabCenter.Y) < 4 && upLeft > tabCenter.X + 30
                                     : zoomCenter.Y > header.TranslatePoint(new(0, header.ActualHeight), tabs).Y && zoomCenter.Y < board.TranslatePoint(default, tabs).Y),
                            $"Whiteboard actions stay right-aligned inside the tab strip ({width}: header center {tabCenter}, zoom center {zoomCenter}, actions right {toolbarRight}, strip width {tabs.ActualWidth})");
                        Require(Math.Abs(canvas.TranslatePoint(new(0, canvas.ActualHeight), board).Y - board.ActualHeight) < 1 &&
                            !Descendants(board).OfType<TextBox>().Any() &&
                            !Descendants(board).OfType<TextBlock>().Any(t => t.Text.Contains("Drag cards to pin", StringComparison.Ordinal)),
                            "the canvas extends to the bottom with no filter or instructional footer");
                        Require(Math.Abs(canvas.TranslatePoint(new(canvas.ActualWidth, 0), board).X - board.ActualWidth) < 1 &&
                            !Descendants(board).OfType<TextBlock>().Any(t => t.Text is "SELECTION" or "CURRENT VIEW") &&
                            !Descendants(board.TabActions).OfType<Button>().Any(b => AutomationProperties.GetName(b) == "Toggle selection details"),
                            "the canvas fills the document width without a Selection panel or toggle");
                    }
                    var overview = board.Graph!;
                    var appOverview = overview.Children(WhiteboardGraph.Root).Single(n => n.Name == "App");
                    var libOverview = overview.Children(WhiteboardGraph.Root).Single(n => n.Name == "Lib");
                    Require(overview.Nodes.Values.All(n => n.Kind is MapKind.Workspace or MapKind.Project) &&
                        overview.Edges.SequenceEqual([new MapEdge(appOverview.Id, libOverview.Id, "References")]),
                        "the first Whiteboard view publishes only projects and declared references without reading source");
                    Require(Find("Lib, Project").IsEnabled, "the project cards are usable while source is locked");
                    var regularIcon = CheckProjectCard("App", "C# project");
                    var testIcon = CheckProjectCard("Empty", "C# test project");
                    Require(!ReferenceEquals(regularIcon, testIcon), "regular and test project icons have distinct artwork");
                    Require(ReferenceEquals(testIcon, CheckProjectCard("Tools.Tests", "C# test project")) &&
                        ReferenceEquals(regularIcon, CheckProjectCard("Not.Tests", "C# project")),
                        "a .Tests suffix is a fallback only when the manifest does not explicitly opt out");

                    ImageSource CheckProjectCard(string name, string type)
                    {
                        var card = Find(name + ", Project");
                        Require(card.Content is Panel content && content.Children.OfType<TextBlock>().Select(t => t.Text).SequenceEqual([name]),
                            "overview project cards show only the project name as text");
                        Require(AutomationProperties.GetHelpText(card).Contains(type, StringComparison.Ordinal), "the project type is announced without an on-card label");
                        return ((Panel)card.Content).Children.OfType<Image>().Single().Source;
                    }
                    Require(symbolQueries.Count == 0 && overview.LockedPaths.Count == 0,
                        "overview neither requests symbols nor opens the locked source file");
                    Require(overview.Notice?.StartsWith("Partial map", StringComparison.Ordinal) == true &&
                        !overview.Nodes.Values.Any(n => n.Name is "BrokenNested" or "Example.Package"),
                        "malformed manifests are omitted with a coverage notice, and packages are not cards");
                    lockedSource.Dispose();
                    Click("App, Project");
                    CheckOverviewDrag();
                    var background = Descendants(board).OfType<Canvas>().Single(c => c.ClipToBounds);
                    var overviewCamera = Camera();
                    Require(board.CaptureNavigationState()?.Scene.Selected == appOverview.Id &&
                        Find("Empty, Project").Opacity < 1, "selecting a project highlights it and dims unrelated cards");
                    background.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                    { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
                    background.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                    { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
                    Require(board.CaptureNavigationState()?.Scene.Selected is null &&
                        AutomationProperties.GetItemStatus(Find("App, Project")) == "" && Find("Empty, Project").Opacity == 1,
                        "clicking the Whiteboard background clears selection and restores unrelated cards");
                    Require(board.Scope == WhiteboardGraph.Root && Camera() == overviewCamera,
                        "clicking the background leaves the scope and camera unchanged");

                    void CheckOverviewDrag()
                    {
                        var preview = typeof(ProjectWhiteboardView).GetMethod("PreviewCard", BindingFlags.Instance | BindingFlags.NonPublic)!;
                        var redraw = typeof(ProjectWhiteboardView).GetMethod("RedrawMovedBoard", BindingFlags.Instance | BindingFlags.NonPublic)!;
                        var appBox = Bounds("App, Project");
                        var libBox = Bounds("Lib, Project");
                        var polylines = Descendants(board).OfType<System.Windows.Shapes.Polyline>().ToArray();
                        var stem = polylines.Single(line => line.Points.Count == 2);
                        var arrow = polylines.Single(line => line.Points.Count == 3);
                        var highlight = arrow.Stroke;
                        try
                        {
                            var appPreview = new Rect(new Point(libBox.Left - appBox.Width - 80, libBox.Top), appBox.Size);
                            preview.Invoke(board, [appOverview.Id, appPreview.TopLeft]);
                            CheckEdge(appPreview, libBox);
                            preview.Invoke(board, [appOverview.Id, libBox.TopLeft]);
                            Require(stem.Visibility != Visibility.Visible && arrow.Visibility != Visibility.Visible,
                                "overlapping drag endpoints hide the connector rather than drawing through the cards");
                            var closePreview = new Rect(new Point(libBox.Left - appBox.Width - 4, libBox.Top), appBox.Size);
                            preview.Invoke(board, [appOverview.Id, closePreview.TopLeft]);
                            CheckEdge(closePreview, libBox);
                            var obliquePreview = new Rect(libBox.TopLeft - new Vector(180, appBox.Height + 2), appBox.Size);
                            preview.Invoke(board, [appOverview.Id, obliquePreview.TopLeft]);
                            CheckEdge(obliquePreview, libBox, minArrowLength: 0);
                            preview.Invoke(board, [appOverview.Id, appBox.TopLeft]);
                            var libPreview = new Rect(new Point(appBox.Left, appBox.Bottom + 80), libBox.Size);
                            preview.Invoke(board, [libOverview.Id, libPreview.TopLeft]);
                            CheckEdge(appBox, libPreview);
                        }
                        finally
                        {
                            preview.Invoke(board, [appOverview.Id, appBox.TopLeft]);
                            preview.Invoke(board, [libOverview.Id, libBox.TopLeft]);
                            redraw.Invoke(board, null);
                        }

                        void CheckEdge(Rect source, Rect target, double minArrowLength = 1)
                        {
                            Require(stem.Visibility == Visibility.Visible && arrow.Visibility == Visibility.Visible &&
                                PortDistance(stem.Points[0], source) is > 0 and <= 3 && PortDistance(stem.Points[1], target) is > 0 and <= 4 &&
                                !WhiteboardEdgeRoute.Intersects(source, stem.Points[0], stem.Points[1]) &&
                                !WhiteboardEdgeRoute.Intersects(target, stem.Points[0], stem.Points[1]),
                                "the drag preview connects the displayed card edges, not their centers");
                            Require(arrow.Opacity == 1 && ReferenceEquals(arrow.Stroke, highlight) && arrow.Points[1] == stem.Points[1] &&
                                (arrow.Points[0] - arrow.Points[1]).Length > minArrowLength &&
                                Vector.Multiply(arrow.Points[0] - arrow.Points[1], stem.Points[1] - stem.Points[0]) < 0,
                                "the highlighted drag arrow remains visible and points into the target port");
                            Require(arrow.StrokeThickness > 0, "the drag arrow retains a visible stroke");
                            var padding = Math.Max(0, arrow.StrokeThickness / 2 - 1e-8);
                            foreach (var box in new[] { source, target })
                            {
                                var card = box;
                                card.Inflate(padding, padding);
                                Require(!WhiteboardEdgeRoute.Intersects(card, arrow.Points[0], arrow.Points[1]) &&
                                    !WhiteboardEdgeRoute.Intersects(card, arrow.Points[1], arrow.Points[2]),
                                    "both drag arrow wings clear the cards even in a tight diagonal gap");
                            }
                        }
                    }

                    Click("App, Project");
                    Click("Zoom in");
                    var parentCamera = Camera();
                    Click("Open App");
                    Require(board.Scope == appOverview.Id, "drill-down enters the project without waiting for source analysis");
                    Click("Return to the previous view");
                    var rootCard = Find("App, Project");
                    Require(Camera() == parentCamera, "Up restores the zoom and pan after the loading status changes the canvas height");
                    PumpUntil(() => board.Graph!.Children(appOverview.Id).Any(n => n.Name == "Entry.cs"), "drilling in indexes the newly unlocked source");
                    Require(board.Scope == WhiteboardGraph.Root && ReferenceEquals(Find("App, Project"), rootCard) &&
                        overview.Children(appOverview.Id).Count == 0,
                        "a completed source pass does not redraw the returned-to overview or mutate its snapshot");
                    Require(board.Graph!.Children(libOverview.Id).Count == 0 &&
                        !board.Graph.Nodes.Values.Any(n => n.Name is "OtherProjectType" or "OwnedByNested.cs"),
                        "opening App skips source belonging to referenced or nested projects");
                    Require(!board.Graph.Nodes.Values.Any(n => n.Name is "BrokenNested" or "OwnedByBroken.cs"),
                        "an unreadable nested manifest still prevents its source from leaking into the parent project");
                    void Layout() => LayoutShell(layoutWidth);
                    Button Find(string label)
                    {
                        Layout();
                        return Descendants(board).Concat(Descendants(board.TabActions)).OfType<Button>()
                            .Single(b => AutomationProperties.GetName(b) == label);
                    }
                    void Click(string label)
                    {
                        Layout();
                        ClickBoardAction(board, label);
                    }
                    MenuItem[] Actions(string card) => CardActions(Find(card)).ToArray();
                    bool PressMouseButton(UIElement target, MouseButton button)
                    {
                        var press = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, button) { RoutedEvent = Mouse.PreviewMouseDownEvent };
                        target.RaiseEvent(press);
                        return press.Handled;
                    }
                    Rect Bounds(string label)
                    {
                        var card = Find(label);
                        return new(Canvas.GetLeft(card), Canvas.GetTop(card), card.Width, card.Height);
                    }
                    static double PortDistance(Point p, Rect r) => r.Contains(p)
                        ? Math.Min(Math.Min(p.X - r.Left, r.Right - p.X), Math.Min(p.Y - r.Top, r.Bottom - p.Y))
                        : (p - new Point(Math.Clamp(p.X, r.Left, r.Right), Math.Clamp(p.Y, r.Top, r.Bottom))).Length;
                    var appGraph = board.Graph!;
                    var files = appGraph.Children(appOverview.Id);
                    var entry = files.Single(n => n.Name == "Entry.cs");
                    Require(files.All(n => n.Kind == MapKind.File) &&
                        files.Count(n => n.Name == "Feature.cs") == 2 && files.Any(n => n.Name == "NoTypes.cs") &&
                        !files.Any(n => n.Name == "NotSource.cs") && symbolQueries.Count == 0,
                        "project drill-down lists distinct, in-scope source files without symbol requests");
                    var reference = Actions("App, Project").Single(action => AutomationProperties.GetName(action).StartsWith("References · ", StringComparison.Ordinal));
                    reference.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, reference));
                    Require(board.CaptureNavigationState()!.Scene.Selected == libOverview.Id,
                        "following the declared connection selects the referenced project");
                    Click("Open Lib");
                    PumpUntil(() => board.Graph!.Children(board.Scope).Any(n => n.Name == "External.cs"), "Lib file discovery completes");
                    Require(board.Graph!.Children(appOverview.Id).Count == 0, "Lib does not show App source files");
                    Click("Return to the previous view");
                    Click("Empty, Project");
                    Click("Open Empty");
                    PumpUntil(() => Descendants(board).OfType<TextBlock>().Any(t => t.Text.Contains("No source files found in this project.", StringComparison.Ordinal)),
                        "empty projects have a labeled empty scene");
                    Click("Return to the previous view");
                    layoutWidth = 1185;
                    Click("App, Project");
                    Click("Open App");
                    Require(ReferenceEquals(board.Graph, appGraph), "reopening App reuses its file inventory");
                    Click("NoTypes.cs, File");
                    Click("Open NoTypes.cs");
                    Require(Descendants(board).OfType<TextBlock>().Any(t => t.Text.StartsWith("The language server returned no symbols", StringComparison.Ordinal)),
                        "a declaration-free file has a labeled empty view");
                    var emptyCanvas = Descendants(board).OfType<Canvas>().Single(c => c.ClipToBounds);
                    Require(CardActions(emptyCanvas).Single(action => AutomationProperties.GetName(action) == "Open source: NoTypes.cs").IsEnabled,
                        "the empty file can be opened from its canvas context menu");
                    Click("Return to the previous view");
                    Click("Entry.cs, File");
                    Click("Open Entry.cs");
                    Require(symbolQueries.SequenceEqual([Path.Combine(workspace.FullName, "App", "NoTypes.cs"), entryPath]) &&
                        board.Graph!.Edges.SequenceEqual(overview.Edges) &&
                        board.Graph.Children(board.Scope).Single() is { Name: "Entry", Kind: MapKind.Type, Source: { Line: 2, Column: 7 } },
                        "only file activation requests document symbols, maps their positions, and does not infer semantic edges");
                    Click("Entry, Type");
                    Click("Open Entry");
                    Require(Find("Run(), Function").IsEnabled, "nested document symbols can be drilled into");
                    Click("Return to the previous view");
                    Click("Entry, Type");
                    Click("Zoom in");
                    var beforeUp = Camera();
                    Click("Return to the previous view");
                    Require(board.Scope == appOverview.Id, "Up restores the parent project");
                    layoutWidth = 1050;
                    Require(PressMouseButton(Find("Zoom in"), MouseButton.XButton1), "Back undoes explicit Up");
                    PumpUntil(() => board.Scope == entry.Id && board.Graph!.Children(entry.Id).Any(n => n.Name == "Entry"),
                        "Back restores the child and its symbols");
                    Layout();
                    Require(Camera() == beforeUp, "Back restores the child camera");
                    Require(PressMouseButton(Find("Entry, Type"), MouseButton.XButton2) && board.Scope == appOverview.Id,
                        "Forward redoes the explicit Up");

                    CheckDiskRefresh();
                    CheckBackgroundRefresh();

                    void CheckDiskRefresh()
                    {
                        // Drive the real disk refresh handler, without a workspace session that would
                        // replace the fixture's simulated readiness on extension inventory updates.
                        Click("Entry.cs, File");
                        Click("Zoom in");
                        var liveScene = board.CaptureNavigationState()!.Scene;
                        Write("AAA/Added.csproj", "<Project />");
                        Write("App/Live.cs", "class Live { }");
                        board.RefreshFromDisk();
                        PumpUntil(() => board.Graph!.Children(WhiteboardGraph.Root).Any(n => n.Name == "Added") &&
                            board.Graph.Children(appOverview.Id).Any(n => n.Name == "Live.cs"), "refresh discovers new manifests and files");
                        Layout();
                        Require(board.CaptureNavigationState()!.Scene == liveScene && board.Graph!.Nodes.ContainsKey(entry.Id),
                            "an earlier project and new file preserve the selected file ID, project scope and camera");
                        Click("Open Entry.cs");
                        Click("Entry, Type");
                        Click("Zoom in");
                        var fileScene = board.CaptureNavigationState()!.Scene;
                        var queryCount = symbolQueries.Count;
                        File.Delete(Path.Combine(workspace.FullName, "AAA", "Added.csproj"));
                        board.RefreshFromDisk();
                        PumpUntil(() => symbolQueries.Count > queryCount && board.Graph!.Children(entry.Id).Any(n => n.Name == "Entry") &&
                            !board.Graph.Children(WhiteboardGraph.Root).Any(n => n.Name == "Added"), "refresh re-requests the active file's symbols");
                        Layout();
                        Require(board.CaptureNavigationState()!.Scene == fileScene,
                            "symbol refresh retains the file view, selected declaration, and camera");

                        var addedManifest = Path.Combine(workspace.FullName, "AAA", "Added.csproj");
                        var appManifest = Path.Combine(workspace.FullName, "App", "App.csproj");
                        using (File.Open(appManifest, FileMode.Open, FileAccess.Read, FileShare.None))
                        {
                            File.WriteAllText(addedManifest, "<Project />");
                            board.RefreshFromDisk();
                            PumpUntil(() => board.Graph!.LockedPaths.Contains(appManifest) &&
                                board.Graph.Children(WhiteboardGraph.Root).Any(n => n.Name == "Added"),
                                "a locked manifest does not block unrelated changes");
                            Require(board.CaptureNavigationState()!.Scene == fileScene,
                                "a cached manifest keeps the active file view during a sharing lock");
                        }
                        PumpUntil(() => !board.Graph!.LockedPaths.Contains(appManifest), "a refresh retries after a read-only lock is released");

                        Click("Open Entry");
                        Click("Run(), Function");
                        Click("Zoom in");
                        var lockedScene = board.CaptureNavigationState()!;
                        queryCount = symbolQueries.Count;
                        using (File.Open(entryPath, FileMode.Open, FileAccess.Read, FileShare.None))
                        {
                            board.RefreshFromDisk();
                            var held = Task.Delay(TimeSpan.FromSeconds(2));
                            PumpUntil(() => held.IsCompleted || board.Scope != lockedScene.Scene.Scope,
                                "drive the real refresh while the current declaration file is locked");
                            Require(board.CaptureNavigationState()!.Scene == lockedScene.Scene,
                                "a sharing violation must not fall back from the active declaration to its project");
                        }
                        PumpUntil(() => symbolQueries.Count > queryCount, "refresh re-queries the unlocked file without a watcher event");
                        Layout();
                        Require(board.CaptureNavigationState()!.Scene == lockedScene.Scene,
                            "retry retains the nested scope, selection and camera");

                        using (File.Open(entryPath, FileMode.Open, FileAccess.Read, FileShare.None))
                        {
                            var identity = MsBuildLocalFile.DirectoryIdentity(workspace.FullName);
                            board.SetFolder(workspace.FullName, identity, "Waiting for the language server", automaticReload: true);
                            Require(board.Graph is null, "reload hides all cards until the server is ready");
                            board.SetFolder(workspace.FullName, identity, null, automaticReload: true);
                            PumpUntil(() => board.Graph?.LockedPaths.Contains(entryPath) == true,
                                "server ready publishes available cards even while the active source stays locked");
                            Require(board.Scope == appOverview.Id && Find("Live.cs, File").IsEnabled,
                                "unrelated file cards are usable during the retry");
                        }
                        PumpUntil(() => board.Scope == lockedScene.Scene.Scope, "unlock restores the nested scene after reload");
                        Click("Return to the previous view");
                        Click("Return to the previous view");
                        Require(board.Scope == appOverview.Id, "return to the project to select a file");
                        Click("Entry.cs, File");
                        var selectedFile = board.CaptureNavigationState()!.Scene;
                        using (File.Open(entryPath, FileMode.Open, FileAccess.Read, FileShare.None))
                        {
                            board.RefreshFromDisk();
                            var held = Task.Delay(TimeSpan.FromSeconds(2));
                            PumpUntil(() => held.IsCompleted || board.CaptureNavigationState()!.Scene.Selected != selectedFile.Selected,
                                "drive refresh while a selected file card is locked");
                            Require(board.CaptureNavigationState()!.Scene == selectedFile, "a lock preserves selection on a file card");
                        }
                        Click("Open Entry.cs");
                        File.Delete(entryPath);
                        board.RefreshFromDisk();
                        PumpUntil(() => board.Scope == appOverview.Id && !board.Graph!.Nodes.ContainsKey(entry.Id),
                            "deleting the current file falls back to the project");
                        Layout();
                        Require(board.CaptureNavigationState()!.Scene.Selected is null && Find("Live.cs, File").IsEnabled,
                            "the vanished selection clears and surviving cards are visible");
                        File.Delete(appManifest);
                        board.RefreshFromDisk();
                        PumpUntil(() => board.Scope == WhiteboardGraph.Root && !board.Graph!.Nodes.ContainsKey(appOverview.Id),
                            "deleting the current project falls back to the overview");
                        // Source activation runs the shell's genuine language gate again and clears
                        // the test-only ready view, so exercise that routed action last.
                        Click("Lib, Project");
                        Click("Open Lib");
                        PumpUntil(() => board.Graph!.Children(board.Scope).Any(n => n.Name == "External.cs"), "Lib files reappear after refresh");
                        Click("External.cs, File");
                        Click("Open External.cs");
                        Click("External, Type");
                        Click("Open source: External.cs");
                        PumpUntil(() => tabs.SelectedItem is TabItem { Header: "External.cs", Content: FileDocumentView { Document: not null } view } &&
                            view.Viewport.CaretOffset == externalText.LastIndexOf("External", StringComparison.Ordinal),
                            "the symbol context menu opens the editor at the exact declaration offset");
                        Layout();
                        Require(!Descendants(tabs).Contains(board.TabActions), "a source tab does not reserve Whiteboard toolbar space");
                    }

                    void CheckBackgroundRefresh()
                    {
                        // A standalone tab host can leave the view alive in the background without
                        // overriding MainWindow's real language gate during a tab switch.
                        using var backgroundBoard = new ProjectWhiteboardView();
                        var boardTab = new TabItem { Header = "Board", Content = backgroundBoard };
                        var otherTab = new TabItem { Header = "Other", Content = new TextBlock { Text = "Other document" } };
                        var host = new TabControl { Items = { boardTab, otherTab }, SelectedItem = otherTab };
                        backgroundBoard.SetFolder(workspace.FullName, MsBuildLocalFile.DirectoryIdentity(workspace.FullName), blocked: null);
                        PumpUntil(() => backgroundBoard.Graph is not null, "the background map discovers manifests");
                        var moved = Directory.CreateDirectory(Path.Combine(root, "Moved"));
                        File.WriteAllText(Path.Combine(moved.FullName, "Moved.csproj"), "<Project />");
                        Directory.Move(moved.FullName, Path.Combine(workspace.FullName, moved.Name));
                        backgroundBoard.RefreshFromDisk();
                        PumpUntil(() => backgroundBoard.Graph!.Children(WhiteboardGraph.Root).Any(n => n.Name == "Moved"),
                            "a background refresh discovers a directory moved into the workspace");
                        Require(ReferenceEquals(host.SelectedItem, otherTab), "refresh does not activate the background tab");
                        host.SelectedItem = boardTab;
                        host.Measure(new(900, 650));
                        host.Arrange(new(0, 0, 900, 650));
                        host.UpdateLayout();
                        Require(Descendants(backgroundBoard).OfType<Button>().Any(b => AutomationProperties.GetName(b) == "Moved, Project"),
                            "the refreshed card appears when returning to the board");
                    }

                    var retired = Directory.CreateDirectory(Path.Combine(root, "Retired")).FullName;
                    File.WriteAllText(Path.Combine(retired, "Retired.csproj"), "<Project />");
                    var original = MsBuildLocalFile.DirectoryIdentity(retired)!.Value;
                    var retiredOverview = WhiteboardIndex.ScanProjects(new(retired, original), default);
                    Directory.Move(retired, retired + "-original");
                    Directory.CreateDirectory(retired);
                    Require(RefusesChangedPath(() => WhiteboardIndex.ScanProjects(new(retired, original), default)),
                        "scan rejects a replacement workspace at the same path");
                    Require(RefusesChangedPath(() => retiredOverview.IndexProject(retiredOverview.Graph.Children(WhiteboardGraph.Root).Single().Id, default)),
                        "deferred file discovery rejects a workspace replaced after project discovery");
                }
                finally { window.Close(); }
            }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
        Console.WriteLine("PASS offline Whiteboard WPF manifest layout, drag, navigation, and disk refresh");
    }

    internal static void InspectBuilderCheckout(string repo, string captures)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            MainWindow? window = null;
            try
            {
#pragma warning disable WPF0001
                _ = new Application { ThemeMode = ThemeMode.Dark, ShutdownMode = ShutdownMode.OnExplicitShutdown };
#pragma warning restore WPF0001
                window = new MainWindow(Path.Combine(captures, "settings"));
                var shell = (FrameworkElement)window.Content;
                int width = 1140, height = 714;
                var timer = System.Diagnostics.Stopwatch.StartNew();
                var menu = (MenuItem)window.FindName("ProjectWhiteboardItem");
                menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, menu));
                var tabs = (TabControl)window.FindName("DocumentTabs");
                var board = (ProjectWhiteboardView)((TabItem)tabs.SelectedItem).Content;
                // Offline capture of the real manifests and in-scope files. Production readiness and
                // document symbols are exercised separately by --whiteboard-approval and --whiteboard-live.
                board.DocumentSymbols = null;
                board.SetFolder(repo, MsBuildLocalFile.DirectoryIdentity(repo) ?? throw new IOException("Cannot open the checkout directory."), blocked: null);
                PumpUntil(() => board.Graph is not null, "real Builder project discovery completes", 90000);
                var overviewTime = timer.Elapsed;
                Require(board.Graph!.Nodes.Values.All(n => n.Kind is MapKind.Workspace or MapKind.Project), "overview does not index real Builder source");
                Directory.CreateDirectory(captures);
                Capture("whiteboard-overview-compact.png");
                CheckOverviewFit(board, shell, minimumZoom: .85);
                // Reset the map before measuring at the new size, rather than scoring a resize of
                // the compact layout. Switching shell tabs would reapply production readiness here.
                Click("Reindex the opened folder");
                (width, height) = (1440, 760);
                Layout();
                PumpUntil(() => board.Graph is not null, "reindex publishes for the wide overview", 90000);
                Capture("whiteboard-overview.png");
                CheckOverviewFit(board, shell, minimumZoom: .95);
                Click("Builder.Core, Project");
                Click("Zoom out");
                var parentCamera = board.CaptureNavigationState()!.Scene;
                var parentCards = OverviewPositions();
                timer.Restart();
                Click("Open Builder.Core");
                PumpUntil(() => board.Graph!.Children(board.Scope).Any(n => n.Kind == MapKind.File), "real Builder.Core file discovery completes", 90000);
                var coreTime = timer.Elapsed;
                Require(board.Graph!.Nodes.Values.All(n => n.Kind is MapKind.Workspace or MapKind.Project or MapKind.File) &&
                    board.Graph.Edges.All(e => e.Verb == "References"), "the offline capture does not infer code structure or relationships");
                Require(board.Graph.Children(board.Graph.Nodes.Values.Single(n => n.Kind == MapKind.Project && n.Name == "Builder.Windows").Id).Count == 0,
                    "opening Builder.Core does not discover Builder.Windows source files");
                Capture("whiteboard-core-files.png");
                (width, height) = (1270, 730);
                Click("Return to the previous view");
                Layout();
                Require(board.CaptureNavigationState()!.Scene == parentCamera && OverviewPositions().SequenceEqual(parentCards),
                    "returning after resize preserves the overview camera and card positions");
                (width, height) = (1440, 760);
                Click("Builder.Windows.Tests, Project");
                Click("Open Builder.Windows.Tests");
                PumpUntil(() => board.Graph!.Children(board.Scope).Any(n => n.Kind == MapKind.File), "real Builder.Windows.Tests file discovery completes", 90000);
                Capture("whiteboard-windows-tests.png");
                Click("Return to the previous view");
                timer.Restart();
                Click("Builder.Windows, Project");
                Click("Open Builder.Windows");
                PumpUntil(() => board.Graph!.Children(board.Scope).Any(n => n.Kind == MapKind.File), "real Builder.Windows file discovery completes", 90000);
                var windowsTime = timer.Elapsed;
                Capture("whiteboard-windows-files.png");
                Console.WriteLine($"PASS offline Builder checkout: overview {overviewTime.TotalMilliseconds:F0} ms; Builder.Core files {coreTime.TotalSeconds:F2}s; Builder.Windows files {windowsTime.TotalSeconds:F2}s. Use --whiteboard-live for Roslyn coverage.");

                (string Name, double X, double Y)[] OverviewPositions() => Descendants(board).OfType<Button>()
                    .Where(button => VisualTreeHelper.GetParent(button) is Canvas)
                    .Select(button => (AutomationProperties.GetName(button), Canvas.GetLeft(button), Canvas.GetTop(button))).ToArray();
                void Layout()
                {
                    shell.Measure(new(width, height));
                    shell.Arrange(new(0, 0, width, height));
                    shell.UpdateLayout();
                }
                void Click(string label)
                {
                    Layout();
                    ClickBoardAction(board, label);
                }
                RenderTargetBitmap Render()
                {
                    Layout();
                    var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                    bitmap.Render(shell);
                    return bitmap;
                }
                void Capture(string name)
                {
                    var png = new PngBitmapEncoder();
                    png.Frames.Add(BitmapFrame.Create(Render()));
                    using var file = File.Create(Path.Combine(captures, name));
                    png.Save(file);
                }
            }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
            finally { window?.Close(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }

    private static IEnumerable<MenuItem> CardActions(FrameworkElement card)
    {
        var menu = card.ContextMenu ?? throw new InvalidOperationException("Whiteboard card has no action menu.");
        menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent, menu));
        return menu.Items.OfType<MenuItem>().SelectMany(item => item.HasItems ? item.Items.OfType<MenuItem>() : [item]);
    }

    internal static void ClickBoardAction(ProjectWhiteboardView board, string label)
    {
        var buttons = Descendants(board).Concat(Descendants(board.TabActions)).OfType<Button>();
        if (label.StartsWith("Open ", StringComparison.Ordinal))
        {
            var card = buttons.Single(button => AutomationProperties.GetItemStatus(button) == "Selected");
            var action = CardActions(card).Single(item => AutomationProperties.GetName(item) == label);
            action.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, action));
        }
        else
        {
            var button = buttons.Single(b => AutomationProperties.GetName(b) == label);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
        }
    }

    private static void CheckOverviewFit(ProjectWhiteboardView board, FrameworkElement shell, double minimumZoom)
    {
        var shapes = Descendants(board).OfType<System.Windows.Shapes.Polyline>().ToArray();
        var world = (Canvas)VisualTreeHelper.GetParent(shapes[0]);
        var viewport = (Canvas)VisualTreeHelper.GetParent(world);
        var camera = board.CaptureNavigationState()!.Scene;
        var cards = world.Children.OfType<Button>().ToArray();
        var positions = cards.Select(card => new Point(Canvas.GetLeft(card), Canvas.GetTop(card))).ToArray();
        var boxes = cards.Select((card, i) => new Rect(positions[i], card.RenderSize)).ToArray();
        var names = cards.Select(card => ((Panel)card.Content).Children.OfType<TextBlock>().Single().Text).ToArray();
        var visible = new Rect(0, 0, viewport.ActualWidth, viewport.ActualHeight);
        var strokes = shapes.Where((_, index) => index % 2 == 0).Select(line => line.Points.Zip(line.Points.Skip(1)).ToArray()).ToArray();
        var crossings = 0;
        for (var i = 0; i < strokes.Length; i++)
        for (var j = i + 1; j < strokes.Length; j++)
        {
            if (strokes[i].Any(a => strokes[j].Any(b =>
                Side(a, b.First) * Side(a, b.Second) < -1e-6 && Side(b, a.First) * Side(b, a.Second) < -1e-6))) crossings++;
        }
        var graph = board.Graph!;
        Require(cards.Length == graph.Children(WhiteboardGraph.Root).Count && shapes.Length == 2 * graph.Edges.Count,
            $"overview renders every project and one stem and arrowhead per declared reference (found {cards.Length} cards and {shapes.Length} polylines)");
        Require(strokes.All(stroke => stroke.Length == 1), "project overview draws every reference as a single straight segment");
        Require(cards.All(card => card.Background is { Opacity: > .65 and < .95 } && card.Opacity == 1 &&
            Panel.GetZIndex(card) > Panel.GetZIndex(shapes[0])), "only the card fill is translucent, above the connectors");
        var pairs = strokes.Select(stroke => (From: Nearest(stroke[0].First), To: Nearest(stroke[^1].Second))).ToArray();
        var nodes = names.Select(name => graph.Children(WhiteboardGraph.Root).Single(node => node.Name == name)).ToArray();
        var references = graph.Edges.ToArray();
        Rect[] Arrange(MapEdge[] edges) => WhiteboardLayout.PlaceOverview(nodes, edges, 4, cards[0].RenderSize, new(80, 59), visible.Size, 30);
        var arranged = Arrange(references);
        Require(arranged.SequenceEqual(Arrange(references.Select(e => e with { From = e.To, To = e.From }).ToArray())) &&
            arranged.SequenceEqual(Arrange(references.Select((e, i) => i % 2 == 0 ? e with { From = e.To, To = e.From } : e).ToArray())),
            "reversing some or all references does not move the fitted project cards");
        Require(pairs.Select(pair => (names[pair.From], names[pair.To])).Order().SequenceEqual(
            graph.Edges.Select(edge => (graph.Nodes[edge.From].Name, graph.Nodes[edge.To].Name)).Order()),
            "every declared reference retains its own correctly directed connector");
        var underpasses = strokes.Select((stroke, i) => boxes.Where((_, j) => j != pairs[i].From && j != pairs[i].To)
            .Count(box => WhiteboardEdgeRoute.Intersects(box, stroke[0].First, stroke[0].Second))).Sum();
        Console.WriteLine($"Builder overview: {viewport.ActualWidth:F0}×{viewport.ActualHeight:F0} DIP, fit {camera.Zoom:P1}, {crossings} crossing pairs, {underpasses} card underpasses");
        // Keep the tuned crossing budget for the original checkout graph. A diagnostic capture
        // also needs to work on checkouts with new projects or references, and reports those metrics.
        var referenceTopology = cards.Length == 10 && references.Length == 16;
        if (referenceTopology)
            Require(camera.Zoom >= minimumZoom && crossings + underpasses <= 4,
                $"the Builder fixture fits at {minimumZoom:P0} or higher with at most four line or card intersections combined");
        var windowsTests = Array.IndexOf(names, "Builder.Windows.Tests");
        if (referenceTopology) Require(strokes.Where((_, i) => pairs[i].From != windowsTests && pairs[i].To != windowsTests)
            .All(stroke => !WhiteboardEdgeRoute.Intersects(boxes[windowsTests], stroke[0].First, stroke[0].Second)),
            "unrelated lines do not intersect Builder.Windows.Tests");
        CheckUnderpassPixels();
        foreach (var (parent, leaf) in new[] { ("Builder.Core", "Builder.Core.Tests"), ("Builder.Windows", "Builder.Windows.Tests") })
        {
            var neighbor = Array.IndexOf(names, parent);
            var test = Array.IndexOf(names, leaf);
            if (neighbor < 0 || test < 0 || !referenceTopology) continue;
            var nearest = Enumerable.Range(0, boxes.Length).Where(i => i != test).MinBy(i => Gap(boxes[i], boxes[test]));
            var linkedGap = Gap(boxes[neighbor], boxes[test]);
            var nearestGap = Gap(boxes[nearest], boxes[test]);
            Require(linkedGap <= nearestGap + 1 / camera.Zoom,
                $"{leaf} is within one rendered DIP of being closest to {parent}, its only neighbor in the dependency graph (gap {linkedGap:F2}; closest {names[nearest]} at {nearestGap:F2})");
        }
        Require(cards.All(card => visible.Contains(card.TransformToAncestor(viewport).TransformBounds(new Rect(card.RenderSize)))) &&
            world.Children.OfType<System.Windows.Shapes.Polyline>().SelectMany(line => line.Points)
                .All(point => visible.Contains(world.TranslatePoint(point, viewport))), "Fit leaves the cards and connectors visible");
        ClickBoardAction(board, "Zoom out");
        Require(board.CaptureNavigationState()!.Scene.Zoom < camera.Zoom, "manual zoom changes the camera");
        ClickBoardAction(board, "Fit map to viewport");
        Require(board.CaptureNavigationState()!.Scene == camera && cards.SequenceEqual(world.Children.OfType<Button>()) &&
            positions.SequenceEqual(cards.Select(card => new Point(Canvas.GetLeft(card), Canvas.GetTop(card)))),
            "Fit restores the original framing without rearranging the overview");

        static double Side((Point First, Point Second) segment, Point point) =>
            Vector.CrossProduct(segment.Second - segment.First, point - segment.First);

        static double Gap(Rect a, Rect b) => new Vector(Math.Max(0, Math.Max(a.Left - b.Right, b.Left - a.Right)),
            Math.Max(0, Math.Max(a.Top - b.Bottom, b.Top - a.Bottom))).Length;

        int Nearest(Point p) => Enumerable.Range(0, boxes.Length).MinBy(i => (p - new Point(
            Math.Clamp(p.X, boxes[i].Left, boxes[i].Right), Math.Clamp(p.Y, boxes[i].Top, boxes[i].Bottom))).LengthSquared);

        void CheckUnderpassPixels()
        {
            // A good route can have only corner grazes or no underpass at all. Temporarily
            // place a third card over the middle of a real stem to test fill independently.
            var edge = Enumerable.Range(0, strokes.Length).MaxBy(i => (strokes[i][0].Second - strokes[i][0].First).LengthSquared);
            var (start, end) = strokes[edge][0];
            var middle = start + (end - start) / 2;
            var blocker = Enumerable.Range(0, cards.Length).First(i => i != pairs[edge].From && i != pairs[edge].To);
            var card = cards[blocker];
            var originalZ = Panel.GetZIndex(card);
            var stem = shapes[edge * 2];
            try
            {
                Canvas.SetLeft(card, middle.X - card.ActualWidth * .75);
                Canvas.SetTop(card, middle.Y - card.ActualHeight * .75);
                Panel.SetZIndex(card, cards.Max(Panel.GetZIndex) + 1);
                var shown = Render();
                stem.Visibility = Visibility.Hidden;
                var hidden = Render();
                var pixel = world.TranslatePoint(middle, shell);
                var region = new Int32Rect((int)pixel.X - 1, (int)pixel.Y - 1, 3, 3);
                var a = new byte[36];
                var b = new byte[36];
                shown.CopyPixels(region, a, 12, 0);
                hidden.CopyPixels(region, b, 12, 0);
                Require(!a.SequenceEqual(b), "an underpass changes painted pixels inside a project card");
            }
            finally
            {
                stem.Visibility = Visibility.Visible;
                Canvas.SetLeft(card, positions[blocker].X);
                Canvas.SetTop(card, positions[blocker].Y);
                Panel.SetZIndex(card, originalZ);
                shell.UpdateLayout();
            }

            RenderTargetBitmap Render()
            {
                shell.UpdateLayout();
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(shell.ActualWidth), (int)Math.Ceiling(shell.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(shell);
                return bitmap;
            }
        }
    }

    private static void CheckLayoutGeometry()
    {
        var occupied = new Dictionary<string, Rect>
        {
            ["drag"] = new(-200, 0, 100, 60), ["left"] = new(0, 0, 100, 60), ["right"] = new(120, 0, 100, 60),
            ["top"] = new(60, -80, 100, 60), ["bottom"] = new(60, 80, 100, 60),
        };
        var target = new Rect(60, 0, 100, 60);
        var yielding = WhiteboardLayout.MakeRoom(occupied, "drag", target, 16);
        Require(yielding.Count == 2 && yielding.ContainsKey("left") && yielding.ContainsKey("right"),
            "a drop across two cards displaces both without moving unrelated neighbors");
        var settled = occupied.Select(pair => pair.Key == "drag" ? target : yielding.GetValueOrDefault(pair.Key, pair.Value)).ToArray();
        for (var i = 0; i < settled.Length; i++)
        for (var j = i + 1; j < settled.Length; j++)
        {
            var clearance = settled[i];
            clearance.Inflate(15, 15);
            Require(!clearance.IntersectsWith(settled[j]), "multiple displaced cards clear the drop and each other");
        }

        var flow = new[] { "Leaf2", "Middle1", "Start", "Middle2", "Leaf1" }
            .Select(id => new MapNode(id, "project", id, MapKind.Type, "")).ToArray();
        MapEdge[] links = [new("Start", "Middle1", "Calls"), new("Start", "Middle2", "Calls"),
            new("Middle1", "Leaf1", "Calls"), new("Middle2", "Leaf2", "Calls")];
        var arranged = WhiteboardLayout.Place(flow, links, 4, new(211, 79), new(80, 59));
        var byId = flow.Select((card, i) => (card.Id, Box: arranged[i])).ToDictionary(p => p.Id, p => p.Box);
        Require(links.All(e => byId[e.To].X > byId[e.From].X + 40), "acyclic branches flow from callers on the left toward callees on the right");
        Require((byId["Middle1"].Y - byId["Middle2"].Y) * (byId["Leaf1"].Y - byId["Leaf2"].Y) > 0,
            "parallel branches keep the same vertical order instead of crossing");

        var reversedLinks = links.Select(edge => new MapEdge(edge.To, edge.From, edge.Verb, edge.Count)).ToArray();
        var overviewSize = new Size(211, 50);
        var overviewGaps = new Vector(80, 59);
        var normalOverview = WhiteboardLayout.PlaceOverview(flow, links, 3, overviewSize, overviewGaps, Size.Empty, 30);
        Require(normalOverview.SequenceEqual(WhiteboardLayout.PlaceOverview(flow, reversedLinks, 3, overviewSize, overviewGaps, Size.Empty, 30)),
            "project proximity is independent of arrow direction before viewport-specific routing");
        var viewport = new Size(875, 543);
        Require(WhiteboardLayout.PlaceOverview(flow, links, 3, overviewSize, overviewGaps, viewport, 30).SequenceEqual(
            WhiteboardLayout.PlaceOverview(flow, reversedLinks, 3, overviewSize, overviewGaps, viewport, 30)),
            "the fitted project layout also preserves card positions when arrows reverse");
        var projects = Enumerable.Range(0, 7).Select(i => new MapNode($"P{i}", null, $"P{i}", MapKind.Project, "")).ToArray();
        (int From, int To)[] mesh = [(0, 2), (0, 4), (0, 6), (1, 2), (1, 3), (2, 5), (3, 4), (3, 6), (4, 5)];
        var references = mesh.Select(e => new MapEdge(projects[e.From].Id, projects[e.To].Id, "References")).ToArray();
        var mixed = references.Select((e, i) => i % 2 == 0 ? e with { From = e.To, To = e.From } : e).ToArray();
        Require(WhiteboardLayout.PlaceOverview(projects, references, 3, overviewSize, overviewGaps, viewport, 30).SequenceEqual(
            WhiteboardLayout.PlaceOverview(projects, mixed, 3, overviewSize, overviewGaps, viewport, 30)),
            "viewport scoring ignores arrow direction on a graph with competing routes");

        var fan = Enumerable.Range(0, 19).Select(i => new MapNode($"fan{i}", "project", $"fan{i}", MapKind.Type, "")).ToArray();
        var spokes = fan.Skip(1).Select(card => new MapEdge(fan[0].Id, card.Id, "Calls")).ToArray();
        var fanBoxes = WhiteboardLayout.Place(fan, spokes, 4, new(211, 79), new(80, 59));
        Require(fanBoxes.Max(b => b.Bottom) - fanBoxes.Min(b => b.Top) < 1300 && fanBoxes.Skip(1).All(b => b.X > fanBoxes[0].X),
            "a broad dependency fan uses canvas width instead of a single tall column");

        var cards = Enumerable.Range(0, 12).Select(i => new MapNode(i.ToString(), null, i.ToString(), MapKind.Function, "")).ToArray();
        var edges = (from a in cards from b in cards where a != b select new MapEdge(a.Id, b.Id, "Calls", a == cards[0] ? 9 : 1)).ToArray();
        var boxes = WhiteboardLayout.Place(cards, edges, 4, new(211, 79), new(80, 59));
        Require(boxes.SequenceEqual(WhiteboardLayout.Place(cards, edges, 4, new(211, 79), new(80, 59))), "dense 2D layout is deterministic");
        for (var i = 0; i < boxes.Length; i++)
        for (var j = i + 1; j < boxes.Length; j++)
        {
            var padded = boxes[i];
            padded.Inflate(23, 23);
            Require(double.IsFinite(boxes[i].X) && double.IsFinite(boxes[j].Y) && !padded.IntersectsWith(boxes[j]), "dense graph keeps a clear gap around all cards");
        }

        var denseOverview = (from i in Enumerable.Range(0, 5) from j in Enumerable.Range(8, 4)
            select new MapEdge(cards[i].Id, cards[j].Id, "References")).ToArray();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var compact = WhiteboardLayout.PlaceOverview(cards, denseOverview, 4, new(211, 79), new(80, 59), new(875, 543), 30);
        Console.WriteLine($"Dense overview candidate search: {cards.Length} cards, {denseOverview.Length} edges, {timer.Elapsed.TotalMilliseconds:F0} ms");
        Require(compact.SequenceEqual(WhiteboardLayout.PlaceOverview(cards, denseOverview, 4, new(211, 79), new(80, 59), new(875, 543), 30)),
            "dense overview candidate search is deterministic");

        var obstacles = new Dictionary<string, Rect> { ["caller"] = new(30, 30, 211, 79), ["callee"] = new(620, 30, 211, 79), ["blocker"] = new(325, 30, 211, 79) };
        var forward = WhiteboardEdgeRoute.Route(obstacles, "caller", "callee", true);
        var back = WhiteboardEdgeRoute.Route(obstacles, "callee", "caller", true);
        var offsetBlocker = new Dictionary<string, Rect>
        {
            ["owner"] = new(0, 0, 211, 79),
            ["neighbor"] = new(227, -40, 211, 58),
        };
        var offsetLoop = WhiteboardEdgeRoute.Loop(offsetBlocker, "owner", []);
        Require(offsetLoop.Length == 4 && offsetLoop[0].X <= offsetBlocker["owner"].Right,
            "a neighbor that misses the loop stem but would clip the diamond forces a different port");
        Require(forward.Length > 2 && back.Length > 2 && forward[^1].X < obstacles["callee"].Left && back[^1].X > obstacles["caller"].Right &&
            Math.Abs(forward[0].Y - back[^1].Y) > 10, "reciprocal arrows detour around the blocker and retain separate ports and direction");
        foreach (var points in new[] { forward, back })
            foreach (var (a, b) in points.Zip(points.Skip(1)))
                Require(new RectangleGeometry(obstacles["blocker"]).FillContainsWithDetail(new LineGeometry(a, b).GetWidenedPathGeometry(new Pen(Brushes.Black, 1))) == IntersectionDetail.Empty,
                    "routed line never intersects the unrelated card");
    }

    private static bool RefusesChangedPath(Action read)
    {
        try { read(); return false; }
        catch (IOException) { return true; }
    }

    internal static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject view)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(view); i++)
        {
            var child = VisualTreeHelper.GetChild(view, i);
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    private static void PumpUntil(Func<bool> condition, string message, int timeoutMs = 20000)
    {
        var until = Environment.TickCount64 + timeoutMs;
        while (!condition() && Environment.TickCount64 < until)
        {
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
            Thread.Sleep(10);
        }
        Require(condition(), message);
    }
}
