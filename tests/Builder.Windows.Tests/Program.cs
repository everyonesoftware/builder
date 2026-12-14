using System.Diagnostics;
using System.IO;
using System.Windows.Automation;

if (args.Length != 1 && !(args.Length == 2 && args[1] == "--installed-smoke"))
    throw new ArgumentException("Pass the path to Builder.exe [--installed-smoke] or --render-only.");
var root = Directory.CreateTempSubdirectory("builder-ui-").FullName;
try
{
    ViewportRendering.Check(root);
    if (args[0] == "--render-only") return;
    var executable = Path.GetFullPath(args[0]);
    var nested = Directory.CreateDirectory(Path.Combine(root, "Nested")).FullName;
    var text = "Builder fixture — 世界\r\n" + new string('x', 250) + "\n" +
        string.Join('\n', Enumerable.Range(1, 500).Select(i => $"Line {i:000}"));
    var file = Path.Combine(nested, "message.txt");
    File.WriteAllText(file, text);
    var other = Path.Combine(nested, "other.txt");
    File.WriteAllText(other, "Picked separately");
    var binary = Path.Combine(root, "binary.bin");
    File.WriteAllBytes(binary, [0, 1, 2]);
    for (var i = 0; i < 80; i++)
        File.WriteAllText(Path.Combine(root, $"wide-{i:00}-{new string('w', 80)}.txt"), "");

    if (args.Length == 2)
    {
        CheckApp(executable, file, window =>
        {
            WaitFor(() => ViewerText(window) == text ? window : null, "installed Builder displaying its fixture");
        }, requireGracefulExit: true);
        Console.WriteLine("PASS installed Builder launched, displayed its fixture, and closed cleanly");
        return;
    }

    CheckApp(executable, null, window =>
    {
        ChoosePath(window, "Open Folder", "Open Folder in Builder", root);
        var tree = WaitFor(() => Find(window, AutomationElement.AutomationIdProperty, "Explorer"), "folder tree");
        var folder = WaitFor(() => Find(tree, AutomationElement.NameProperty, "Nested"), "nested folder");
        Check(Find(tree, AutomationElement.NameProperty, "message.txt") is null, "Unexpanded folder does not expose its files");
        ((ExpandCollapsePattern)folder.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
        var item = WaitFor(() => Find(tree, AutomationElement.NameProperty, "message.txt"), "nested file");
        ((SelectionItemPattern)item.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        WaitFor(() => ViewerText(window) == text ? window : null, "selected UTF-8 file in custom viewer");
        var scroll = WaitFor(() => Find(window, AutomationElement.AutomationIdProperty, "DocumentScroll"), "document scroll area");
        var pattern = (ScrollPattern)scroll.GetCurrentPattern(ScrollPattern.Pattern);
        Check(pattern.Current.HorizontallyScrollable, "A long line can scroll horizontally");
        Check(pattern.Current.VerticallyScrollable, "Long document can scroll vertically");
        var handle = (nint)window.Current.NativeWindowHandle;
        NativeWheel.Focus(handle);
        CheckWheel(handle, scroll, "document pane");
        CheckWheel(handle, tree, "folder tree");
        Console.WriteLine("PASS Shift+wheel horizontal and plain wheel vertical in both panes");
        pattern.SetScrollPercent(ScrollPattern.NoScroll, 100);
        WaitFor(() => pattern.Current.VerticalScrollPercent >= 99.9 ? scroll : null, "scroll to the end of a long document");
        ChoosePath(window, "Open File", "Open File in Builder", other);
        WaitFor(() => ViewerText(window) == "Picked separately" ? window : null, "file picked from Open File dialog");
        ((SelectionItemPattern)item.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        WaitFor(() => ViewerText(window) == text ? window : null, "reselect nested file after using picker");
        var bad = WaitFor(() => Find(tree, AutomationElement.NameProperty, "binary.bin"), "binary file tree item");
        ((SelectionItemPattern)bad.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        WaitFor(() => Find(window, AutomationElement.NameProperty, "This file contains non-text control characters."), "binary file error");
        Check(ViewerText(window) == "", "Previous document clears on failed open");

        Console.WriteLine("PASS Windows folder and file pickers, lazy tree, Unicode text, scrolling and binary error");
    });

    CheckApp(executable, file, window =>
    {
        WaitFor(() => ViewerText(window) == text ? window : null, "standalone text file");
        Console.WriteLine("PASS Windows standalone text file");
    });
}
finally { Directory.Delete(root, recursive: true); }

static string? ViewerText(AutomationElement window)
{
    var viewport = Find(window, AutomationElement.AutomationIdProperty, "TextViewport");
    return viewport?.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern) == true
        ? ((ValuePattern)pattern).Current.Value : null;
}

static void CheckWheel(nint window, AutomationElement pane, string name)
{
    var scroll = (ScrollPattern)pane.GetCurrentPattern(ScrollPattern.Pattern);
    var bounds = pane.Current.BoundingRectangle;
    var x = (int)(bounds.Left + bounds.Width / 2);
    var y = (int)(bounds.Top + bounds.Height / 2);
    scroll.SetScrollPercent(ScrollPattern.NoScroll, 0);
    WaitFor(() => scroll.Current.VerticalScrollPercent == 0 ? pane : null, $"{name} at top");
    var horizontal = scroll.Current.HorizontalScrollPercent;
    NativeWheel.Run(window, x, y, -120, shift: false, () =>
        WaitFor(() => scroll.Current.VerticalScrollPercent > 0 ? pane : null, $"plain wheel down in {name}"));
    Check(scroll.Current.HorizontalScrollPercent == horizontal, $"Plain wheel must not scroll {name} horizontally");
    var vertical = scroll.Current.VerticalScrollPercent;
    NativeWheel.Run(window, x, y, -120, shift: true, () =>
        WaitFor(() => scroll.Current.HorizontalScrollPercent > Math.Max(0, horizontal) ? pane : null, $"Shift+wheel right in {name}"));
    Check(scroll.Current.VerticalScrollPercent == vertical, $"Shift+wheel must not scroll {name} vertically");
    var right = scroll.Current.HorizontalScrollPercent;
    NativeWheel.Run(window, x, y, 120, shift: true, () =>
        WaitFor(() => scroll.Current.HorizontalScrollPercent < right ? pane : null, $"Shift+wheel left in {name}"));
    Check(scroll.Current.VerticalScrollPercent == vertical, $"Shift+wheel must not scroll {name} vertically");
}

static AutomationElement? Find(AutomationElement parent, AutomationProperty property, string value) =>
    parent.FindFirst(TreeScope.Descendants, new PropertyCondition(property, value));

static AutomationElement WaitFor(Func<AutomationElement?> get, string description)
{
    var timer = Stopwatch.StartNew();
    do
    {
        var result = get();
        if (result is not null) return result;
        Thread.Sleep(40);
    } while (timer.Elapsed < TimeSpan.FromSeconds(5));
    throw new InvalidOperationException($"Timed out waiting for {description}.");
}

static void ChoosePath(AutomationElement window, string button, string title, string path)
{
    var invoke = WaitFor(() => Find(window, AutomationElement.NameProperty, button), button);
    // Invoke can wait until a modal dialog closes; keep the automation thread free to drive it.
    var activation = Task.Run(() => ((InvokePattern)invoke.GetCurrentPattern(InvokePattern.Pattern)).Invoke());
    var dialog = WaitFor(() => Find(window, AutomationElement.NameProperty, title), title);
    if (button == "Open File")
    {
        InvokeListItem(dialog, "Nested");
        InvokeListItem(dialog, Path.GetFileNameWithoutExtension(path));
    }
    else
    {
        var field = WaitFor(() => dialog.FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit))
            .Cast<AutomationElement>().FirstOrDefault(element => element.TryGetCurrentPattern(ValuePattern.Pattern, out _) &&
                element.Current.Name.StartsWith("Folder", StringComparison.Ordinal)), "native folder path field");
        field.SetFocus();
        ((ValuePattern)field.GetCurrentPattern(ValuePattern.Pattern)).SetValue(path);
        var accept = WaitFor(() => dialog.FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.AutomationIdProperty, "1"),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button))), "native folder picker confirmation");
        ((InvokePattern)accept.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
    }
    activation.GetAwaiter().GetResult();
    try { WaitFor(() => Find(window, AutomationElement.NameProperty, title) is null ? window : null, $"{title} to close"); }
    catch (InvalidOperationException)
    {
        foreach (AutomationElement element in dialog.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text)))
            Console.Error.WriteLine($"Dialog text: {element.Current.Name}");
        throw;
    }
}

static void InvokeListItem(AutomationElement dialog, string name)
{
    var item = WaitFor(() => dialog.FindAll(TreeScope.Descendants,
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem)).Cast<AutomationElement>()
        .FirstOrDefault(element => element.Current.Name == name || Path.GetFileNameWithoutExtension(element.Current.Name) == name),
        $"native picker item {name}");
    ((InvokePattern)item.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
}

static void CheckApp(string executable, string? path, Action<AutomationElement> test, bool requireGracefulExit = false)
{
    var info = new ProcessStartInfo(executable) { UseShellExecute = false };
    if (path is not null) info.ArgumentList.Add(path);
    using var app = Process.Start(info) ?? throw new InvalidOperationException("Builder did not start.");
    try
    {
        var window = WaitFor(() =>
        {
            app.Refresh();
            if (app.HasExited) throw new InvalidOperationException($"Builder exited with code {app.ExitCode}.");
            return app.MainWindowHandle == IntPtr.Zero ? null : AutomationElement.FromHandle(app.MainWindowHandle);
        }, "Builder window");
        test(window);
        if (requireGracefulExit && (!app.CloseMainWindow() || !app.WaitForExit(5000) || app.ExitCode != 0))
            throw new InvalidOperationException("Installed Builder did not close cleanly.");
    }
    finally
    {
        if (!app.HasExited)
        {
            app.CloseMainWindow();
            if (!app.WaitForExit(3000)) { app.Kill(); app.WaitForExit(); }
        }
    }
}

static void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
}