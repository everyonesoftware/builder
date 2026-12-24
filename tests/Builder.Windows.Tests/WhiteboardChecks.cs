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
using Builder.Windows;
using Builder.Windows.Extensions;

internal static class WhiteboardChecks
{
    internal static void Run(string root)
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
        Write("TopLevel/TopLevel.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType></PropertyGroup></Project>");
        Write("TopLevel/Program.cs", "Work.Run(); public partial class Program { public static void Check() => Work.Run(); } static class Work { public static void Run() {} }");
        Write("TopLevelLocal/TopLevelLocal.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType></PropertyGroup></Project>");
        Write("TopLevelLocal/Program.cs", "Execute(); static void Execute() { Work? item = null; } static void Uncalled() { } class Work { }");
        Write("App/MethodGroup.cs", "using static Helpers; public class Caller { public System.Action Callback => Run; } public static class Helpers { public static void Run() {} }");
        Write("App/Entry.cs", "public class Entry { public static void Main() { Library.Api.Run(1); Library.Api.Run(2); Library.Api.Run(3); Library.Api.Run(4); Library.Other.Weak(); } }");
        Write("App/Api.cs", "namespace Library; public static class Api { public static string Run(int x) => System.Math.Abs(x).ToString(); public static string Run(string x) => x; }");
        Write("App/Other.cs", "namespace Library; public static class Other { public static void Weak() { } }");
        Write("App/Layout.cs", """
            class LayoutCaller
            {
                void Invoke() { Strong.Call(); Strong.Call(); Strong.Call(); Strong.Call(); Weak.Call(); }
            }
            class Strong { public static void Call() {} }
            class Weak { public static void Call() {} }
            """);
        Write("Lib/External.cs", "public class OtherProjectType { public static void Invoke() {} }");
        Write("App/NestedProject/NestedProject.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"/>");
        Write("App/NestedProject/OwnedByNested.cs", "class OwnedByNested {}");
        Write("App/BrokenNested/BrokenNested.csproj", "<Project>");
        Write("App/BrokenNested/OwnedByBroken.cs", "class OwnedByBroken {}");
        Write("App/Boundary.cs", "public class Boundary { public static void Test() => OtherProjectType.Invoke(); }");
        Write("App/Many.cs", string.Join('\n', Enumerable.Range(0, 32).Select(i => $"class Extra{i:00} {{ }}")));
        Write("App/Catalog.cs", "public record SearchFile(string Path); public record SearchCatalog(System.Collections.Generic.IReadOnlyList<SearchFile> Files);");
        Write("App/Nested.cs", "public class Owner { private class UnusedNested {} private class StoredNested {} private StoredNested? value; }");
        Write("App/ParentLinks.cs", """
            #nullable enable
            class ParentIgnore(ParentIgnore? parent) { private ParentIgnore? Parent { get; } = parent; }
            class ComputedIgnore { private ComputedIgnore Parent => this; }
            class FieldBackedComputedIgnore { private FieldBackedComputedIgnore? Parent { get => field ?? this; set => field = value; } }
            partial class PartialComputedIgnore { private partial PartialComputedIgnore? Parent { get; set; } = null; }
            class StaticIgnore { private static StaticIgnore? Parent { get; set; } }
            class FieldIgnore { private FieldIgnore? first, second; }
            class CollectionIgnore { private System.Collections.Generic.List<CollectionIgnore>? Children { get; } }
            """);
        Write("App/ParentLinks.Partial.cs", """
            #nullable enable
            partial class PartialComputedIgnore { private partial PartialComputedIgnore? Parent { get => field ?? this; set => field = value; } }
            """);
        Write("App/MarkerClearance.cs", "class MarkerSource : MarkerTarget {} class MarkerTarget {} class MarkerBlocker {}");
        Write("App/Relationships.cs", """
            #nullable enable
            class LineSource : LineBase, ILineContract
            {
                LineMember? first, second;
                static LineReference? shared;
                LineReference? Computed => shared;
                LineReference? Read(LineReference input) => input;
                LineBase? ReadBase() => this;
                class NestedOnly { }
            }
            class LineBase { }
            interface ILineContract { }
            class LineMember { }
            class LineReference { }
            """);
        Write("App/Parts/Feature.cs", "partial class Feature { private int state; private partial void Complete(); }");
        Write("App/Other/Feature.cs", "partial class Feature { private partial void Complete() { state++; } public void Start() => Complete(); }");
        Write("App/NoTypes.cs", "// Source file without type declarations");
        Write("App/Imports.cs", "global using Alias = Library.Api;");
        Write("App/ScopedA.cs", "file class LocalOnly { public void Run() => Run(); } partial class Indexed { int Read() => this[0]; }");
        Write("App/ScopedB.cs", "file class LocalOnly { public void Run() => Run(); } partial class Indexed { int this[int i] => i; }");
        Write("App/bin/NotSource.cs", "class MustNotAppear {}");
        Write("App/TooLong.cs", new string('a', 100_000));
        Write("Bad/Bad.csproj", "<!DOCTYPE Project [<!ENTITY x SYSTEM 'outside.txt'>]><Project>&x;</Project>");
        Write("compose.yaml", """
            services:
              frontend:
                build: ./App
                depends_on:
                  database:
                    condition: service_started
              database:
                image: postgres:17
              worker:
                depends_on: [database]
            """);
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var relationshipCapture = Environment.GetEnvironmentVariable("BUILDER_WHITEBOARD_RELATIONSHIP_CAPTURE");
            try
            {
#pragma warning disable WPF0001
                if (!string.IsNullOrEmpty(relationshipCapture))
                    _ = new Application { ThemeMode = ThemeMode.Dark, ShutdownMode = ShutdownMode.OnExplicitShutdown };
#pragma warning restore WPF0001
                var window = new MainWindow(Path.Combine(root, "map-settings"));
                try
                {
                    var open = typeof(MainWindow).GetMethod("OpenFolderAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    var opening = (Task)open.Invoke(window, [workspace.FullName, true, null])!;
                    PumpUntil(() => opening.IsCompleted, "workspace opens");
                    opening.GetAwaiter().GetResult();
                    var item = window.FindName("ProjectWhiteboardItem") as MenuItem;
                    Require(item is not null, "View exposes Project Whiteboard");
                    using var lockedSource = File.Open(Path.Combine(workspace.FullName, "App", "Entry.cs"), FileMode.Open, FileAccess.Read, FileShare.None);
                    item!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
                    var tabs = (TabControl)window.FindName("DocumentTabs");
                    PumpUntil(() => tabs.SelectedItem is TabItem { Header: "Project Whiteboard" }, "whiteboard tab opens");
                    var board = (ProjectWhiteboardView)((TabItem)tabs.SelectedItem).Content;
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
                    lockedSource.Dispose();
                    Click("App, Project");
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
                    layoutWidth = 1185;
                    var graph = board.Graph!;
                    var sourceProject = graph.Nodes.Values.Single(n => n.Name == "App");
                    var sourceCards = graph.Children(sourceProject.Id);
                    Require(sourceCards.Any(n => n.Name == "Entry.cs") && sourceCards.Any(n => n.Name == "Api.cs") && sourceCards.All(n => n.Source?.Path.EndsWith(".cs", StringComparison.Ordinal) == true),
                        "opening a project starts at its C# source files, not a flat type view");
                    Require(sourceCards.Count(n => n.Name == "Feature.cs") == 2 && sourceCards.Any(n => n.Name == "NoTypes.cs"),
                        "same-name and declaration-free files each have their own card");
                    var featureParts = graph.Nodes.Values.Where(n => n.Name == "Feature").ToArray();
                    var locals = graph.Nodes.Values.Where(n => n.Name == "LocalOnly").ToArray();
                    Require(locals.Length == 2 && locals.All(n => graph.Children(n.Id).Single().Source!.Path == n.Source!.Path),
                        "same-named file-local types retain separate types and methods");
                    var indexedA = graph.Nodes.Values.Single(n => n.Name == "Indexed" && n.Source!.Path.EndsWith("ScopedA.cs", StringComparison.Ordinal));
                    var indexedB = graph.Nodes.Values.Single(n => n.Name == "Indexed" && n.Source!.Path.EndsWith("ScopedB.cs", StringComparison.Ordinal));
                    Require(graph.Edges.Contains(new(indexedA.Id, indexedB.Id, "Uses type")), "indexer use reaches the partial file that declares it");
                    var declaration = featureParts.Single(n => n.Source!.Path.Contains("\\Parts\\", StringComparison.Ordinal));
                    var implementation = featureParts.Single(n => n.Source!.Path.Contains("\\Other\\", StringComparison.Ordinal));
                    var start = graph.Children(implementation.Id).Single(n => n.Name == "Start()");
                    var complete = graph.Children(implementation.Id).Single(n => n.Name == "Complete()");
                    Require(graph.Edges.Contains(new(start.Id, complete.Id, "Calls")), "calls to a partial method target its implementing file");
                    Require(graph.Edges.Contains(new(implementation.Id, declaration.Id, "Uses type")), "a field reference reaches the file declaring that field on a partial type");
                    var catalog = graph.Nodes.Values.Single(n => n.Name == "SearchCatalog");
                    var fileType = graph.Nodes.Values.Single(n => n.Name == "SearchFile");
                    Require(graph.Edges.Contains(new(catalog.Id, fileType.Id, "Uses type")), "record signature references inside generic arguments create type arrows");
                    var caller = graph.Nodes.Values.Single(n => n.Name == "Caller");
                    var helpers = graph.Nodes.Values.Single(n => n.Name == "Helpers");
                    Require(graph.Edges.Contains(new(caller.Id, helpers.Id, "Uses type")), "method-group references through using static create type arrows");
                    Require(graph.Children(WhiteboardGraph.Root).All(n => n.Kind == MapKind.Project), "the overview contains only C# projects");
                    var topGraph = OpenProject("TopLevel");
                    var topTypes = topGraph.Children(topGraph.Children(board.Scope).Single().Id);
                    Require(topTypes.Count == 2 && topTypes.Any(n => n.Name == "Program") && topTypes.Any(n => n.Name == "Work"),
                        "an explicit partial Program owns top-level statements instead of duplicating the Program card");
                    var topProgram = topTypes.Single(n => n.Name == "Program");
                    var topEntry = topGraph.Children(topProgram.Id).Single(n => n.Name == "Top-level statements");
                    var workRun = topGraph.Children(topTypes.Single(n => n.Name == "Work").Id).Single(n => n.Name == "Run()");
                    Require(topGraph.Edges.Contains(new(topEntry.Id, workRun.Id, "Calls")), "the merged Program retains top-level calls");
                    Click("Return to the previous view");
                    var localGraph = OpenProject("TopLevelLocal");
                    var localTypes = localGraph.Children(localGraph.Children(board.Scope).Single().Id);
                    var localProgram = localTypes.Single(n => n.Name == "Top-level code");
                    Require(localTypes.Count == 2 && localGraph.Children(localProgram.Id).Count == 3,
                        "top-level local functions share the entry card even without an explicit Program type");
                    var execute = localGraph.Children(localProgram.Id).Single(n => n.Name == "Execute()");
                    var localWork = localTypes.Single(n => n.Name == "Work");
                    Require(localGraph.Edges.Contains(new(execute.Id, localWork.Id, "Uses type")), "top-level local functions retain type references");
                    Click("Return to the previous view");
                    var app = graph.Nodes.Values.Single(n => n.Name == "App" && n.Kind == MapKind.Project);
                    var lib = graph.Nodes.Values.Single(n => n.Name == "Lib" && n.Kind == MapKind.Project);
                    var entry = graph.Nodes.Values.Single(n => n.Name == "Main()");
                    var runInt = graph.Nodes.Values.Single(n => n.Name == "Run(int)");
                    var runString = graph.Nodes.Values.Single(n => n.Name == "Run(string)");
                    Require(!graph.Nodes.Values.Any(n => n.Name is "Abs(int)" or "Example.Package" or "frontend"), "external libraries and Compose services are not indexed as cards");
                    Require(graph.Edges.Contains(new(app.Id, lib.Id, "References")), "manifest connects App to Lib");
                    Require(graph.Edges.Contains(new(entry.Id, runInt.Id, "Calls", 4)) && !graph.Edges.Any(e => e.From == entry.Id && e.To == runString.Id),
                        "four call sites resolve to one weighted edge to the correct overload");
                    Require(!graph.Nodes.Values.Any(n => n.Name == "MustNotAppear"), "build outputs are excluded");
                    Require(graph.Notice?.StartsWith("Partial map", StringComparison.Ordinal) == true && !graph.Nodes.Values.Any(n => n.Name == "Bad"),
                        "invalid XML is skipped and coverage notice remains visible");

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
                    MenuItem Action(string card, string name) => Actions(card).Single(item => AutomationProperties.GetName(item) == name);
                    WhiteboardGraph OpenProject(string name)
                    {
                        Click(name + ", Project");
                        Click("Open " + name);
                        PumpUntil(() => board.Graph!.Children(board.Scope).Count > 0, name + " source is indexed");
                        return board.Graph!;
                    }
                    bool PressMouseButton(UIElement target, MouseButton button)
                    {
                        var press = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, button) { RoutedEvent = Mouse.PreviewMouseDownEvent };
                        target.RaiseEvent(press);
                        return press.Handled;
                    }
                    Require(Find("Lib, Project").IsEnabled, "other source projects appear at the root");
                    var libGraph = OpenProject("Lib");
                    Require(Find("External.cs, File").IsEnabled && libGraph.Children(app.Id).Count == 0,
                        "the referenced project can be opened separately without showing App source");
                    Click("Return to the previous view");
                    Click("Empty, Project");
                    Click("Open Empty");
                    PumpUntil(() => Descendants(board).OfType<TextBlock>().Any(text => text.Text.Contains("No indexed C# source files in this project.", StringComparison.Ordinal)),
                        "empty project index settles");
                    Require(board.Scope == graph.Nodes.Values.Single(n => n.Name == "Empty").Id &&
                        Descendants(board).OfType<TextBlock>().Any(text => text.Text.Contains("No indexed C# source files in this project.", StringComparison.Ordinal)),
                        "an empty project drills into a clearly labeled empty scope");
                    Click("Return to the previous view");
                    Click("App, Project");
                    Click("Open App");
                    Require(ReferenceEquals(board.Graph, graph), "reopening App reuses its project index after opening other projects");
                    Require(board.Scope == app.Id && !Descendants(board).OfType<Button>().Any(b => AutomationProperties.GetName(b) is "Lib, Project" or "OtherProjectType, Type"),
                        "opening a project shows only its own files even when it calls into another project");
                    Click("Entry.cs, File");
                    Require(Actions("Entry.cs, File").Any(action => AutomationProperties.GetName(action).StartsWith("Calls · ", StringComparison.Ordinal) &&
                        AutomationProperties.GetName(action).EndsWith(" · Api.cs", StringComparison.Ordinal)), "the project map rolls resolved calls up to their files");
                    Click("Imports.cs, File");
                    Require(Action("Imports.cs, File", "Uses type · Api.cs").IsEnabled, "a resolved type alias links its file to the type declaration file even if it declares no types");
                    Click("Boundary.cs, File");
                    Require(!Descendants(board).OfType<Button>().Any(b => AutomationProperties.GetName(b) == "External.cs, File") &&
                        !Actions("Boundary.cs, File").Any(action => AutomationProperties.GetName(action).EndsWith(" · External.cs", StringComparison.Ordinal)),
                        "the file map omits references into other projects");
                    Click("NoTypes.cs, File");
                    Click("Open NoTypes.cs");
                    Require(Descendants(board).OfType<TextBlock>().Any(t => t.Text.StartsWith("No indexed types in this file.", StringComparison.Ordinal)),
                        "a declaration-free file has a labeled empty view");
                    var emptyCanvas = Descendants(board).OfType<Canvas>().Single(c => c.ClipToBounds);
                    var openEmptySource = CardActions(emptyCanvas).Single(action => AutomationProperties.GetName(action) == "Open source: NoTypes.cs");
                    openEmptySource.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, openEmptySource));
                    PumpUntil(() => tabs.SelectedItem is TabItem { Header: "NoTypes.cs", Content: FileDocumentView { Document: not null } },
                        "the current file can be opened from the canvas even when there are no cards");
                    item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
                    Click("Return to the previous view");
                    Click("Catalog.cs, File");
                    Click("Open Catalog.cs");
                    Click("SearchCatalog, Type");
                    var follow = Action("SearchCatalog, Type", "Uses type · SearchFile");
                    Require(follow.IsEnabled && Descendants(board).OfType<System.Windows.Shapes.Polyline>().Any(),
                        "the type reference is visible in the card menu and on the canvas");
                    follow.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, follow));
                    Require(AutomationProperties.GetItemStatus(Find("SearchFile, Type")) == "Selected", "following a connection selects its target card");
                    Require(!Descendants(board).OfType<Button>().Any(b => AutomationProperties.GetName(b) == "Entry, Type"), "file scope excludes types in other files");
                    Click("Return to the previous view");
                    Click("Relationships.cs, File");
                    Click("Open Relationships.cs");
                    Click("LineSource, Type");
                    var relationSource = graph.Nodes.Values.Single(n => n.Name == "LineSource");
                    var relationMember = graph.Nodes.Values.Single(n => n.Name == "LineMember");
                    var relationReference = graph.Nodes.Values.Single(n => n.Name == "LineReference");
                    Require(graph.Edges.Where(e => e.From == relationSource.Id && e.Verb == "Has field")
                        .SequenceEqual([new MapEdge(relationSource.Id, relationMember.Id, "Has field")]),
                        "direct nullable instance fields create one semantic edge; static fields and computed properties do not");
                    Require(graph.Edges.Contains(new MapEdge(relationSource.Id, relationReference.Id, "Uses type")) &&
                        Action("LineSource, Type", "Uses type · LineReference").IsEnabled && Action("LineSource, Type", "Has field · LineMember").IsEnabled &&
                        !Actions("LineSource, Type").Any(b => AutomationProperties.GetName(b) is
                            "Uses type · LineBase" or "Uses type · ILineContract" or "Uses type · LineMember"),
                        "plain references are a fallback rather than duplicate connections in the card menu");

                    var triangle = Descendants(board).OfType<System.Windows.Shapes.Polygon>().Single(shape => shape.Points.Count == 3);
                    var diamond = Descendants(board).OfType<System.Windows.Shapes.Polygon>().Single(shape => shape.Points.Count == 4);
                    var circle = Descendants(board).OfType<System.Windows.Shapes.Path>().Single(shape => shape.Data is EllipseGeometry);
                    var originBounds = Bounds("LineSource, Type");
                    var triangleTip = triangle.Points[1];
                    var diamondTip = diamond.Points[0];
                    var circleGeometry = (EllipseGeometry)circle.Data;
                    var circleCenter = circleGeometry.Center;
                    Require(triangle.Fill is null && PortDistance(triangleTip, Bounds("LineBase, Type")) < 5,
                        "inheritance has a hollow triangle at the base type");
                    Require(diamond.Fill == diamond.Stroke && PortDistance(diamondTip, originBounds) < 5,
                        "field links have a filled diamond at the declaring type");
                    Require(circle.Fill is null && PortDistance(circleCenter, originBounds) < 12,
                        "implementation has a hollow circle at the implementing type");
                    Require(!originBounds.Contains(circleCenter) && PortDistance(circleCenter, originBounds) >= circleGeometry.RadiusX,
                        "an oblique connector leaves the full circle outside the card rather than clipping it");
                    var polylines = Descendants(board).OfType<System.Windows.Shapes.Polyline>().ToArray();
                    var referenceBounds = Bounds("LineReference, Type");
                    var referenceArrow = polylines.Single(line => line.Points.Count == 3 && PortDistance(line.Points[1], referenceBounds) < 5);
                    Require(Find("NestedOnly, Type").IsEnabled && polylines.All(line => line.StrokeDashArray.Count == 0),
                        "a nested declaration is a regular type card without a dashed connector");
                    CheckRelationshipPixels(shell, triangle, circle, diamond, referenceArrow, relationshipCapture);
                    Click("Return to the previous view");
                    Click("Nested.cs, File");
                    Click("Open Nested.cs");
                    Click("Owner, Type");
                    var nodes = graph.Children(board.Scope).ToDictionary(node => node.Name);
                    var owner = nodes["Owner"].Id;
                    var unused = nodes["UnusedNested"].Id;
                    Require(Find("UnusedNested, Type").IsEnabled && !graph.Edges.Any(e => e.From == unused || e.To == unused),
                        "an otherwise unused nested type is indexed as a standalone card without relationships");
                    Require(graph.Edges.Contains(new MapEdge(owner, nodes["StoredNested"].Id, "Has field")) &&
                        Action("Owner, Type", "Has field · Owner.StoredNested").IsEnabled &&
                        !Actions("Owner, Type").Any(button =>
                            AutomationProperties.GetName(button).StartsWith("Contains type ·", StringComparison.Ordinal)),
                        "the card menu keeps the field relationship without treating nesting as a relationship");
                    var stored = Bounds("StoredNested, Type");
                    var fieldMarker = Descendants(board).OfType<System.Windows.Shapes.Polygon>().Single(shape => shape.Points.Count == 4);
                    var fieldLine = Descendants(board).OfType<System.Windows.Shapes.Polyline>().Single();
                    Require(fieldMarker.Fill == fieldMarker.Stroke && fieldLine.StrokeDashArray.Count == 0 &&
                        fieldLine.Points[0] == fieldMarker.Points[2] && PortDistance(fieldLine.Points[^1], stored) < 5,
                        "the only connector to the nested type stored in a field is a solid diamond connector");
                    Click("Return to the previous view");
                    Click("ParentLinks.cs, File");
                    Require(!Actions("ParentLinks.cs, File").Any(button =>
                        AutomationProperties.GetName(button).StartsWith("Has field ·", StringComparison.Ordinal)),
                        "no storage loop rolls up to the file card");
                    Click("Open ParentLinks.cs");
                    var linkTypes = graph.Children(board.Scope).ToDictionary(n => n.Name);
                    var parentId = linkTypes["ParentIgnore"].Id;
                    var fieldId = linkTypes["FieldIgnore"].Id;
                    var selfEdges = graph.Edges.Where(e => e.From == e.To && linkTypes.Values.Any(n => n.Id == e.From)).ToHashSet();
                    Require(selfEdges.SetEquals([new MapEdge(parentId, parentId, MapEdge.HasField), new MapEdge(fieldId, fieldId, MapEdge.HasField)]),
                        "a stored auto-property and explicit fields each make one self edge; computed, static and collection properties do not");
                    Click("ParentIgnore, Type");
                    Require(Action("ParentIgnore, Type", "Has field · ParentIgnore").IsEnabled, "the self-reference is listed as storage in the card menu");
                    var initialLoop = CheckParentLoop().Points.ToArray();
                    var parentBox = Bounds("ParentIgnore, Type");
                    Require(board.MoveCard(linkTypes["ComputedIgnore"].Id, new Point(parentBox.Right + 16, parentBox.Top)),
                        "place a neighbor in the loop's preferred lane");
                    WaitForSettle();
                    var blockedLoop = CheckParentLoop();
                    var neighbor = Bounds("ComputedIgnore, Type");
                    Require(!initialLoop.SequenceEqual(blockedLoop.Points) &&
                        !new Rect(blockedLoop.Points[1], blockedLoop.Points[2]).IntersectsWith(neighbor),
                        "the loop reroutes or shrinks to clear a nearby card");
                    Require(board.MoveCard(parentId, new Point(-180, -100)), "the loop's card can be dragged beyond the origin");
                    WaitForSettle();
                    Click("Fit map to viewport");
                    Require(Bounds("ParentIgnore, Type") != parentBox, "the card moved before checking the loop again");
                    CheckParentLoop();
                    void WaitForSettle()
                    {
                        var timer = typeof(ProjectWhiteboardView).GetField("settling", BindingFlags.Instance | BindingFlags.NonPublic)!;
                        PumpUntil(() => timer.GetValue(board) is null, "card reflow completes before checking loop routing");
                    }
                    System.Windows.Shapes.Polyline CheckParentLoop()
                    {
                        var box = Bounds("ParentIgnore, Type");
                        var markers = Descendants(board).OfType<System.Windows.Shapes.Polygon>().ToArray();
                        Require(markers.Length == 2, "each stored self-reference has exactly one diamond");
                        var marker = markers.Single(p => PortDistance(p.Points[0], box) < 5);
                        var loop = Descendants(board).OfType<System.Windows.Shapes.Polyline>().Single(p => p.Points[0] == marker.Points[2]);
                        var view = Descendants(board).OfType<Canvas>().Single(c => c.ClipToBounds);
                        var layer = (Canvas)VisualTreeHelper.GetParent(loop);
                        Require(marker.Fill == marker.Stroke && loop.StrokeDashArray.Count == 0 &&
                            loop.Points.Count == 4 && PortDistance(loop.Points[^1], box) < 5 &&
                            loop.Points.All(p => !box.Contains(p) && new Rect(view.RenderSize).Contains(layer.TranslatePoint(p, view))),
                            "the solid loop starts at a filled diamond, returns to the same card, and fits entirely in the canvas");
                        return loop;
                    }
                    Click("Return to the previous view");
                    Click("MarkerClearance.cs, File");
                    Click("Open MarkerClearance.cs");
                    var markerNodes = graph.Children(board.Scope).ToDictionary(n => n.Name);
                    Require(board.MoveCard(markerNodes["MarkerSource"].Id, new Point(0, 0)) &&
                        board.MoveCard(markerNodes["MarkerTarget"].Id, new Point(500, 0)) &&
                        board.MoveCard(markerNodes["MarkerBlocker"].Id, new Point(273, 45.5)), "place a blocker six DIPs from the direct inheritance stem");
                    Click("MarkerSource, Type");
                    var routedMarker = Descendants(board).OfType<System.Windows.Shapes.Polygon>().Single(shape => shape.Points.Count == 3);
                    var footprint = routedMarker.RenderedGeometry.GetRenderBounds(new Pen(routedMarker.Stroke, routedMarker.StrokeThickness));
                    Require(!footprint.IntersectsWith(Bounds("MarkerBlocker, Type")) && footprint.Height >= 8,
                        "the painted triangle clears a nearby third card and remains readable");
                    Click("Return to the previous view");
                    Click("Many.cs, File");
                    Click("Open Many.cs");
                    Require(Find("Extra31, Type").IsEnabled && Find("Extra00, Type").IsEnabled,
                        "all project cards are on the same canvas without paging");
                    Click("Return to the previous view");
                    Click("Entry.cs, File");
                    Click("Open Entry.cs");
                    Click("Entry, Type");
                    var entryType = graph.Nodes[entry.Parent!];
                    var typeActions = Actions("Entry, Type");
                    Require(typeActions.Any(action => Equals(action.Header, "Open source")) &&
                        !typeActions.Any(action => Equals(action.Header, "Look inside")),
                        "a type offers Open source, not Look inside");
                    ActivateCard(board, entryType);
                    PumpUntil(() => tabs.SelectedItem is TabItem { Header: "Entry.cs", Content: FileDocumentView { Document: not null } },
                        "activating a type opens the source document");
                    var sourceView = (FileDocumentView)((TabItem)tabs.SelectedItem).Content;
                    Require(board.Scope == entryType.Parent && sourceView.Document!.Text.AsSpan(sourceView.CSharpOffset).StartsWith("Entry {"),
                        "type activation stays on the type map and puts the caret at the declaration name");
                    var entryTab = tabs.SelectedItem;
                    sourceView.Viewport.PlaceCaret(0);
                    sourceView.Viewport.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice,
                        new TextComposition(InputManager.Current, sourceView.Viewport, "// Unsaved edit"))
                        { RoutedEvent = TextCompositionManager.TextInputEvent });
                    sourceView.Viewport.HandleEditingKey(Key.Enter, ModifierKeys.None);
                    try
                    {
                        Require(sourceView.Document!.Text.StartsWith("// Unsaved edit", StringComparison.Ordinal), "the fixture has an unsaved edit before its declaration");
                        sourceView.Viewport.PlaceCaret(sourceView.Document.Text.Length);
                        var editedCaret = sourceView.CSharpOffset;
                        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
                        ActivateCard(board, entryType);
                        PumpUntil(() => ReferenceEquals(tabs.SelectedItem, entryTab), "type activation reuses the unsaved tab");
                        Require(sourceView.CSharpOffset == editedCaret, "a jump with stale coordinates leaves the unsaved tab's caret alone");
                    }
                    finally
                    {
                        while (sourceView.IsDirty && sourceView.Viewport.HandleEditingKey(Key.Z, ModifierKeys.Control)) { }
                    }
                    item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
                    Click("Return to the previous view");
                    OpenLayout();
                    var layoutCaller = graph.Children(board.Scope).Single(n => n.Name == "LayoutCaller");
                    void OpenLayout()
                    {
                        Click("Layout.cs, File");
                        Click("Open Layout.cs");
                        Click("LayoutCaller, Type");
                    }
                    Rect Bounds(string label)
                    {
                        var card = Find(label);
                        return new(Canvas.GetLeft(card), Canvas.GetTop(card), card.Width, card.Height);
                    }
                    static double PortDistance(Point p, Rect r) => r.Contains(p)
                        ? Math.Min(Math.Min(p.X - r.Left, r.Right - p.X), Math.Min(p.Y - r.Top, r.Bottom - p.Y))
                        : (p - new Point(Math.Clamp(p.X, r.Left, r.Right), Math.Clamp(p.Y, r.Top, r.Bottom))).Length;
                    var mainBox = Bounds("LayoutCaller, Type");
                    var strongBox = Bounds("Strong, Type");
                    var weakBox = Bounds("Weak, Type");
                    Require(!mainBox.IntersectsWith(strongBox) && !mainBox.IntersectsWith(weakBox) && !strongBox.IntersectsWith(weakBox),
                        "automatic layout keeps cards from overlapping");
                    Require(Descendants(board).OfType<System.Windows.Shapes.Polyline>().Where(line => line.Points.Count == 2)
                        .Any(line => Math.Abs(line.Points[0].X - line.Points[1].X) > 2 && Math.Abs(line.Points[0].Y - line.Points[1].Y) > 2),
                        "an unobstructed relationship is drawn as a direct diagonal line");
                    Require(Action("LayoutCaller, Type", "Calls · 4 call sites · Strong").IsEnabled,
                        "the card menu explains the strong connection using static call-site count");
                    Click("Return to the previous view");
                    OpenLayout();
                    Require(Bounds("LayoutCaller, Type") == mainBox && Bounds("Strong, Type") == strongBox && Bounds("Weak, Type") == weakBox,
                        "reopening the same scene gives the same layout");
                    var drop = new Point(-80, -110);
                    var oldArrows = Descendants(board).OfType<System.Windows.Shapes.Polyline>().SelectMany(line => line.Points).ToArray();
                    var blocker = Find("Strong, Type");
                    var dragged = Find("LayoutCaller, Type");
                    Require(board.MoveCard(layoutCaller.Id, strongBox.TopLeft), "a drop onto another card is accepted");
                    if (SystemParameters.ClientAreaAnimation)
                    {
                        Require(!blocker.RenderTransform.Value.IsIdentity && Panel.GetZIndex(dragged) > Panel.GetZIndex(blocker),
                            "the drop remains above the obstructing card while it starts animating from its former position");
                        var visualOrigin = blocker.RenderTransform.Transform(Bounds("Strong, Type").TopLeft);
                        blocker.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                        { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent });
                        var pendingDrag = typeof(ProjectWhiteboardView).GetField("cardDrag", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(board);
                        Require(pendingDrag is ValueTuple<string, Point, Point> grab && grab.Item3 == visualOrigin && !blocker.RenderTransform.Value.IsIdentity,
                            "grabbing an animating card records its displayed position without snapping it to the destination");
                        var heldTransform = blocker.RenderTransform.Value;
                        var heldUntil = Environment.TickCount64 + 240;
                        PumpUntil(() => Environment.TickCount64 >= heldUntil, "hold the card past the usual settling duration");
                        Require(blocker.RenderTransform.Value == heldTransform, "a held card stays under the pointer until the press ends");
                        var dragCanvas = Descendants(board).OfType<Canvas>().Single(c => c.ClipToBounds);
                        dragCanvas.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                        { RoutedEvent = UIElement.PreviewMouseLeftButtonUpEvent });
                        PumpUntil(() => blocker.RenderTransform.Value.IsIdentity, "the obstructing card finishes animating");
                    }
                    var displaced = Bounds("Strong, Type");
                    Require(Bounds("LayoutCaller, Type").TopLeft == strongBox.TopLeft && !displaced.IntersectsWith(strongBox) &&
                        Bounds("Weak, Type") == weakBox && !displaced.IntersectsWith(weakBox),
                        "the drop stays at the requested position and only obstructing cards yield");
                    Require(board.MoveCard(layoutCaller.Id, drop) && Bounds("LayoutCaller, Type").TopLeft == drop && Bounds("Strong, Type") == displaced,
                        "moving a card updates its rendered position without moving another card");
                    Require(!oldArrows.SequenceEqual(Descendants(board).OfType<System.Windows.Shapes.Polyline>().SelectMany(line => line.Points)), "edges are rerouted after a move");
                    Click("Fit map to viewport");
                    var map = Descendants(board).OfType<Canvas>().Single(c => c.ClipToBounds);
                    var card = Find("LayoutCaller, Type");
                    var viewport = new Rect(0, 0, map.ActualWidth, map.ActualHeight);
                    Require(viewport.Contains(card.TranslatePoint(default, map)) && viewport.Contains(card.TranslatePoint(new(card.Width, card.Height), map)),
                        "Fit includes cards moved left and above the origin");
                    Click("Zoom out");
                    Click("Zoom out");
                    Require(board.Scope == layoutCaller.Parent, "zooming out keeps the same canvas open");
                    Click("Return to the previous view");
                    OpenLayout();
                    Require(Bounds("LayoutCaller, Type").TopLeft == drop && Bounds("Strong, Type") == displaced,
                        "the pinned card and displaced neighbor keep their new positions on return");
                    Click("Reset card positions in this view");
                    Require(Bounds("LayoutCaller, Type") == mainBox && Bounds("Strong, Type") == strongBox,
                        "reset restores the automatic layout for the pinned card and displaced neighbor");
                    LayoutShell(715);
                    var compactCanvas = Descendants(board).OfType<Canvas>().Single(c => c.ClipToBounds);
                    var rightSide = new Point(compactCanvas.ActualWidth - 10, 20);
                    Require(board.CanDropAt(rightSide) && board.CanDropAt(new Point(10, 20)) &&
                        !board.CanDropAt(new Point(-1, 20)) && !board.CanDropAt(new Point(compactCanvas.ActualWidth + 1, 20)),
                        "the compact canvas accepts drops on either side, but not outside its bounds");
                    Layout();
                    Click("Return to the previous view");
                    Click("Entry.cs, File");
                    Click("Open Entry.cs");
                    Click("Zoom in");
                    var sourceOriginCamera = Camera();
                    var openEntry = Action("Entry, Type", "Open source: Entry.cs");
                    openEntry.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, openEntry));
                    PumpUntil(() => ReferenceEquals(tabs.SelectedItem, entryTab), "Open source reuses the source document tab");
                    tabs.UpdateLayout();
                    Require(!Descendants(tabs).Contains(board.TabActions), "the Whiteboard toolbar does not appear on a source tab");
                    Require(sourceView.Viewport.RequestHover is null && !((MenuItem)window.FindName("GoToCSharpDefinitionItem")).IsEnabled,
                        "a Whiteboard source jump does not activate C# in an unapproved workspace");
                    var sameFolder = window.OpenStartupPath(workspace.FullName);
                    PumpUntil(() => sameFolder.IsCompleted, "reopening the same workspace from source completes");
                    sameFolder.GetAwaiter().GetResult();
                    LayoutShell(1050);
                    Require(PressMouseButton(sourceView.Viewport, MouseButton.XButton1), "mouse Back returns from source to Whiteboard");
                    Require(ReferenceEquals(board, ((TabItem)tabs.SelectedItem).Content), "Back reuses the board");
                    tabs.UpdateLayout();
                    Require(board.Scope == entryType.Parent && Camera() == sourceOriginCamera, "Back restores the exact board scope and camera");
                    Require(Descendants(tabs).Contains(board.TabActions), "returning to the Whiteboard restores its toolbar");
                    Require(PressMouseButton(Find("Zoom in"), MouseButton.XButton2) && ReferenceEquals(tabs.SelectedItem, entryTab),
                        "mouse Forward over Whiteboard controls returns to the same source tab");
                    item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
                    Find("Zoom in"); // Lay out the reselected board before capturing the origin of Up.
                    var beforeUp = Camera();
                    Click("Return to the previous view");
                    Require(board.Scope == app.Id, "Up restores the parent scene");
                    Require(PressMouseButton(Find("Zoom in"), MouseButton.XButton1) && board.Scope == entryType.Parent && Camera() == beforeUp,
                        "Back undoes an explicit Whiteboard Up and restores the child scene and camera");
                    Require(PressMouseButton(Find("Entry, Type"), MouseButton.XButton2) && board.Scope == app.Id,
                        "Forward redoes Whiteboard Up");
                    Require(Find("Entry.cs, File").IsEnabled && Find("Many.cs, File").IsEnabled,
                        "large scopes keep all their file cards available");
                    Click("Entry.cs, File");
                    Click("Open Entry.cs");
                    tabs.SelectedItem = entryTab;
                    tabs.UpdateLayout();
                    Require(PressMouseButton(sourceView.Viewport, MouseButton.XButton1) && tabs.SelectedContent == board && board.Scope == entryType.Parent,
                        "Back includes a manual switch from a Whiteboard scene to an open source tab");
                    Require(PressMouseButton(Find("Entry, Type"), MouseButton.XButton2) && tabs.SelectedItem == entryTab,
                        "Forward revisits the manually selected source tab");
                    Require(PressMouseButton(sourceView.Viewport, MouseButton.XButton1) && tabs.SelectedContent == board,
                        "Back returns to the board before traversing its drill-downs");
                    Require(PressMouseButton(Find("Entry, Type"), MouseButton.XButton1) && board.Scope == app.Id,
                        "the next Back traverses the Whiteboard drill-down below the tab switch");
                    Click("Entry.cs, File");
                    Click("Open Entry.cs");
                    Require(!PressMouseButton(Find("Entry, Type"), MouseButton.XButton2) && board.Scope == entryType.Parent,
                        "a new drill-down clears Forward");
                    Require(PressMouseButton(Find("Entry, Type"), MouseButton.XButton1) && board.Scope == app.Id,
                        "the mouse back button over a card returns exactly one breadcrumb level");
                    Require(DocumentViews.PressAltArrow(Find("Zoom in"), Key.Left) && board.Scope == entryType.Parent,
                        "Alt+Left follows the timeline back into the file, not the breadcrumb to the root");
                    Require(PressMouseButton(Find("Zoom in"), MouseButton.XButton2) && board.Scope == app.Id,
                        "mouse Forward redoes the step taken with Alt+Left");
                    Click("Return to the previous view");
                    OpenProject("Lib");
                    Click("Zoom in");
                    var evictedCamera = Camera();
                    Click("Return to the previous view");
                    Require(DocumentViews.PressAltArrow(Find("Zoom in"), Key.Left) && Find("External.cs, File").IsEnabled,
                        "Alt+Left restores the previous project and its source graph");
                    Require(DocumentViews.PressAltArrow(Find("Zoom in"), Key.Right) && board.Scope == WhiteboardGraph.Root,
                        "Alt+Right returns to the workspace overview");
                    OpenProject("App");
                    // Simulate LRU eviction without adding more projects to every layout fixture.
                    var sourceCache = typeof(ProjectWhiteboardView).GetField("recentProjects", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    ((System.Collections.IList)sourceCache.GetValue(board)!).Clear();
                    Require(DocumentViews.PressAltArrow(Find("Zoom in"), Key.Left) && board.Scope == WhiteboardGraph.Root,
                        "Back reaches the overview before the earlier project");
                    Require(DocumentViews.PressAltArrow(Find("Zoom in"), Key.Left), "Back can revisit an evicted project");
                    PumpUntil(() => board.Graph!.Children(board.Scope).Any(node => node.Name == "External.cs"),
                        "Back reindexes the evicted project before restoring its scene");
                    Require(Camera() == evictedCamera, "reindex completion restores the saved camera instead of fitting the scene");
                    var externalPath = Path.Combine(workspace.FullName, "Lib", "External.cs");
                    var externalText = File.ReadAllText(externalPath);
                    foreach (var removeFile in new[] { false, true })
                    {
                        Click("Zoom in");
                        var fallbackCamera = Camera();
                        Click("External.cs, File");
                        Click("Open External.cs");
                        var oldFileScope = board.Scope;
                        if (!removeFile) Click("OtherProjectType, Type");
                        Click("Return to the previous view");
                        Click("Return to the previous view");
                        OpenProject("App");
                        ((System.Collections.IList)sourceCache.GetValue(board)!).Clear();
                        var survivingSource = Path.Combine(workspace.FullName, "Lib", "Surviving.cs");
                        try
                        {
                            if (removeFile)
                            {
                                File.WriteAllText(survivingSource, "public class SurvivingType {}");
                                File.Delete(externalPath);
                            }
                            else File.WriteAllText(externalPath, externalText.Replace("OtherProjectType", "RenamedType", StringComparison.Ordinal));
                            for (var step = 0; step < 3; step++)
                                Require(DocumentViews.PressAltArrow(Find("Zoom in"), Key.Left), "Back revisits the evicted file scene");
                            if (removeFile)
                            {
                                PumpUntil(() => Descendants(board).OfType<TextBlock>().Any(text => text.Text.Contains("previous Whiteboard view", StringComparison.Ordinal)),
                                    "a missing saved scope explains why the project was shown instead");
                                Require(board.Scope != oldFileScope && board.Scope != WhiteboardGraph.Root, "missing file falls back to its project");
                                Layout();
                                Require(Camera() == fallbackCamera, "the fallback notice cannot refit the saved parent camera");
                            }
                            else
                            {
                                PumpUntil(() => board.Scope == oldFileScope && board.Graph!.Children(board.Scope).Any(node => node.Name == "RenamedType"),
                                    "replayed file scene shows the updated source types");
                                Require(board.CaptureNavigationState()?.Scene.Selected is null, "a vanished type selection is cleared");
                                Click("Return to the previous view");
                            }
                        }
                        finally
                        {
                            File.WriteAllText(externalPath, externalText);
                            File.Delete(survivingSource);
                        }
                    }
                    Click("Return to the previous view");

                    var alias = Path.Combine(workspace.FullName, "App", "APP.csproj");
                    var openingAlias = window.OpenStartupPath(alias);
                    PumpUntil(() => openingAlias.IsCompleted, "open project under alternate casing");
                    openingAlias.GetAwaiter().GetResult();
                    var aliasTab = (TabItem)tabs.SelectedItem;
                    var tabCount = tabs.Items.Count;
                    item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
                    Click("App, Project");
                    Click("Open source: App.csproj");
                    PumpUntil(() => tabs.SelectedItem != null && !ReferenceEquals(((TabItem)tabs.SelectedItem).Content, board), "source jump finishes");
                    Require(ReferenceEquals(tabs.SelectedItem, aliasTab) && tabs.Items.Count == tabCount,
                        "source jump reuses a matching file identity under alternate casing");

                    item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
                    CancellationToken sourceToken = default;
                    Task ObserveSource(MapSource _, WhiteboardGraph __, CancellationToken token)
                    {
                        sourceToken = token;
                        return Task.Delay(Timeout.Infinite, token).ContinueWith(_ => { }, TaskScheduler.Default);
                    }
                    board.SourceRequested += ObserveSource;
                    Click("Open source: App.csproj");
                    Click("Lib, Project");
                    Require(sourceToken.IsCancellationRequested && ReferenceEquals(((TabItem)tabs.SelectedItem).Content, board),
                        "selecting a different card cancels the pending source jump");
                    board.SourceRequested -= ObserveSource;

                    OpenProject("App");
                    var liveProject = board.Scope;
                    var entryFile = board.Graph!.Children(liveProject).Single(node => node.Name == "Entry.cs");
                    Click("Entry.cs, File");
                    Click("Zoom in");
                    var liveCamera = Camera();
                    var addedProject = Directory.CreateDirectory(Path.Combine(workspace.FullName, "AAA"));
                    var addedManifest = Path.Combine(addedProject.FullName, "Added.csproj");
                    var addedSource = Path.Combine(addedProject.FullName, "New.cs");
                    var addedAppSource = Path.Combine(workspace.FullName, "App", "Live.cs");
                    File.WriteAllText(addedManifest, "<Project />");
                    File.WriteAllText(addedSource, "class NewType {}");
                    File.WriteAllText(addedAppSource, "class LiveType {}");
                    PumpUntil(() => board.Graph!.Children(WhiteboardGraph.Root).Any(node => node.Name == "Added") &&
                        board.Graph.Children(liveProject).Any(node => node.Name == "Live.cs"),
                        "external file and project creation update the open Whiteboard without Refresh");
                    Layout();
                    Require(board.Scope == liveProject && Camera() == liveCamera && board.CaptureNavigationState()?.Scene.Selected == entryFile.Id,
                        "adding an earlier project preserves the existing project scope, selection, and camera");
                    Click("Open Entry.cs");
                    Click("Entry, Type");
                    var typedScene = board.CaptureNavigationState()!.Scene;
                    var oldGraph = board.Graph;
                    File.Delete(addedManifest);
                    PumpUntil(() => board.Graph != oldGraph && !board.Graph!.Children(WhiteboardGraph.Root).Any(node => node.Name == "Added"),
                        "removing an earlier project refreshes a file scene");
                    Require(board.CaptureNavigationState()!.Scene == typedScene, "an unchanged type stays selected after project order changes");

                    var extraSource = Path.Combine(workspace.FullName, "App", "Extra.cs");
                    using (File.Open(entryFile.Source!.Path, FileMode.Open, FileAccess.Read, FileShare.None))
                    {
                        File.WriteAllText(extraSource, "class ExtraType {}");
                        File.WriteAllText(addedManifest, "<Project />");
                        PumpUntil(() => board.Graph!.Children(liveProject).Any(node => node.Name == "Extra.cs") &&
                            board.Graph.Children(WhiteboardGraph.Root).Any(node => node.Name == "Added"),
                            "an active sharing lock does not block unrelated source and project changes");
                        Require(board.Graph!.LockedPaths.Contains(entryFile.Source!.Path), "the published refresh actually encountered the lock");
                        Require(board.CaptureNavigationState()!.Scene == typedScene, "a temporary sharing lock does not eject the active file scene");
                    }
                    Require(RefusesChangedPath(() => board.Graph!.Workspace.ReadSource(entryFile.Source!, default)),
                        "releasing the lock does not authorize a source jump from a cached snapshot");
                    PumpUntil(() => board.Graph!.LockedPaths.Count == 0,
                        "the map retries after the sharing lock clears without another filesystem mutation");
                    Require(board.CaptureNavigationState()!.Scene == typedScene, "retry preserves the active scene");

                    Click("Return to the previous view");
                    Click("Return to the previous view");
                    using (File.Open(entryFile.Source!.Path, FileMode.Open, FileAccess.Read, FileShare.None))
                    {
                        var beforeOverviewRefresh = board.Graph;
                        File.WriteAllText(addedSource, "class RefreshedType {}");
                        PumpUntil(() => board.Graph != beforeOverviewRefresh, "the overview refreshes while App source is locked");
                        OpenProject("App");
                        Require(board.Graph!.LockedPaths.Contains(entryFile.Source!.Path) &&
                            board.Graph.Children(liveProject).Any(node => node.Id == entryFile.Id),
                            "drilling in after an overview refresh reuses the last readable locked source");
                    }
                    PumpUntil(() => board.Graph!.LockedPaths.Count == 0 &&
                        board.Graph.Children(liveProject).Any(node => node.Id == entryFile.Id),
                        "reopening an affected project schedules recovery without another file event");
                    Click("Entry.cs, File");
                    Click("Open Entry.cs");
                    Click("Entry, Type");
                    typedScene = board.CaptureNavigationState()!.Scene;

                    var localProps = Path.Combine(workspace.FullName, "App", "Directory.Build.props");
                    const string defaults = "<Project><PropertyGroup><EnableDefaultCompileItems>{0}</EnableDefaultCompileItems></PropertyGroup></Project>";
                    File.WriteAllText(localProps, string.Format(defaults, "true"));
                    File.WriteAllText(Path.Combine(workspace.FullName, "Directory.Build.props"), string.Format(defaults, "false"));
                    var propsSource = Path.Combine(workspace.FullName, "App", "PropsReady.cs");
                    File.WriteAllText(propsSource, "class PropsReady {}");
                    PumpUntil(() => board.Graph!.Children(liveProject).Any(node => node.Name == "PropsReady.cs"), "local props take precedence");
                    using (File.Open(localProps, FileMode.Open, FileAccess.Read, FileShare.None))
                    using (File.Open(Path.Combine(workspace.FullName, "App", "App.csproj"), FileMode.Open, FileAccess.Read, FileShare.None))
                    {
                        File.Delete(propsSource);
                        PumpUntil(() => board.Graph!.LockedPaths.Contains(localProps) &&
                            !board.Graph.Children(liveProject).Any(node => node.Name == "PropsReady.cs"),
                            "locked local props and manifest do not block unrelated deletion");
                        Require(board.CaptureNavigationState()!.Scene == typedScene, "locked configuration preserves the last known source scope");
                    }
                    File.Delete(Path.Combine(workspace.FullName, "Directory.Build.props"));
                    Click("Return to the previous view");
                    Click("Live.cs, File");
                    Click("Open Live.cs");
                    File.Delete(addedAppSource);
                    PumpUntil(() => board.Scope == liveProject && !board.Graph!.Children(liveProject).Any(node => node.Name == "Live.cs"),
                        "deleting the displayed file returns to its project and removes its card");
                    Require(board.CaptureNavigationState()?.Scene.Selected is null, "live refresh clears a deleted file selection");
                    Click("Return to the previous view");
                    PumpUntil(() => board.Graph!.Children(WhiteboardGraph.Root).Any(node => node.Name == "Added"),
                        "the recreated project appears before opening it");
                    OpenProject("Added");
                    File.Delete(addedManifest);
                    PumpUntil(() => board.Scope == WhiteboardGraph.Root &&
                        !board.Graph!.Children(WhiteboardGraph.Root).Any(node => node.Name == "Added"),
                        "deleting the displayed project returns to the workspace and removes its card");

                    tabs.SelectedItem = aliasTab;
                    var movedProject = Directory.CreateDirectory(Path.Combine(root, "Moved"));
                    File.WriteAllText(Path.Combine(movedProject.FullName, "Moved.csproj"), "<Project />");
                    Directory.Move(movedProject.FullName, Path.Combine(workspace.FullName, "Moved"));
                    PumpUntil(() => board.Graph!.Children(WhiteboardGraph.Root).Any(node => node.Name == "Moved"),
                        "moving in a populated directory updates the background Whiteboard tab");
                    Require(tabs.SelectedItem == aliasTab, "a live refresh never activates the Whiteboard tab");
                    item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
                    Require(Find("Moved, Project").IsEnabled, "the refreshed project appears when returning to the board");

                    var replacedFile = entry.Source!.Path;
                    File.Move(replacedFile, replacedFile + ".old");
                    File.WriteAllText(replacedFile, "class ReplacementFile {} ");
                    Require(RefusesChangedPath(() => graph.Workspace.ReadSource(entry.Source, default)), "source jumps reject a replacement file at the same path");
                    var rootIdentity = MsBuildLocalFile.DirectoryIdentity(workspace.FullName)!.Value;
                    // A separate scope fixture avoids Explorer watcher handles pinning the test window's root.
                    var retired = Directory.CreateDirectory(Path.Combine(root, "Retired")).FullName;
                    File.WriteAllText(Path.Combine(retired, "Retired.csproj"), "<Project />");
                    var original = MsBuildLocalFile.DirectoryIdentity(retired)!.Value;
                    var retiredOverview = WhiteboardIndex.ScanProjects(new(retired, original), default);
                    Directory.Move(retired, retired + "-original");
                    Directory.CreateDirectory(retired);
                    Require(rootIdentity != original && RefusesChangedPath(() => WhiteboardIndex.ScanProjects(new(retired, original), default)),
                        "scan rejects a replacement workspace at the same path");
                    Require(RefusesChangedPath(() => retiredOverview.IndexProject(retiredOverview.Graph.Children(WhiteboardGraph.Root).Single().Id, default)),
                        "deferred source analysis rejects a workspace replaced after project discovery");
                }
                finally { window.Close(); }
            }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
        Console.WriteLine("PASS whiteboard opens from View and maps local projects, type references, and overloads");
    }

    private static void CheckRelationshipPixels(FrameworkElement shell, System.Windows.Shapes.Polygon triangle,
        System.Windows.Shapes.Path circle, System.Windows.Shapes.Polygon diamond, System.Windows.Shapes.Polyline arrow, string? capture)
    {
        var width = (int)Math.Ceiling(shell.ActualWidth);
        var height = (int)Math.Ceiling(shell.ActualHeight);
        var visible = Render();
        var pixels = Bytes(visible);
        var triangleCenter = triangle.Points[0] + ((triangle.Points[1] - triangle.Points[0]) + (triangle.Points[2] - triangle.Points[0])) / 3;
        var diamondCenter = diamond.Points[0] + (diamond.Points[2] - diamond.Points[0]) / 2;
        Check(triangle, triangleCenter, filled: false);
        Check(circle, ((EllipseGeometry)circle.Data).Center, filled: false);
        Check(diamond, diamondCenter, filled: true);
        Check(arrow, null, filled: false);
        if (!string.IsNullOrEmpty(capture))
        {
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(visible));
            using var file = File.Create(capture);
            png.Save(file);
        }

        void Check(System.Windows.Shapes.Shape marker, Point? sample, bool filled)
        {
            var opacity = marker.Opacity;
            marker.Opacity = 0;
            var hidden = Bytes(Render());
            marker.Opacity = opacity;
            Require(!pixels.AsSpan().SequenceEqual(hidden), $"{marker.GetType().Name} endpoint paints in the actual Whiteboard");
            if (sample is not { } point) return;
            var position = marker.TranslatePoint(point, shell);
            var (x, y) = ((int)position.X, (int)position.Y);
            Require(x >= 0 && x < width && y >= 0 && y < height, "the endpoint interior is within the rendered viewport");
            var offset = (y * width + x) * 4;
            Require(pixels.AsSpan(offset, 4).SequenceEqual(hidden.AsSpan(offset, 4)) != filled,
                $"{marker.GetType().Name} endpoint paints only the intended interior");
        }

        RenderTargetBitmap Render()
        {
            shell.UpdateLayout();
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(shell);
            return bitmap;
        }
        byte[] Bytes(RenderTargetBitmap bitmap)
        {
            var data = new byte[width * height * 4];
            bitmap.CopyPixels(data, width * 4, 0);
            return data;
        }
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
                var opening = window.OpenStartupPath(repo);
                PumpUntil(() => opening.IsCompleted, "real Builder workspace opens");
                opening.GetAwaiter().GetResult();
                var timer = System.Diagnostics.Stopwatch.StartNew();
                var menu = (MenuItem)window.FindName("ProjectWhiteboardItem");
                menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, menu));
                var tabs = (TabControl)window.FindName("DocumentTabs");
                var board = (ProjectWhiteboardView)((TabItem)tabs.SelectedItem).Content;
                PumpUntil(() => board.Graph is not null, "real Builder project discovery completes", 90000);
                var overviewTime = timer.Elapsed;
                Require(board.Graph!.Nodes.Values.All(n => n.Kind is MapKind.Workspace or MapKind.Project), "overview does not index real Builder source");
                Directory.CreateDirectory(captures);
                Capture("whiteboard-overview-compact.png");
                CheckOverviewFit(board, minimumZoom: .85);
                var boardTab = (TabItem)tabs.SelectedItem;
                var openingSource = window.OpenStartupPath(Path.Combine(repo, "README.md"));
                PumpUntil(() => openingSource.IsCompleted, "source tab opens before the background overview test");
                openingSource.GetAwaiter().GetResult();
                var sourceTab = (TabItem)tabs.SelectedItem;
                Require(sourceTab != boardTab, "the source is in a separate tab");
                tabs.SelectedItem = boardTab;
                Click("Reindex the opened folder");
                Layout(); // Arrange the loading banner at the old viewport size.
                tabs.SelectedItem = sourceTab;
                (width, height) = (1440, 760);
                Layout();
                PumpUntil(() => board.Graph is not null, "reindex publishes with the source tab selected", 90000);
                Layout();
                var measuredViewport = typeof(ProjectWhiteboardView).GetField("overviewViewport", BindingFlags.Instance | BindingFlags.NonPublic)!;
                Require(tabs.SelectedItem == sourceTab && ((Size)measuredViewport.GetValue(board)!).IsEmpty,
                    "a hidden overview does not spend time scoring or adopt its stale viewport");
                tabs.SelectedItem = boardTab;
                Capture("whiteboard-overview.png");
                CheckOverviewFit(board, minimumZoom: .95);
                Click("Builder.Core, Project");
                Click("Zoom out");
                var parentCamera = board.CaptureNavigationState()!.Scene;
                var parentCards = OverviewPositions();
                timer.Restart();
                Click("Open Builder.Core");
                PumpUntil(() => board.Graph!.Nodes.Values.Any(n => n.Kind == MapKind.File), "real Builder source indexing completes", 90000);
                var graph = board.Graph!;
                var catalog = graph.Nodes.Values.Single(n => n.Kind == MapKind.Type && n.Detail == "Builder.Core.SearchCatalog");
                var file = graph.Nodes.Values.Single(n => n.Kind == MapKind.Type && n.Detail == "Builder.Core.SearchFile");
                Require(graph.Edges.Contains(new(catalog.Id, file.Id, "Uses type")), "real SearchCatalog points to SearchFile");
                Require(graph.Nodes.Values.Any(n => n.Name == "Builder.Core" && n.Kind == MapKind.Project), "real project found");
                var coreTime = timer.Elapsed;
                Require(graph.Children(graph.Nodes.Values.Single(n => n.Kind == MapKind.Project && n.Name == "Builder.Windows").Id).Count == 0,
                    "opening Builder.Core does not index Builder.Windows");
                Capture("whiteboard-core-files.png");
                Click(Path.GetFileName(catalog.Source!.Path) + ", File");
                Click("Open " + Path.GetFileName(catalog.Source.Path));
                Click("SearchCatalog, Type");
                Capture("whiteboard-types.png");
                Click("Return to the previous view");
                Click("WorkspaceSearchIgnore.cs, File");
                Click("Open WorkspaceSearchIgnore.cs");
                Click("WorkspaceSearchIgnore, Type");
                var searchIgnore = graph.Children(board.Scope).Single(n => n.Name == "WorkspaceSearchIgnore");
                var rule = graph.Children(board.Scope).Single(n => n.Name == "Rule");
                Require(graph.Edges.Contains(new MapEdge(searchIgnore.Id, searchIgnore.Id, MapEdge.HasField)) &&
                    graph.Edges.Any(e => e.From == searchIgnore.Id && e.To == rule.Id && e.Verb == "Uses type"),
                    "real WorkspaceSearchIgnore stores a Parent and references Rule");
                var parentDiamond = Descendants(board).OfType<System.Windows.Shapes.Polygon>().Single(p => p.Points.Count == 4);
                var parentLoop = Descendants(board).OfType<System.Windows.Shapes.Polyline>().Single(p => p.Points[0] == parentDiamond.Points[2]);
                var ruleStem = Descendants(board).OfType<System.Windows.Shapes.Polyline>().Single(p => p.Points.Count == 2);
                var loopArea = new Rect(parentDiamond.Points[0], parentLoop.Points[2]);
                Require(!loopArea.Contains(ruleStem.Points[0]), "the loop uses a different port region than the connector to Rule");
                var frame = Render();
                var world = (Canvas)VisualTreeHelper.GetParent(parentLoop);
                var middle = parentDiamond.Points[0] + (parentDiamond.Points[2] - parentDiamond.Points[0]) / 2;
                var side = parentLoop.Points[1] + (parentLoop.Points[2] - parentLoop.Points[1]) / 2;
                parentDiamond.Opacity = parentLoop.Opacity = 0;
                var hidden = Render();
                parentDiamond.Opacity = parentLoop.Opacity = 1;
                foreach (var point in new[] { middle, side })
                {
                    var at = world.TranslatePoint(point, shell);
                    var region = new Int32Rect((int)at.X - 1, (int)at.Y - 1, 3, 3);
                    var shownPixels = new byte[36];
                    var hiddenPixels = new byte[36];
                    frame.CopyPixels(region, shownPixels, 12, 0);
                    hidden.CopyPixels(region, hiddenPixels, 12, 0);
                    Require(!shownPixels.SequenceEqual(hiddenPixels), "the real parent loop's diamond and stem paint in the canvas");
                }
                Capture("whiteboard-parent-loop.png");
                Click("Return to the previous view");
                (width, height) = (1270, 730);
                Click("Return to the previous view");
                Layout();
                Require(board.CaptureNavigationState()!.Scene == parentCamera && OverviewPositions().SequenceEqual(parentCards),
                    "returning after resize preserves the overview camera and card positions");
                (width, height) = (1440, 760);
                Click("Builder.Windows.Tests, Project");
                Click("Open Builder.Windows.Tests");
                PumpUntil(() => board.Graph!.Children(board.Scope).Any(n => n.Kind == MapKind.File), "real Builder.Windows.Tests source is indexed", 90000);
                Capture("whiteboard-windows-tests.png");
                Click("Return to the previous view");
                timer.Restart();
                Click("Builder.Windows, Project");
                Click("Open Builder.Windows");
                PumpUntil(() => board.Graph!.Children(board.Scope).Any(n => n.Kind == MapKind.File), "real Builder.Windows source is indexed", 90000);
                var windowsTime = timer.Elapsed;
                graph = board.Graph!;
                var query = graph.Nodes.Values.Single(n => n.Name.StartsWith("QueryRoslynAsync(", StringComparison.Ordinal));
                var definition = graph.Nodes.Values.Single(n => n.Name.StartsWith("DefinitionAsync(", StringComparison.Ordinal) && n.Detail.EndsWith(".CSharpLanguageServer", StringComparison.Ordinal));
                Require(graph.Edges.Contains(new(query.Id, definition.Id, "Calls")), "real Go to Definition call resolved");
                Console.WriteLine($"PASS live Builder checkout: overview {overviewTime.TotalMilliseconds:F0} ms; Builder.Core {coreTime.TotalSeconds:F2}s; Builder.Windows {windowsTime.TotalSeconds:F2}s");
                Capture("whiteboard-windows-files.png");
                Layout();
                var queryFile = Path.GetFileName(query.Source!.Path);
                Click(queryFile + ", File");
                Click("Open " + queryFile);
                Click("MainWindow, Type");
                var mainWindowPart = graph.Children(board.Scope).Single(n => n.Name == "MainWindow");
                Capture("whiteboard-mainwindow-type.png");
                ActivateCard(board, mainWindowPart);
                PumpUntil(() => tabs.SelectedItem is TabItem { Content: FileDocumentView { Document: not null } } tab &&
                    Equals(tab.Tag, query.Source.Path), "activating the partial MainWindow opens its declaring file");
                Capture("whiteboard-mainwindow-source.png");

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

    private static void ClickBoardAction(ProjectWhiteboardView board, string label)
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

    private static void ActivateCard(ProjectWhiteboardView board, MapNode node) =>
        // Both the completed double-click and keyboard Enter call this activation handler.
        typeof(ProjectWhiteboardView).GetMethod("Open", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(board, [node.Id]);

    private static void CheckOverviewFit(ProjectWhiteboardView board, double minimumZoom)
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
        Require(cards.Length == 10 && shapes.Length == 32,
            $"overview renders all ten Builder project cards and sixteen connectors with arrowheads (found {cards.Length} cards and {shapes.Length} polylines)");
        Require(strokes.All(stroke => stroke.Length == 1), "project overview draws every reference as a single straight segment");
        Require(cards.All(card => card.Background is { Opacity: > .65 and < .95 } && card.Opacity == 1 &&
            Panel.GetZIndex(card) > Panel.GetZIndex(shapes[0])), "only the card fill is translucent, above the connectors");
        var pairs = strokes.Select(stroke => (From: Nearest(stroke[0].First), To: Nearest(stroke[^1].Second))).ToArray();
        var graph = board.Graph!;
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
        Require(camera.Zoom >= minimumZoom && crossings + underpasses <= 4,
            $"the Builder fixture fits at {minimumZoom:P0} or higher with at most four line or card intersections combined");
        var windowsTests = Array.IndexOf(names, "Builder.Windows.Tests");
        Require(strokes.Where((_, i) => pairs[i].From != windowsTests && pairs[i].To != windowsTests)
            .All(stroke => !WhiteboardEdgeRoute.Intersects(boxes[windowsTests], stroke[0].First, stroke[0].Second)),
            "unrelated lines do not intersect Builder.Windows.Tests");
        if (underpasses > 0) CheckUnderpassPixels();
        foreach (var (parent, leaf) in new[] { ("Builder.Core", "Builder.Core.Tests"), ("Builder.Windows", "Builder.Windows.Tests") })
        {
            var neighbor = Array.IndexOf(names, parent);
            var test = Array.IndexOf(names, leaf);
            var nearest = Enumerable.Range(0, boxes.Length).Where(i => i != test).MinBy(i => Gap(boxes[i], boxes[test]));
            Require(nearest == neighbor,
                $"{leaf} is closest to {parent}, its only neighbor in the dependency graph (gap {Gap(boxes[neighbor], boxes[test]):F2}; closest {names[nearest]} at {Gap(boxes[nearest], boxes[test]):F2})");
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
            var stems = shapes.Where((_, i) => i % 2 == 0).ToArray();
            var samples = new List<Int32Rect>();
            for (var i = 0; i < stems.Length; i++)
            for (var j = 0; j < boxes.Length; j++)
            {
                if (j == pairs[i].From || j == pairs[i].To) continue;
                var interior = boxes[j];
                interior.Inflate(-7, -7);
                var (start, end) = strokes[i][0];
                for (var step = 1; step < 40; step++)
                {
                    var point = start + (end - start) * (step / 40d);
                    if (!interior.Contains(point)) continue;
                    var pixel = world.TranslatePoint(point, viewport);
                    samples.Add(new((int)pixel.X - 1, (int)pixel.Y - 1, 3, 3));
                }
            }
            var shown = Render();
            try
            {
                foreach (var stem in stems) stem.Visibility = Visibility.Hidden;
                var hidden = Render();
                var a = new byte[36];
                var b = new byte[36];
                Require(samples.Any(region =>
                {
                    shown.CopyPixels(region, a, 12, 0);
                    hidden.CopyPixels(region, b, 12, 0);
                    return !a.SequenceEqual(b);
                }), "an underpass changes painted pixels inside a project card");
            }
            finally { foreach (var stem in stems) stem.Visibility = Visibility.Visible; }

            RenderTargetBitmap Render()
            {
                viewport.UpdateLayout();
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(visible.Width), (int)Math.Ceiling(visible.Height), 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(viewport);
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
