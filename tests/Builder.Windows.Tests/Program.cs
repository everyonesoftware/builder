using System.Diagnostics;
using System.IO;
using System.Windows.Automation;
using Builder.Extensions.Lsp;
using Builder.Extensions.Rust;

if (args is ["serve"])
{
    var connection = new LspConnection(Console.OpenStandardInput(), Console.OpenStandardOutput());
    while (await connection.ReadAsync() is { } message)
    {
        if (!message.TryGetProperty("id", out var id)) continue;
        object? result = message.GetProperty("method").GetString() switch
        {
            "initialize" => new { capabilities = new { semanticTokensProvider = new { legend = new { tokenTypes = new[] { "keyword" } } } } },
            "textDocument/semanticTokens/full" => new { data = new[] { 0, 0, 7, 0, 0 } },
            _ => null,
        };
        await connection.WriteAsync(new { jsonrpc = "2.0", id, result });
    }
    return;
}
if (args is ["--rust-toolchain", var rustArchive])
{
    await RustToolchainChecks.RunAsync(rustArchive);
    return;
}
if (args is ["--rust-lsp", var rustAnalyzer])
{
    await RustLspChecks.RunAsync(rustAnalyzer);
    return;
}
if (args is ["--extension-host", var fixture])
{
    ExtensionChecks.HoldWorker(fixture);
    return;
}
if (args is ["--editing-host", var settings, var source])
{
    NativeEditing.Host(settings, source);
    return;
}
if (args is ["--workspace-host", var workspaceSettings, var expectedWorkspace, .. var startup])
{
    DocumentViews.HoldWorkspace(workspaceSettings, expectedWorkspace, startup);
    return;
}
if (args.FirstOrDefault() == "--whiteboard-repo")
{
    if (args is not [_, var repo, var captures])
        throw new ArgumentException("Pass --whiteboard-repo <Builder checkout> <captures directory> for offline overview and file captures. Use --whiteboard-live for Roslyn coverage.");
    WhiteboardChecks.InspectBuilderCheckout(Path.GetFullPath(repo), Path.GetFullPath(captures));
    return;
}

if (args.Length != 1 && !(args.Length == 2 && args[1] == "--installed-smoke"))
    throw new ArgumentException("Pass the path to Builder.exe [--installed-smoke], --render-only, or --roslyn-live.");
var root = Directory.CreateTempSubdirectory("builder-ui-").FullName;
var failed = false;
try
{
    if (args[0] is "--rust-workspace-graph" or "--render-only") RustWorkspaceGraphChecks.Run(root);
    if (args[0] == "--rust-workspace-graph") return;
    if (args[0] is "--rust-extension" or "--rust-extension-live")
    {
        DocumentViews.CheckRustExtension(root, live: args[0] == "--rust-extension-live");
        return;
    }
    if (args[0] is "--code-structure" or "--render-only") CodeStructureChecks.Run(root);
    if (args[0] == "--code-structure") return;
    if (args[0] is "--oak" or "--render-only") await OakChecks.RunAsync();
    if (args[0] == "--oak") return;
    if (args[0] == "--oak-live")
    {
        await OakChecks.RunLiveAsync();
        return;
    }
    if (args[0] is "--whiteboard-approval" or "--render-only") WhiteboardChecks.CheckLanguageServerApproval(root);
    if (args[0] == "--whiteboard-approval") return;
    if (args[0] is "--project-whiteboard" or "--render-only") WhiteboardChecks.CheckRendering(root);
    if (args[0] == "--project-whiteboard") return;
    if (args[0] is "--workspace-search" or "--long-lines")
    {
        DocumentViews.Check(root, args[0]);
        return;
    }
    if (args[0] == "--json")
    {
        ExtensionChecks.CheckJsonWorker(root);
        DocumentViews.Check(root, "--json");
        return;
    }
    if (args[0] is "--workspace-actions" or "--document-views" or "--new-file" or "--document-breadcrumbs" or "--web-script" or "--powershell" or "--compose" or "--markdown" or "--go" or "--workspace-extensions" or "--workspace-recovery" or "--file-menu-hover" or "--markdown-icon" or "--terminal-selection" or "--terminal-automation" or "--extension-artwork" or "--extension-modes" or "--extension-modes-native")
    {
        DocumentViews.Check(root, args[0] == "--document-views" ? null : args[0]);
        return;
    }
    if (args[0] is "--csharp-project" or "--roslyn-live" or "--whiteboard-live")
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var roslynSettings = Path.Combine(root, "installed-roslyn");
        InstalledRoslyn.CopyTo(roslynSettings);
        var roslyn = await Builder.Extensions.CSharp.RoslynToolchain.InstallAsync(roslynSettings,
            timeout.Token);
        var whiteboardOnly = args[0] == "--whiteboard-live";
        if (!whiteboardOnly) await RoslynLanguageServerChecks.RunAsync(roslyn, root);
        DocumentViews.Check(root, whiteboardOnly ? "--whiteboard-live" : "--roslyn-live", roslyn);
        return;
    }
    if (args[0] == "--editing-smoke")
    {
        NativeEditing.Check(root);
        return;
    }
    if (args[0] == "--viewport-editing")
    {
        ViewportEditing.Check(root);
        return;
    }
    if (args[0] == "--document-wheel")
    {
        ViewportRendering.CheckWheel(root);
        return;
    }
    if (args[0] == "--word-occurrences")
    {
        WordOccurrenceChecks.Run(root);
        return;
    }
    var installedSmoke = args.Length == 2;
    if (!installedSmoke)
    {
        ReleaseChecks.Run();
        ExtensionChecks.Run(root);
        GoToolchainChecks.RunAsync().GetAwaiter().GetResult();
        RoslynToolchainChecks.RunAsync().GetAwaiter().GetResult();
        ViewportRendering.Check(root);
        ViewportRendering.CheckWheel(root);
        ViewportEditing.Check(root);
        WordOccurrenceChecks.Run(root);
        DocumentViews.Check(root);
        if (args[0] == "--render-only") return;
    }
    var executable = Path.GetFullPath(args[0]);
    var nested = Directory.CreateDirectory(Path.Combine(root, "Nested")).FullName;
    var text = "Builder fixture — 世界\r\n" + new string('x', 250) + "\n" +
        string.Join('\n', Enumerable.Range(1, 500).Select(i => $"Line {i:000}"));
    var file = Path.Combine(nested, "message.txt");
    File.WriteAllText(file, text);
    if (installedSmoke)
    {
        CheckApp(executable, file, window =>
        {
            WaitFor(() => ViewerText(window) == text ? window : null, "installed Builder displaying its fixture");
        }, requireGracefulExit: true);
        Console.WriteLine("PASS installed Builder launched, displayed its fixture, and closed cleanly");
        return;
    }

    var other = Path.Combine(nested, "other.txt");
    File.WriteAllText(other, "Picked separately");
    var binary = Path.Combine(root, "binary.bin");
    File.WriteAllBytes(binary, [0, 1, 2]);
    for (var i = 0; i < 80; i++)
        File.WriteAllText(Path.Combine(root, $"wide-{i:00}-{new string('w', 80)}.txt"), "");

    CheckApp(executable, null, window =>
    {
        var logo = WaitFor(() => Find(window, AutomationElement.AutomationIdProperty, "TitleBarLogo"), "Builder title-bar logo");
        var menu = WaitFor(() => Find(window, AutomationElement.AutomationIdProperty, "FileMenu"), "title-bar File menu");
        var logoBounds = logo.Current.BoundingRectangle;
        var menuBounds = menu.Current.BoundingRectangle;
        Check(logoBounds.Right < menuBounds.Left && Math.Abs((logoBounds.Top + logoBounds.Bottom) -
            (menuBounds.Top + menuBounds.Bottom)) < 4, "Logo and File must share the same title-bar row");
        NativeWheel.CheckMaximizeHitTarget((nint)window.Current.NativeWindowHandle);
        var caption = (WindowPattern)window.GetCurrentPattern(WindowPattern.Pattern);
        caption.SetWindowVisualState(WindowVisualState.Maximized);
        WaitFor(() => caption.Current.WindowVisualState == WindowVisualState.Maximized ? window : null, "native maximized state");
        caption.SetWindowVisualState(WindowVisualState.Normal);
        WaitFor(() => caption.Current.WindowVisualState == WindowVisualState.Normal ? window : null, "native restored state");
        ChoosePath(window, "OpenFolderItem", "Open Folder in Builder", root);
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
        InvokeMenuItem(window, "ExtensionsItem", "ViewMenu");
        var closeExtensions = WaitFor(() => Find(window, AutomationElement.NameProperty, "Close Extensions"), "Close Extensions button");
        Check(Find(window, AutomationElement.AutomationIdProperty, "Explorer") is not null, "Extensions keeps the Explorer visible");
        ((InvokePattern)closeExtensions.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        WaitFor(() => ViewerText(window) == text && pattern.Current.VerticalScrollPercent >= 99.9 ? scroll : null,
            "Extensions closes back to the same document and scroll offset");
        Console.WriteLine("PASS View → Extensions and document restoration");
        InvokeMenuItem(window, "AboutItem");
        WaitFor(() => Find(window, AutomationElement.AutomationIdProperty, "AboutRepository"), "About repository link");
        var version = FileVersionInfo.GetVersionInfo(executable).ProductVersion?.Split('+')[0];
        WaitFor(() => Find(window, AutomationElement.NameProperty, version!), "About version from the running build");
        var updates = WaitFor(() => Find(window, AutomationElement.AutomationIdProperty, "AboutUpdateStatus"), "About update status");
        WaitFor(() => updates.Current.Name.StartsWith("Checking", StringComparison.Ordinal) ? null : updates,
            "terminal About update status", TimeSpan.FromSeconds(10));
        if (updates.Current.Name.StartsWith("Couldn", StringComparison.Ordinal))
            WaitFor(() => Find(window, AutomationElement.AutomationIdProperty, "AboutReleasesLink"), "GitHub Releases fallback link");
        var closeAbout = WaitFor(() => Find(window, AutomationElement.NameProperty, "Close About Builder"), "Close About button");
        ((InvokePattern)closeAbout.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        WaitFor(() => ViewerText(window) == text && pattern.Current.VerticalScrollPercent >= 99.9 ? scroll : null,
            "About closes back to the same document and scroll offset");
        Console.WriteLine("PASS About document, installed version and document restoration");
        ChoosePath(window, "OpenFileItem", "Open File in Builder", other);
        WaitFor(() => ViewerText(window) == "Picked separately" ? window : null, "file picked from Open File dialog");
        var tabs = WaitFor(() => Find(window, AutomationElement.AutomationIdProperty, "DocumentTabs"), "document tabs");
        var originalTab = WaitFor(() => Find(tabs, AutomationElement.NameProperty, "message.txt"), "first file still open");
        var otherTab = WaitFor(() => Find(tabs, AutomationElement.NameProperty, "other.txt"), "second file tab");
        ((SelectionItemPattern)originalTab.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        WaitFor(() => ViewerText(window) == text && pattern.Current.VerticalScrollPercent >= 99.9 ? scroll : null,
            "selecting the first tab restores its file and scroll position");
        var closeOther = WaitFor(() => Find(otherTab, AutomationElement.NameProperty, "Close other.txt"), "second file close button");
        ((InvokePattern)closeOther.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        WaitFor(() => Find(tabs, AutomationElement.NameProperty, "other.txt") is null && ViewerText(window) == text ? tabs : null,
            "closing the background tab leaves the selected file open");
        CheckRecentFlyout(window, "OpenFileItem", other);
        WaitFor(() => ViewerText(window) == "Picked separately" ? window : null, "recent file reopened without the picker");
        CheckRecentFlyout(window, "OpenFolderItem", root);
        WaitFor(() => Find(tree, AutomationElement.NameProperty, "Nested") is not null ? tree : null,
            "recent folder reopened without the picker");
        folder = WaitFor(() => Find(tree, AutomationElement.NameProperty, "Nested"), "reopened nested folder");
        ((ExpandCollapsePattern)folder.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
        item = WaitFor(() => Find(tree, AutomationElement.NameProperty, "message.txt"), "reopened nested file");
        Console.WriteLine("PASS right-hand recent flyouts, top-edge alignment and quick reopen");
        ((SelectionItemPattern)item.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        WaitFor(() => ViewerText(window) == text ? window : null, "reselect nested file after using picker");
        var bad = WaitFor(() => Find(tree, AutomationElement.NameProperty, "binary.bin"), "binary file tree item");
        ((SelectionItemPattern)bad.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        WaitFor(() => Find(window, AutomationElement.NameProperty, "This file contains non-text control characters."), "binary file error");
        Check(ViewerText(window) == "", "Previous document clears on failed open");

        Console.WriteLine("PASS Windows folder and file pickers, lazy tree, Unicode text, scrolling and binary error");
        InvokeMenuItem(window, "ExitItem");
    }, expectMenuExit: true);
    Console.WriteLine("PASS File → Exit closed Builder cleanly");

    CheckApp(executable, file, window =>
    {
        WaitFor(() => ViewerText(window) == text ? window : null, "standalone text file");
        Console.WriteLine("PASS Windows standalone text file");
    });
}
catch { failed = true; throw; }
finally
{
    for (var attempt = 0; ; attempt++)
    {
        try { Directory.Delete(root, recursive: true); break; }
        catch (IOException) when (attempt < 20) { await Task.Delay(100); }
        catch (IOException) when (failed) { break; }
    }
}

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
    // The virtualized tree can revise its measured extent after the scroll event.
    Thread.Sleep(150);
    Check(scroll.Current.HorizontalScrollPercent == horizontal, $"Plain wheel must not scroll {name} horizontally");
    var vertical = scroll.Current.VerticalScrollPercent;
    NativeWheel.Run(window, x, y, -120, shift: true, () =>
        WaitFor(() => scroll.Current.HorizontalScrollPercent > Math.Max(0, horizontal) ? pane : null, $"Shift+wheel right in {name}"));
    Thread.Sleep(150);
    var actualVertical = scroll.Current.VerticalScrollPercent;
    Check(actualVertical == vertical, $"Shift+wheel must not scroll {name} vertically ({vertical} → {actualVertical})");
    var right = scroll.Current.HorizontalScrollPercent;
    NativeWheel.Run(window, x, y, 120, shift: true, () =>
        WaitFor(() => scroll.Current.HorizontalScrollPercent < right ? pane : null, $"Shift+wheel left in {name}"));
    Thread.Sleep(150);
    Check(scroll.Current.VerticalScrollPercent == vertical, $"Shift+wheel must not scroll {name} vertically");
}

static AutomationElement? Find(AutomationElement parent, AutomationProperty property, string value) =>
    parent.FindFirst(TreeScope.Descendants, new PropertyCondition(property, value));

static AutomationElement WaitFor(Func<AutomationElement?> get, string description, TimeSpan? timeout = null)
{
    var timer = Stopwatch.StartNew();
    do
    {
        var result = get();
        if (result is not null) return result;
        Thread.Sleep(40);
    } while (timer.Elapsed < (timeout ?? TimeSpan.FromSeconds(5)));
    throw new InvalidOperationException($"Timed out waiting for {description}.");
}

static void ChoosePath(AutomationElement window, string button, string title, string path)
{
    var invoke = FindMenuItem(window, button);
    // Invoke can wait until a modal dialog closes; keep the automation thread free to drive it.
    var activation = Task.Run(() => ((InvokePattern)invoke.GetCurrentPattern(InvokePattern.Pattern)).Invoke());
    var dialog = WaitFor(() => Find(window, AutomationElement.NameProperty, title), title);
    if (button == "OpenFileItem")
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

static void CheckRecentFlyout(AutomationElement window, string parentId, string path)
{
    var parent = FindMenuItem(window, parentId);
    var bounds = parent.Current.BoundingRectangle;
    var label = parentId == "OpenFileItem" ? "Recent files" : "Recent folders";
    AutomationElement FindChevron() => WaitFor(() => parent.FindFirst(TreeScope.Descendants, new AndCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
        new PropertyCondition(AutomationElement.NameProperty, label))), $"{label} chevron");
    ((InvokePattern)FindChevron().GetCurrentPattern(InvokePattern.Pattern)).Invoke();
    WaitFor(() => Find(parent, AutomationElement.NameProperty, path), $"recent item for {parentId}");
    ((InvokePattern)FindChevron().GetCurrentPattern(InvokePattern.Pattern)).Invoke();
    var entry = WaitFor(() => Find(parent, AutomationElement.NameProperty, path), $"recent item after invoking the expanded {label} chevron");
    var recent = entry.Current.BoundingRectangle;
    Check(recent.Left >= bounds.Right && Math.Abs(recent.Top - bounds.Top) <= 2 && recent.Height > bounds.Height,
        "First recent entry should begin at the top edge of its normal-height picker and extend downward");
    ((InvokePattern)entry.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
}

static AutomationElement FindMenuItem(AutomationElement window, string id, string menuId = "FileMenu")
{
    var menu = WaitFor(() => Find(window, AutomationElement.AutomationIdProperty, menuId), menuId);
    ((ExpandCollapsePattern)menu.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
    return WaitFor(() => Find(menu, AutomationElement.AutomationIdProperty, id), id);
}

static void InvokeMenuItem(AutomationElement window, string id, string menuId = "FileMenu") =>
    ((InvokePattern)FindMenuItem(window, id, menuId).GetCurrentPattern(InvokePattern.Pattern)).Invoke();

static void InvokeListItem(AutomationElement dialog, string name)
{
    var item = WaitFor(() => dialog.FindAll(TreeScope.Descendants,
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem)).Cast<AutomationElement>()
        .FirstOrDefault(element => element.Current.Name == name || Path.GetFileNameWithoutExtension(element.Current.Name) == name),
        $"native picker item {name}");
    ((InvokePattern)item.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
}

static void CheckApp(string executable, string? path, Action<AutomationElement> test, bool requireGracefulExit = false, bool expectMenuExit = false)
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
            if (app.MainWindowTitle != "Builder" || app.MainWindowHandle == IntPtr.Zero) return null;
            var candidate = AutomationElement.FromHandle(app.MainWindowHandle);
            return Find(candidate, AutomationElement.AutomationIdProperty, "Explorer") is null ? null : candidate;
        }, "Builder window");
        test(window);
        if (expectMenuExit && (!app.WaitForExit(5000) || app.ExitCode != 0))
            throw new InvalidOperationException("Builder did not close cleanly through File → Exit.");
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