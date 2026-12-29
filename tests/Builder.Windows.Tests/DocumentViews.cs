using Builder.Extensions.CSharp;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Builder.Extensions.Compose;
using Builder.Extensions.Markdown;
using Builder.Windows;
using Builder.Windows.Extensions;
using ExtensionApi = Builder.Extensions.Api;

internal static partial class DocumentViews
{
    internal static void Check(string root, string? languageOnly = null, string? roslynExecutable = null)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
                if (languageOnly is null or "--roslyn-live") CSharpSetupDialogChecks.Run();
                if (languageOnly is "--workspace-actions" or "--document-breadcrumbs" or "--workspace-extensions" or "--workspace-recovery" or "--file-menu-hover" or "--markdown-icon" or "--extension-artwork" or "--extension-modes" or "--extension-modes-native" or "--roslyn-live" or "--whiteboard-live") LoadFluentTheme();
                if (languageOnly is "--workspace-search" or "--new-file") LoadFluentTheme();
                var settings = Path.Combine(root, languageOnly is "--roslyn-live" or "--whiteboard-live" ? "installed-roslyn" : "settings");
                var window = new MainWindow(settings);
                try
                {
                    if (languageOnly is not null)
                    {
                        if (languageOnly == "--workspace-actions") CheckWorkspaceActions(window, root);
                        else if (languageOnly == "--new-file")
                        {
                            CheckFileMenuOrder(window);
                            CheckNewFileTabBar(window);
                            CheckSaveUntitled(window, root);
                        }
                        else if (languageOnly == "--long-lines") CheckLongLines(window, root);
                        else if (languageOnly == "--workspace-search")
                        {
                            CheckLargeSearch(window, root);
                            CheckSearchTabs(window, root);
                        }
                        else if (languageOnly == "--go") CheckGo(window, root, settings, nativeDialog: true);
                        else if (languageOnly == "--workspace-extensions")
                        {
                            CheckLiveWorkspaceExtensions(root);
                            CheckLiveGoIdle(root);
                            CheckWorkspaceExtensions(window, root, settings);
                        }
                        else if (languageOnly == "--file-menu-hover") CheckPickerHover((MenuItem)window.FindName("FileMenu"));
                        else if (languageOnly == "--workspace-recovery") CheckWorkspaceRecovery(root);
                        else if (languageOnly == "--document-breadcrumbs") CheckDocumentBreadcrumbs(window, root);
                        else if (languageOnly == "--markdown-icon") CheckMarkdownIcon(window);
                        else if (languageOnly == "--terminal-selection") TerminalSelectionTests.Run();
                        else if (languageOnly == "--terminal-automation") TerminalSelectionTests.RunAutomation();
                        else if (languageOnly == "--extension-artwork") CheckExtensionArtwork(window, root);
                        else if (languageOnly is "--roslyn-live" or "--whiteboard-live")
                            CheckCSharpProjectCommands(window, root, roslynExecutable, whiteboardOnly: languageOnly == "--whiteboard-live");
                        else if (languageOnly is "--extension-modes" or "--extension-modes-native")
                        {
                            CheckExtensionModes(root, languageOnly == "--extension-modes-native");
                            CheckExtensionModeScope(root);
                            CheckGoModeLaunchGate(root);
                            CheckGoStartsWhileFolderScanIsPending(root);
                            CheckAlwaysGoProcessRetry(root);
                        }
                        else if (languageOnly == "--compose") CheckCompose(window, root, settings);
                        else if (languageOnly == "--markdown") CheckMarkdown(window, root, settings);
                        else if (languageOnly == "--json") CheckJson(window, root, settings);
                        else if (languageOnly == "--powershell") CheckPowerShell(window, root, settings);
                        else CheckWebScript(window, root, settings);
                        return;
                    }
                    CheckFileTabs(window, root);
                    CheckLongLines(window, root);
                    CheckFileMenuOrder(window);
                    CheckJson(window, root, settings);
                    CheckMarkdown(window, root, settings);
                    CheckMsBuild(window, root, settings);
                    CheckMsBuildInlays(window, root);
                    CheckCSharp(window, root, settings);
                    CheckPowerShell(window, root, settings);
                    CheckWebScript(window, root, settings);
                    CheckGo(window, root, settings);
                    CheckCompose(window, root, settings);
                    CheckWorkspaceExtensions(window, root, settings);
                    CheckSmartIndentation(window, root);
                    CheckCSharpProjectCommands(window, root);
                    CheckRetry(window, root);
                    CheckRecent(window, root, settings);
                    CheckWorkspaceRestore(root);
                    CheckDefinitionTabsDoNotRestore(root);
                    CheckExplicitOpenDuringRestore(root);
                    CheckSaveEditing(window, root);
                }
                finally { window.Close(); }
                LoadFluentTheme();
                window = new MainWindow(settings);
                try
                {
                    CheckNewFileTabBar(window);
                    CheckSaveUntitled(window, root);
                    var workspaceActions = new MainWindow(Path.Combine(root, "action-settings"));
                    try { CheckWorkspaceActions(workspaceActions, root); }
                    finally { workspaceActions.Close(); }
                    CheckExtensionModes(root);
                    CheckWorkspaceRecovery(root);
                    CheckExtensionModeScope(root);
                    CheckGoModeLaunchGate(root);
                    CheckGoStartsWhileFolderScanIsPending(root);
                    CheckAlwaysGoProcessRetry(root);
                    CheckLiveWorkspaceExtensions(root);
                    CheckLiveGoIdle(root);
                    CheckLiveExplorer(window, root);
                    CheckSearchTabs(window, root);
                    CheckTerminalTab(window);
                    CheckExplorerDirectoryReplacement(window, root);
                    CheckExplorerSelectionAfterDelete(window, root);
                    var menu = (MenuItem)window.FindName("FileMenu");
                    foreach (var picker in menu.Items.OfType<RecentPickerMenuItem>())
                    {
                        picker.ApplyTemplate();
                        CheckPickerDivider(picker, (Button)picker.Template.FindName("PART_RecentChevron", picker));
                    }
                    Console.WriteLine("PASS both inset dividers render with the production Fluent theme");
                    CheckPickerHover(menu);
                    CheckScrollbarGutters(window, root);
                    CheckMarkdownIcon(window);
                    var artwork = new MainWindow(Path.Combine(root, "artwork-settings"));
                    try { CheckExtensionArtwork(artwork, root); }
                    finally { artwork.Close(); }
                    TerminalSessionTests.Run(root);
                    TerminalSelectionTests.Run();
                    TerminalSelectionTests.RunAutomation();
                    var breadcrumbs = new MainWindow(Path.Combine(root, "breadcrumb-settings"));
                    try { CheckDocumentBreadcrumbs(breadcrumbs, root); }
                    finally { breadcrumbs.Close(); }
                    var search = new MainWindow(Path.Combine(root, "large-search-settings"));
                    try { CheckLargeSearch(search, root); }
                    finally { search.Close(); }
                }
                finally { window.Close(); }
            }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }

    private static void CheckExtensionModes(string root, bool showNativeWindow = false)
    {
        var settings = Directory.CreateDirectory(Path.Combine(root, "extension-mode-settings")).FullName;
        File.WriteAllText(Path.Combine(settings, "powershell-extension.disabled"), "");
        var window = new MainWindow(settings);
        try
        {
            if (window.FindName("ExtensionModeMaster") is not ComboBox master ||
                window.FindName("ExtensionModeHelp") is not Button help ||
                window.FindName("JsonExtensionMode") is not ComboBox json ||
                window.FindName("PowerShellExtensionMode") is not ComboBox powerShell ||
                window.FindName("GoExtensionMode") is not ComboBox go)
                throw new InvalidOperationException("Extensions needs a bulk dropdown, individual dropdowns and a separate mode-help button.");
            if (window.FindName("RustExtensionMode") is not ComboBox { SelectedIndex: 1 } rust ||
                AutomationProperties.GetName(rust) != "Rust mode")
                throw new InvalidOperationException("Rust needs an accessible mode dropdown defaulting to Folder approval.");
            if (master.SelectedIndex != -1 || powerShell.SelectedIndex != 0 || go.SelectedIndex != 1)
                throw new InvalidOperationException("Legacy disabled settings must migrate without implicitly enabling Go everywhere.");
            var languages = new[] { "Json", "Markdown", "MsBuild", "CSharp", "PowerShell", "Compose", "WebScript", "Go", "Rust" };
            var modes = languages.Select(id => (ComboBox)window.FindName($"{id}ExtensionMode")).ToArray();
            string[] labels = ["Disabled", "Folder approval", "Always enabled"];
            if (modes.Append(master).Any(mode => !mode.Items.Cast<string>().SequenceEqual(labels)))
                throw new InvalidOperationException("Use the same three selectable choices for all nine extensions and the bulk dropdown.");

            if (showNativeWindow) window.Show();
            var menu = (MenuItem)window.FindName("ExtensionsItem");
            menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, menu));
            var rows = languages.Select(id => (Border)window.FindName($"{id}ExtensionRow")).ToArray();
            var goActions = (Button)window.FindName("GoExtensionActions");
            if (window.FindName("RustExtensionActions") is not Button rustActions ||
                AutomationProperties.GetName(rustActions) != "Set up Rust")
                throw new InvalidOperationException("Rust needs a separate accessible setup action beside its mode.");
            if (window.FindName("CSharpExtensionActions") is not Button csharpActions ||
                !csharpActions.ContextMenu.Items.OfType<MenuItem>().Any(item => Equals(item.Header, "Set up C#/.NET…")))
                throw new InvalidOperationException("C#/.NET needs an explicit setup action beside its mode, like Go.");
            var legacySettings = Directory.CreateDirectory(Path.Combine(settings, "legacy-csharp-trust")).FullName;
            File.WriteAllText(Path.Combine(legacySettings, "extension-modes.json"), "{\"csharp\":\"Always enabled\"}");
            var legacyCSharp = new MainWindow(legacySettings);
            try
            {
                if (legacyCSharp.FindName("CSharpExtensionMode") is not ComboBox { SelectedIndex: 1 })
                    throw new InvalidOperationException("Legacy syntax preferences must not authorize the new C# server to run project code.");
            }
            finally { legacyCSharp.Close(); }
            var popup = (Popup)window.FindName("ExtensionModeHelpPopup");
            if (popup.IsOpen || AutomationProperties.GetItemStatus(master) != "Mixed")
                throw new InvalidOperationException("Mode help starts hidden and Mixed must be exposed to assistive technology.");
            var page = (FrameworkElement)window.FindName("ExtensionsPage");
            foreach (var width in new[] { 1000, 600 })
            {
                if (showNativeWindow) window.Width = width;
                WaitFor(window, () => master.ActualWidth > 0, width);
                CheckGeometry();
                if (!showNativeWindow) continue;
                var peer = new ButtonAutomationPeer(help);
                ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
                WaitFor(window, () => popup.IsOpen && popup.Child.IsVisible, width);
                CheckGeometry();
                var copy = new TextRange(((TextBlock)window.FindName("ExtensionModeDefinitions")).ContentStart,
                    ((TextBlock)window.FindName("ExtensionModeDefinitions")).ContentEnd).Text.TrimEnd();
                if (copy.Replace("\r\n", "\n") != "Disabled: never active.\nFolder approval: turn it on in Folder extensions.\nAlways enabled: active for matching files without folder approval.")
                    throw new InvalidOperationException($"Unexpected mode definitions: {copy}");
                help.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(help), 0, Key.Escape)
                    { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                if (popup.IsOpen) throw new InvalidOperationException("Escape should dismiss mode help.");
                help.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, help));
                master.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                    { RoutedEvent = Mouse.PreviewMouseDownEvent });
                if (popup.IsOpen) throw new InvalidOperationException("Clicking the neighboring dropdown should dismiss mode help.");
            }
            void CheckGeometry()
            {
                double Left(FrameworkElement element) => element.TranslatePoint(new Point(), page).X;
                if (modes.Any(mode => Math.Abs(Left(mode) - Left(master)) > 0.5 || Math.Abs(mode.ActualWidth - master.ActualWidth) > 0.5) ||
                    rows.Any(row => Math.Abs(row.ActualHeight - rows[0].ActualHeight) > 0.5 || row.ActualHeight < 32) ||
                    Left(help) < Left(master) + master.ActualWidth || Left(goActions) < Left(go) + go.ActualWidth ||
                    Left(csharpActions) < Left(modes[3]) + modes[3].ActualWidth || Left(rustActions) < Left(rust) + rust.ActualWidth)
                    throw new InvalidOperationException("Mode dropdowns must align and their adjacent actions must not change row height.");
            }

            var confirmations = 0;
            var discoveries = 0;
            window.ConfirmAlwaysEnabledGo = () => { confirmations++; return false; };
            window.DiscoverGoTools = _ => { discoveries++; return (null, null); };
            master.SelectedIndex = 2;
            if (confirmations != 1 || discoveries != 0 || master.SelectedIndex != -1 ||
                File.Exists(Path.Combine(settings, "extension-modes.json")))
                throw new InvalidOperationException("Declining Go's broader trust must leave every mode and the settings file untouched.");
            window.ConfirmAlwaysEnabledGo = () => { confirmations++; return true; };
            master.SelectedIndex = 2;
            if (confirmations != 2 || discoveries != 0 || modes.Any(mode => mode.SelectedIndex != 2))
                throw new InvalidOperationException("Confirmed bulk Always enabled must update all nine without setting up tools.");
            var undo = (Button)window.FindName("UndoExtensionModes");
            undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, undo));
            if (master.SelectedIndex != -1 || powerShell.SelectedIndex != 0 || go.SelectedIndex != 1)
                throw new InvalidOperationException("Undo must restore each previous mode independently.");
            master.SelectedIndex = 0;
            if (modes.Any(mode => mode.SelectedIndex != 0))
                throw new InvalidOperationException("Selecting Disabled in the bulk dropdown must set all extension modes.");
            json.SelectedIndex = 2;
            if (master.SelectedIndex != -1 || go.SelectedIndex != 0)
                throw new InvalidOperationException("An individual change must leave other extensions unchanged and show Mixed.");
            var reopened = new MainWindow(settings);
            try
            {
                if (((ComboBox)reopened.FindName("JsonExtensionMode")).SelectedIndex != 2 ||
                    ((ComboBox)reopened.FindName("GoExtensionMode")).SelectedIndex != 0)
                    throw new InvalidOperationException("The exact extension modes must survive restart.");
            }
            finally { reopened.Close(); }
            if (showNativeWindow) CheckGoSetupDialog(window);
            CheckSaveFailure();

            void CheckSaveFailure()
            {
                if (showNativeWindow)
                {
                    window.Width = window.MinWidth;
                    window.Height = window.MinHeight;
                }
                var scroll = (ScrollViewer)window.FindName("ExtensionsScroll");
                var error = (TextBlock)window.FindName("ExtensionSettingsError");
                master.SelectedIndex = 1;
                var modesFile = Path.Combine(settings, "extension-modes.json");
                var saved = File.ReadAllText(modesFile);
                using (File.Open(modesFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, undo));
                    CheckVisibleError("Undo");
                    master.SelectedIndex = 0;
                    CheckVisibleError("bulk");
                    if (File.ReadAllText(modesFile) != saved || master.SelectedIndex != 1 || undo.Visibility != Visibility.Visible)
                        throw new InvalidOperationException("Failed mode writes must preserve the saved modes and leave Undo available.");
                }
                undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, undo));
                if (master.SelectedIndex != -1 || go.SelectedIndex != 0 || error.Text != "")
                    throw new InvalidOperationException("Undo should succeed after the storage failure is resolved and clear the error.");

                void CheckVisibleError(string action)
                {
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                    if (showNativeWindow) window.UpdateLayout();
                    else
                    {
                        var surface = (FrameworkElement)window.Content;
                        var minimum = new Size(window.MinWidth, window.MinHeight);
                        surface.Measure(minimum);
                        surface.Arrange(new Rect(minimum));
                        surface.UpdateLayout();
                    }
                    var viewport = (ScrollContentPresenter)scroll.Template.FindName("PART_ScrollContentPresenter", scroll);
                    var bounds = error.TransformToAncestor(viewport).TransformBounds(new Rect(error.RenderSize));
                    var peer = new TextBlockAutomationPeer(error);
                    if (bounds.Width <= 0 || bounds.Height <= 0 || bounds.Top < 0 || bounds.Bottom > viewport.ActualHeight ||
                        peer.GetName() != "Couldn’t save the extension modes." || peer.GetLiveSetting() != AutomationLiveSetting.Polite ||
                        showNativeWindow && peer.IsOffscreen())
                        throw new InvalidOperationException($"The {action} save error must be visible and accessible at minimum size ({bounds}, viewport height {viewport.ActualHeight}).");
                }
            }
        }
        finally { window.Close(); }
        Console.WriteLine("PASS all nine mode controls, aligned rows, legacy migration, Go trust, bulk/Undo, Mixed and persistence");
        if (showNativeWindow) Console.WriteLine("PASS native anchored help popup, Escape/outside dismissal, and Go menu opening the real setup dialog");
    }

    private static void LoadFluentTheme()
    {
        // Load the production theme without running Builder's startup or showing a window.
#pragma warning disable WPF0001 // Match App.xaml's Fluent theme in the render host.
        var app = new Application { ThemeMode = ThemeMode.System };
#pragma warning restore WPF0001
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/Builder;component/Scrollbars.xaml", UriKind.Relative)
        });
    }

    private static void CheckExtensionModeScope(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "extension-mode-workspace")).FullName;
        var jsonPath = Path.Combine(folder, "invalid.json");
        var goPath = Path.Combine(folder, "main.go");
        var standaloneGo = Path.Combine(root, "standalone-mode.go");
        File.WriteAllText(jsonPath, "{\n\"port\": }\n");
        File.WriteAllText(goPath, "package main\n");
        File.WriteAllText(standaloneGo, "package main\n");
        var settings = Path.Combine(root, "extension-mode-scope-settings");
        var window = new MainWindow(settings);
        try
        {
            var tabs = (TabControl)window.FindName("DocumentTabs");
            var discoveries = 0;
            window.ConfirmAlwaysEnabledGo = () => true;
            window.DiscoverGoTools = _ => { discoveries++; return (null, null); };
            Open(folder);
            WaitForWorkspaceExtensionScan(window);
            var view = Open(jsonPath)!;
            var jsonTab = tabs.SelectedItem;
            var goView = Open(goPath)!;
            var json = (ComboBox)window.FindName("JsonExtensionMode");
            var go = (ComboBox)window.FindName("GoExtensionMode");
            if (HasDiagnostic(view) || discoveries != 0 || GoSetupVisible(goView))
                throw new InvalidOperationException("Folder approval must not analyze an unapproved workspace.");
            json.SelectedIndex = 2;
            tabs.SelectedItem = jsonTab;
            WaitFor(window, () => HasDiagnostic(view));
            go.SelectedIndex = 2;
            if (discoveries != 1 || !GoSetupVisible(goView) || Directory.Exists(Path.Combine(settings, "workspace-extension-approvals")))
                throw new InvalidOperationException("Always enabled must bypass only the folder grant, not Go's installed tools gate, and must not persist a folder grant.");
            var standaloneView = Open(standaloneGo)!;
            if (!GoSetupVisible(standaloneView) || discoveries != 1)
                throw new InvalidOperationException("Always enabled must not discover or launch tools for a standalone Go file without its explicit action.");
            Open(Directory.CreateDirectory(Path.Combine(root, "extension-mode-empty-workspace")).FullName);
            WaitForWorkspaceExtensionScan(window);
            if (discoveries != 1 || GoSetupVisible(goView))
                throw new InvalidOperationException("Leaving an Always enabled Go workspace must retire it without restarting tool discovery.");
            Open(folder);
            WaitForWorkspaceExtensionScan(window);
            if (discoveries != 2 || !GoSetupVisible(goView))
                throw new InvalidOperationException("Reopening an eligible Go workspace should recheck its installed tools once.");
            json.SelectedIndex = 1;
            go.SelectedIndex = 1;
            if (HasDiagnostic(view) || GoSetupVisible(goView) || !GoSetupVisible(standaloneView))
                throw new InvalidOperationException("Returning to Folder approval must reapply the original folder gate and retain standalone Go consent.");
            if (tabs.Items.Count != 3) throw new InvalidOperationException("Mode changes must not close affected files.");

            FileDocumentView? Open(string path)
            {
                var open = window.OpenStartupPath(path);
                WaitFor(window, () => open.IsCompleted);
                open.GetAwaiter().GetResult();
                return tabs.SelectedContent as FileDocumentView;
            }
            static bool HasDiagnostic(FileDocumentView view) => Enumerable.Range(45, 200)
                .Any(x => view.Viewport.WarningAt(new Point(x, 34)) is not null);
            static bool GoSetupVisible(FileDocumentView view) => view.FindName("GoFileSetup") is Button { Visibility: Visibility.Visible };
        }
        finally { window.Close(); }
        Console.WriteLine("PASS workspace analysis follows modes, Always retains Go tool/standalone gates, and no folder grants are created");
    }

    private static void CheckGoModeLaunchGate(string root)
    {
        foreach (var (bulk, destination) in new[] { (false, 0), (false, 1), (true, 0), (true, 1) })
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, $"go-launch-gate-{bulk}-{destination}")).FullName;
            File.WriteAllText(Path.Combine(folder, "main.go"), "package main\n");
            var window = new MainWindow(Path.Combine(folder, "settings"));
            try
            {
                window.ConfirmAlwaysEnabledGo = () => true;
                var missing = Path.Combine(folder, "not-a-real-tool.exe");
                window.DiscoverGoTools = _ => (missing, missing);
                var open = window.OpenStartupPath(folder);
                WaitFor(window, () => open.IsCompleted);
                open.GetAwaiter().GetResult();
                WaitForWorkspaceExtensionScan(window);
                var go = (ComboBox)window.FindName("GoExtensionMode");
                var master = (ComboBox)window.FindName("ExtensionModeMaster");
                master.SelectedIndex = 2;
                const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
                var servers = (Dictionary<string, GoLanguageServer>)typeof(MainWindow).GetField("goServers", fields)!.GetValue(window)!;
                var finalApproval = (Func<bool>)typeof(GoLanguageServer).GetField("isApproved", fields)!.GetValue(servers[folder])!;
                if (!finalApproval()) throw new InvalidOperationException("The final launch gate should accept an eligible Always-enabled workspace before switching modes.");

                // Probe the worker's exact final predicate reentrantly while the new mode is published
                // to the controls, with no dispatcher pump or dependency on process scheduling.
                bool? allowedDuringPublication = null;
                var observer = bulk ? go : master;
                observer.SelectionChanged += (_, _) => allowedDuringPublication = finalApproval();
                (bulk ? master : go).SelectedIndex = destination;
                if (allowedDuringPublication != false || finalApproval() || servers.ContainsKey(folder))
                    throw new InvalidOperationException($"The final Go launch gate must reject the previous session at mode publication (bulk={bulk}, destination={destination}, allowed={allowedDuringPublication}).");
            }
            finally { window.Close(); }
        }
        Console.WriteLine("PASS Go launch gate revokes old workspace authorization at individual and bulk mode publication");
    }

    private static void CheckAlwaysGoProcessRetry(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "go-always-retry")).FullName;
        var file = Path.Combine(folder, "main.go");
        File.WriteAllText(file, "package main\n");
        var settings = Path.Combine(root, "go-always-retry-settings");
        var window = new MainWindow(settings);
        try
        {
            int discoveries = 0;
            window.ConfirmAlwaysEnabledGo = () => true;
            window.DiscoverGoTools = _ => { discoveries++; return (GoProcessFixture(), GoProcessFixture()); };
            Open(folder);
            WaitForWorkspaceExtensionScan(window);
            Open(file);
            var view = (FileDocumentView)((TabControl)window.FindName("DocumentTabs")).SelectedContent;
            var action = (Button)view.FindName("GoFileSetup");
            var status = (TextBlock)view.FindName("LanguageStatus");
            var servers = (System.Collections.IDictionary)typeof(MainWindow)
                .GetField("goServers", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
            ((ComboBox)window.FindName("GoExtensionMode")).SelectedIndex = 2;
            var first = servers[folder];
            if (first is null) throw new InvalidOperationException("Always Go should start with detected tools and no saved grant.");
            WaitFor(window, () => !servers.Contains(folder));
            OpenWorkspaceExtensionFlyout(window);
            var error = (TextBlock)window.FindName("WorkspaceExtensionError");
            if (error.Visibility != Visibility.Visible || !error.Text.Contains("Go language server stopped", StringComparison.Ordinal))
                throw new InvalidOperationException("An exited Always Go worker must report its failure in Folder extensions even without a saved grant.");
            if (status.Visibility != Visibility.Visible || status.Text != error.Text ||
                action is not { Visibility: Visibility.Visible, Content: "Go · Retry" })
                throw new InvalidOperationException("The affected document must show the server failure and offer retry, not tool setup.");
            if (window.FindName("RetryWorkspaceGo") is not Button { Visibility: Visibility.Visible } retry)
                throw new InvalidOperationException("Folder extensions must offer retry without showing a Go approval switch in Always mode.");
            retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            CheckNewAttempt(first, 2);
            var second = servers[folder];
            WaitFor(window, () => !servers.Contains(folder));
            action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            CheckNewAttempt(second, 3);

            void CheckNewAttempt(object? previous, int expectedDiscoveries)
            {
                if (servers[folder] is not GoLanguageServer current || ReferenceEquals(current, previous) || discoveries != expectedDiscoveries ||
                    Directory.Exists(Path.Combine(settings, "workspace-extension-approvals")))
                    throw new InvalidOperationException("Retry must start a new worker in the same Always folder without saving a grant.");
            }
            void Open(string path)
            {
                var open = window.OpenStartupPath(path);
                WaitFor(window, () => open.IsCompleted);
                open.GetAwaiter().GetResult();
            }
        }
        finally { window.Close(); }
        Console.WriteLine("PASS Always Go process exit shows the failure and both retry actions start a fresh worker without a grant");
    }

    private static void CheckGoStartsWhileFolderScanIsPending(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "go-warmup")).FullName;
        var goFile = Path.Combine(folder, "main.go");
        File.WriteAllText(goFile, "package main\n");
        var window = new MainWindow(Path.Combine(root, "go-warmup-settings"));
        var scan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var discoveries = 0;
            window.DiscoverGoTools = _ => { discoveries++; return (GoProcessFixture(), GoProcessFixture()); };
            window.ConfirmAlwaysEnabledGo = () => true;
            ((ComboBox)window.FindName("GoExtensionMode")).SelectedIndex = 2;
            window.BeforeWorkspaceExtensionScan = token => scan.Task.WaitAsync(token);
            var tabs = (TabControl)window.FindName("DocumentTabs");
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            var servers = (Dictionary<string, GoLanguageServer>)typeof(MainWindow).GetField("goServers", fields)!.GetValue(window)!;
            var launchGate = typeof(MainWindow).GetField("goLaunchPolicyLock", fields)!.GetValue(window)!;
            GoLanguageServer server;
            // Hold process creation only until we've captured the server to observe. The
            // fixture can exit before the dispatcher returns from opening the folder.
            lock (launchGate)
            {
                OpenFolder();
                if (tabs.Items.OfType<TabItem>().Any(tab => tab.Content is FileDocumentView) || discoveries != 1 ||
                    !servers.TryGetValue(folder, out var started))
                    throw new InvalidOperationException("Opening a matching Always-enabled Go folder must start Go before the full scan or any source tab.");
                server = started;
            }
            // The disposable executable exits instead of serving LSP. An attached transport
            // proves that process creation actually happened, not just tool discovery.
            WaitFor(window, () => !servers.ContainsKey(folder));
            if (typeof(GoLanguageServer).GetField("transport", fields)!.GetValue(server) is null)
                throw new InvalidOperationException("The Go process must launch while the scan is still held.");
            scan.SetResult();
            WaitForWorkspaceExtensionScan(window);
            if (discoveries != 1)
                throw new InvalidOperationException("Finishing the scan must not start Go again.");

            var mode = (ComboBox)window.FindName("GoExtensionMode");
            mode.SelectedIndex = 1;
            scan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            OpenFolder();
            File.Delete(goFile);
            scan.SetResult();
            WaitForWorkspaceExtensionScan(window);
            mode.SelectedIndex = 2;
            if (discoveries != 1)
                throw new InvalidOperationException("A completed scan with no Go files must supersede the initial Explorer evidence.");

            var nested = Directory.CreateDirectory(Path.Combine(folder, "nested"));
            File.WriteAllText(Path.Combine(nested.FullName, "existing.go"), "package main\n");
            var replacementStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var initialScans = 0;
            scan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.BeforeWorkspaceExtensionScan = token =>
            {
                if (++initialScans > 1) replacementStarted.TrySetResult();
                return scan.Task.WaitAsync(token);
            };
            OpenFolder();
            File.WriteAllText(Path.Combine(folder, "unrelated.txt"), "invalidate the first scan");
            WaitFor(window, () => replacementStarted.Task.IsCompleted);
            scan.SetResult();
            WaitForWorkspaceExtensionScan(window);
            if (discoveries != 2)
                throw new InvalidOperationException("An unrelated change during initial discovery must not suppress warmup for an existing nested Go file.");

            WaitFor(window, () => !servers.ContainsKey(folder));
            window.BeforeWorkspaceExtensionScan = null;
            GoLanguageServer queued;
            lock (launchGate)
            {
                OpenFolder();
                WaitFor(window, () => servers.ContainsKey(folder));
                queued = servers[folder];
                File.Delete(Path.Combine(nested.FullName, "existing.go"));
            }
            WaitFor(window, () => !servers.ContainsKey(folder));
            if (typeof(GoLanguageServer).GetField("transport", fields)!.GetValue(queued) is not null)
                throw new InvalidOperationException("Deleting the only nested Go file before process creation must cancel scan-driven Go warmup.");

            var failed = window.OpenStartupPath(Path.Combine(folder, "missing.go"));
            WaitFor(window, () => failed.IsCompleted);
            failed.GetAwaiter().GetResult();
            if (tabs.SelectedContent is not FileDocumentView { LoadFailed: true })
                throw new InvalidOperationException("The missing-file tab must remain open in its failed state.");
            var attempts = discoveries;
            OpenFolder();
            WaitForWorkspaceExtensionScan(window);
            if (discoveries != attempts || servers.ContainsKey(folder))
                throw new InvalidOperationException("A failed Go tab is not a file match or an open source buffer and must not cause warmup.");

            void OpenFolder()
            {
                var open = window.OpenStartupPath(folder);
                WaitFor(window, () => open.IsCompleted);
                open.GetAwaiter().GetResult();
            }
        }
        finally { window.Close(); }
        Console.WriteLine("PASS opening a Go folder starts one worker before the full scan and before any document");
    }

    private static void CheckLiveWorkspaceExtensions(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "live-extensions"));
        var nested = folder.CreateSubdirectory("collapsed");
        var source = Path.Combine(nested.FullName, "main.go");
        var temporary = Path.Combine(nested.FullName, "main.txt");
        var settings = Path.Combine(root, "live-extension-settings");
        var window = new MainWindow(settings);
        try
        {
            var discoveries = 0;
            window.DiscoverGoTools = _ => { discoveries++; return (null, null); };
            var open = window.OpenStartupPath(folder.FullName);
            WaitFor(window, () => open.IsCompleted);
            open.GetAwaiter().GetResult();
            WaitForWorkspaceExtensionScan(window);
            OpenWorkspaceExtensionFlyout(window);
            if (VisibleWorkspaceExtensionRows(window).Any())
                throw new InvalidOperationException("The empty workspace must have no extension matches.");

            File.WriteAllText(temporary, "package main\n");
            File.Move(temporary, source);
            WaitFor(window, () => VisibleWorkspaceExtensionRows(window).Any(row => RowMatchText(row) == "1 .go file"));
            var toggle = WorkspaceExtensionSwitch(window, "Go");
            if (toggle.IsChecked != false || discoveries != 0)
                throw new InvalidOperationException("Finding a Go file in an unexpanded folder must not grant approval or discover tools.");

            File.Delete(source);
            WaitFor(window, () => !VisibleWorkspaceExtensionRows(window).Any());
            File.WriteAllText(source, "package main\n");
            WaitFor(window, () => VisibleWorkspaceExtensionRows(window).Any(row => RowMatchText(row) == "1 .go file"));
            ToggleProvider(toggle).Toggle();
            var grant = Directory.GetFiles(Path.Combine(settings, "workspace-extension-approvals"), "*.Go").Single();
            File.Delete(source);
            WaitFor(window, () => VisibleWorkspaceExtensionRows(window).Any(row => RowMatchText(row) == "Approval saved for this folder"));
            if (toggle.IsChecked != true || File.ReadAllText(grant) != folder.FullName || discoveries != 1)
                throw new InvalidOperationException("Removing the last match must not revoke approval or retry Go setup.");

            var releaseRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var json = Path.Combine(nested.FullName, "settings.json");
            window.AfterFirstWorkspaceExtensionMatch = (path, token) =>
            {
                if (path == json) releaseRefresh.Task.WaitAsync(token).GetAwaiter().GetResult();
            };
            try
            {
                File.WriteAllText(json, "{}");
                WaitFor(window, () => VisibleWorkspaceExtensionRows(window).Any(row => RowMatchText(row) == "Found a .json file"));
                // The watch can deliver a batch for the same revision after its scan has already started.
                const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
                var activeFolder = typeof(MainWindow).GetField("appliedWorkspaceExtensionFolder", privateInstance)!.GetValue(window);
                typeof(MainWindow).GetMethod("QueueWorkspaceExtensionRefresh", privateInstance)!.Invoke(window, [activeFolder]);
                if (!VisibleWorkspaceExtensionRows(window).Any(row => RowMatchText(row) == "Found a .json file"))
                    throw new InvalidOperationException("A late notification for the active scan revision must not remove its matches.");
                if (WorkspaceExtensionSwitch(window, "Json").IsEnabled || !toggle.IsEnabled || toggle.IsChecked != true ||
                    !VisibleWorkspaceExtensionRows(window).Any(row => RowMatchText(row) == "Approval saved for this folder"))
                    throw new InvalidOperationException("A refresh must show new matches without displacing settled approvals or making provisional rows actionable.");
                var master = (CheckBox)window.FindName("WorkspaceExtensionMaster");
                master.ApplyTemplate();
                if (master.Template.FindName("FocusRing", master) is not Border { Opacity: < 1 })
                    throw new InvalidOperationException("The temporarily disabled mixed master must look disabled.");
                var other = Directory.CreateDirectory(Path.Combine(root, "live-extensions-other"));
                open = window.OpenStartupPath(other.FullName);
                WaitFor(window, () => open.IsCompleted);
                open.GetAwaiter().GetResult();
            }
            finally
            {
                window.AfterFirstWorkspaceExtensionMatch = null;
                releaseRefresh.TrySetResult();
            }
            WaitForWorkspaceExtensionScan(window);
            OpenWorkspaceExtensionFlyout(window);
            if (VisibleWorkspaceExtensionRows(window).Any() || discoveries != 1)
                throw new InvalidOperationException("A refresh for the old folder must not update the new folder or start Go.");
            Console.WriteLine("PASS live nested extension counts follow renames and deletion, and provisional matches stay in their folder");
        }
        finally { window.Close(); }
    }

    private static void CheckLiveGoIdle(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "live-go"));
        var source = Path.Combine(folder.FullName, "main.go");
        var settings = Path.Combine(root, "live-go-settings");
        var fixture = Path.Combine(AppContext.BaseDirectory, "Builder.Windows.Tests.exe");
        var window = new MainWindow(settings);
        try
        {
            var discoveries = 0;
            window.DiscoverGoTools = _ => { discoveries++; return (fixture, fixture); };
            Open(folder.FullName);
            WaitForWorkspaceExtensionScan(window);
            OpenWorkspaceExtensionFlyout(window);
            File.WriteAllText(source, "package main\n");
            WaitFor(window, () => VisibleWorkspaceExtensionRows(window).Any(row => RowMatchText(row) == "1 .go file"));
            ToggleProvider(WorkspaceExtensionSwitch(window, "Go")).Toggle();
            var servers = (Dictionary<string, GoLanguageServer>)typeof(MainWindow)
                .GetField("goServers", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
            var server = servers[folder.FullName];
            Open(source);
            var tabs = (TabControl)window.FindName("DocumentTabs");
            var tab = (TabItem)tabs.SelectedItem;
            var view = (FileDocumentView)tab.Content;
            var active = server.RunApprovedSessionAsync();
            var highlight = server.AnalyzeAsync(source, "package main\n", 1000, default);
            WaitFor(window, () => highlight.IsCompleted);
            if (highlight.GetAwaiter().GetResult().Length == 0)
                throw new InvalidOperationException("The real Go transport must receive fixture highlighting.");

            File.Delete(source);
            WaitFor(window, () => VisibleWorkspaceExtensionRows(window).Any(row => RowMatchText(row) == "Approval saved for this folder"));
            // Let the idle grace elapse while the deleted buffer remains open.
            var grace = Task.Delay(TimeSpan.FromSeconds(3));
            WaitFor(window, () => grace.IsCompleted || active.IsCompleted);
            if (active.IsCompleted || !tabs.Items.Contains(tab) || view.Document?.Text != "package main\n")
                throw new InvalidOperationException("The deleted Go buffer must keep its live session and source text.");

            WaitFor(window, () => Visuals(tab).OfType<Button>().Any(button => ReferenceEquals(button.Tag, tab)));
            Visuals(tab).OfType<Button>().Single(button => ReferenceEquals(button.Tag, tab)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            File.WriteAllText(source, "package main\n");
            WaitFor(window, () => VisibleWorkspaceExtensionRows(window).Any(row => RowMatchText(row) == "1 .go file"));
            grace = Task.Delay(TimeSpan.FromSeconds(3));
            WaitFor(window, () => grace.IsCompleted || active.IsCompleted);
            if (active.IsCompleted || discoveries != 1)
                throw new InvalidOperationException("Returning a Go file during the idle grace must retain the original session.");

            var nested = folder.CreateSubdirectory("beyond-count-limit");
            var nestedGo = Path.Combine(nested.FullName, "keep.go");
            File.WriteAllText(nestedGo, "package main\n");
            File.WriteAllText(Path.Combine(folder.FullName, "unrelated.txt"), "force a capped count");
            var normalLimit = window.WorkspaceExtensionScanLimit;
            window.WorkspaceExtensionScanLimit = 1;
            File.Delete(source);
            WaitFor(window, () => VisibleWorkspaceExtensionRows(window).Any(row => RowMatchText(row) == "Approval saved for this folder"));
            grace = Task.Delay(TimeSpan.FromSeconds(3));
            WaitFor(window, () => grace.IsCompleted || active.IsCompleted);
            if (active.IsCompleted) throw new InvalidOperationException("A Go file beyond the flyout counting limit must keep the worker alive.");
            File.Delete(nestedGo);
            WaitFor(window, () => active.IsCompleted && !servers.ContainsKey(folder.FullName));
            if (!WorkspaceExtensionSwitch(window, "Go").IsChecked.GetValueOrDefault() || discoveries != 1)
                throw new InvalidOperationException("Idle shutdown must not revoke approval or restart Go.");

            var mode = (ComboBox)window.FindName("GoExtensionMode");
            mode.SelectedIndex = 0;
            Open(folder.FullName);
            WaitForWorkspaceExtensionScan(window);
            mode.SelectedIndex = 1;
            if (!servers.ContainsKey(folder.FullName) || discoveries != 2)
                throw new InvalidOperationException("Restoring Folder approval must restore the approved worker.");
            WaitFor(window, () => !servers.ContainsKey(folder.FullName));
            OpenWorkspaceExtensionFlyout(window);
            window.WorkspaceExtensionScanLimit = normalLimit;
            File.WriteAllText(source, "package main\n");
            WaitFor(window, () => VisibleWorkspaceExtensionRows(window).Any(row => RowMatchText(row) == "1 .go file"));
            if (discoveries != 2) throw new InvalidOperationException("Live discovery must not launch the toolchain in the background.");
            Open(source);
            if (discoveries != 3 || !servers.TryGetValue(folder.FullName, out var resumed) || resumed == server)
                throw new InvalidOperationException("Opening Go after idle shutdown must reuse the saved grant to start a fresh session.");
            CloseTab(window, (TabItem)tabs.SelectedItem);
            var longSource = "package main\n//" + new string('x', 33_000);
            File.WriteAllText(source, longSource);
            Open(source);
            var plainTab = (TabItem)tabs.SelectedItem;
            var plainView = (FileDocumentView)plainTab.Content;
            if (plainView.Document?.Text != longSource || plainView.AnalysisDocument is not null || servers.GetValueOrDefault(folder.FullName) != resumed)
                throw new InvalidOperationException("A long Go file must open as plain text while the folder still has a worker.");
            File.Delete(source);
            WaitFor(window, () => !servers.ContainsKey(folder.FullName));
            if (!tabs.Items.Contains(plainTab) || plainView.Document.Text != longSource)
                throw new InvalidOperationException("The plain text tab must stay readable without keeping the Go worker alive.");
            Console.WriteLine("PASS Go keeps deleted buffers live, shuts down when idle, and resumes on open without reapproval");
        }
        finally { window.Close(); }

        void Open(string path)
        {
            var open = window.OpenStartupPath(path);
            WaitFor(window, () => open.IsCompleted);
            open.GetAwaiter().GetResult();
        }
    }

    private static void CheckWorkspaceExtensions(MainWindow window, string root, string settings)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "discovered-project"));
        var nested = folder.CreateSubdirectory("src");
        var json = Path.Combine(nested.FullName, "settings.json");
        File.WriteAllText(json, "{\n\"port\": }\n");
        var goFile = Path.Combine(nested.FullName, "main.go");
        File.WriteAllText(goFile, "package main\n");
        File.WriteAllText(Path.Combine(nested.FullName, "globally-off.ts"), "const id = 1;\n");
        File.WriteAllText(Path.Combine(folder.CreateSubdirectory(".git").FullName, "ignored.md"), "# Hidden\n");
        File.WriteAllText(Path.Combine(folder.FullName, "ignore.txt"), "text");
        var other = Directory.CreateDirectory(Path.Combine(root, "other-project"));
        var otherJson = Path.Combine(other.FullName, "settings.json");
        File.Copy(json, otherJson);
        File.Copy(goFile, Path.Combine(other.FullName, "main.go"));
        var intermediate = Directory.CreateDirectory(Path.Combine(root, "superseded-project"));
        var caseAlias = Path.Combine(folder.Parent!.FullName, folder.Name.ToUpperInvariant(), "src", "settings.json");
        var tabs = (TabControl)window.FindName("DocumentTabs");
        var webScript = (ComboBox)window.FindName("WebScriptExtensionMode");
        webScript.SelectedIndex = 0;
        var processFixture = GoProcessFixture();
        var standalone = window.StartGoWorkspace(folder.FullName, processFixture, processFixture);
        if (window.FindName("WorkspaceExtensionLayout") is not null)
            throw new InvalidOperationException("The unified flyout must replace the workspace extension layout setting.");
        var captures = Environment.GetEnvironmentVariable("BUILDER_WORKSPACE_EXTENSION_CAPTURES");
        var scanGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeAfterFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeAfterSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var streamedMatches = 0;
        window.BeforeWorkspaceExtensionScan = token => scanGate.Task.WaitAsync(token);
        window.AfterFirstWorkspaceExtensionMatch = (path, token) =>
        {
            if (path == json || path == goFile)
                (Interlocked.Increment(ref streamedMatches) == 1 ? resumeAfterFirst : resumeAfterSecond).Task.WaitAsync(token).GetAwaiter().GetResult();
        };
        var badge = (Border)window.FindName("WorkspaceExtensionScanBadge");
        var status = (TextBlock)window.FindName("WorkspaceExtensionStatus");
        var master = (CheckBox)window.FindName("WorkspaceExtensionMaster");
        var count = (TextBlock)window.FindName("WorkspaceExtensionCount");
        try
        {
            var open = window.OpenStartupPath(folder.FullName);
            WaitFor(window, () => open.IsCompleted && badge.Visibility == Visibility.Visible);
            open.GetAwaiter().GetResult();
            OpenWorkspaceExtensionFlyout(window);
            if (WorkspaceExtensionRows(window).Any(row => row.Visibility != Visibility.Collapsed) ||
                status is not { Visibility: Visibility.Visible, Text: "Scanning for extensions…" } ||
                ((FrameworkElement)window.FindName("WorkspaceExtensionMasterControls")).Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("The pending scan must show its status without any rows or master controls.");
            var arc = (System.Windows.Shapes.Path)window.FindName("WorkspaceExtensionScanArc");
            var track = (System.Windows.Shapes.Ellipse)((Grid)badge.Child).Children[0];
            WaitFor(window, () => badge.ActualWidth > 0);
            if (arc.Stroke is null || track.Stroke is null || badge.IsHitTestVisible && VisualTreeHelper.GetParent(badge) is Grid { IsHitTestVisible: true })
                throw new InvalidOperationException("Scan badge must resolve both strokes and not be a separate hit target.");
            if (arc.RenderTransform.HasAnimatedProperties != SystemParameters.ClientAreaAnimation)
                throw new InvalidOperationException("Scan badge must obey the Windows animation setting.");
            Capture("scanning");
            scanGate.SetResult();
            WaitFor(window, () => VisibleWorkspaceExtensionRows(window).Any());
            var earlyRow = VisibleWorkspaceExtensionRows(window).Single();
            var expectedEarlyText = AutomationProperties.GetAutomationId(RowSwitch(earlyRow)) switch
            {
                "WorkspaceExtensionJsonSwitch" => "Found a .json file",
                "WorkspaceExtensionGoSwitch" => "Found a .go file",
                _ => throw new InvalidOperationException("Only enabled matches should appear during the scan."),
            };
            if (badge.Visibility != Visibility.Visible || status.Visibility != Visibility.Visible ||
                RowMatchText(earlyRow) != expectedEarlyText || RowSwitch(earlyRow).IsEnabled || master.IsEnabled || count.Text != "0 of 1")
                throw new InvalidOperationException("The first match must appear while the scan is held, without offering approval for provisional results.");
            Capture("scanning-with-match");
            resumeAfterFirst.SetResult();
            WaitFor(window, () => VisibleWorkspaceExtensionRows(window).Count() == 2);
            if (badge.Visibility != Visibility.Visible || count.Text != "0 of 2" ||
                !VisibleWorkspaceExtensionRows(window).Contains(earlyRow))
                throw new InvalidOperationException("The next match must appear before completion without replacing the existing row.");
        }
        finally
        {
            window.BeforeWorkspaceExtensionScan = null;
            window.AfterFirstWorkspaceExtensionMatch = null;
            scanGate.TrySetResult();
            resumeAfterFirst.TrySetResult();
            resumeAfterSecond.TrySetResult();
        }
        WaitForWorkspaceExtensionScan(window);
        if (((Border)window.FindName("WorkspaceExtensionPopup")).Visibility != Visibility.Visible ||
            status.Visibility != Visibility.Collapsed || VisibleWorkspaceExtensionRows(window).Count() != 2 || !master.IsEnabled)
            throw new InvalidOperationException("The open flyout must replace scanning status with only the two available matches.");
        foreach (var row in WorkspaceExtensionRows(window))
        {
            var id = AutomationProperties.GetAutomationId(RowSwitch(row));
            var expectedMatch = id switch
            {
                "WorkspaceExtensionJsonSwitch" => "1 .json file",
                "WorkspaceExtensionGoSwitch" => "1 .go file",
                _ => null,
            };
            if (row.Visibility != (expectedMatch is null ? Visibility.Collapsed : Visibility.Visible) ||
                (expectedMatch is not null && (RowMatchText(row) != expectedMatch || !RowSwitch(row).IsEnabled)))
                throw new InvalidOperationException($"Unexpected visibility or match text for {id} after discovery.");
        }
        Console.WriteLine("PASS the open flyout shows each match before scan completion and replaces previews with final counts");
        try
        {
            standalone.RunApprovedSessionAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            throw new InvalidOperationException("A standalone session survived conversion to a scoped workspace.");
        }
        catch (OperationCanceledException) { }
        var jsonSwitch = WorkspaceExtensionSwitch(window, "Json");
        var toggle = WorkspaceExtensionSwitch(window, "Go");
        var masterProvider = ToggleProvider(master);
        CheckSwitches(false, false, false, ToggleState.Off, "0 of 2");
        const string trustHint = "Go runs your Go toolchain. Only enable it in folders you trust.";
        if (!Equals(toggle.ToolTip, trustHint) || AutomationProperties.GetHelpText(toggle) != trustHint ||
            !Equals(master.ToolTip, $"Enable all extensions. {trustHint}") ||
            !AutomationProperties.GetHelpText(master).EndsWith(trustHint, StringComparison.Ordinal))
            throw new InvalidOperationException("Both switches must explain Go toolchain trust without a dialog.");
        Capture("folder-extensions-off");
        var opened = window.OpenStartupPath(json);
        WaitFor(window, () => opened.IsCompleted);
        opened.GetAwaiter().GetResult();
        static bool HasDiagnostic(FileDocumentView file) => Enumerable.Range(45, 200)
            .Any(x => file.Viewport.WarningAt(new Point(x, 34)) is not null);
        if (tabs.SelectedContent is not FileDocumentView view || HasDiagnostic(view))
            throw new InvalidOperationException("A discovered workspace extension should start off.");
        var originalTab = (TabItem)tabs.SelectedItem;
        OpenWorkspaceExtensionFlyout(window);
        var discoverTools = window.DiscoverGoTools;
        window.DiscoverGoTools = _ => (null, null);
        try
        {
            masterProvider.Toggle();
            CheckSwitches(true, true, true, ToggleState.On, "2 of 2");
            masterProvider.Toggle();
            CheckSwitches(false, false, false, ToggleState.Off, "0 of 2");

            var jsonProvider = ToggleProvider(jsonSwitch);
            jsonProvider.Toggle();
            WaitFor(window, () => HasDiagnostic(view));
            CheckSwitches(true, false, null, ToggleState.Indeterminate, "1 of 2");
            Capture("folder-extensions-mixed");
            masterProvider.Toggle();
            CheckSwitches(true, true, true, ToggleState.On, "2 of 2");
            var jsonGrant = Directory.GetFiles(Path.Combine(settings, "workspace-extension-approvals"), "*.Json").Single();
            var goGrant = Directory.GetFiles(Path.Combine(settings, "workspace-extension-approvals"), "*.Go").Single();
            if (File.ReadAllText(goGrant) != folder.FullName || !Equals(master.ToolTip, "Disable all extensions"))
                throw new InvalidOperationException("Enable all must save Go approval for the active folder and offer Disable all.");
            var jsonApproval = File.ReadAllText(jsonGrant);
            File.Delete(jsonGrant);
            Directory.CreateDirectory(jsonGrant);
            try
            {
                masterProvider.Toggle();
                CheckSwitches(true, false, null, ToggleState.Indeterminate, "1 of 2");
                if (File.Exists(goGrant) || !((TextBlock)window.FindName("WorkspaceExtensionError")).Text.Contains("JSON", StringComparison.Ordinal))
                    throw new InvalidOperationException("Failing to revoke JSON must not retain Go approval, and the flyout must identify the failed revocation.");
            }
            finally
            {
                Directory.Delete(jsonGrant);
                File.WriteAllText(jsonGrant, jsonApproval);
            }
            masterProvider.Toggle();
            CheckSwitches(true, true, true, ToggleState.On, "2 of 2");
            masterProvider.Toggle();
            CheckSwitches(false, false, false, ToggleState.Off, "0 of 2");
            if (HasDiagnostic(view)) throw new InvalidOperationException("Disabling all must clear JSON annotations.");
            jsonProvider.Toggle();
            WaitFor(window, () => HasDiagnostic(view));
            jsonProvider.Toggle();
            if (HasDiagnostic(view)) throw new InvalidOperationException("Disabling JSON individually must clear its annotations.");
            jsonProvider.Toggle();
        }
        finally { window.DiscoverGoTools = discoverTools; }
        WaitFor(window, () => HasDiagnostic(view));
        ((Button)window.FindName("WorkspaceExtensionClose")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (((Border)window.FindName("WorkspaceExtensionPopup")).Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("The Close button must dismiss the flyout.");
        var openGo = window.OpenStartupPath(goFile);
        WaitFor(window, () => openGo.IsCompleted);
        openGo.GetAwaiter().GetResult();
        OpenWorkspaceExtensionFlyout(window);
        CheckSwitches(true, false, null, ToggleState.Indeterminate, "1 of 2");
        if (tabs.SelectedContent is not FileDocumentView goView || goView.Viewport.RequestHover is not null)
            throw new InvalidOperationException("Reviewing Go must not approve or start the toolchain.");
        var provider = ToggleProvider(toggle);
        var servers = (System.Collections.IDictionary)typeof(MainWindow)
            .GetField("goServers", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
        try
        {
            string? detectedServer = null;
            window.DiscoverGoTools = configured => (configured ?? processFixture, detectedServer);
            provider.Toggle();
            if (toggle.IsChecked != true || window.FindName("WorkspaceExtensionError") is not TextBlock { Visibility: Visibility.Visible } error ||
                !error.Text.Contains("Open the Go row’s menu in View → Extensions", StringComparison.Ordinal) || servers.Contains(folder.FullName))
                throw new InvalidOperationException("Missing Go tools must retain folder approval and offer a setup instruction.");
            var setup = window.CreateGoSetupDialog();
            try
            {
                if (setup.FindName("Next") is not Button { Visibility: Visibility.Visible, Content: "Install gopls" })
                    throw new InvalidOperationException("Go setup must still offer installation when gopls is missing.");
                detectedServer = processFixture;
                // Refresh through the same path that runs after installation or selecting an SDK.
                const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
                var refreshTools = typeof(GoSetupDialog).GetMethod("RefreshTools", privateInstance)!;
                refreshTools.Invoke(setup, null);
                if (setup.FindName("Next") is not Button { Visibility: Visibility.Collapsed } || !servers.Contains(folder.FullName))
                    throw new InvalidOperationException("Tools becoming ready must start the approved workspace without another action.");

                var firstServer = servers[folder.FullName];
                var alternateSdk = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "alternate-sdk")).FullName, "go.exe");
                File.Copy(processFixture, alternateSdk);
                typeof(GoSetupDialog).GetField("configuredGo", privateInstance)!.SetValue(setup, alternateSdk);
                refreshTools.Invoke(setup, null);
                if (toggle.IsChecked != true || servers[folder.FullName] is not GoLanguageServer replacement ||
                    ReferenceEquals(replacement, firstServer) || !Equals(typeof(GoLanguageServer).GetField("go", privateInstance)!.GetValue(replacement), alternateSdk))
                    throw new InvalidOperationException("Changing Go SDK must rebind the existing folder approval to the new SDK.");
                refreshTools.Invoke(setup, null);
                if (!ReferenceEquals(servers[folder.FullName], replacement))
                    throw new InvalidOperationException("Detecting the same SDK again must not interrupt the approved session.");
            }
            finally { setup.Close(); }
            WaitFor(window, () => !servers.Contains(folder.FullName));
            if (toggle.IsChecked != true)
                throw new InvalidOperationException("An exited Go process must not revoke folder approval.");
            provider.Toggle();
            provider.Toggle();
            if (!servers.Contains(folder.FullName))
                throw new InvalidOperationException("With tools ready, the folder switch alone must start the server.");
            WaitFor(window, () => !servers.Contains(folder.FullName));
            window.DiscoverGoTools = _ => (null, null);
            provider.Toggle();
            window.DiscoverGoTools = _ => (processFixture, processFixture);
            var afterDisable = window.CreateGoSetupDialog();
            try
            {
                if (toggle.IsChecked != false || servers.Contains(folder.FullName))
                    throw new InvalidOperationException("Tool setup must not start Go after folder approval is revoked.");
            }
            finally { afterDisable.Close(); }
            window.DiscoverGoTools = _ => (null, null);
            provider.Toggle();
        }
        finally { window.DiscoverGoTools = discoverTools; }
        Console.WriteLine("PASS Go folder switch starts Go directly or after tools become available, without Continue");
        var changeFolder = window.OpenStartupPath(other.FullName);
        WaitFor(window, () => changeFolder.IsCompleted);
        changeFolder.GetAwaiter().GetResult();
        var openOther = window.OpenStartupPath(otherJson);
        WaitFor(window, () => openOther.IsCompleted);
        openOther.GetAwaiter().GetResult();
        if (tabs.SelectedContent is not FileDocumentView otherView || HasDiagnostic(otherView))
            throw new InvalidOperationException("One folder’s enable decision must not activate another folder.");
        var child = window.OpenStartupPath(nested.FullName);
        WaitFor(window, () => child.IsCompleted);
        WaitForWorkspaceExtensionScan(window);
        if (HasDiagnostic(view)) throw new InvalidOperationException("The newly opened child’s default must supersede its enabled parent.");
        if (File.Exists(caseAlias))
        {
            var alias = window.OpenStartupPath(caseAlias);
            WaitFor(window, () => alias.IsCompleted);
            if (tabs.SelectedContent is not FileDocumentView aliasView) throw new InvalidOperationException("Could not open the case alias.");
            var timer = Stopwatch.StartNew();
            WaitFor(window, () => HasDiagnostic(aliasView) || timer.ElapsedMilliseconds >= 700);
            if (HasDiagnostic(aliasView)) throw new InvalidOperationException("A casing alias must still use the active folder’s disabled state.");
        }
        var parent = window.OpenStartupPath(folder.FullName);
        tabs.SelectedItem = originalTab;
        WaitFor(window, () => parent.IsCompleted && HasDiagnostic(view));
        var aliasRoot = Path.GetDirectoryName(Path.GetDirectoryName(caseAlias))!;
        if (Directory.Exists(aliasRoot) && MsBuildLocalFile.DirectoryIdentity(aliasRoot) is { } aliasId &&
            MsBuildLocalFile.DirectoryIdentity(folder.FullName) == aliasId)
        {
            var reopenAlias = window.OpenStartupPath(aliasRoot);
            WaitFor(window, () => reopenAlias.IsCompleted && HasDiagnostic(view));
        }
        _ = window.OpenStartupPath(intermediate.FullName);
        var winningOpen = window.OpenStartupPath(other.FullName);
        WaitFor(window, () => winningOpen.IsCompleted);
        if (HasDiagnostic(view)) throw new InvalidOperationException("A superseded open must not replace the last applied folder when refreshing surviving tabs.");
        var reopened = new MainWindow(settings);
        try
        {
            var discoveries = 0;
            reopened.DiscoverGoTools = _ => { discoveries++; return (processFixture, processFixture); };
            OpenFolder(other.FullName);
            var restoredSwitch = WorkspaceExtensionSwitch(reopened, "Go");
            if (restoredSwitch.IsChecked != false || discoveries != 0)
                throw new InvalidOperationException("An unrelated folder must not inherit Go approval or attempt to start tools.");
            OpenFolder(folder.FullName);
            if (WorkspaceExtensionSwitch(reopened, "Json").IsChecked != true)
                throw new InvalidOperationException("An approved extension must stay enabled in a new Builder window.");
            if (restoredSwitch.IsChecked != true || discoveries != 1)
                throw new InvalidOperationException("Remembered Go approval must attempt startup even with no source tab open.");

            // A normal folder switch stops the process but must not discard the grant.
            var reopenedServers = (System.Collections.IDictionary)typeof(MainWindow)
                .GetField("goServers", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(reopened)!;
            OpenFolder(other.FullName);
            if (reopenedServers.Contains(folder.FullName))
                throw new InvalidOperationException("Switching away must retire the approved Go session.");
            OpenFolder(folder.FullName);
            if (restoredSwitch.IsChecked != true || discoveries != 2)
                throw new InvalidOperationException("Returning to an approved folder must restore the Go session.");
            var globalGo = (ComboBox)reopened.FindName("GoExtensionMode");
            globalGo.SelectedIndex = 0;
            if (reopenedServers.Contains(folder.FullName))
                throw new InvalidOperationException("A global disable must stop the approved Go session.");
            globalGo.SelectedIndex = 1;
            OpenWorkspaceExtensionFlyout(reopened);
            if (restoredSwitch.IsChecked != true || discoveries != 3)
                throw new InvalidOperationException("Global re-enable must honor the remembered folder approval.");

            OpenFolder(other.FullName);
            var original = Path.Combine(root, "original-discovered-project");
            Directory.Move(folder.FullName, original);
            try
            {
                var replacement = Directory.CreateDirectory(folder.FullName);
                File.Copy(otherJson, Path.Combine(replacement.FullName, "settings.json"));
                File.Copy(Path.Combine(other.FullName, "main.go"), Path.Combine(replacement.FullName, "main.go"));
                OpenFolder(folder.FullName);
                if (restoredSwitch.IsChecked != false || discoveries != 3)
                    throw new InvalidOperationException("A different directory at the old path must not inherit Go approval.");
            }
            finally
            {
                OpenFolder(other.FullName);
                Directory.Delete(folder.FullName, recursive: true);
                Directory.Move(original, folder.FullName);
            }
            OpenFolder(folder.FullName);
            if (restoredSwitch.IsChecked != true || discoveries != 4)
                throw new InvalidOperationException("The original directory must still have its own approval.");
            restoredSwitch.IsChecked = false;
            OpenFolder(other.FullName);
            OpenFolder(folder.FullName);
            if (restoredSwitch.IsChecked != false || discoveries != 4)
                throw new InvalidOperationException("Turning off the folder switch must revoke remembered Go approval.");

            reopened.DiscoverGoTools = _ => (null, null);
            restoredSwitch.IsChecked = true;
            var second = new MainWindow(settings);
            try
            {
                second.DiscoverGoTools = _ => (null, null);
                OpenFolderIn(second, folder.FullName);
                var secondSwitch = WorkspaceExtensionSwitch(second, "Go");
                var secondGoRow = VisibleWorkspaceExtensionRows(second).Single(row => ReferenceEquals(RowSwitch(row), secondSwitch));
                if (secondSwitch.IsChecked != true) throw new InvalidOperationException("A second window must see the saved Go approval.");
                restoredSwitch.IsChecked = false;
                second.DiscoverGoTools = _ => (processFixture, processFixture);
                var secondSetup = second.CreateGoSetupDialog();
                secondSetup.Close();
                var secondServers = (System.Collections.IDictionary)typeof(MainWindow)
                    .GetField("goServers", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(second)!;
                if (secondServers.Contains(folder.FullName))
                    throw new InvalidOperationException("Tool setup must recheck whether another window revoked approval.");

                restoredSwitch.IsChecked = true;
                second.DiscoverGoTools = _ => (null, null);
                OpenFolderIn(second, folder.FullName);
                if (secondGoRow.Visibility != Visibility.Visible || secondSwitch.IsChecked != true)
                    throw new InvalidOperationException("Reopening must read the newly saved Go approval.");
                restoredSwitch.IsChecked = false;
                WaitFor(second, () => secondGoRow.Visibility == Visibility.Visible && secondSwitch.IsChecked == false);

                var pausedGo = (ComboBox)second.FindName("GoExtensionMode");
                pausedGo.SelectedIndex = 0;
                OpenWorkspaceExtensionFlyout(second);
                if (secondGoRow.Visibility != Visibility.Collapsed || VisibleWorkspaceExtensionRows(second).Count() != 1)
                    throw new InvalidOperationException("Paused Go must be hidden unless it has a saved approval.");
                try
                {
                    restoredSwitch.IsChecked = true;
                    WaitFor(second, () => secondGoRow.Visibility == Visibility.Visible && secondSwitch.IsChecked == true);
                    restoredSwitch.IsChecked = false;
                    WaitFor(second, () => secondGoRow.Visibility == Visibility.Collapsed && secondSwitch.IsChecked == false);
                    if (secondServers.Contains(folder.FullName))
                        throw new InvalidOperationException("A paused window must track approvals without starting Go.");
                }
                finally { pausedGo.SelectedIndex = 1; }
            }
            finally { second.Close(); }

            restoredSwitch.IsChecked = true;
            OpenFolder(other.FullName);
            File.Delete(goFile);
            globalGo.SelectedIndex = 0;
            OpenFolder(folder.FullName);
            var goRow = VisibleWorkspaceExtensionRows(reopened).SingleOrDefault(row => ReferenceEquals(RowSwitch(row), restoredSwitch));
            if (goRow is null || RowMatchText(goRow) != "Approval saved for this folder" || restoredSwitch.IsChecked != true)
                throw new InvalidOperationException("Go approval must be revocable without matching files or globally enabled Go.");
            ToggleProvider(restoredSwitch).Toggle();
            if (goRow.Visibility != Visibility.Collapsed || restoredSwitch.IsChecked != false)
                throw new InvalidOperationException("Revoking approval must hide unmatched, globally paused Go.");
            OpenFolder(other.FullName);
            OpenFolder(folder.FullName);
            if (goRow.Visibility != Visibility.Collapsed || restoredSwitch.IsChecked != false)
                throw new InvalidOperationException("Reopening must not restore the revoked approval.");
            File.WriteAllText(goFile, "package main\n");
            globalGo.SelectedIndex = 1;

            void OpenFolder(string path) => OpenFolderIn(reopened, path);
        }
        finally { reopened.Close(); }
        webScript.SelectedIndex = 1;
        CheckApprovedGoProcessBoundary(folder.FullName, goFile);
        Console.WriteLine("PASS unified workspace extension flyout, scan state, bulk toggle, scoped activation, remembered approvals, folder replacement, and revocation");

        static void OpenFolderIn(MainWindow target, string path)
        {
            var load = target.OpenStartupPath(path);
            WaitFor(target, () => load.IsCompleted);
            load.GetAwaiter().GetResult();
            WaitForWorkspaceExtensionScan(target);
            OpenWorkspaceExtensionFlyout(target);
        }

        void CheckSwitches(bool jsonOn, bool goOn, bool? allOn, ToggleState automationState, string enabledCount)
        {
            if (jsonSwitch.IsChecked != jsonOn || toggle.IsChecked != goOn || master.IsChecked != allOn ||
                masterProvider.ToggleState != automationState || count.Text != enabledCount)
                throw new InvalidOperationException($"Expected JSON={jsonOn}, Go={goOn}, master={automationState}, and count {enabledCount}.");
        }

        void Capture(string name)
        {
            if (string.IsNullOrEmpty(captures)) return;
            var surface = (FrameworkElement)window.Content;
            WaitFor(window, () => true);
            var bitmap = new RenderTargetBitmap((int)surface.ActualWidth, (int)surface.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(surface);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(Path.Combine(captures, name + ".png"));
            encoder.Save(stream);
        }
    }

    private static void WaitForWorkspaceExtensionScan(MainWindow window) =>
        WaitFor(window, () => ((Border)window.FindName("WorkspaceExtensionScanBadge")).Visibility == Visibility.Collapsed);

    private static void OpenWorkspaceExtensionFlyout(MainWindow window)
    {
        if (window.FindName("WorkspaceExtensionButtons") is not Panel buttons ||
            window.FindName("WorkspaceExtensionsLauncher") is not Button launcher ||
            buttons.Children.Count != 1 || !ReferenceEquals(buttons.Children[0], launcher) ||
            window.FindName("WorkspaceExtensionPopup") is not Border popup)
            throw new InvalidOperationException("Expected one declarative workspace extension launcher and its flyout.");
        if (popup.Visibility != Visibility.Visible) launcher.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (popup.Visibility != Visibility.Visible) throw new InvalidOperationException("The launcher must open the folder extensions flyout.");
    }

    private static IEnumerable<Border> WorkspaceExtensionRows(MainWindow window) =>
        ((Panel)window.FindName("WorkspaceExtensionRows")).Children.Cast<Border>();

    private static IEnumerable<Border> VisibleWorkspaceExtensionRows(MainWindow window) =>
        WorkspaceExtensionRows(window).Where(row => row.Visibility == Visibility.Visible);

    private static CheckBox RowSwitch(Border row) => (CheckBox)((DockPanel)row.Child).Children[0];

    private static string RowMatchText(Border row) => ((TextBlock)((StackPanel)((DockPanel)row.Child).Children[2]).Children[1]).Text;

    private static CheckBox WorkspaceExtensionSwitch(MainWindow window, string extension) =>
        VisibleWorkspaceExtensionRows(window).Select(RowSwitch)
            .Single(toggle => AutomationProperties.GetAutomationId(toggle) == $"WorkspaceExtension{extension}Switch");

    private static IToggleProvider ToggleProvider(CheckBox toggle) =>
        (IToggleProvider)new CheckBoxAutomationPeer(toggle).GetPattern(PatternInterface.Toggle);

    private static string GoProcessFixture() => Path.Combine(Environment.SystemDirectory, "whoami.exe");

    private static void CheckApprovedGoProcessBoundary(string folder, string goFile)
    {
        // A known local executable that exits without speaking LSP. The real
        // launcher must start it from approval (no open buffer) exactly once.
        var exitsImmediately = GoProcessFixture();
        var parent = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(folder)!, "pinned-go-parent"));
        var pinned = parent.CreateSubdirectory("workspace").FullName;
        var pinnedFile = Path.Combine(pinned, Path.GetFileName(goFile));
        var moved = parent.FullName + "-moved";
        var inspected = false;
        using var server = new GoLanguageServer(exitsImmediately, exitsImmediately, pinned, approvedSessionOnly: true,
            approvedIdentity: MsBuildLocalFile.DirectoryIdentity(pinned) ?? throw new InvalidOperationException("Missing Go fixture identity."),
            isApproved: () =>
            {
                try
                {
                    Directory.Move(parent.FullName, moved);
                    throw new InvalidOperationException("Go must guard workspace ancestors before starting the process.");
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                File.WriteAllText(pinnedFile, "package main");
                inspected = true;
                return true;
            });
        ExpectNoSession();
        try
        {
            server.RunApprovedSessionAsync().WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
            throw new InvalidOperationException("The protocol fixture unexpectedly initialized.");
        }
        catch (IOException error) when (error.Message.StartsWith("The Go language server", StringComparison.Ordinal) &&
                                       !error.Message.Contains("approved", StringComparison.Ordinal)) { }
        ExpectNoSession();
        if (!inspected) throw new InvalidOperationException("The directory guard must allow ordinary edits inside the workspace.");
        server.Dispose();
        Directory.Move(parent.FullName, moved);
        Console.WriteLine("PASS scoped Go process uses guarded directory paths, releases them on dispose, and cannot be restarted by analysis");

        void ExpectNoSession()
        {
            try
            {
                server.AnalyzeAsync(pinnedFile, "package main", 1, default).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                throw new InvalidOperationException("Analysis unexpectedly proceeded without a live, explicitly approved session.");
            }
            catch (IOException error) when (error.Message.Contains("approved Go session", StringComparison.Ordinal)) { }
        }
    }

    private static void CheckTerminalTab(MainWindow window)
    {
        if (window.FindName("TerminalItem") is not MenuItem { Header: "New _Terminal", Command: RoutedCommand create, InputGestureText: "Ctrl+`" } ||
            window.InputBindings.OfType<KeyBinding>().All(binding => binding.Command != create || binding.Key != Key.Oem3 || binding.Modifiers != ModifierKeys.Control))
            throw new InvalidOperationException("View must expose the Terminal command and its shortcut.");
        var tabs = (TabControl)window.FindName("DocumentTabs");
        if (window.FindName("TerminalButton") is not null || window.FindName("WorkspaceSearchButton") is not null)
            throw new InvalidOperationException("Search and Terminal must not appear in the title bar.");
        var search = tabs.Items.OfType<TabItem>().First(tab => tab.Content is WorkspaceSearchView);
        var file = tabs.Items.OfType<TabItem>().First(tab => tab.Content is FileDocumentView);
        tabs.ApplyTemplate();
        var plus = (Button?)tabs.Template.FindName("NewTerminalTabButton", tabs) ?? throw new InvalidOperationException("Missing tab-strip plus.");
        tabs.SelectedItem = search;
        if (plus.Visibility != Visibility.Visible || !ReferenceEquals(plus.Command, create))
            throw new InvalidOperationException("Plus must create a terminal from Search.");
        tabs.SelectedItem = file;
        if (plus.Visibility != Visibility.Collapsed) throw new InvalidOperationException("Plus must be hidden on a file tab.");
        create.Execute(null, window);
        if (tabs.SelectedItem is not TabItem { Header: "Terminal · PowerShell", Content: TerminalSessionView session } terminal || plus.Visibility != Visibility.Visible)
            throw new InvalidOperationException("Terminal must fill the tab directly with the strip plus visible.");
        create.Execute(null, window);
        if (tabs.SelectedItem is not TabItem { Header: "Terminal · PowerShell 2", Content: TerminalSessionView } second || !tabs.Items.Contains(terminal))
            throw new InvalidOperationException("New Terminal must create an independent session even from a Terminal tab.");
        session.SendInput("Write-Output ('Hidden_' + 'session_ok')\r");
        tabs.SelectedItem = terminal;
        WaitFor(window, () => session.ScreenText.Contains("Hidden_session_ok", StringComparison.Ordinal), timeoutMs: 20_000);
        WaitFor(window, () => Visuals(second).OfType<Button>().Any(button => ReferenceEquals(button.Tag, second)));
        Visuals(second).OfType<Button>().Single(button => ReferenceEquals(button.Tag, second)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (tabs.Items.Contains(second) || !tabs.Items.Contains(terminal))
            throw new InvalidOperationException("End session must close only the chosen terminal.");
        tabs.SelectedItem = file;
        if (plus.Visibility != Visibility.Collapsed) throw new InvalidOperationException("Switching back to a document must hide plus.");
        Console.WriteLine("PASS Terminal tabs: no title-bar buttons or toolbar, contextual plus, new sessions, and independent close");
    }

    private static void CheckLargeSearch(MainWindow window, string root)
    {
        const string term = "powershell";
        var folder = Directory.CreateDirectory(Path.Combine(root, "large-search")).FullName;
        File.WriteAllLines(Path.Combine(folder, "000-dense.txt"), Enumerable.Repeat(term, 480));
        for (var i = 1; i <= 300; i++) File.WriteAllText(Path.Combine(folder, $"{i:D3}-sparse.txt"), term);
        Run(folder, 780);
        if (Environment.GetEnvironmentVariable("BUILDER_SEARCH_REPO") is { Length: > 0 } repo) Run(repo, null);

        void Run(string path, int? expected)
        {
            var opened = window.OpenStartupPath(path);
            WaitFor(window, () => opened.IsCompleted);
            opened.GetAwaiter().GetResult();
            MainWindow.NewSearchTabCommand.Execute(null, window);
            var tabs = (TabControl)window.FindName("DocumentTabs");
            var sibling = (TabItem)tabs.SelectedItem;
            MainWindow.NewSearchTabCommand.Execute(null, window);
            var tab = (TabItem)tabs.SelectedItem;
            var query = SearchControl<TextBox>(tab, "SearchQuery");
            var list = SearchControl<ListBox>(tab, "SearchResults");
            var status = SearchControl<TextBlock>(tab, "SearchStatus");
            if (expected is not null) SearchControl<RadioButton>(tab, "ContentMatches").IsChecked = true;
            if (list.Items.Groups is not null)
                throw new InvalidOperationException("Large search must display headers and matches in one virtualized list, not nested WPF groups.");
            var started = Stopwatch.GetTimestamp();
            var previous = started;
            var longest = TimeSpan.Zero;
            var partial = false;
            var first = TimeSpan.Zero;
            var heartbeat = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(15) };
            heartbeat.Tick += (_, _) =>
            {
                var now = Stopwatch.GetTimestamp();
                var interval = Stopwatch.GetElapsedTime(previous, now);
                if (interval > longest) longest = interval;
                previous = now;
                if (!partial && list.Items.Count > 0 && status.Text.EndsWith("Searching…", StringComparison.Ordinal))
                {
                    first = Stopwatch.GetElapsedTime(started, now);
                    tabs.SelectedItem = sibling;
                    partial = ReferenceEquals(tabs.SelectedItem, sibling);
                    tabs.SelectedItem = tab;
                }
            };
            heartbeat.Start();
            query.Text = term;
            try { WaitFor(window, () => !status.Text.EndsWith("Searching…", StringComparison.Ordinal), timeoutMs: 20_000); }
            finally { heartbeat.Stop(); }
            if (!partial || longest >= TimeSpan.FromMilliseconds(500) || list.Items.Count < 50 ||
                (expected is { } count && !status.Text.StartsWith($"{count:N0} matching lines", StringComparison.Ordinal)))
                throw new InvalidOperationException($"Search did not stream responsively: {status.Text}; input gap {longest.TotalMilliseconds:F0} ms.");
            var last = list.Items[^1];
            list.ScrollIntoView(last);
            WaitFor(window, () => list.ItemContainerGenerator.ContainerFromItem(last) is ListBoxItem);
            if (Visuals(list).OfType<ListBoxItem>().Count() >= 120)
                throw new InvalidOperationException("Search must not realize offscreen rows when scrolling to the end.");
            if (expected is not null)
            {
                var selected = list.Items[1];
                list.SelectedItem = selected;
                var scroller = Visuals(list).OfType<ScrollViewer>().First();
                var disclosure = Visuals(list).OfType<Expander>().Single(item => AutomationProperties.GetName(item) == "300-sparse.txt");
                WaitFor(window, () => scroller.VerticalOffset > 1000);
                var offset = scroller.VerticalOffset;
                var visibleCount = list.Items.Count;
                // Model the focused disclosure without stealing focus from the active desktop.
                var focusKey = (DependencyPropertyKey)typeof(UIElement).GetField("IsKeyboardFocusWithinPropertyKey",
                    BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
                list.SetValue(focusKey, true);
                try
                {
                    ((IExpandCollapseProvider)UIElementAutomationPeer.CreatePeerForElement(disclosure)!
                        .GetPattern(PatternInterface.ExpandCollapse)).Collapse();
                    var settled = window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
                    WaitFor(window, () => list.Items.Count == visibleCount - 1 && settled.Task.IsCompleted);
                    if (!ReferenceEquals(list.SelectedItem, selected) || scroller.VerticalOffset < offset / 2)
                        throw new InvalidOperationException("Collapsing a distant file must not scroll back to the still-selected hit.");
                }
                finally { list.ClearValue(focusKey); }
            }
            var resultsStatus = status.Text;
            var elapsed = Stopwatch.GetElapsedTime(started);
            SearchControl<Button>(tab, "RefreshSearch").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            WaitFor(window, () => list.Items.Count > 0 && status.Text.EndsWith("Searching…", StringComparison.Ordinal));
            query.Text = Guid.NewGuid().ToString("N");
            WaitFor(window, () => status.Text.StartsWith("No matches", StringComparison.Ordinal) && list.Items.Count == 0, timeoutMs: 20_000);
            Console.WriteLine($"PASS large search ({(expected is null ? "Builder checkout" : "fixture")}): {resultsStatus}; first observed results {first.TotalMilliseconds:F0} ms, completion and end scroll {elapsed.TotalMilliseconds:F0} ms, max input gap {longest.TotalMilliseconds:F0} ms; streamed tab switch and query replacement");
        }
    }

    private static void CheckSearchTabs(MainWindow window, string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "search-fixture")).FullName;
        var nested = Directory.CreateDirectory(Path.Combine(folder, "nested")).FullName;
        var file = Path.Combine(nested, "workspace.txt");
        File.WriteAllText(file, "first\r\n🌱 workspace watch\n");
        var opened = window.OpenStartupPath(folder);
        WaitFor(window, () => opened.IsCompleted);
        opened.GetAwaiter().GetResult();
        var tabs = (TabControl)window.FindName("DocumentTabs");
        if (window.FindName("NewSearchItem") is not MenuItem { Command: RoutedCommand open, InputGestureText: "Ctrl+Shift+F" })
            throw new InvalidOperationException("New Search must be discoverable under View.");
        if (window.InputBindings.OfType<KeyBinding>().All(binding => binding.Command != open || binding.Key != Key.F ||
            binding.Modifiers != (ModifierKeys.Control | ModifierKeys.Shift)))
            throw new InvalidOperationException("Workspace Search must use Ctrl+Shift+F.");

        open.Execute(null, window);
        var first = (TabItem)tabs.SelectedItem;
        var query = SearchControl<TextBox>(first, "SearchQuery");
        var results = SearchControl<ListBox>(first, "SearchResults");
        var copy = SearchControl<Button>(first, "CopySearchDiagnostics");
        string diagnostics = "";
        ((WorkspaceSearchView)first.Content).WriteDiagnosticsClipboard = value => diagnostics = value;
        if (copy.IsEnabled) throw new InvalidOperationException("An empty query must not export an older search.");
        query.Text = "workspace";
        copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (!diagnostics.Contains("state=running; stage=debounce", StringComparison.Ordinal))
            throw new InvalidOperationException("Diagnostics must be copyable before a slow search returns.");
        WaitFor(window, () => results.Items.Count == 4);
        WaitFor(window, () =>
        {
            copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            return diagnostics.Contains("state=completed", StringComparison.Ordinal);
        });
        if (!diagnostics.Contains("catalog_files=1; discovery_skipped=0; read_attempts=1; read_failures=0", StringComparison.Ordinal) ||
            !diagnostics.Contains("filename_hits=1; content_line_hits=1; skipped_total=0; truncated=false", StringComparison.Ordinal) ||
            diagnostics.Contains("first_content_ms=n/a", StringComparison.Ordinal) || diagnostics.Contains("first_filename_ms=n/a", StringComparison.Ordinal) ||
            diagnostics.Contains("workspace", StringComparison.OrdinalIgnoreCase) || diagnostics.Contains(folder, StringComparison.OrdinalIgnoreCase) ||
            diagnostics.Contains("watch", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Copy diagnostics must include measured work without query, path, or source text.");
        Console.WriteLine("PASS Workspace Search diagnostics: in-flight and completed reports, exact counters, and redaction");
        if (!Equals(first.Header, "Search: workspace")) throw new InvalidOperationException("Search tab must show its query.");
        window.UpdateLayout();
        Expander? Group(string name) => Visuals(results).OfType<Expander>().SingleOrDefault(item => AutomationProperties.GetName(item) == name);
        static IExpandCollapseProvider Disclosure(Expander expander) => (IExpandCollapseProvider)
            UIElementAutomationPeer.CreatePeerForElement(expander)!.GetPattern(PatternInterface.ExpandCollapse);
        var groupName = Path.Combine("nested", "workspace.txt");
        WaitFor(window, () => Group(groupName) is not null);
        results.SelectedIndex = 3;
        Disclosure(Group(groupName)!).Collapse();
        WaitFor(window, () => results.SelectedIndex == 1 && results.Items.Count == 3 && Group(groupName) is { IsExpanded: false });
        if (SearchControl<TextBlock>(first, "SearchStatus").Text != "1 filename match · 1 matching line")
            throw new InvalidOperationException("Collapsing must keep all matches counted.");
        Disclosure(Group(groupName)!).Expand();
        WaitFor(window, () => results.Items.Count == 4 && Group(groupName) is { IsExpanded: true });

        open.Execute(null, window);
        var second = (TabItem)tabs.SelectedItem;
        var secondQuery = SearchControl<TextBox>(second, "SearchQuery");
        var secondResults = SearchControl<ListBox>(second, "SearchResults");
        if (ReferenceEquals(first, second) || secondQuery.Text.Length != 0 || !Equals(second.Header, "New Search"))
            throw new InvalidOperationException("New Search must leave the old search alone.");
        secondQuery.Text = "watch";
        SearchControl<RadioButton>(second, "ContentMatches").IsChecked = true;
        WaitFor(window, () => secondResults.Items.Count == 2);
        tabs.SelectedItem = first;
        var previousDiagnostics = diagnostics;
        copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (!Equals(previousDiagnostics, diagnostics)) throw new InvalidOperationException("Another tab overwrote finished search diagnostics.");
        if (query.Text != "workspace" || results.Items.Count != 4 || !Equals(second.Header, "Search: watch") ||
            SearchControl<RadioButton>(first, "AllMatches").IsChecked != true)
            throw new InvalidOperationException("Each search tab must retain independent results and query.");
        WaitFor(window, () => query.ActualWidth > 200 && Visuals(first).OfType<TextBlock>().Any(text => text.Text == "Search: workspace") &&
            Visuals(results).OfType<TextBlock>().Any(text => text.Inlines.OfType<Run>().Any(run => run.Text == "workspace" && run.Background is not null)));
        if (Environment.GetEnvironmentVariable("BUILDER_SEARCH_CAPTURE") is { Length: > 0 } capture)
        {
            var visual = (FrameworkElement)window.Content;
            var bitmap = new RenderTargetBitmap((int)visual.ActualWidth, (int)visual.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(capture);
            png.Save(stream);
        }
        results.SelectedIndex = 3;
        SearchControl<Button>(first, "OpenSearchResult").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        WaitFor(window, () => tabs.SelectedContent is FileDocumentView { Document: not null } view &&
            view.Viewport.CaretOffset == "first\r\n🌱 workspace".Length);
        var source = (FileDocumentView)tabs.SelectedContent;
        if (!PressMouseBack(source.Viewport) || !ReferenceEquals(tabs.SelectedItem, first) ||
            results.SelectedIndex != 3 || tabs.Items.IndexOf(second) < 0)
            throw new InvalidOperationException("Mouse Back must return to the originating search and retain its selected hit.");
        var end = source.Document!.Text.Length;
        if (source.Viewport.ReplaceText?.Invoke(end, 0, "draft-only hit\n") != true) throw new InvalidOperationException("Could not edit search fixture.");
        try
        {
            query.Text = "draft-only";
            WaitFor(window, () => results.Items.Count == 2);
            if (File.ReadAllText(file).Contains("draft-only", StringComparison.Ordinal))
                throw new InvalidOperationException("Search must not save the edited buffer.");
        }
        finally { source.Viewport.ReplaceText?.Invoke(end, "draft-only hit\n".Length, ""); }
        // Replacing a query and closing another tab cannot publish into the surviving session.
        query.Text = "workspace";
        var secondClose = default(Button);
        WaitFor(window, () => (secondClose = Visuals(second).OfType<Button>()
            .SingleOrDefault(button => AutomationProperties.GetName(button) == "Close Search: watch")) is not null);
        secondQuery.Text = "no-such-result";
        secondClose!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        WaitFor(window, () => results.Items.Count == 4 && !tabs.Items.Contains(second));
        if (!ReferenceEquals(tabs.SelectedItem, first) || !Equals(first.Header, "Search: workspace"))
            throw new InvalidOperationException("Closing a search must not reset the other tab.");
        var stale = Directory.CreateDirectory(Path.Combine(folder, "stale")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(root, "search-outside")).FullName;
        File.WriteAllText(Path.Combine(stale, "moved.txt"), "stale fixture");
        File.WriteAllText(Path.Combine(outside, "moved.txt"), "outside fixture");
        SearchControl<RadioButton>(first, "FilenameMatches").IsChecked = true;
        query.Text = "moved.txt";
        SearchControl<Button>(first, "RefreshSearch").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        WaitFor(window, () => results.Items.Count == 2);
        Directory.Delete(stale, recursive: true);
        using var junction = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{stale}\" \"{outside}\"")
            { UseShellExecute = false, CreateNoWindow = true })!;
        if (!junction.WaitForExit(5_000) || junction.ExitCode != 0) throw new InvalidOperationException("Could not create search-scope fixture.");
        try
        {
            SearchControl<Button>(first, "OpenSearchResult").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            WaitFor(window, () => !ReferenceEquals(tabs.SelectedItem, first) ||
                SearchControl<TextBlock>(first, "SearchStatus").Text.StartsWith("Couldn’t open that result", StringComparison.Ordinal));
            if (!ReferenceEquals(tabs.SelectedItem, first) || tabs.Items.OfType<TabItem>().Any(tab => Equals(tab.Tag, Path.Combine(stale, "moved.txt"))))
                throw new InvalidOperationException("A stale Search result must not open a directory-redirected file.");
        }
        finally { Directory.Delete(stale); }

        SearchControl<RadioButton>(first, "ContentMatches").IsChecked = true;
        query.Text = " workspace ";
        WaitFor(window, () => results.Items.Count == 2);
        SearchControl<Button>(first, "OpenSearchResult").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        WaitFor(window, () => tabs.SelectedContent is FileDocumentView current &&
            current.Viewport.CaretOffset == "first\r\n🌱 workspace ".Length);
        tabs.SelectedItem = first;

        var ignore = Path.Combine(folder, ".gitignore");
        File.WriteAllText(ignore, "unrelated\n");
        var ignoreTarget = Path.Combine(folder, "ignore-rule.txt");
        File.WriteAllText(ignoreTarget, "plain fixture");
        SearchControl<RadioButton>(first, "FilenameMatches").IsChecked = true;
        query.Text = "ignore-rule";
        SearchControl<Button>(first, "RefreshSearch").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        WaitFor(window, () => results.Items.Count == 2);
        var watched = (ExplorerFolder)typeof(MainWindow).GetField("workspaceFolder", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
        var revision = watched.SearchRevision;
        File.WriteAllText(ignore, "ignore-rule.txt\n");
        WaitFor(window, () => watched.SearchRevision != revision);
        query.Text = "ignore-rule.txt";
        WaitFor(window, () => SearchControl<TextBlock>(first, "SearchStatus").Text == "No matches.");
        if (results.Items.Count != 0) throw new InvalidOperationException("An edited ignore file must invalidate the filename catalog.");
        var actualPath = Path.Combine(folder, "alias-case.txt");
        var aliasPath = Path.Combine(folder, "ALIAS-CASE.txt");
        File.WriteAllText(actualPath, "alias fixture");
        var openingAlias = window.OpenStartupPath(aliasPath);
        WaitFor(window, () => openingAlias.IsCompleted && tabs.SelectedContent is FileDocumentView { Document: not null });
        var aliasTab = (TabItem)tabs.SelectedItem;
        var aliasView = (FileDocumentView)aliasTab.Content;
        const string draft = " unsaved-casing-hit";
        var originalLength = aliasView.Document!.Text.Length;
        if (aliasView.Viewport.ReplaceText?.Invoke(originalLength, 0, draft) != true) throw new InvalidOperationException("Could not edit casing fixture.");
        try
        {
            tabs.SelectedItem = first;
            SearchControl<RadioButton>(first, "ContentMatches").IsChecked = true;
            query.Text = "unsaved-casing-hit";
            SearchControl<Button>(first, "RefreshSearch").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            WaitFor(window, () => results.Items.Count == 2);
            SearchControl<Button>(first, "OpenSearchResult").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            WaitFor(window, () => aliasView.Viewport.CaretOffset == originalLength + draft.Length);
            if (!ReferenceEquals(tabs.SelectedItem, aliasTab) || tabs.Items.OfType<TabItem>().Any(tab => Equals(tab.Tag, actualPath)))
                throw new InvalidOperationException("A verified casing alias must reuse the existing edited tab.");
        }
        finally { aliasView.Viewport.ReplaceText?.Invoke(originalLength, draft.Length, ""); }
        File.WriteAllText(Path.Combine(folder, "a-many.txt"), "group-check\ngroup-check\ngroup-check");
        File.WriteAllText(Path.Combine(folder, "b-few.txt"), "group-check");
        tabs.SelectedItem = first;
        query.Text = "group-check";
        var refresh = SearchControl<Button>(first, "RefreshSearch");
        refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        WaitFor(window, () => results.Items.Count == 6 && Group("a-many.txt") is not null && Group("b-few.txt") is not null &&
            results.ItemContainerGenerator.ContainerFromIndex(1) is ListBoxItem);
        var firstLine = (ListBoxItem)results.ItemContainerGenerator.ContainerFromIndex(1);
        using (var keySource = new HwndSource(new HwndSourceParameters("Builder search key fixture", 1, 1)))
        {
            results.SelectedIndex = 1;
            var key = new KeyEventArgs(Keyboard.PrimaryDevice, keySource, 0, Key.Down) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            firstLine.RaiseEvent(key);
            if (key.Handled || results.SelectedIndex != 1)
                throw new InvalidOperationException("Arrow keys from a focused result must reach native ListBox focus navigation.");
        }
        results.SelectedIndex = 1;
        Disclosure(Group("a-many.txt")!).Collapse();
        WaitFor(window, () => results.Items.Count == 3 && Group("a-many.txt") is { IsExpanded: false } && Group("b-few.txt") is { IsExpanded: true });
        if (results.SelectedIndex != 2 || AutomationProperties.GetHelpText(Group("a-many.txt")!) != "Matching lines: 3")
            throw new InvalidOperationException("The next file must remain reachable and the collapsed file must retain its count.");
        refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        WaitFor(window, () => results.Items.Count == 3 && Group("a-many.txt") is { IsExpanded: false } && Group("b-few.txt") is { IsExpanded: true });
        Disclosure(Group("a-many.txt")!).Expand();
        WaitFor(window, () => results.Items.Count == 6 && Group("a-many.txt") is { IsExpanded: true });
        Console.WriteLine("PASS Search content groups: independent expansion, visible selection, preserved count, and refresh retention");
        Console.WriteLine("PASS Workspace Search tabs: independent query/filter/results, UTF-16 and whitespace navigation, unsaved casing aliases, independent close, stale-path rejection, and ignore refresh");
    }

    private static T SearchControl<T>(TabItem tab, string name) where T : FrameworkElement =>
        (tab.Content as FrameworkElement)?.FindName(name) as T ??
        throw new InvalidOperationException($"Missing search control {name}");

    private static void CheckSmartIndentation(MainWindow window, string root)
    {
        var tabs = (TabControl)window.FindName("DocumentTabs");
        foreach (var (extension, toggleName, source, typed, expected) in new[]
        {
            ("json", "JsonExtensionMode", "{\n  \"items\": ", "[", "\n    "),
            ("json", "JsonExtensionMode", "{\n\t\"items\": ", "[", "\n\t\t"),
            ("json", "JsonExtensionMode", "{\n  \"items\": ", "{", "\n    "),
            ("json", "JsonExtensionMode", "{\n  \"value\": \"", "[", "\n  "),
            ("csproj", "MsBuildExtensionMode", "<Project>\n  <ItemGroup", " Condition='x > y'>", "\n    "),
            ("csproj", "MsBuildExtensionMode", "<Project>\n  <ItemGroup", " />", "\n  "),
            ("csproj", "MsBuildExtensionMode", "<Project>\n  <!-- ", "<ItemGroup>", "\n  "),
            ("csproj", "MsBuildExtensionMode", "<Project>\n  <ItemGroup>", "</ItemGroup>", "\n  "),
        })
        {
            var path = Path.Combine(root, $"indent-{Guid.NewGuid():N}.{extension}");
            File.WriteAllText(path, source);
            _ = window.OpenStartupPath(path);
            WaitFor(window, () => VisibleText(tabs) == source);
            var view = (FileDocumentView)((TabItem)tabs.SelectedItem).Content;
            var viewport = view.Viewport;
            viewport.PlaceCaret(source.Length);
            viewport.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice,
                new TextComposition(InputManager.Current, viewport, typed)) { RoutedEvent = TextCompositionManager.TextInputEvent });
            var beforeEnter = source + typed;
            if (view.Document?.Text != beforeEnter || !viewport.HandleEditingKey(Key.Enter, ModifierKeys.None) ||
                view.Document?.Text != beforeEnter + expected || viewport.CaretOffset != beforeEnter.Length + expected.Length)
                throw new InvalidOperationException($"{extension} Enter must use syntax from the current buffer after typing {typed} ({source}).");
            viewport.HandleEditingKey(Key.Enter, ModifierKeys.None);
            if (view.Document?.Text != beforeEnter + expected + expected)
                throw new InvalidOperationException($"{extension} must keep the same indentation when pressing Enter again on a blank line.");
            viewport.HandleEditingKey(Key.Z, ModifierKeys.Control);
            if (view.Document?.Text != beforeEnter + expected)
                throw new InvalidOperationException("One Undo must remove only the last smart newline and its indentation.");
            viewport.HandleEditingKey(Key.Z, ModifierKeys.Control);
            if (view.Document?.Text != beforeEnter)
                throw new InvalidOperationException("One Undo must remove the smart newline and indentation together.");

            var toggle = (ComboBox)window.FindName(toggleName);
            toggle.SelectedIndex = 0;
            viewport.HandleEditingKey(Key.Enter, ModifierKeys.None);
            var baseline = "\n" + string.Concat(beforeEnter.Split('\n')[^1].TakeWhile(c => c is ' ' or '\t'));
            if (view.Document?.Text != beforeEnter + baseline)
                throw new InvalidOperationException($"Disabling {extension} must immediately fall back to plain auto-indent in an open tab.");
            viewport.HandleEditingKey(Key.Z, ModifierKeys.Control);
            toggle.SelectedIndex = 1;
            viewport.HandleEditingKey(Key.Enter, ModifierKeys.None);
            if (view.Document?.Text != beforeEnter + expected)
                throw new InvalidOperationException($"Re-enabling {extension} must immediately restore smart indentation.");
            viewport.HandleEditingKey(Key.Z, ModifierKeys.Control);
            viewport.HandleEditingKey(Key.Z, ModifierKeys.Control);
        }

        var boundaryPath = Path.Combine(root, "indent-style-boundary.json");
        var boundarySource = "{" + new string('\n', 32) + "    \"value\": true\n}";
        File.WriteAllText(boundaryPath, boundarySource);
        _ = window.OpenStartupPath(boundaryPath);
        WaitFor(window, () => VisibleText(tabs) == boundarySource);
        var boundaryView = (FileDocumentView)((TabItem)tabs.SelectedItem).Content;
        boundaryView.Viewport.PlaceCaret(1);
        boundaryView.Viewport.HandleEditingKey(Key.Enter, ModifierKeys.None);
        var firstIndent = boundaryView.Document!.GetLine(1).ToString();
        boundaryView.Viewport.HandleEditingKey(Key.Enter, ModifierKeys.None);
        if (firstIndent.Length == 0 || !boundaryView.Document!.GetLine(2).SequenceEqual(firstIndent))
            throw new InvalidOperationException("Pressing Enter repeatedly must not change indentation as later lines move.");
        boundaryView.Viewport.HandleEditingKey(Key.Z, ModifierKeys.Control);
        boundaryView.Viewport.HandleEditingKey(Key.Z, ModifierKeys.Control);
        Console.WriteLine("PASS JSON and MSBuild smart Enter uses current syntax, respects toggles and undoes in one step");
    }

    private static void CheckSaveEditing(MainWindow window, string root)
    {
        var fixture = Directory.CreateDirectory(Path.Combine(root, "editing")).FullName;
        var path = Path.Combine(fixture, "editable.txt");
        const string before = "one\r\nsecond 🌱\n";
        const string after = "new\r\nsecond 🌱\n";
        var encoding = System.Text.Encoding.BigEndianUnicode;
        File.WriteAllText(path, before, encoding);
        _ = window.OpenStartupPath(path);
        var tabs = (TabControl)window.FindName("DocumentTabs");
        WaitFor(window, () => VisibleText(tabs) == before);
        if (window.FindName("SaveFileItem") is not MenuItem { InputGestureText: "Ctrl+S" } save)
            throw new InvalidOperationException("Opened documents should provide File → Save (Ctrl+S).");
        var tab = (TabItem)tabs.SelectedItem;
        var view = (FileDocumentView)tab.Content;
        var edit = typeof(TextViewport).GetProperty("ReplaceText", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(view.Viewport)
            as Func<int, int, string, bool>;
        if (edit?.Invoke(0, 3, "new") != true || VisibleText(tabs) != after || File.ReadAllText(path) != before ||
            AutomationProperties.GetItemStatus(tab) != "Unsaved changes")
            throw new InvalidOperationException("Edits should update the visible buffer and dirty indicator but not touch disk.");
        WaitFor(window, () => Visuals(tab).OfType<System.Windows.Shapes.Ellipse>()
            .Any(dot => dot.Name == "UnsavedDot" && dot.Visibility == Visibility.Visible && dot.ActualWidth > 0));
        ((RoutedCommand)save.Command).Execute(null, window);
        WaitFor(window, () => AutomationProperties.GetItemStatus(tab) != "Unsaved changes");
        if (!File.ReadAllBytes(path).SequenceEqual(encoding.GetPreamble().Concat(encoding.GetBytes(after))))
            throw new InvalidOperationException("The real Save command should preserve BOM, line endings and Unicode.");

        if (!edit(0, 3, "draft")) throw new InvalidOperationException("A second edit should remain possible after saving.");
        File.WriteAllText(path, "external update", encoding);
        ((RoutedCommand)save.Command).Execute(null, window);
        var error = (TextBlock)view.FindName("EditError");
        WaitFor(window, () => error.Text.Contains("changed on disk", StringComparison.Ordinal));
        if (VisibleText(tabs) != "draft\r\nsecond 🌱\n" || File.ReadAllText(path) != "external update" ||
            AutomationProperties.GetItemStatus(tab) != "Unsaved changes")
            throw new InvalidOperationException("A save conflict must keep the unsaved buffer and external changes intact.");
        // Return to the saved text before closing the fixture tab.
        _ = edit(0, 5, "new");
        CloseTab(window, tab);
        Console.WriteLine("PASS edited file saves with its original bytes, and an external change keeps the buffer dirty");
    }

    private static void CheckLiveExplorer(MainWindow window, string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "live-explorer")).FullName;
        var nested = Directory.CreateDirectory(Path.Combine(folder, "Nested")).FullName;
        var sibling = Directory.CreateDirectory(Path.Combine(folder, "Sibling")).FullName;
        File.WriteAllText(Path.Combine(nested, "keep.txt"), "selected");
        var tree = (TreeView)window.FindName("Explorer");
        window.OpenStartupPath(folder);
        WaitFor(window, () => tree.ItemContainerGenerator.ContainerFromIndex(0) is TreeViewItem
            { DataContext: ExplorerNode { Label: "Nested" } });
        var branch = (TreeViewItem)tree.ItemContainerGenerator.ContainerFromIndex(0);
        var siblingNode = (ExplorerNode)tree.Items[1];
        branch.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
        WaitFor(window, () => branch.ItemContainerGenerator.ContainerFromIndex(0) is TreeViewItem
            { DataContext: ExplorerNode { Label: "keep.txt" } });
        var selected = (TreeViewItem)branch.ItemContainerGenerator.ContainerFromIndex(0);
        selected.IsSelected = true;
        var selectedNode = (ExplorerNode)selected.DataContext;
        var branchNode = (ExplorerNode)branch.DataContext;
        var items = tree.ItemsSource;
        var observed = new List<(NotifyCollectionChangedAction Action, string? Name)>();
        ((INotifyCollectionChanged)items).CollectionChanged += (_, e) =>
            observed.Add((e.Action, (e.NewItems?[0] as ExplorerNode)?.Label));
        var branchChanges = new List<(NotifyCollectionChangedAction Action, string? Name)>();
        branchNode.Children.CollectionChanged += (_, e) =>
            branchChanges.Add((e.Action, (e.NewItems?[0] as ExplorerNode)?.Label));

        var added = Path.Combine(nested, "added.txt");
        var newFolder = Path.Combine(folder, "First");
        File.AppendAllText(Path.Combine(nested, "keep.txt"), "edited outside Builder");
        File.WriteAllText(added, "added");
        Directory.CreateDirectory(newFolder);
        bool Has(ItemsControl parent, string name) => parent.Items.OfType<ExplorerNode>().Any(node => node.Label == name);
        WaitFor(window, () => Has(branch, "added.txt") && Has(tree, "First"));
        if (!observed.SequenceEqual([(NotifyCollectionChangedAction.Add, "First")]) ||
            !branchChanges.SequenceEqual([(NotifyCollectionChangedAction.Add, "added.txt")]))
            throw new InvalidOperationException("Only the new rows should receive a collection notification.");
        if (!ReferenceEquals(tree.ItemsSource, items) || !branch.IsExpanded || !ReferenceEquals(tree.SelectedItem, selectedNode) ||
            !ReferenceEquals(tree.ItemContainerGenerator.ContainerFromIndex(1), branch) ||
            !ReferenceEquals(tree.Items[2], siblingNode) ||
            !ReferenceEquals(branch.Items[1], selectedNode))
            throw new InvalidOperationException($"Live changes should retain unaffected WPF rows, expansion, and selection: " +
                $"source={ReferenceEquals(tree.ItemsSource, items)}, expanded={branch.IsExpanded}, selected={ReferenceEquals(tree.SelectedItem, selectedNode)}, " +
                $"branch={ReferenceEquals(tree.ItemContainerGenerator.ContainerFromIndex(1), branch)}, " +
                $"sibling={ReferenceEquals(tree.Items[2], siblingNode)}, " +
                $"file={ReferenceEquals(branch.Items[1], selectedNode)}.");

        File.Move(added, Path.Combine(sibling, "moved.txt"));
        // Virtualization can recycle an unrelated offscreen container. Realize the target before expanding it.
        var scroll = FindVisual<ScrollViewer>(tree)!;
        scroll.ScrollToBottom();
        WaitFor(window, () => tree.ItemContainerGenerator.ContainerFromItem(siblingNode) is TreeViewItem);
        var siblingRow = (TreeViewItem)tree.ItemContainerGenerator.ContainerFromItem(siblingNode);
        siblingRow.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
        WaitFor(window, () => !Has(branch, "added.txt") && Has(siblingRow, "moved.txt"));
        var moved = Path.Combine(sibling, "Moved.txt");
        File.Move(Path.Combine(sibling, "moved.txt"), moved);
        WaitFor(window, () => Has(siblingRow, "Moved.txt") && !Has(siblingRow, "moved.txt"));
        File.Move(moved, added);
        WaitFor(window, () => Has(siblingRow, "Empty folder"));
        WaitFor(window, () => branchNode.Children.Any(node => node.Label == "added.txt"));
        File.Delete(added);
        WaitFor(window, () => branchNode.Children.Count == 1 && ReferenceEquals(branchNode.Children[0], selectedNode));
        Directory.Move(sibling, Path.Combine(folder, "Renamed"));
        WaitFor(window, () => Has(tree, "Renamed") && !Has(tree, "Sibling"));

        var replacement = Directory.CreateDirectory(Path.Combine(root, "live-explorer-replacement")).FullName;
        var previousChanges = observed.Count;
        File.WriteAllText(Path.Combine(folder, "old workspace.txt"), "queued before switching");
        window.OpenStartupPath(replacement);
        WaitFor(window, () => Has(tree, "Empty folder"));
        File.WriteAllText(Path.Combine(replacement, "replacement.txt"), "new workspace");
        WaitFor(window, () => Has(tree, "replacement.txt"));
        if (tree.Items.Count != 1 || observed.Count != previousChanges)
            throw new InvalidOperationException("Switching folders should stop updates from the old workspace.");
        Console.WriteLine("PASS live Explorer changes preserve unaffected WPF rows, expansion, and selection");
    }

    private static void CheckExplorerDirectoryReplacement(MainWindow window, string root)
    {
        var workspace = Directory.CreateDirectory(Path.Combine(root, "watched workspace")).FullName;
        var branch = Directory.CreateDirectory(Path.Combine(workspace, "Branch")).FullName;
        File.WriteAllText(Path.Combine(branch, "old.txt"), "old");
        var incoming = Directory.CreateDirectory(Path.Combine(root, "incoming branch")).FullName;
        File.WriteAllText(Path.Combine(incoming, "new.txt"), "new");
        var tree = (TreeView)window.FindName("Explorer");
        window.OpenStartupPath(workspace);
        WaitFor(window, () => tree.ItemContainerGenerator.ContainerFromIndex(0) is TreeViewItem
            { DataContext: ExplorerNode { Label: "Branch" } });
        var row = (TreeViewItem)tree.ItemContainerGenerator.ContainerFromIndex(0);
        row.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
        WaitFor(window, () => row.Items[0] is ExplorerNode { Label: "old.txt" });
        Directory.Move(branch, Path.Combine(root, "retired branch"));
        Directory.Move(incoming, branch);
        WaitFor(window, () => row.Items.Count == 1 && row.Items[0] is ExplorerNode { Label: "new.txt" });
        File.WriteAllText(Path.Combine(branch, "later.txt"), "later");
        WaitFor(window, () => row.Items.Count == 2);
        if (!row.IsExpanded || !ReferenceEquals(tree.ItemContainerGenerator.ContainerFromIndex(0), row))
            throw new InvalidOperationException("Replacing a directory at the same path should retain the expanded row.");

        Directory.Move(workspace, Path.Combine(root, "retired workspace"));
        WaitFor(window, () => tree.Items.Count == 1 && tree.Items[0] is ExplorerNode { Label: "Cannot read folder" });
        Directory.CreateDirectory(workspace);
        File.WriteAllText(Path.Combine(workspace, "restored.txt"), "replacement root");
        WaitFor(window, () => tree.Items.Count == 1 && tree.Items[0] is ExplorerNode { Label: "restored.txt" });
        File.WriteAllText(Path.Combine(workspace, "second.txt"), "live again");
        WaitFor(window, () => tree.Items.Count == 2);
        Console.WriteLine("PASS Explorer rebinds to replaced directories and a recreated workspace root");
    }

    private static void CheckExplorerSelectionAfterDelete(MainWindow window, string root)
    {
        var workspace = Directory.CreateDirectory(Path.Combine(root, "watched selection")).FullName;
        var selected = Path.Combine(workspace, "selected.txt");
        var remaining = Path.Combine(workspace, "other.txt");
        File.WriteAllText(selected, "selected file");
        File.WriteAllText(remaining, "other file");
        var tree = (TreeView)window.FindName("Explorer");
        var tabs = (TabControl)window.FindName("DocumentTabs");
        window.OpenStartupPath(workspace);
        WaitFor(window, () => tree.ItemContainerGenerator.ContainerFromIndex(1) is TreeViewItem
            { DataContext: ExplorerNode { Label: "selected.txt" } });
        ((TreeViewItem)tree.ItemContainerGenerator.ContainerFromIndex(1)).IsSelected = true;
        WaitFor(window, () => VisibleText(tabs) == "selected file");
        var count = tabs.Items.Count;
        File.Delete(selected);
        WaitFor(window, () => tree.Items.Count == 1);
        if (tabs.Items.Count != count || VisibleText(tabs) != "selected file" || tree.SelectedItem is not null)
            throw new InvalidOperationException("Deleting the selected file must not automatically select or open another file.");
        WaitFor(window, () => tree.ItemContainerGenerator.ContainerFromIndex(0) is TreeViewItem);
        ((TreeViewItem)tree.ItemContainerGenerator.ContainerFromIndex(0)).IsSelected = true;
        WaitFor(window, () => VisibleText(tabs) == "other file");
        Console.WriteLine("PASS Explorer deletion never opens an unrelated file");
    }

    private static void CheckWorkspaceRestore(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "workspace folder")).FullName;
        var settings = Path.Combine(root, "workspace-settings");
        var first = Path.Combine(folder, "first.txt");
        var second = Path.Combine(folder, "second.txt");
        var closed = Path.Combine(root, "closed.txt");
        var deleted = Path.Combine(folder, "deleted.txt");
        File.WriteAllText(first, "First restored document");
        File.WriteAllText(second, "Second restored document");
        File.WriteAllText(closed, "Not open at exit");
        File.WriteAllText(deleted, "Deleted between launches");

        var window = new MainWindow(settings);
        var tabs = (TabControl)window.FindName("DocumentTabs");
        try
        {
            window.OpenStartupPath(folder);
            window.OpenStartupPath(first);
            window.OpenStartupPath(closed);
            window.OpenStartupPath(second);
            window.OpenStartupPath(deleted);
            var explorer = (TreeView)window.FindName("Explorer");
            WaitFor(window, () => explorer.Items.Count == 3 && tabs.Items.OfType<TabItem>()
                .All(tab => tab.Content is FileDocumentView { Document: not null }));
            CloseTab(window, tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Tag, closed)));
            ((MenuItem)window.FindName("ExtensionsItem")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            tabs.SelectedIndex = 0;
        }
        finally { window.Close(); }
        File.Delete(deleted);

        var restored = new MainWindow(settings);
        try
        {
            var recentEvents = 0;
            restored.PathOpened += (_, _) => recentEvents++;
            var opened = App.StartWorkspaceAsync(restored, []);
            WaitFor(restored, () => opened.IsCompleted);
            opened.GetAwaiter().GetResult();
            tabs = (TabControl)restored.FindName("DocumentTabs");
            if (!tabs.Items.OfType<TabItem>().Select(tab => tab.Tag).SequenceEqual(new[] { first, second }) ||
                ((TabItem?)tabs.SelectedItem)?.Tag as string != first)
                throw new InvalidOperationException("Restart should restore only open, available files in order and reselect the active file.");
            if (((TextBlock)restored.FindName("FolderLabel")).ToolTip as string != folder ||
                ((TreeView)restored.FindName("Explorer")).Items.Count != 2)
                throw new InvalidOperationException("Restart should reload the open folder in Explorer.");
            WaitFor(restored, () => VisibleText(tabs) == "First restored document");
            if (recentEvents != 0) throw new InvalidOperationException("Automatic restore should not change recent items.");
            tabs.SelectedIndex = 1;
            WaitFor(restored, () => VisibleText(tabs) == "Second restored document");
        }
        finally { restored.Close(); }
        Console.WriteLine("PASS restart restores the open folder, ordered file tabs and active document");

        var replacement = Directory.CreateDirectory(Path.Combine(root, "replacement workspace")).FullName;
        var explicitFolder = new MainWindow(settings);
        try
        {
            var opened = App.StartWorkspaceAsync(explicitFolder, [replacement]);
            WaitFor(explicitFolder, () => opened.IsCompleted);
            opened.GetAwaiter().GetResult();
            if (((TextBlock)explicitFolder.FindName("FolderLabel")).ToolTip as string != replacement ||
                ((TabControl)explicitFolder.FindName("DocumentTabs")).Items.Count != 2)
                throw new InvalidOperationException("Launching with a folder should replace the Explorer root without discarding file tabs.");
        }
        finally { explicitFolder.Close(); }

        var explicitFile = new MainWindow(settings);
        try
        {
            var opened = App.StartWorkspaceAsync(explicitFile, [Path.Combine(folder, ".", "first.txt")]);
            WaitFor(explicitFile, () => opened.IsCompleted);
            opened.GetAwaiter().GetResult();
            tabs = (TabControl)explicitFile.FindName("DocumentTabs");
            if (tabs.Items.Count != 2 || ((TabItem?)tabs.SelectedItem)?.Tag as string != first)
                throw new InvalidOperationException("Launching with a file should select its existing tab without duplicating it.");
            // The next launch should not revive either tab after the user closes them.
            while (tabs.Items.Count != 0) CloseTab(explicitFile, (TabItem)tabs.Items[0]);
        }
        finally { explicitFile.Close(); }
        Directory.Delete(replacement);

        var empty = new MainWindow(settings);
        try
        {
            var opened = App.StartWorkspaceAsync(empty, []);
            WaitFor(empty, () => opened.IsCompleted);
            opened.GetAwaiter().GetResult();
            if (!((TabControl)empty.FindName("DocumentTabs")).Items.IsEmpty ||
                !((TreeView)empty.FindName("Explorer")).Items.IsEmpty ||
                ((TextBlock)empty.FindName("FolderLabel")).ToolTip is not null)
                throw new InvalidOperationException("Restart should stay empty after closing all files and removing the workspace folder.");
        }
        finally { empty.Close(); }
        Console.WriteLine("PASS explicit file and folder launches, closing all tabs, and missing workspace folder on restart");
    }

    private static void CheckWorkspaceRecovery(string root)
    {
        var settings = Path.Combine(root, "folder-recovery-settings");
        var first = Directory.CreateDirectory(Path.Combine(root, "First workspace")).FullName;
        var replacement = Directory.CreateDirectory(Path.Combine(root, "Replacement workspace")).FullName;
        File.WriteAllText(Path.Combine(first, "first.txt"), "Workspace entry");
        var document = Path.Combine(root, "scratch.txt");
        File.WriteAllText(document, "Independent open document");
        Directory.CreateDirectory(settings);
        File.WriteAllText(Path.Combine(settings, "workspace.json"),
            System.Text.Json.JsonSerializer.Serialize(new { Folder = first, Files = new[] { document }, ActiveFile = document }));

        static void Complete(MainWindow window, Task open)
        {
            WaitFor(window, () => open.IsCompleted);
            open.GetAwaiter().GetResult();
        }
        static TextBlock Label(MainWindow window) => (TextBlock)window.FindName("FolderLabel");
        static Button ButtonNamed(MainWindow window, string name) => (Button)window.FindName(name);
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        var stale = new MainWindow(settings);
        var writer = new MainWindow(settings);
        try
        {
            Complete(stale, App.StartWorkspaceAsync(stale, []));
            if (!Equals(Label(stale).ToolTip, first)) throw new InvalidOperationException("Legacy folder did not restore.");
            Complete(writer, App.StartWorkspaceAsync(writer, [replacement]));
            var reader = new MainWindow(settings);
            try
            {
                Complete(reader, App.StartWorkspaceAsync(reader, []));
                if (!Equals(Label(reader).ToolTip, replacement))
                    throw new InvalidOperationException("A successful folder open must persist before the opening window closes.");
            }
            finally { reader.Close(); }
        }
        finally { writer.Close(); stale.Close(); }
        Directory.Delete(replacement);

        var missing = new MainWindow(settings);
        try
        {
            Complete(missing, App.StartWorkspaceAsync(missing, []));
            var notice = (FrameworkElement)missing.FindName("WorkspaceFolderNotice");
            var path = (TextBox)missing.FindName("WorkspaceFolderNoticePath");
            if (Label(missing).Visibility != Visibility.Collapsed || notice.Visibility != Visibility.Visible || path.Text != replacement)
                throw new InvalidOperationException("The missing saved folder must show its path without an empty heading.");
            var recoveryPicker = ButtonNamed(missing, "OpenRecoveryWorkspaceFolder");
            if (recoveryPicker.Command != MainWindow.OpenFolderCommand ||
                ButtonNamed(missing, "OpenEmptyWorkspaceFolder").Command != MainWindow.OpenFolderCommand)
                throw new InvalidOperationException("Both Explorer folder actions must route to Builder's existing folder picker.");
            var panel = (DockPanel)VisualTreeHelper.GetParent(notice);
            path.Text = Path.Combine(Path.GetPathRoot(replacement)!, string.Join('\\', Enumerable.Repeat("long workspace folder name", 120)));
            foreach (var width in new[] { 145d, 252d })
            {
                panel.Width = width - 10;
                panel.Height = 260;
                panel.Measure(new Size(width - 10, 260));
                panel.Arrange(new Rect(0, 0, width - 10, 260));
                panel.UpdateLayout();
                foreach (var button in new[] { recoveryPicker, ButtonNamed(missing, "RetryWorkspaceFolder"),
                    ButtonNamed(missing, "DismissWorkspaceFolderNotice") })
                {
                    var bounds = button.TransformToAncestor(panel).TransformBounds(new Rect(button.RenderSize));
                    if (bounds.Width <= 0 || bounds.Height <= 0 || !new Rect(0, 0, width - 10, 260).Contains(bounds))
                        throw new InvalidOperationException($"Recovery action '{button.Content}' ({bounds}, desired {button.DesiredSize}) does not fit the {width}-DIP Explorer (notice {notice.RenderSize}, path {path.RenderSize}, panel {panel.RenderSize}).");
                }
            }
            panel.ClearValue(FrameworkElement.WidthProperty);
            panel.ClearValue(FrameworkElement.HeightProperty);
            var tabs = (TabControl)missing.FindName("DocumentTabs");
            WaitFor(missing, () => VisibleText(tabs) == "Independent open document");
            var recentEvents = 0;
            missing.PathOpened += (_, _) => recentEvents++;
            var retry = ButtonNamed(missing, "RetryWorkspaceFolder");
            Click(retry);
            var message = (TextBlock)missing.FindName("WorkspaceFolderNoticeMessage");
            WaitFor(missing, () => message.Text == "The folder is still unavailable.");
            Click(ButtonNamed(missing, "DismissWorkspaceFolderNotice"));
            if (notice.Visibility != Visibility.Collapsed || Label(missing).Visibility != Visibility.Collapsed ||
                ButtonNamed(missing, "OpenEmptyWorkspaceFolder").Visibility != Visibility.Visible)
                throw new InvalidOperationException("Dismissing the notice should leave the empty Explorer action.");

            var reopened = new MainWindow(settings);
            try
            {
                Complete(reopened, App.StartWorkspaceAsync(reopened, []));
                if (((TextBox)reopened.FindName("WorkspaceFolderNoticePath")).Text != replacement)
                    throw new InvalidOperationException("Dismissal must not forget the saved folder on relaunch.");
                Directory.CreateDirectory(replacement);
                File.WriteAllText(Path.Combine(replacement, "back.txt"), "Reconnected");
                var retryEvents = 0;
                reopened.PathOpened += (_, _) => retryEvents++;
                Click(ButtonNamed(reopened, "RetryWorkspaceFolder"));
                WaitFor(reopened, () => Equals(Label(reopened).ToolTip, replacement) &&
                    ((TreeView)reopened.FindName("Explorer")).Items.GetItemAt(0) is ExplorerNode { Label: "back.txt" });
                if (((FrameworkElement)reopened.FindName("WorkspaceFolderNotice")).Visibility != Visibility.Collapsed ||
                    retryEvents != 0 || recentEvents != 0)
                    throw new InvalidOperationException("Retry should restore the folder without a banner or a recent-item event.");
            }
            finally { reopened.Close(); }
        }
        finally { missing.Close(); }
        Console.WriteLine("PASS workspace folder is saved immediately, retained across failed restore and dismissal, and reopened on Retry");
        var blocked = new MainWindow(settings);
        try
        {
            using (File.Open(Path.Combine(settings, "last-folder.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Complete(blocked, App.StartWorkspaceAsync(blocked, [first]));
                if (!Equals(Label(blocked).ToolTip, first) ||
                    ((FrameworkElement)blocked.FindName("WorkspaceFolderNotice")).Visibility != Visibility.Visible ||
                    ((TextBlock)blocked.FindName("WorkspaceFolderNoticeMessage")).Text != "Builder couldn’t save this folder for next launch.")
                    throw new InvalidOperationException("A failed atomic write must keep the current folder usable and visibly report that it was not remembered.");
                var previous = new MainWindow(settings);
                try
                {
                    Complete(previous, App.StartWorkspaceAsync(previous, []));
                    if (!Equals(Label(previous).ToolTip, replacement)) throw new InvalidOperationException("A failed write must leave the previous setting intact.");
                }
                finally { previous.Close(); }
            }
            var saveWarningRetry = ButtonNamed(blocked, "RetryWorkspaceFolder");
            if (saveWarningRetry.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("A save warning must not offer a stale retry that could overwrite another window's explicit choice.");
            Complete(blocked, App.StartWorkspaceAsync(blocked, [first]));
            var afterReopen = new MainWindow(settings);
            try
            {
                Complete(afterReopen, App.StartWorkspaceAsync(afterReopen, []));
                if (!Equals(Label(afterReopen).ToolTip, first) ||
                    ((FrameworkElement)blocked.FindName("WorkspaceFolderNotice")).Visibility != Visibility.Collapsed)
                    throw new InvalidOperationException("Explicitly reopening the folder should save it and clear the warning.");
            }
            finally { afterReopen.Close(); }
        }
        finally { blocked.Close(); }
        CheckWorkspaceForcedExit(root, replacement);
    }

    private static void CheckWorkspaceForcedExit(string root, string folder)
    {
        var settings = Path.Combine(root, "forced-exit-settings");
        RunHost(folder);
        if (File.Exists(Path.Combine(settings, "workspace.json")))
            throw new InvalidOperationException("The forced-exit fixture unexpectedly ran the normal close hook.");
        RunHost();
        Console.WriteLine("PASS a fresh Builder window restores the folder after the opening process is force-stopped");

        void RunHost(params string[] startup)
        {
            var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Builder.Windows.Tests.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
            };
            foreach (var argument in new[] { "--workspace-host", settings, folder }.Concat(startup))
                start.ArgumentList.Add(argument);
            using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not launch the disposable workspace host.");
            try
            {
                if (child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(25)).GetAwaiter().GetResult() != "ready" || child.HasExited)
                    throw new InvalidOperationException("The workspace host did not open the expected Explorer folder.");
            }
            finally { if (!child.HasExited) { child.Kill(); child.WaitForExit(); } }
        }
    }

    internal static void HoldWorkspace(string settings, string expected, string[] startup)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
                var window = new MainWindow(settings);
                var opened = App.StartWorkspaceAsync(window, startup);
                WaitFor(window, () => opened.IsCompleted);
                opened.GetAwaiter().GetResult();
                if (!Equals(((TextBlock)window.FindName("FolderLabel")).ToolTip, expected) ||
                    ((TreeView)window.FindName("Explorer")).Items.Count != 1)
                    throw new InvalidOperationException("Expected a populated Explorer for the disposable fixture folder.");
                Console.WriteLine("ready");
                Dispatcher.Run(); // Do not run Window.Close; termination is the behavior under test.
            }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }

    private static void CheckDefinitionTabsDoNotRestore(string root)
    {
        var settings = Path.Combine(root, "definition-restore-settings");
        var project = Path.Combine(root, "restore-source.csproj");
        var imported = Path.Combine(root, "restore-import.props");
        var projectText = "<Project>\n" + string.Concat(Enumerable.Repeat("<!-- " + new string('x', 300) + " -->\n", 100)) + "</Project>";
        File.WriteAllText(project, projectText);
        File.WriteAllText(imported, "<Project/>");
        var window = new MainWindow(settings);
        try
        {
            window.OpenStartupPath(project);
            var tabs = (TabControl)window.FindName("DocumentTabs");
            WaitFor(window, () => VisibleText(tabs) == projectText);
            var view = (FileDocumentView)tabs.SelectedContent;
            var viewport = view.Viewport;
            viewport.PlaceCaret(view.Document!.GetLineStart(30) + 50);
            viewport.SetVerticalOffset(620);
            viewport.SetHorizontalOffset(180);
            var origin = viewport.CaptureNavigationPosition();
            if (viewport.HorizontalOffset <= 0 || viewport.VerticalOffset <= 0)
                throw new InvalidOperationException("The fixture must be scrolled on both axes before jumping.");
            view.Viewport.RequestDefinition(new(imported, 1, "", null, false), project);
            WaitFor(window, () => tabs.SelectedItem is TabItem { Tag: string path, Content: FileDocumentView { Document: not null } } && path == imported);
            var importViewport = ((FileDocumentView)tabs.SelectedContent).Viewport;
            WaitFor(window, () => VisibleText(tabs) == "<Project/>");
            if (!PressMouseBack(importViewport) || !ReferenceEquals(tabs.SelectedContent, view) || viewport.CaptureNavigationPosition() != origin)
                throw new InvalidOperationException("Mouse Back must restore the MSBuild origin's caret and both scroll offsets.");
        }
        finally { window.Close(); }
        var restored = new MainWindow(settings);
        try
        {
            var restoredWorkspace = App.StartWorkspaceAsync(restored, []);
            WaitFor(restored, () => restoredWorkspace.IsCompleted);
            restoredWorkspace.GetAwaiter().GetResult();
            var tabs = (TabControl)restored.FindName("DocumentTabs");
            if (!tabs.Items.OfType<TabItem>().Select(tab => tab.Tag).SequenceEqual(new[] { project }))
                throw new InvalidOperationException("Definition-only tabs must not be auto-opened through the ordinary restore path.");
        }
        finally { restored.Close(); }
        Console.WriteLine("PASS workspace restore excludes tabs opened only by MSBuild definition links");
    }

    private static void CheckExplicitOpenDuringRestore(string root)
    {
        var settings = Path.Combine(root, "pending-workspace-settings");
        var existing = Path.Combine(root, "pending-existing.txt");
        var missing = Path.Combine(root, "pending-missing.txt");
        File.WriteAllText(existing, "Existing file explicitly opened during restore");
        File.WriteAllText(missing, "Will be removed before restart");
        var before = new MainWindow(settings);
        try
        {
            before.OpenStartupPath(existing);
            before.OpenStartupPath(missing);
        }
        finally { before.Close(); }
        File.Delete(missing);

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = new List<string>();
        var window = new MainWindow(settings, async (path, token) =>
        {
            reads.Add(path);
            await release.Task.WaitAsync(token);
            return await Task.Run(() => Builder.Core.TextDocument.Open(path, token), token);
        });
        try
        {
            var recents = new List<string>();
            window.PathOpened += (path, _) => recents.Add(path);
            var startup = App.StartWorkspaceAsync(window, []);
            window.OpenStartupPath(existing);
            window.OpenStartupPath(missing);
            release.SetResult();
            WaitFor(window, () => startup.IsCompleted);
            startup.GetAwaiter().GetResult();
            var tabs = (TabControl)window.FindName("DocumentTabs");
            if (!reads.SequenceEqual(new[] { existing, missing }) || !recents.SequenceEqual(new[] { existing }) ||
                tabs.Items.Count != 2 || tabs.SelectedContent is not FileDocumentView { LoadFailed: true })
                throw new InvalidOperationException("Explicit opens during restore should share the pending reads, update recents on success, and show a normal error for a missing file.");
        }
        finally
        {
            release.TrySetResult();
            window.Close();
        }
        Console.WriteLine("PASS explicit opens promote pending restores without restarting reads");
    }

    private static void CheckExtensionArtwork(MainWindow window, string root)
    {
        var cases = new (string Extension, string File, string Icon, string Toggle)[]
        {
            ("Json", "settings.json", "JsonExtensionIcon", "JsonExtensionMode"),
            ("Markdown", "README.md", "MarkdownIconGeometry", "MarkdownExtensionMode"),
            ("MsBuild", "project.csproj", "MsBuildExtensionIcon", "MsBuildExtensionMode"),
            ("CSharp", "Program.cs", "CSharpExtensionIcon", "CSharpExtensionMode"),
            ("PowerShell", "setup.ps1", "PowerShellExtensionIcon", "PowerShellExtensionMode"),
            ("Compose", "compose.yml", "ComposeExtensionIcon", "ComposeExtensionMode"),
            ("WebScript", "site.ts", "WebScriptExtensionIcon", "WebScriptExtensionMode"),
            ("Go", "main.go", "GoExtensionIcon", "GoExtensionMode"),
            ("Rust", "Cargo.toml", "RustExtensionIcon", "RustExtensionMode"),
        };
        var folder = Directory.CreateDirectory(Path.Combine(root, "extension-artwork"));
        foreach (var entry in cases) File.WriteAllText(Path.Combine(folder.FullName, entry.File), "");
        static object? Asset(FrameworkElement element) => element switch
        {
            Image image => image.Source,
            System.Windows.Shapes.Path path => path.Data,
            _ => null,
        };
        var pageIcons = cases.ToDictionary(entry => entry.Extension,
            entry => window.FindName(entry.Icon) as FrameworkElement ?? throw new InvalidOperationException($"Missing Extensions page artwork for {entry.Extension}."));
        var menu = (MenuItem)window.FindName("ExtensionsItem");
        menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, menu));
        var surface = (FrameworkElement)window.Content;
        WaitFor(window, () => pageIcons["Json"].ActualWidth > 0);
        foreach (var width in new[] { 1000, 600 })
        {
            WaitFor(window, () => true, width);
            foreach (var entry in cases)
            {
                var icon = pageIcons[entry.Extension];
                if (icon.Width != 36 || icon.Height != 36 || icon.ActualWidth <= 0 || icon.ActualHeight <= 0)
                    throw new InvalidOperationException($"Expected {entry.Extension} artwork in the 36-DIP slot at width {width}.");
                var row = (Border)window.FindName($"{entry.Extension}ExtensionRow");
                var mode = (ComboBox)window.FindName(entry.Toggle);
                if (Asset(icon) is null || icon.TranslatePoint(new Point(icon.ActualWidth, 0), row).X > mode.TranslatePoint(new Point(), row).X)
                    throw new InvalidOperationException($"Expected {entry.Extension} artwork before its mode dropdown at width {width}.");
            }
        }
        var desktop = new Size(1100, 1100);
        surface.Measure(desktop);
        surface.Arrange(new Rect(desktop));
        CheckPaint(pageIcons.Values.ToArray(), "Extensions page");
        Capture("extensions");

        var opened = window.OpenStartupPath(folder.FullName);
        WaitFor(window, () => opened.IsCompleted);
        opened.GetAwaiter().GetResult();
        WaitForWorkspaceExtensionScan(window);
        var document = window.OpenStartupPath(Path.Combine(folder.FullName, cases[0].File));
        WaitFor(window, () => document.IsCompleted);
        document.GetAwaiter().GetResult();
        OpenWorkspaceExtensionFlyout(window);
        var rows = VisibleWorkspaceExtensionRows(window).ToArray();
        if (rows.Length != cases.Length) throw new InvalidOperationException("Every discovered extension should have a visible row.");
        foreach (var width in new[] { 1000, 600 })
        {
            WaitFor(window, () => true, width);
            var marks = new List<FrameworkElement>();
            foreach (var entry in cases)
            {
                var toggle = WorkspaceExtensionSwitch(window, entry.Extension);
                var border = rows.Single(row => ReferenceEquals(RowSwitch(row), toggle));
                if (border.Child is not DockPanel { Children.Count: 3 } row || row.Children[1] is not Grid { Children.Count: 1 } slot ||
                    slot.Children[0] is not FrameworkElement artwork || row.Children[2] is not StackPanel copy ||
                    !ReferenceEquals(Asset(artwork), Asset(pageIcons[entry.Extension])) || artwork.Width >= 36 || artwork.Height >= 36 ||
                    artwork.ActualWidth <= 0 || artwork.ActualHeight <= 0 || toggle.ActualWidth <= 0 ||
                    artwork.TranslatePoint(new Point(artwork.ActualWidth, 0), row).X > copy.TranslatePoint(new Point(), row).X ||
                    copy.TranslatePoint(new Point(copy.ActualWidth, 0), row).X > toggle.TranslatePoint(new Point(), row).X)
                    throw new InvalidOperationException($"The {entry.Extension} flyout row must lay out shared compact artwork, copy, then its switch at width {width}.");
                marks.Add(artwork);
            }
            CheckPaint(marks, $"workspace flyout at width {width}");
            Capture($"workspace-flyout-{width}");
        }
        Console.WriteLine("PASS all nine Extensions page vectors paint and are shared by the workspace flyout, which paints at desktop and narrow widths");

        RenderTargetBitmap Render()
        {
            surface.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(surface.ActualWidth), (int)Math.Ceiling(surface.ActualHeight),
                96, 96, PixelFormats.Pbgra32);
            bitmap.Render(surface);
            return bitmap;
        }

        void CheckPaint(IReadOnlyList<FrameworkElement> marks, string name)
        {
            var painted = Render();
            try
            {
                foreach (var mark in marks) mark.Opacity = 0;
                var blank = Render();
                for (var i = 0; i < marks.Count; i++)
                {
                    var mark = marks[i];
                    var bounds = mark.TransformToAncestor(surface).TransformBounds(new Rect(mark.RenderSize));
                    if (bounds.IsEmpty || !new Rect(surface.RenderSize).Contains(bounds))
                        throw new InvalidOperationException($"{cases[i].Extension} artwork ({bounds}) must lie inside the {name} render surface ({surface.RenderSize}).");
                    var x = (int)Math.Floor(bounds.Left);
                    var y = (int)Math.Floor(bounds.Top);
                    var rect = new Int32Rect(x, y, (int)Math.Ceiling(bounds.Right) - x, (int)Math.Ceiling(bounds.Bottom) - y);
                    var stride = rect.Width * 4;
                    var withArtwork = new byte[stride * rect.Height];
                    var withoutArtwork = new byte[withArtwork.Length];
                    painted.CopyPixels(rect, withArtwork, stride, 0);
                    blank.CopyPixels(rect, withoutArtwork, stride, 0);
                    if (withArtwork.AsSpan().SequenceEqual(withoutArtwork))
                        throw new InvalidOperationException($"{cases[i].Extension} artwork must paint visible pixels in {name}.");
                }
            }
            finally { foreach (var mark in marks) mark.Opacity = 1; }
        }

        void Capture(string name)
        {
            if (Environment.GetEnvironmentVariable("BUILDER_EXTENSION_ARTWORK_CAPTURES") is not { Length: > 0 } directory) return;
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(Render()));
            using var stream = File.Create(Path.Combine(directory, name + ".png"));
            encoder.Save(stream);
        }
    }

    private static void CheckMarkdownIcon(MainWindow window)
    {
        var tab = (TabItem)window.FindName("ExtensionsTab");
        var page = (FrameworkElement)tab.Content;
        var icon = (System.Windows.Shapes.Path)window.FindName("MarkdownIconGeometry");
        // The selected tab's content can be presented before its Window ancestor is available.
        tab.Content = null;
        const int width = 600, height = 360;
        // Preserve the intended viewport in DIPs even when the native host scales its pixel size.
        page.Width = width;
        page.Height = height;
        using var host = new HwndSource(new HwndSourceParameters("Builder Extensions render fixture", width, height)
        {
            WindowStyle = unchecked((int)0x80000000) // Hidden WS_POPUP.
        });
        host.SizeToContent = SizeToContent.WidthAndHeight;
        host.RootVisual = page;
        page.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        page.UpdateLayout();
        var iconBounds = icon.TransformToAncestor(page).TransformBounds(new Rect(icon.RenderSize));
        if (iconBounds.IsEmpty || !new Rect(page.RenderSize).Contains(iconBounds))
            throw new InvalidOperationException($"The Markdown icon bounds ({iconBounds}) must be visible in the fixture viewport ({page.RenderSize}).");
        var region = new Int32Rect((int)Math.Floor(iconBounds.Left), (int)Math.Floor(iconBounds.Top),
            (int)Math.Ceiling(iconBounds.Right) - (int)Math.Floor(iconBounds.Left),
            (int)Math.Ceiling(iconBounds.Bottom) - (int)Math.Floor(iconBounds.Top));

        byte[] RenderIconRegion()
        {
            page.UpdateLayout();
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(page);
            var stride = region.Width * 4;
            var pixels = new byte[stride * region.Height];
            bitmap.CopyPixels(region, pixels, stride, 0);
            return pixels;
        }

        var withIcon = RenderIconRegion();
        icon.Fill = null;
        if (withIcon.AsSpan().SequenceEqual(RenderIconRegion()))
            throw new InvalidOperationException("The Markdown icon should paint visible pixels without a Window ancestor.");
        Console.WriteLine("PASS the Markdown extension icon paints with the Fluent theme");
    }

    private static void CheckScrollbarGutters(MainWindow window, string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "scrollbars")).FullName;
        var label = new string('w', 100) + ".txt";
        for (var i = 0; i < 60; i++) File.WriteAllText(Path.Combine(folder, $"{i:00}-{label}"), "");
        window.OpenStartupPath(folder);
        var tree = (TreeView)window.FindName("Explorer");
        WaitFor(window, () => tree.Items.Count == 60 && FindVisual<ScrollViewer>(tree)?.ScrollableHeight > 0);
        var explorer = FindVisual<ScrollViewer>(tree)!;
        CheckGutters(explorer, horizontal: true, vertical: true, "Explorer");
        var row = (TreeViewItem)tree.ItemContainerGenerator.ContainerFromIndex(0);
        var name = Visuals(row).OfType<TextBlock>().Single(block => block.Text == $"00-{label}");
        var explorerContent = (ScrollContentPresenter)explorer.Template.FindName("PART_ScrollContentPresenter", explorer);
        var originalNameWidth = name.ActualWidth;
        if (name.TextTrimming != TextTrimming.CharacterEllipsis ||
            name.TranslatePoint(new Point(originalNameWidth, 0), explorerContent).X > explorerContent.ActualWidth ||
            !Visuals(row).OfType<FrameworkElement>().Any(element => Equals(element.ToolTip, Path.Combine(folder, name.Text))))
            throw new InvalidOperationException("Long filenames should ellipsize before the gutter and retain the full path on hover.");
        explorer.ScrollToRightEnd();
        WaitFor(window, () => explorer.HorizontalOffset > 0 && name.ActualWidth > originalNameWidth);
        explorer.ScrollToLeftEnd();
        WaitFor(window, () => explorer.HorizontalOffset == 0 && Math.Abs(name.ActualWidth - originalNameWidth) < 1);
        explorer.ScrollToVerticalOffset(100);
        WaitFor(window, () => explorer.VerticalOffset > 0);

        var file = Path.Combine(root, "scrollbars.md");
        var text = new string('w', 300) + "\n\n" + string.Concat(Enumerable.Repeat("Paragraph text.\n\n", 100));
        File.WriteAllText(file, text);
        window.OpenStartupPath(file);
        var tabs = (TabControl)window.FindName("DocumentTabs");
        var view = (FileDocumentView)tabs.SelectedContent;
        var source = (ScrollViewer)view.FindName("SourceScroll");
        WaitFor(window, () => source.ScrollableHeight > 0 && source.ScrollableWidth > 0);
        CheckGutters(source, horizontal: true, vertical: true, "source editor");
        var horizontalTrack = TrackFor(source, "PART_HorizontalScrollBar");
        var verticalTrack = TrackFor(source, "PART_VerticalScrollBar");
        var horizontalBar = (ScrollBar)horizontalTrack.TemplatedParent;
        var verticalBar = (ScrollBar)verticalTrack.TemplatedParent;
        InvokeScrollButton(horizontalBar.Template.FindName("LineForward", horizontalBar) as RepeatButton);
        WaitFor(window, () => source.HorizontalOffset is > 0 and < 100 && source.VerticalOffset == 0);
        InvokeScrollButton(horizontalBar.Template.FindName("LineBack", horizontalBar) as RepeatButton);
        WaitFor(window, () => source.HorizontalOffset == 0);
        InvokeScrollButton(verticalBar.Template.FindName("LineForward", verticalBar) as RepeatButton);
        WaitFor(window, () => source.VerticalOffset is > 0 and < 100 && source.HorizontalOffset == 0);
        InvokeScrollButton(verticalBar.Template.FindName("LineBack", verticalBar) as RepeatButton);
        WaitFor(window, () => source.VerticalOffset == 0);
        InvokeScrollButton(horizontalTrack.IncreaseRepeatButton);
        WaitFor(window, () => source.HorizontalOffset >= 100 && source.VerticalOffset == 0);
        verticalTrack.Thumb.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
        verticalTrack.Thumb.RaiseEvent(new DragDeltaEventArgs(0, 25) { RoutedEvent = Thumb.DragDeltaEvent });
        verticalTrack.Thumb.RaiseEvent(new DragCompletedEventArgs(0, 25, false) { RoutedEvent = Thumb.DragCompletedEvent });
        WaitFor(window, () => source.VerticalOffset > 0);
        source.ScrollToBottom();
        source.ScrollToRightEnd();
        WaitFor(window, () => source.VerticalOffset == source.ScrollableHeight && source.HorizontalOffset == source.ScrollableWidth);

        var split = (ToggleButton)tabs.Template.FindName("MarkdownSplit", tabs);
        WaitFor(window, () => ((FrameworkElement)split.Parent).Visibility == Visibility.Visible);
        split.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var preview = (FlowDocumentScrollViewer)view.FindName("MarkdownPreview");
        WaitFor(window, () => FindVisual<ScrollViewer>(preview)?.ScrollableHeight > 0);
        CheckGutters(FindVisual<ScrollViewer>(preview)!, horizontal: false, vertical: true, "Markdown preview");

        var shortFile = Path.Combine(root, "short.txt");
        File.WriteAllText(shortFile, "Fits without scrollbars.");
        window.OpenStartupPath(shortFile);
        WaitFor(window, () => VisibleText(tabs) == "Fits without scrollbars.");
        var shortView = (FileDocumentView)tabs.SelectedContent;
        CheckGutters((ScrollViewer)shortView.FindName("SourceScroll"), horizontal: false, vertical: false, "short document");
        Console.WriteLine("PASS native scrollbar layout, thumb rendering, paging and dragging, and Explorer ellipsis");
    }

    private static void CheckGutters(ScrollViewer viewer, bool horizontal, bool vertical, string name)
    {
        var content = (ScrollContentPresenter)viewer.Template.FindName("PART_ScrollContentPresenter", viewer);
        var xBar = (ScrollBar)viewer.Template.FindName("PART_HorizontalScrollBar", viewer);
        var yBar = (ScrollBar)viewer.Template.FindName("PART_VerticalScrollBar", viewer);
        var edge = content.TranslatePoint(new Point(content.ActualWidth, content.ActualHeight), viewer);
        if (xBar.Visibility != (horizontal ? Visibility.Visible : Visibility.Collapsed) ||
            yBar.Visibility != (vertical ? Visibility.Visible : Visibility.Collapsed) ||
            (horizontal && (xBar.ActualHeight is < 10 or > 14 || xBar.TranslatePoint(new Point(), viewer).Y < edge.Y - 0.5)) ||
            (vertical && (yBar.ActualWidth is < 10 or > 14 || yBar.TranslatePoint(new Point(), viewer).X < edge.X - 0.5)))
            throw new InvalidOperationException($"{name} should reserve slim scrollbar gutters outside its content.");
        if (horizontal) CheckThumb(TrackFor(viewer, "PART_HorizontalScrollBar"), name);
        if (vertical) CheckThumb(TrackFor(viewer, "PART_VerticalScrollBar"), name);
    }

    private static void InvokeScrollButton(RepeatButton? button)
    {
        if (button is null || new RepeatButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke) is not IInvokeProvider invoke)
            throw new InvalidOperationException("The scrollbar should offer invokable line and page buttons.");
        invoke.Invoke();
    }

    private static Track TrackFor(ScrollViewer viewer, string part)
    {
        var bar = (ScrollBar)viewer.Template.FindName(part, viewer);
        return (Track)bar.Template.FindName("PART_Track", bar);
    }

    private static void CheckThumb(Track track, string name)
    {
        var thumb = track.Thumb;
        var width = (int)thumb.ActualWidth;
        var height = (int)thumb.ActualHeight;
        if (width < 8 || height < 8) throw new InvalidOperationException($"{name} should have a usable scrollbar thumb.");
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(thumb);
        var pixels = new byte[width * height * 4];
        bitmap.CopyPixels(pixels, width * 4, 0);
        int AlphaAt(int x, int y) => pixels[(y * width + x) * 4 + 3];
        var edge = track.Orientation == Orientation.Vertical ? AlphaAt(0, height / 2) : AlphaAt(width / 2, 0);
        if (edge != 0 || AlphaAt(width / 2, height / 2) == 0)
            throw new InvalidOperationException($"{name} should paint a visible thumb inset from the gutter edge.");
    }

    private static void CheckDocumentBreadcrumbs(MainWindow window, string root)
    {
        var workspace = Path.Combine(root, "Breadcrumbs");
        var nested = Directory.CreateDirectory(Path.Combine(workspace, "src", "Editor", new string('n', 100))).FullName;
        var first = Path.Combine(nested, "first.txt");
        var sibling = Directory.CreateDirectory(workspace + "Other").FullName;
        var second = Path.Combine(sibling, "second.txt");
        var rootFile = Path.Combine(workspace, "root.txt");
        File.WriteAllText(first, string.Join('\n', Enumerable.Repeat(new string('a', 200), 100)));
        File.WriteAllText(second, "outside");
        File.WriteAllText(rootFile, "root file");
        var tabs = (TabControl)window.FindName("DocumentTabs");

        var firstTab = Open(first);
        AssertTrail(first, first);
        Pump(window.OpenStartupPath(workspace));
        var relative = $"src › Editor › {Path.GetFileName(nested)} › first.txt";
        var trail = AssertTrail(relative, first);
        var view = (FileDocumentView)firstTab.Content;
        var scroll = view.Viewport.ScrollOwner!;
        var position = trail.TranslatePoint(new Point(), tabs);
        var editorTop = scroll.TranslatePoint(new Point(), tabs).Y;
        if (trail.ActualHeight <= 0 || position.Y + trail.ActualHeight > editorTop || scroll.IsAncestorOf(trail))
            throw new InvalidOperationException("The breadcrumb must sit above and outside the document scroller.");
        scroll.ScrollToVerticalOffset(200);
        scroll.ScrollToHorizontalOffset(100);
        WaitFor(window, () => scroll.VerticalOffset == 200 && scroll.HorizontalOffset == 100);
        if (trail.TranslatePoint(new Point(), tabs) != position)
            throw new InvalidOperationException("Scrolling the editor must not move the breadcrumb.");
        WaitFor(window, () => true, width: 600);
        if (trail.TextTrimming != TextTrimming.CharacterEllipsis ||
            trail.TranslatePoint(new Point(trail.ActualWidth, 0), view).X > view.ActualWidth)
            throw new InvalidOperationException("A long breadcrumb must fit inside a narrow document pane.");

        var secondTab = Open(second);
        AssertTrail(second, second);
        var rootFileAlias = Path.Combine(root, "BREADCRUMBS", "root.txt");
        var rootTab = Open(rootFileAlias);
        AssertTrail("root.txt", rootFileAlias);
        var extensionsItem = (MenuItem)window.FindName("ExtensionsItem");
        extensionsItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, extensionsItem));
        WaitFor(window, () => tabs.SelectedItem is TabItem { Header: "Extensions" } && tabs.SelectedContent is FrameworkElement);
        if (Visuals((DependencyObject)tabs.SelectedContent).OfType<FrameworkElement>().Any(item => item.Name == "DocumentBreadcrumb"))
            throw new InvalidOperationException("Tool tabs must not show a document breadcrumb.");
        firstTab.IsSelected = true;
        AssertTrail(relative, first);
        Pump(window.OpenStartupPath(sibling));
        AssertTrail(first, first);
        secondTab.IsSelected = true;
        AssertTrail("second.txt", second);
        foreach (var tab in new[] { firstTab, secondTab, rootTab }) CloseTab(window, tab);
        Console.WriteLine("PASS document breadcrumbs follow file tabs and workspace changes, stay above the scroller, and fit narrow panes");

        TabItem Open(string file)
        {
            Pump(window.OpenStartupPath(file));
            return (TabItem)tabs.SelectedItem;
        }

        void Pump(Task task)
        {
            WaitFor(window, () => task.IsCompleted);
            task.GetAwaiter().GetResult();
        }

        TextBlock AssertTrail(string text, string path)
        {
            WaitFor(window, () => tabs.SelectedContent is FileDocumentView { Document: not null });
            if (((FileDocumentView)tabs.SelectedContent).FindName("DocumentBreadcrumb") is not TextBlock trail ||
                trail.Text != text || !Equals(trail.ToolTip, path) || AutomationProperties.GetName(trail) != path)
                throw new InvalidOperationException($"Expected the document breadcrumb to show {text} and expose the full path.");
            return trail;
        }
    }

    private static void CheckFileTabs(MainWindow window, string root)
    {
        var first = Path.Combine(root, "first.txt");
        var second = Path.Combine(root, "second.txt");
        var firstText = string.Join('\n', Enumerable.Repeat(new string('a', 250), 100));
        var secondText = "Second file";
        File.WriteAllText(first, firstText);
        File.WriteAllText(second, secondText);
        window.OpenStartupPath(first);
        window.OpenStartupPath(second);
        var tabs = window.FindName("DocumentTabs") as TabControl;
        if (tabs?.Items.Count != 2 || tabs.SelectedIndex != 1)
            throw new InvalidOperationException("Opening two files should keep both tabs and select the second.");
        WaitFor(window, () => VisibleText(tabs) == secondText);
        var firstTab = (TabItem)tabs.Items[0];
        var secondTab = (TabItem)tabs.Items[1];
        firstTab.IsSelected = true;
        WaitFor(window, () => VisibleText(tabs) == firstText);
        var viewport = FindVisual<TextViewport>((DependencyObject)tabs.SelectedContent)!;
        CheckFilePathTooltip(firstTab, viewport, first);
        var scroll = viewport.ScrollOwner!;
        scroll.ScrollToVerticalOffset(300);
        scroll.ScrollToHorizontalOffset(100);
        WaitFor(window, () => scroll.VerticalOffset == 300 && scroll.HorizontalOffset == 100);

        secondTab.IsSelected = true;
        WaitFor(window, () => VisibleText(tabs) == secondText);
        window.OpenStartupPath(Path.Combine(root, ".", "first.txt"));
        WaitFor(window, () => VisibleText(tabs) == firstText && scroll.VerticalOffset == 300 && scroll.HorizontalOffset == 100);
        if (tabs.Items.Count != 2 || tabs.SelectedItem != firstTab)
            throw new InvalidOperationException("Reopening an existing file should select its tab without duplicating it.");

        CheckExtensions(window, tabs, firstTab, secondTab);
        secondTab.IsSelected = true;
        CloseTab(window, firstTab);
        if (tabs.Items.Count != 1 || tabs.SelectedItem != secondTab)
            throw new InvalidOperationException("Closing a background tab should preserve the selected document.");
        WaitFor(window, () => VisibleText(tabs) == secondText);
        CloseTab(window, secondTab);
        if (!tabs.Items.IsEmpty || tabs.Visibility != Visibility.Visible ||
            ((FrameworkElement)window.FindName("EmptyDocuments")).Visibility != Visibility.Visible)
            throw new InvalidOperationException("Closing the last document should restore the empty state.");
        Console.WriteLine("PASS multiple documents, independent loading, selection, scroll restoration, duplicate prevention, and tab closing");
    }

    private static void CheckLongLines(MainWindow window, string root)
    {
        var path = Path.Combine(root, "Forecast Comparison Study.html");
        var other = Path.Combine(root, "long-line-neighbor.txt");
        const string marker = "TAIL_世界_👩‍💻_e\u0301";
        var lineStart = $"<!doctype html><!--{marker}-->\r\n";
        var prefix = lineStart + "<script type=\"application/json\">\t\"" + new string('x', 700_000) + marker + new string('x', 300_000);
        var text = prefix + marker + "\"</script>\r\n";
        File.WriteAllText(path, text);
        File.WriteAllText(other, "Normal document");
        window.OpenStartupPath(path);
        var tabs = (TabControl)window.FindName("DocumentTabs");
        var tab = (TabItem)tabs.SelectedItem;
        var view = (FileDocumentView)tab.Content;
        WaitFor(window, () => view.Document is not null || view.LoadFailed);
        if (view.Document?.Text != text)
            throw new InvalidOperationException("Generated HTML with a million-character line should open intact.");
        var viewport = view.Viewport;
        if (((IValueProvider)UIElementAutomationPeer.CreatePeerForElement(viewport)!.GetPattern(PatternInterface.Value)!).IsReadOnly == false)
            throw new InvalidOperationException("Long-line files must expose a read-only text surface.");
        if (!ApplicationCommands.Find.CanExecute(null, window))
            throw new InvalidOperationException("The active long-line tab must expose the Find command.");
        ApplicationCommands.Find.Execute(null, window);
        var query = (TextBox)view.FindName("FileFindQuery");
        query.Text = marker.ToLowerInvariant();
        Click("FileFindPrevious"); // From the start of the file, wrap to the last match.
        WaitFor(window, () => viewport.HorizontalOffset > 1_000_000);
        Click("FileFindNext");
        if (viewport.CaretOffset != text.IndexOf(marker, StringComparison.Ordinal) + marker.Length || viewport.HorizontalOffset != 0)
            throw new InvalidOperationException("Find next should wrap to the first match and reveal it horizontally.");
        Click("FileFindNext");
        if (viewport.HorizontalOffset < 1_000_000 || viewport.CaptureNavigationPosition() is not { } selection ||
            selection.Anchor != prefix.Length - 300_000 - marker.Length || selection.Caret != prefix.Length - 300_000)
            throw new InvalidOperationException("Find must pass through the middle match before reaching the tail.");
        Click("FileFindNext");
        var tail = viewport.CaptureNavigationPosition()!.Value;
        Click("FileFindPrevious");
        if (viewport.HorizontalOffset >= tail.Horizontal || viewport.CaretAt(new Point(35, 29)) is not { } left || left > selection.Anchor)
            throw new InvalidOperationException("Find previous must reveal the start of an earlier match on the same long line.");
        Click("FileFindNext");
        selection = viewport.CaptureNavigationPosition()!.Value;
        if (selection.Anchor != prefix.Length || selection.Caret != prefix.Length + marker.Length)
            throw new InvalidOperationException("Selection near the tail must reveal the original source offsets.");
        query.Text = "not in fixture";
        Click("FileFindNext");
        if (((TextBlock)view.FindName("FileFindStatus")).Text != "No matches" || viewport.CaptureNavigationPosition() != selection)
            throw new InvalidOperationException("A failed Find must report no matches and preserve the selection.");
        query.Text = marker;
        Click("FileFindClose");
        WaitFor(window, () => viewport.ActualWidth > 0);
        string? copied = null;
        viewport.WriteClipboardText = value => copied = value;
        viewport.HandleEditingKey(Key.C, ModifierKeys.Control);
        if (copied != marker || viewport.HandleEditingKey(Key.Delete, ModifierKeys.None) || view.Document.Text != text || view.IsDirty)
            throw new InvalidOperationException("The tail selection must copy exact Unicode source without enabling edits.");

        var end = prefix.Length + marker.Length + "\"</script>".Length;
        viewport.PlaceCaret(end);
        WaitFor(window, () => viewport.CaretAt(new Point(viewport.ActualWidth - 2, 29)) == end);
        var width = (int)viewport.ActualWidth;
        var bitmap = new RenderTargetBitmap(width, 44, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(viewport);
        var stride = width * 4;
        var pixels = new byte[stride * 44];
        bitmap.CopyPixels(pixels, stride, 0);
        if (!Enumerable.Range(width - 78, 62).Any(x => Enumerable.Range(26, 15).Any(y => pixels[y * stride + x * 4 + 3] != 0)))
            throw new InvalidOperationException("The tail must paint source glyphs, not just expose text through UI Automation.");
        viewport.SelectSearchMatch(prefix.Length, marker.Length);
        selection = viewport.CaptureNavigationPosition()!.Value;
        window.OpenStartupPath(other);
        WaitFor(window, () => VisibleText(tabs) == "Normal document");
        var otherTab = (TabItem)tabs.SelectedItem;
        tab.IsSelected = true;
        WaitFor(window, () => ReferenceEquals(tabs.SelectedContent, view) && viewport.CaptureNavigationPosition() == selection);
        CloseTab(window, otherTab);
        CloseTab(window, tab);

        // The match ends at a block boundary; the next block's first logical glyph is on its right edge.
        const string boundaryMatch = "EDGE";
        const int boundary = 512;
        var bidi = Path.Combine(root, "long-line-bidi.txt");
        File.WriteAllText(bidi, new string('x', boundary - boundaryMatch.Length) + boundaryMatch +
            new string('א', boundary) + new string('x', 33_000));
        window.OpenStartupPath(bidi);
        var bidiTab = (TabItem)tabs.SelectedItem;
        var bidiView = (FileDocumentView)bidiTab.Content;
        WaitFor(window, () => bidiView.Document is not null, width: 700);
        ApplicationCommands.Find.Execute(null, window);
        ((TextBox)bidiView.FindName("FileFindQuery")).Text = boundaryMatch;
        ((Button)bidiView.FindName("FileFindNext")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        ((Button)bidiView.FindName("FileFindClose")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var bidiViewport = bidiView.Viewport;
        WaitFor(window, () => bidiViewport.HorizontalOffset > 0, width: 700);
        var match = bidiViewport.CaptureNavigationPosition()!.Value;
        var highlighted = PaintFirstRow(bidiViewport);
        bidiViewport.RestoreNavigationPosition(match with { Anchor = match.Caret });
        if (highlighted.SequenceEqual(PaintFirstRow(bidiViewport)))
            throw new InvalidOperationException("Find must paint a match that ends immediately before an RTL block.");
        CloseTab(window, bidiTab);
        Console.WriteLine("PASS generated HTML opens read-only, finds and copies the Unicode tail, paints it, and preserves selection across tabs");

        void Click(string name) => ((Button)view.FindName(name)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        static byte[] PaintFirstRow(TextViewport viewport)
        {
            viewport.UpdateLayout();
            var width = (int)viewport.ActualWidth;
            var bitmap = new RenderTargetBitmap(width, 22, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(viewport);
            var pixels = new byte[width * 22 * 4];
            bitmap.CopyPixels(pixels, width * 4, 0);
            return pixels;
        }
    }

    private static void CheckFilePathTooltip(TabItem tab, TextViewport viewport, string path)
    {
        // Run WPF's mouse tooltip lookup without moving the desktop pointer.
        const BindingFlags staticInternal = BindingFlags.Static | BindingFlags.NonPublic;
        var service = typeof(FrameworkElement).GetProperty("PopupControlService", staticInternal)!.GetValue(null)!;
        var findOwner = service.GetType().GetMethod("FindToolTipOwner", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var mouse = Enum.Parse(findOwner.GetParameters()[1].ParameterType, "Mouse");
        object? FindTooltip(IInputElement target) => findOwner.Invoke(service, [target, mouse]) is DependencyObject owner
            ? ToolTipService.GetToolTip(owner) : null;

        if (FindTooltip(viewport) is not null)
            throw new InvalidOperationException("Hovering over the document must not resolve the file path tooltip.");
        var header = Visuals(tab).OfType<TextBlock>().Single(text => Equals(text.Text, tab.Header));
        if (!Equals(FindTooltip(header), path))
            throw new InvalidOperationException("Hovering over the tab header should resolve the full file path.");
        Console.WriteLine("PASS WPF resolves the file path tooltip from the tab header only");
    }

    private static void CheckMarkdown(MainWindow window, string root, string settings)
    {
        ExtensionApi.ISourceAnalysisExtension extension = new MarkdownExtension();
        CheckExtensionReferences(extension, "Markdig");
        if (!extension.Supports("README.MD") || !extension.Supports("notes.markdown") || extension.Supports("notes.txt"))
            throw new InvalidOperationException("Markdown must recognize its extensions through the public API.");
        var path = Path.Combine(root, "README.MD");
        const string source = "# Trail\r\n\r\n- [x] Ready\r\n\r\n| Route | Distance |\r\n| --- | --- |\r\n| Ridge | 4 mi |\r\n\r\n[Packing](packing.md\r\n\r\n```js\r\nconst track = 1;";
        var analysis = Parse(source);
        if (!analysis.Diagnostics.Select(w => w.Start).SequenceEqual(new[] { source.IndexOf("[Packing]", StringComparison.Ordinal), source.IndexOf("```", StringComparison.Ordinal) }))
            throw new InvalidOperationException("Markdown should flag both likely mistakes at the original UTF-16 offsets: " + string.Join(", ", analysis.Diagnostics));
        const string incompleteUrl = "😀 [Trail](https://example.test/route";
        if (Parse(incompleteUrl).Diagnostics is not [{ Start: 3 }])
            throw new InvalidOperationException("A recognized URL inside an incomplete link must not hide its warning or shift its UTF-16 offset.");
        var entities = Parse("# Heading\n\n&#x1; 😀\n\n[Link](incomplete");
        if (!entities.Highlights.Any(highlight => highlight.Kind == ExtensionApi.SourceHighlightKind.Heading) ||
            entities.Diagnostics.Count != 1 || entities.Preview?.Element("h1")?.Value != "Heading" ||
            !entities.Preview.Value.Contains("😀"))
            throw new InvalidOperationException("An invalid XML character decoded from a Markdown entity must not disable analysis or damage valid Unicode.");
        const string valid = "`[no](warning`\r\n\r\n\\[escaped](literal\n\n[OK](path.md)\n\n~~~\n[also](literal\n~~~\n\n![Alt](https://example.test/image.png)\n\n<script src=\"https://example.test\"></script>";
        var safe = Parse(valid);
        if (safe.Diagnostics.Count != 0 || safe.Preview is null || safe.Preview.Descendants("script").Any())
            throw new InvalidOperationException($"Markdown should ignore valid fences, code spans and escaped brackets; raw HTML must not create preview elements. Warnings: {string.Join(", ", safe.Diagnostics)}. Preview: {safe.Preview}");
        var large = Parse("# Heading\n\n[Link](incomplete\n\n" + string.Concat(Enumerable.Repeat(new string('x', 4096) + "\n", 128)));
        if (large.Preview is not null || large.Highlights.Count == 0 || large.Diagnostics.Count != 1)
            throw new InvalidOperationException("Markdown must retain source analysis when its preview size budget is exceeded.");
        try
        {
            _ = extension.Analyze(new TestExtensionDocument(path, source), new CancellationToken(canceled: true));
            throw new InvalidOperationException("Markdown must honor cancellation through the public API.");
        }
        catch (OperationCanceledException) { }
        Console.WriteLine("PASS Markdown analysis and optional preview through the separate, platform-neutral extension API");
        File.WriteAllText(path, source);
        window.OpenStartupPath(path);
        var tabs = (TabControl)window.FindName("DocumentTabs");
        WaitFor(window, () => VisibleText(tabs) == source);
        var view = (FileDocumentView)tabs.SelectedContent;
        if (tabs.Template.FindName("MarkdownModes", tabs) is not FrameworkElement modes)
            throw new InvalidOperationException("Markdown should add view controls to the document tab row.");
        WaitFor(window, () => modes.Visibility == Visibility.Visible);
        var preview = (FlowDocumentScrollViewer)view.FindName("MarkdownPreview");
        var rendered = new TextRange(preview.Document.ContentStart, preview.Document.ContentEnd).Text;
        if (preview.Document.Blocks.FirstBlock is not Paragraph heading || new TextRange(heading.ContentStart, heading.ContentEnd).Text.Trim() != "Trail" ||
            !preview.Document.Blocks.OfType<Table>().Any() || !rendered.Contains("☑ Ready"))
            throw new InvalidOperationException($"Markdown preview should render a heading, task list and GFM table: {rendered}");
        foreach (var id in new[] { "MarkdownSource", "MarkdownRendered", "MarkdownSplit" })
        {
            var button = (ToggleButton)tabs.Template.FindName(id, tabs);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var scroll = (ScrollViewer)view.FindName("SourceScroll");
            if (scroll.Visibility != (id == "MarkdownRendered" ? Visibility.Collapsed : Visibility.Visible) ||
                preview.Visibility != (id == "MarkdownSource" ? Visibility.Collapsed : Visibility.Visible) || button.ToolTip is null)
                throw new InvalidOperationException($"Unexpected Markdown pane visibility or missing tooltip for {id}.");
        }
        var selected = (TabItem)tabs.SelectedItem;
        var viewport = (TextViewport)view.FindName("Viewport");
        TextElement.SetForeground(viewport, Brushes.Black);
        WaitFor(window, () => viewport.ActualHeight > 245);
        if (!SystemParameters.HighContrast && (!PaintsColor(viewport) || !PaintsWarning(viewport, 8) || !PaintsWarning(viewport, 10)))
            throw new InvalidOperationException("Markdown should paint colored glyphs and both inline squiggles on the affected rows.");
        if (viewport.WarningAt(new Point(55, 8 * 22 + 12)) is not { } linkWarning || !linkWarning.StartsWith("Link looks incomplete", StringComparison.Ordinal) ||
            viewport.WarningAt(new Point(55, 9 * 22 + 12)) is not null || viewport.WarningAt(new Point(55, 10 * 22 + 12)) != "Code fence is not closed.")
            throw new InvalidOperationException("Warning hover text should resolve only at the annotated source ranges.");

        viewport.PlaceCaret(source.IndexOf("packing.md", StringComparison.Ordinal) + "packing.md".Length);
        try
        {
            viewport.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice,
                new TextComposition(InputManager.Current, viewport, ")")) { RoutedEvent = TextCompositionManager.TextInputEvent });
            WaitFor(window, () => VisibleText(tabs)?.Contains("[Packing](packing.md)", StringComparison.Ordinal) == true &&
                viewport.WarningAt(new Point(55, 8 * 22 + 12)) is null &&
                new TextRange(preview.Document.ContentStart, preview.Document.ContentEnd).Text.Contains("\r\nPacking", StringComparison.Ordinal));
        }
        finally { viewport.HandleEditingKey(Key.Z, ModifierKeys.Control); }
        WaitFor(window, () => VisibleText(tabs) == source && viewport.WarningAt(new Point(55, 8 * 22 + 12)) == linkWarning);

        var menu = (MenuItem)window.FindName("ExtensionsItem");
        menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, menu));
        if (modes.Visibility != Visibility.Collapsed) throw new InvalidOperationException("Tool tabs should hide Markdown view controls.");
        var toggle = (ComboBox)window.FindName("MarkdownExtensionMode");
        toggle.SelectedIndex = 0;
        var second = new MainWindow(settings);
        try
        {
            if (((ComboBox)second.FindName("MarkdownExtensionMode")).SelectedIndex != 0)
                throw new InvalidOperationException("The disabled Markdown extension setting should survive a new window.");
        }
        finally { second.Close(); }
        selected.IsSelected = true;
        WaitFor(window, () => VisibleText(tabs) == source);
        if (modes.Visibility != Visibility.Collapsed || preview.Visibility != Visibility.Collapsed || PaintsColor(viewport) || PaintsWarning(viewport, 10))
            throw new InvalidOperationException("Disabling Markdown should return already-open files to plain source.");
        toggle.SelectedIndex = 1;
        WaitFor(window, () => modes.Visibility == Visibility.Visible && preview.Visibility == Visibility.Visible);
        while (tabs.Items.Count != 0) CloseTab(window, (TabItem)tabs.Items[0]);
        Console.WriteLine("PASS Markdown source colors, inline diagnostics, safe GFM preview, live editing, tab modes and persistent toggle");

        ExtensionApi.SourceAnalysis Parse(string input) => extension.Analyze(new TestExtensionDocument(path, input), default)
            ?? throw new InvalidOperationException("Markdown returned no source analysis for the fixture.");
    }

    private static bool PressMouseBack(UIElement target) => PressMouseButton(target, MouseButton.XButton1);

    private static bool PressMouseButton(UIElement target, MouseButton button)
    {
        var press = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, button)
            { RoutedEvent = Mouse.PreviewMouseDownEvent };
        target.RaiseEvent(press);
        return press.Handled;
    }

    private sealed class ShortcutKeyboard() : KeyboardDevice(InputManager.Current)
    {
        internal bool Shift { get; set; }
        protected override KeyStates GetKeyStatesFromSystem(Key key) =>
            key == Key.LeftAlt || (Shift && key == Key.LeftShift) ? KeyStates.Down : KeyStates.None;
    }

    internal static bool PressAltArrow(UIElement target, Key direction, bool shift = false)
    {
        using var inputSource = new HwndSource(new HwndSourceParameters("Navigation keyboard test"));
        var key = new KeyEventArgs(new ShortcutKeyboard { Shift = shift }, inputSource, Environment.TickCount, direction)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        typeof(KeyEventArgs).GetMethod("MarkSystem", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(key, null);
        target.RaiseEvent(key);
        return key.Handled;
    }

    private static void CheckPowerShell(MainWindow window, string root, string settings)
    {
        if (window.FindName("PowerShellToolsButton") is not Button)
            throw new InvalidOperationException("PowerShell must offer explicit setup from the Extensions row.");
        CheckPowerShellSetupReview(window, root, settings);
        CheckPowerShellPlainText(window, root);
        if (Environment.GetEnvironmentVariable("BUILDER_TEST_PSES_INSTALL") == "1") CheckLivePowerShell(root);
    }

    private static void CheckGo(MainWindow window, string root, string settings, bool nativeDialog = false)
    {
        var toolsPath = Directory.CreateDirectory(Path.Combine(root, "go-setup-tools")).FullName;
        var sdk = Path.Combine(toolsPath, "go.exe");
        File.Copy(GoProcessFixture(), sdk);
        File.Copy(GoProcessFixture(), Path.Combine(toolsPath, "gopls.exe"));
        var previousPath = Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH", toolsPath + Path.PathSeparator + previousPath);
        try
        {
            var dialog = new GoSetupDialog(sdk, (_, _, _) => { }, GoToolchain.Discover);
            try
            {
                if (dialog.FindName("SdkState") is not TextBlock { Text.Length: > 0 } ||
                    dialog.FindName("Next") is not Button { Visibility: Visibility.Collapsed })
                    throw new InvalidOperationException("With tools ready, Go setup must not offer a Continue action.");
            }
            finally { dialog.Close(); }
        }
        finally { Environment.SetEnvironmentVariable("PATH", previousPath); }

        const string source = "package main\r\nimport \"flag\"\r\nfunc main() {\r\n\tflags := flag.NewFlagSet(\"Roost 🏔\", flag.ContinueOnError)\r\n" +
            "\tport := flags.Int(\"port\", 0, \"loopback port\")\r\n\t_ = *port == \"3000\"\r\n}\r\n";
        var fixture = Path.Combine(root, "go-workspace");
        Directory.CreateDirectory(fixture);
        File.WriteAllText(Path.Combine(fixture, "go.mod"), "module example.invalid/roost\n\ngo 1.23\n");
        var path = Path.Combine(fixture, "main.go");
        File.WriteAllText(path, source);
        _ = window.OpenStartupPath(path);
        var tabs = (TabControl)window.FindName("DocumentTabs");
        WaitFor(window, () => VisibleText(tabs) == source);
        if (window.FindName("GoExtensionMode") is not ComboBox { SelectedIndex: 1 } toggle ||
            AutomationProperties.GetName(toggle) != "Go mode")
            throw new InvalidOperationException("Extensions should expose an accessible Go toggle.");
        var file = (TabItem)tabs.SelectedItem;
        var viewport = ((FileDocumentView)file.Content).Viewport;
        TextElement.SetForeground(viewport, Brushes.Black);
        if (((FileDocumentView)file.Content).FindName("GoFileSetup") is not Button { Visibility: Visibility.Visible } setup ||
            viewport.RequestHover is not null || PaintsColor(viewport))
            throw new InvalidOperationException("A Go file must expose setup without starting a parser or language server before consent.");
        var discoverTools = window.DiscoverGoTools;
        try
        {
            window.DiscoverGoTools = _ => (null, null);
            ((IInvokeProvider)new ButtonAutomationPeer(setup).GetPattern(PatternInterface.Invoke)).Invoke();
            WaitFor(window, () => tabs.SelectedItem == window.FindName("ExtensionsTab"));
        }
        finally { window.DiscoverGoTools = discoverTools; }
        if (nativeDialog) CheckGoSetupDialog(window);
        tabs.SelectedItem = file;
        CheckGoApprovalScope(window, fixture, path, setup);
        CheckGoOversizedOverlay(window, fixture, path, (FileDocumentView)file.Content);
        if (Environment.GetEnvironmentVariable("BUILDER_TEST_GO") is { } go &&
            Environment.GetEnvironmentVariable("BUILDER_TEST_GOPLS") is { } gopls)
        {
            window.StartGoWorkspace(fixture, go, gopls);
            WaitFor(window, () => viewport.RequestHover is not null || Equals(setup.Content, "Go · Retry setup…"), timeoutMs: 35000);
            var beforeEdit = viewport.RequestHover ?? throw new InvalidOperationException("gopls could not initialize the Go fixture.");
            bool DiagnosticAtComparison() => Enumerable.Range(45, 300).Any(x => viewport.WarningAt(new Point(x, 5 * 22 + 12)) is not null);
            WaitFor(window, DiagnosticAtComparison, timeoutMs: 15000);
            var end = source.IndexOf("\"3000\"", StringComparison.Ordinal);
            viewport.PlaceCaret(end);
            for (var index = 0; index < 6; index++) viewport.HandleEditingKey(Key.Right, ModifierKeys.Shift);
            void Type(string text) => viewport.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice,
                new TextComposition(InputManager.Current, viewport, text)) { RoutedEvent = TextCompositionManager.TextInputEvent });
            Type("3000");
            WaitFor(window, () => viewport.RequestHover is not null && viewport.RequestHover != beforeEdit && setup.Visibility == Visibility.Collapsed,
                timeoutMs: 35000);
            if (VisibleText(tabs) != source.Replace("\"3000\"", "3000", StringComparison.Ordinal) || DiagnosticAtComparison())
                throw new InvalidOperationException("Removing the quotes must clear the type error from the live unsaved buffer.");
            var lookup = viewport.RequestHover!;
            var hover = lookup(source.IndexOf(".Int", StringComparison.Ordinal) + 1, default);
            WaitFor(window, () => hover.IsCompleted, timeoutMs: 15000);
            if (hover.GetAwaiter().GetResult() is not { } doc ||
                !(doc.Documentation.Signature + doc.Documentation.Description).Contains("FlagSet", StringComparison.Ordinal) ||
                (!SystemParameters.HighContrast && !PaintsColor(viewport)))
                throw new InvalidOperationException("Live gopls must return FlagSet method documentation and semantic highlighting.");
            viewport.HandleEditingKey(Key.Z, ModifierKeys.Control);
            WaitFor(window, () => VisibleText(tabs) == source && DiagnosticAtComparison(), timeoutMs: 15000);
            if (File.ReadAllText(path) != source) throw new InvalidOperationException("Live analysis must not save the editor buffer.");
            Console.WriteLine("PASS gopls semantic color, FlagSet hover, versioned diagnostics and unsaved buffers");
        }
        toggle.SelectedIndex = 0;
        WaitFor(window, () => toggle.SelectedIndex == 0);
        if (setup.Visibility != Visibility.Collapsed || viewport.RequestHover is not null || PaintsColor(viewport) || VisibleText(tabs) != source)
            throw new InvalidOperationException("Disabling Go must clear annotations without closing the file.");
        var second = new MainWindow(settings);
        try
        {
            if (second.FindName("GoExtensionMode") is not ComboBox { SelectedIndex: 0 } ||
                second.FindName("WebScriptExtensionMode") is not ComboBox { SelectedIndex: 1 })
                throw new InvalidOperationException("The Go setting must persist independently of the TypeScript and JavaScript toggle.");
        }
        finally { second.Close(); }
        toggle.SelectedIndex = 1;
        WaitFor(window, () => setup.Visibility == Visibility.Visible);
        CloseTab(window, file);
        Console.WriteLine("PASS Go plain-text fallback, setup entry point and independent persistent toggle");
    }

    private static void CheckGoApprovalScope(MainWindow window, string workspace, string path, Button setup)
    {
        // No server is started: these checks exercise only the UI approval state.
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var otherWorkspace = Path.Combine(Path.GetDirectoryName(workspace)!, "GO-WORKSPACE");
        var refresh = typeof(MainWindow).GetMethod("RefreshGoDocuments", flags)!;
        const string marker = "Go · Pending setup…";
        setup.Content = marker;
        refresh.Invoke(window, [otherWorkspace]);
        if (!Equals(setup.Content, marker))
            throw new InvalidOperationException("A Go workspace refresh must leave a differently cased scope unchanged.");
        refresh.Invoke(window, [workspace]);
        if (Equals(setup.Content, marker))
            throw new InvalidOperationException("A Go workspace refresh must update the exact scope.");

        foreach (var (name, key, distinctKey) in new[]
        {
            ("goServers", workspace, otherWorkspace),
            ("goSnapshots", path, Path.Combine(workspace, "MAIN.go")),
        })
        {
            var map = (System.Collections.IDictionary)typeof(MainWindow).GetField(name, flags)!.GetValue(window)!;
            map.Add(key, null);
            try
            {
                if (!map.Contains(key) || map.Contains(distinctKey))
                    throw new InvalidOperationException($"{name} must match the exact casing of its path keys.");
            }
            finally { map.Remove(key); }
        }
        using var server = new GoLanguageServer(Path.Combine(workspace, "go.exe"), Path.Combine(workspace, "gopls.exe"), workspace);
        var local = typeof(GoLanguageServer).GetMethod("LocalDocument", flags)!;
        if (local.Invoke(server, [path]) is null || local.Invoke(server, [Path.Combine(otherWorkspace, "main.go")]) is not null ||
            local.Invoke(server, [Path.Combine(workspace + "-other", "main.go")]) is not null)
            throw new InvalidOperationException("The Go server must limit document paths to its exact workspace folder.");
        Console.WriteLine("PASS Go workspace scope and approval keys preserve case");
    }

    private static void CheckGoOversizedOverlay(MainWindow window, string workspace, string path, FileDocumentView view)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(MainWindow);
        var servers = (System.Collections.IDictionary)type.GetField("goServers", flags)!.GetValue(window)!;
        var snapshots = (System.Collections.IDictionary)type.GetField("goSnapshots", flags)!.GetValue(window)!;
        using var server = new GoLanguageServer(Path.Combine(workspace, "go.exe"), Path.Combine(workspace, "gopls.exe"), workspace);
        var document = view.Document!;
        var viewport = view.Viewport;
        servers.Add(workspace, server);
        snapshots.Add(path, Activator.CreateInstance(type.GetNestedType("GoSnapshot", BindingFlags.NonPublic)!, server, document, 1));
        try
        {
            // Seed the UI snapshot without launching a tool. A large edit must retire it, not reanalyze it.
            var text = string.Concat(Enumerable.Repeat(new string(' ', 79) + "\n", TreeSitterSyntax.MaxSourceLength / 80 + 1));
            if (viewport.ReplaceText?.Invoke(document.Text.Length, 0, text) != true)
                throw new InvalidOperationException("The oversized Go edit must still fit the viewer's editing budget.");
            WaitFor(window, () => view.FindName("LanguageStatus") is TextBlock { Visibility: Visibility.Visible, Text: "This file exceeds the Go analysis limit." });
            if (snapshots.Contains(path)) throw new InvalidOperationException("An oversized Go buffer must retire its previous overlay snapshot.");
        }
        finally
        {
            servers.Remove(workspace);
            snapshots.Remove(path);
            var added = view.Document!.Text.Length - document.Text.Length;
            if (added != 0) viewport.ReplaceText!.Invoke(document.Text.Length, added, "");
            if (view.Document.Text != document.Text) throw new InvalidOperationException("Could not restore the Go fixture after the edit.");
        }
        Console.WriteLine("PASS oversized Go edit retires its previous overlay");
    }

    private static void CheckGoSetupDialog(MainWindow window)
    {
        var launch = (Button)window.FindName("GoExtensionActions");
        var extensions = (MenuItem)window.FindName("ExtensionsItem");
        extensions.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, extensions));
        WaitFor(window, () => launch.ActualWidth > 0);
        _ = new WindowInteropHelper(window).EnsureHandle();
        var openedSetup = false;
        var watchSetup = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        watchSetup.Tick += (_, _) =>
        {
            if (window.OwnedWindows.OfType<GoSetupDialog>().FirstOrDefault(dialog => dialog.IsVisible) is not { } dialog) return;
            watchSetup.Stop();
            openedSetup = dialog.FindName("SdkState") is TextBlock { Text.Length: > 0 } &&
                dialog.FindName("ServerState") is TextBlock { Text.Length: > 0 };
            dialog.Close();
        };
        watchSetup.Start();
        try
        {
            ((IInvokeProvider)new ButtonAutomationPeer(launch).GetPattern(PatternInterface.Invoke)).Invoke();
            WaitFor(window, () => launch.ContextMenu.IsOpen);
            var setup = (MenuItem)launch.ContextMenu.Items[0];
            if (!Equals(setup.Header, "Set up Go…") || !Equals(((MenuItem)launch.ContextMenu.Items[1]).Header, "Use existing Go…"))
                throw new InvalidOperationException("The Go menu should expose both supported setup paths.");
            ((IInvokeProvider)new MenuItemAutomationPeer(setup).GetPattern(PatternInterface.Invoke)).Invoke();
            WaitFor(window, () => openedSetup);
        }
        finally { watchSetup.Stop(); }
    }

    private static void CheckWebScript(MainWindow window, string root, string settings)
    {
        CheckWebScriptWorker();
        const string source = "import { Trail } from './missing';\r\nconst title: string = '🏔';\r\tconst badge = <Trail label={title} />;\nconst broken = ;\nconst separator = 42;\nconst next = ;\n" +
            "type Options = Partial<{ name: string }>;\n/** Decode trail data. */\nfunction decode(text: string) { return JSON.parse(text); }\ndecode(title);\n[title].map(decode);\n";
        var path = Path.Combine(root, "Badge.TSX");
        File.WriteAllText(path, source);
        _ = window.OpenStartupPath(path);
        var tabs = (TabControl)window.FindName("DocumentTabs");
        WaitFor(window, () => VisibleText(tabs) == source);
        if (window.FindName("WebScriptExtensionMode") is not ComboBox { SelectedIndex: 1 } toggle ||
            AutomationProperties.GetName(toggle) != "TypeScript / JavaScript mode")
            throw new InvalidOperationException("Extensions should expose an accessible TypeScript and JavaScript toggle.");
        var file = (TabItem)tabs.SelectedItem;
        var viewport = ((FileDocumentView)file.Content).Viewport;
        TextElement.SetForeground(viewport, Brushes.Black);
        string? ErrorAt(int row) => Enumerable.Range(45, 380)
            .Select(x => viewport.WarningAt(new Point(x, row * 22 + 12))).FirstOrDefault(text => text is not null);
        WaitFor(window, () => ErrorAt(3) is not null && (SystemParameters.HighContrast || PaintsColor(viewport)));
        DocumentationSpan? ScriptDoc(int row, string name) => Enumerable.Range(45, 500)
            .Select(x => viewport.DocumentationAt(new Point(x, row * 22 + 12)))
            .FirstOrDefault(span => span?.Documentation.Name == name);
        if (ScriptDoc(6, "Partial")?.Documentation.Link?.Fragment != "#partialtype" ||
            ScriptDoc(8, "JSON.parse")?.Documentation.Link?.Fragment != "#sec-json.parse" ||
            ScriptDoc(9, "decode")?.Documentation.Description != "Decode trail data.")
            throw new InvalidOperationException("TypeScript hover must show utility types, built-in methods and same-file JSDoc.");
        var local = ScriptDoc(9, "decode")!.Value.Documentation;
        var card = DocumentationHover.CreateContent(local, _ => throw new InvalidOperationException("Local JSDoc has no external link."));
        var localText = ((StackPanel)((ScrollViewer)card.Child).Content).Children.OfType<TextBlock>().ToArray();
        if (localText.Length != 3 || localText[1].Text != "function decode(text: string)" || localText[2].Text != "Decode trail data.")
            throw new InvalidOperationException("The native documentation card must display the declaration and literal JSDoc without a fabricated link.");
        const string shadowScript = "type Partial<T> = T;\nlet a: Partial<string>;\nfunction f(JSON: Other) { return JSON.parse('🏔'); }\n";
        if (WebScriptWorker.AnalyzeAsync(shadowScript, WebScriptGrammar.TypeScript, default).GetAwaiter().GetResult() is not
            { Hovers: [{ Documentation.Name: "f", Documentation.Link: null }] })
            throw new InvalidOperationException("TypeScript hover must not confuse a local type or receiver with a built-in one.");
        const string escapedBindings = "const \\u004aSON = { parse: (text: string) => text }; JSON.parse('x');\n" +
            "type \\u{50}artial<T> = T; let x: Partial<string>;\n";
        if (WebScriptWorker.AnalyzeAsync(escapedBindings, WebScriptGrammar.TypeScript, default).GetAwaiter().GetResult() is not { Hovers.Length: 0 })
            throw new InvalidOperationException("Escaped TypeScript identifiers must participate in shadow detection.");
        if (Enumerable.Range(0, 3).Any(row => ErrorAt(row) is not null) ||
            (!SystemParameters.HighContrast && !PaintsWarning(viewport, 3, error: true)))
            throw new InvalidOperationException("Only the malformed declaration should show a TSX syntax error.");
        viewport.PlaceCaret(source.IndexOf(";\n", source.IndexOf("const broken", StringComparison.Ordinal), StringComparison.Ordinal));
        try
        {
            viewport.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice,
                new TextComposition(InputManager.Current, viewport, "42")) { RoutedEvent = TextCompositionManager.TextInputEvent });
            WaitFor(window, () => ErrorAt(5) is not null);
            if (ErrorAt(3) is not null) throw new InvalidOperationException("Unsaved corrections must remove the old syntax error.");
        }
        finally { viewport.HandleEditingKey(Key.Z, ModifierKeys.Control); }
        WaitFor(window, () => VisibleText(tabs) == source && ErrorAt(3) is not null);

        toggle.SelectedIndex = 0;
        WaitFor(window, () => toggle.SelectedIndex == 0);
        if (ErrorAt(3) is not null || ScriptDoc(6, "Partial") is not null || PaintsColor(viewport) || VisibleText(tabs) != source)
            throw new InvalidOperationException("Disabling TypeScript and JavaScript must clear annotations without closing the file.");
        var second = new MainWindow(settings);
        try
        {
            if (second.FindName("WebScriptExtensionMode") is not ComboBox { SelectedIndex: 0 })
                throw new InvalidOperationException("The disabled TypeScript and JavaScript setting must persist.");
        }
        finally { second.Close(); }
        toggle.SelectedIndex = 1;
        WaitFor(window, () => ErrorAt(3) is not null && ScriptDoc(6, "Partial") is not null);
        CloseTab(window, file);
        Console.WriteLine("PASS TSX worker colors, diagnostic pixels, utility types, built-ins, JSDoc and persistent toggle");
    }

    private static void CheckWebScriptWorker()
    {
        if (Marshal.SizeOf<NativeGrammarLibrary.Cursor>() != 32 || Marshal.SizeOf<NativeGrammarLibrary.Node>() != 32)
            throw new InvalidOperationException("Tree-sitter 0.25.10 TSTreeCursor and TSNode must each occupy 32 bytes on Windows x64.");
        foreach (var extension in new[] { ".js", ".jsx", ".mjs", ".cjs" })
            if (WebScriptAnalysis.GrammarFor("file" + extension) != WebScriptGrammar.JavaScript)
                throw new InvalidOperationException($"Expected JavaScript grammar for {extension}.");
        foreach (var extension in new[] { ".ts", ".mts", ".cts" })
            if (WebScriptAnalysis.GrammarFor("file" + extension) != WebScriptGrammar.TypeScript)
                throw new InvalidOperationException($"Expected TypeScript grammar for {extension}.");
        if (WebScriptAnalysis.GrammarFor("file.TSX") != WebScriptGrammar.Tsx || WebScriptAnalysis.GrammarFor("file.json") is not null)
            throw new InvalidOperationException("TSX must select its own grammar and not claim unrelated files.");

        const string js = "// source only\r\nconst label = `🏔 ${42}`;\rconst node = <Badge title={label} />;\nconst broken = ;";
        var javascript = Analyze(js, WebScriptGrammar.JavaScript);
        if (javascript.Diagnostics is not [var issue] || issue.Start != js.LastIndexOf('=') || !issue.IsError ||
            !HasColor(javascript, js, "// source only", 2) || !HasColor(javascript, js, "42", 3) ||
            !HasColor(javascript, js, "Badge", 3) || !HasColor(javascript, js, "title", 3))
            throw new InvalidOperationException("JavaScript must preserve UTF-16 diagnostic offsets and paint JSX separately from expressions.");

        const string ts = "import { value } from './not-loaded';\r\nconst typed = <string>value;\n";
        var typescript = Analyze(ts, WebScriptGrammar.TypeScript);
        if (typescript.Diagnostics.Length != 0 || !HasColor(typescript, ts, "string", 3) ||
            Analyze(ts, WebScriptGrammar.Tsx).Diagnostics.Length == 0)
            throw new InvalidOperationException("Angle-bracket assertions must use the TypeScript grammar, not TSX, without resolving imports.");

        if (WebScriptWorker.AnalyzeAsync(new string(' ', TreeSitterSyntax.MaxSourceLength + 1), WebScriptGrammar.JavaScript, default)
            .GetAwaiter().GetResult() is not null)
            throw new InvalidOperationException("Oversized source must not be analyzed.");
        Console.WriteLine("PASS isolated JavaScript/TypeScript grammars, JSX highlighting, UTF-16 diagnostic offsets and source limit");

        static SyntaxAnalysis Analyze(string text, WebScriptGrammar grammar) =>
            WebScriptWorker.AnalyzeAsync(text, grammar, default).GetAwaiter().GetResult()
            ?? throw new InvalidOperationException("The web script worker produced no result.");
        static bool HasColor(SyntaxAnalysis analysis, string text, string token, int kind) =>
            analysis.Highlights.Any(span => span.Kind == kind && text.AsSpan(span.Start, span.Length).SequenceEqual(token));
    }

    private static void CheckCompose(MainWindow window, string root, string settings)
    {
        CheckComposeParser();
        const string source = "version: '3.9'\r\nservices:\r  web:\n    image: nginx:alpine\n    ports: [\"8080:80\"]\n    environment: { BANNER: '🏔', image: custom }\n    image: nginx:stable\n";
        var path = Path.Combine(root, "Docker-Compose.YML");
        File.WriteAllText(path, source);
        _ = window.OpenStartupPath(path);
        var tabs = (TabControl)window.FindName("DocumentTabs");
        WaitFor(window, () => VisibleText(tabs) == source);
        if (window.FindName("ComposeExtensionMode") is not ComboBox { SelectedIndex: 1 } toggle ||
            AutomationProperties.GetName(toggle) != "Docker Compose mode")
            throw new InvalidOperationException("Extensions should expose an accessible Docker Compose toggle.");
        var file = (TabItem)tabs.SelectedItem;
        var viewport = ((FileDocumentView)file.Content).Viewport;
        TextElement.SetForeground(viewport, Brushes.Black);
        string? Warning(int row) => Enumerable.Range(45, 380)
            .Select(x => viewport.WarningAt(new Point(x, row * 22 + 12))).FirstOrDefault(text => text is not null);
        DocumentationSpan? Doc(int row, string title) => Enumerable.Range(45, 380)
            .Select(x => viewport.DocumentationAt(new Point(x, row * 22 + 12))).FirstOrDefault(doc => doc?.Documentation.Name == title);
        WaitFor(window, () => Warning(0)?.Contains("obsolete") == true && Warning(6)?.Contains("Duplicate") == true &&
            Doc(3, "image") is not null && (SystemParameters.HighContrast || PaintsColor(viewport)));
        if ((!SystemParameters.HighContrast && !PaintsWarning(viewport, 6, error: true)) || Doc(5, "image") is not null)
            throw new InvalidOperationException("Compose must paint duplicate keys and avoid treating environment names as service fields.");
        var lastKey = source.LastIndexOf("image", StringComparison.Ordinal);
        viewport.PlaceCaret(lastKey);
        try
        {
            viewport.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice,
                new TextComposition(InputManager.Current, viewport, "x-")) { RoutedEvent = TextCompositionManager.TextInputEvent });
            WaitFor(window, () => VisibleText(tabs)?.Contains("x-image") == true && Warning(0) is not null);
            if (Warning(6) is not null) throw new InvalidOperationException("Renaming the duplicate must clear its diagnostic.");
        }
        finally { viewport.HandleEditingKey(Key.Z, ModifierKeys.Control); }
        WaitFor(window, () => VisibleText(tabs) == source && Warning(6) is not null);
        viewport.PlaceCaret(source.IndexOf("nginx:alpine", StringComparison.Ordinal));
        try
        {
            viewport.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice,
                new TextComposition(InputManager.Current, viewport, "\"\\UFFFFFFFF\" # ")) { RoutedEvent = TextCompositionManager.TextInputEvent });
            WaitFor(window, () => Warning(3)?.Contains("Unicode escape", StringComparison.Ordinal) == true);
        }
        finally { viewport.HandleEditingKey(Key.Z, ModifierKeys.Control); }
        WaitFor(window, () => VisibleText(tabs) == source && Warning(6) is not null);
        toggle.SelectedIndex = 0;
        WaitFor(window, () => toggle.SelectedIndex == 0);
        if (Warning(0) is not null || Doc(3, "image") is not null || PaintsColor(viewport) || VisibleText(tabs) != source)
            throw new InvalidOperationException("Disabling Compose must clear annotations without closing the source.");
        var second = new MainWindow(settings);
        try
        {
            if (second.FindName("ComposeExtensionMode") is not ComboBox { SelectedIndex: 0 })
                throw new InvalidOperationException("The disabled Compose setting must persist.");
        }
        finally { second.Close(); }
        CheckExtensionAnnotationOrder(window, (FileDocumentView)file.Content, source);
        toggle.SelectedIndex = 1;
        WaitFor(window, () => Doc(3, "image") is not null && Warning(6) is not null);
        Uri? opened = null;
        var card = DocumentationHover.CreateContent(Doc(3, "image")!.Value.Documentation, uri => opened = uri);
        var link = (Hyperlink)((TextBlock)((StackPanel)card.Child).Children[^1]).Inlines.FirstInline;
        if (link.NavigateUri?.AbsoluteUri != "https://docs.docker.com/reference/compose-file/container-spec/#image" ||
            link.Inlines.FirstInline is not Run { Text: "Docker documentation ↗" } || opened is not null)
            throw new InvalidOperationException("The Compose hover must link to Docker's documentation for the exact field.");
        ((IInvokeProvider)new HyperlinkAutomationPeer(link).GetPattern(PatternInterface.Invoke)).Invoke();
        WaitFor(window, () => opened == link.NavigateUri);
        CloseTab(window, file);
        Console.WriteLine("PASS Docker Compose highlights, field hover, duplicate-key diagnostics, live editing and persistent toggle");
    }

    private static void CheckExtensionAnnotationOrder(MainWindow window, FileDocumentView view, string source)
    {
        var later = source.LastIndexOf("image", StringComparison.Ordinal);
        var first = new ExtensionApi.SourceHighlight(0, 7, ExtensionApi.SourceHighlightKind.Key);
        var last = new ExtensionApi.SourceHighlight(later, 5, ExtensionApi.SourceHighlightKind.QuotedValue);
        var firstWarning = new ExtensionApi.SourceDiagnostic(0, 7, "First diagnostic");
        var lastWarning = new ExtensionApi.SourceDiagnostic(later, 5, "Last diagnostic");
        var documentation = new ExtensionApi.SourceDocumentation("Public API", "Fixture help", new Uri("https://example.com"), "Fixture");
        var firstHover = new ExtensionApi.SourceHover(0, 7, documentation);
        var lastHover = new ExtensionApi.SourceHover(later, 5, documentation);
        bool HasFirstAnnotation() => Enumerable.Range(45, 160).Any(x =>
            view.Viewport.WarningAt(new Point(x, 12)) == firstWarning.Message && view.Viewport.DocumentationAt(new Point(x, 12)) is not null);
        view.ShowSourceAnalysis(new([first, last], [firstWarning, lastWarning], [firstHover, lastHover]));
        WaitFor(window, HasFirstAnnotation);
        var ordered = Capture();
        view.ShowSourceAnalysis(new(
            [last, first, new(1, 2, ExtensionApi.SourceHighlightKind.Comment), new(0, int.MaxValue, ExtensionApi.SourceHighlightKind.Comment)],
            [lastWarning, firstWarning, new(1, 2, "Overlap"), new(-1, 3, "Invalid")],
            [lastHover, firstHover, new(1, 2, documentation), new(source.Length, 2, documentation)]));
        WaitFor(window, () => true);
        if (!Capture().AsSpan().SequenceEqual(ordered) || !HasFirstAnnotation())
            throw new InvalidOperationException("The extension adapter must preserve valid annotations regardless of order and discard invalid or conflicting ranges.");
        view.ShowSourceAnalysis(null);
        Console.WriteLine("PASS public extension annotations render consistently with unsorted, overlapping and out-of-range entries");

        byte[] Capture()
        {
            const int width = 250, height = 175;
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(view.Viewport);
            var pixels = new byte[width * height * 4];
            bitmap.CopyPixels(pixels, width * 4, 0);
            return pixels;
        }
    }

    private static void CheckComposeParser()
    {
        ExtensionApi.ISourceAnalysisExtension extension = new ComposeExtension();
        CheckExtensionReferences(extension, "YamlDotNet");
        const string valid = "# Compose fixture\nx-defaults: &defaults { image: nginx }\r\ninclude: [not-opened.yaml]\rservices:\n" +
            "  frontend: { <<: *defaults, environment: { LABEL: '🏔', PORT: '${PORT:-80}' }, 'ports': !override [\"8080:80\"] }\n" +
            "  worker: { image: alpine, command: [echo, done] }\n";
        var analysis = Parse(valid);
        var ports = valid.IndexOf("'ports'", StringComparison.Ordinal);
        if (analysis.Diagnostics.Count != 0 || !analysis.Highlights.Contains(new ExtensionApi.SourceHighlight(0, "# Compose fixture".Length, ExtensionApi.SourceHighlightKind.Comment)) ||
            !analysis.Hovers.Any(hover => hover.Start == ports && hover.Length == 7 && hover.Documentation.Name == "ports"))
            throw new InvalidOperationException("Compose must keep exact UTF-16 spans and accept anchors, flow syntax, interpolation, includes and override tags without evaluating them.");
        const string invalid = "services:\r\n  web:\n    image: '🏔'\r    ports: [80, }\n";
        var syntax = Parse(invalid).Diagnostics.Single();
        if (!syntax.IsError || !syntax.Message.StartsWith("YAML syntax:", StringComparison.Ordinal) ||
            syntax.Start < invalid.IndexOf("ports", StringComparison.Ordinal) || syntax.Start > invalid.Length)
            throw new InvalidOperationException("Compose YAML errors must use original source offsets after mixed newline sequences and a supplementary character.");
        foreach (var (input, markedEscape) in new[] { ("\\UFFFFFFFF", "\\UFFFFFFFF"), ("\\uD800\\u0000", "\\u0000") })
        {
            var yaml = $"services: {{web: {{image: \"{input}\"}}}}";
            if (Parse(yaml).Diagnostics is not [{ IsError: true } unicode] ||
                !unicode.Message.Contains("Unicode escape", StringComparison.Ordinal) ||
                yaml.Substring(unicode.Start, unicode.Length) != markedEscape)
                throw new InvalidOperationException("An invalid Unicode escape must yield a localized YAML error rather than shutting down analysis.");
        }
        if (Parse("services: [web]").Diagnostics is not [{ IsError: true }] ||
            Parse("services: { web: nginx }").Diagnostics is not [{ IsError: true }] ||
            Parse("services:\n  web:\n").Diagnostics.Count != 0 ||
            Analyze(new string('[', 100) + new string(']', 100)) is not null ||
            Analyze(new string(' ', extension.MaxSourceLength + 1)) is not null)
            throw new InvalidOperationException("Compose must diagnose malformed service mappings and stop at its depth and size limits.");
        string[] supported = ["compose.yml", "compose.yaml", "docker-compose.yml", "Docker-Compose.YAML",
            "compose.override.yml", "compose.override.yaml", "docker-compose.override.yml", "docker-compose.override.yaml"];
        if (!supported.All(extension.Supports) || extension.Supports("workflow.yml") || extension.Supports("compose.txt"))
            throw new InvalidOperationException("Only conventional Compose filenames should activate the extension.");
        try
        {
            _ = Analyze(valid, new CancellationToken(canceled: true));
            throw new InvalidOperationException("The Compose extension must honor cancellation through the public API.");
        }
        catch (OperationCanceledException) { }
        Console.WriteLine("PASS Compose analysis through the separate, platform-neutral extension API");
        ExtensionApi.SourceAnalysis? Analyze(string input, CancellationToken cancellation = default) =>
            extension.Analyze(new TestExtensionDocument("compose.yml", input), cancellation);
        ExtensionApi.SourceAnalysis Parse(string input) => Analyze(input)
            ?? throw new InvalidOperationException("A small Compose fixture exceeded the analysis limit.");
    }

    private static void CheckExtensionReferences(ExtensionApi.ISourceAnalysisExtension extension, string parserAssembly)
    {
        var assembly = extension.GetType().Assembly;
        var api = typeof(ExtensionApi.ISourceAnalysisExtension).Assembly;
        var apiName = api.GetName().Name;
        var references = assembly.GetReferencedAssemblies();
        if (assembly == typeof(MainWindow).Assembly || assembly == api ||
            !references.Any(reference => reference.Name == apiName) ||
            references.Any(reference => reference.Name != apiName && reference.Name != parserAssembly && !IsFrameworkLibrary(reference)) ||
            api.GetReferencedAssemblies().Any(reference => !IsFrameworkLibrary(reference)))
            throw new InvalidOperationException($"{assembly.GetName().Name} must use Builder only through the platform-neutral public API.");
        static bool IsFrameworkLibrary(AssemblyName reference) => reference.Name is { } name && name.StartsWith("System.", StringComparison.Ordinal) &&
            !name.StartsWith("System.Windows", StringComparison.Ordinal);
    }

    private sealed record TestExtensionDocument(string FilePath, string Text) : ExtensionApi.IExtensionDocument;

    private static void CheckCSharp(MainWindow window, string root, string settings)
    {
        var path = Path.Combine(root, "Hike.CS");
        const string source = "namespace Trails;\r\npublic record Hike(string Name)\r{\n    public string Label => $\"🏔 {Name}\";\r\n\tint Km => ;\n\tint Mi => ;\n}";
        File.WriteAllText(path, source);
        _ = window.OpenStartupPath(path);
        var tabs = (TabControl)window.FindName("DocumentTabs");
        WaitFor(window, () => VisibleText(tabs) == source);
        if (window.FindName("CSharpExtensionMode") is not ComboBox { SelectedIndex: 1 } toggle ||
            AutomationProperties.GetName(toggle) != "C#/.NET mode")
            throw new InvalidOperationException("Extensions should include an accessible, enabled-by-default C#/.NET toggle.");

        var file = (TabItem)tabs.SelectedItem;
        var viewport = ((FileDocumentView)file.Content).Viewport;
        TextElement.SetForeground(viewport, Brushes.Black);
        var pending = (System.Collections.IDictionary)typeof(MainWindow).GetField("pendingAnalysis", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
        WaitFor(window, () => !pending.Contains(file));
        if (PaintsColor(viewport) || Enumerable.Range(45, 400).Any(x => viewport.WarningAt(new Point(x, 4 * 22 + 12)) is not null) ||
            viewport.RequestHover is not null || ((MenuItem)window.FindName("GoToCSharpDefinitionItem")).IsEnabled)
            throw new InvalidOperationException("Standalone C# must be plain text with no C# diagnostics, hover, or navigation.");

        var menu = (MenuItem)window.FindName("ExtensionsItem");
        menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, menu));
        toggle.SelectedIndex = 0;
        var second = new MainWindow(settings);
        try
        {
            if (second.FindName("CSharpExtensionMode") is not ComboBox { SelectedIndex: 0 })
                throw new InvalidOperationException("The C# extension toggle should persist across windows.");
        }
        finally { second.Close(); }
        file.IsSelected = true;
        WaitFor(window, () => VisibleText(tabs) == source);
        toggle.SelectedIndex = 1;
        WaitFor(window, () => !pending.Contains(file));
        if (PaintsColor(viewport) || viewport.RequestHover is not null)
            throw new InvalidOperationException("Re-enabling C# without a workspace must not activate language services.");
        while (tabs.Items.Count != 0) CloseTab(window, (TabItem)tabs.Items[0]);
        Console.WriteLine("PASS standalone C# stays plain text and extension mode persists");
    }

    private static void CheckCSharpProjectCommands(MainWindow window, string root, string? roslynExecutable = null, bool whiteboardOnly = false)
    {
        var path = Path.Combine(root, "ProjectCommand.cs");
        const string source = "\tclass Trail { }";
        File.WriteAllText(path, source);
        _ = window.OpenStartupPath(path);
        var tabs = (TabControl)window.FindName("DocumentTabs");
        WaitFor(window, () => VisibleText(tabs) == source);
        if (window.FindName("LoadCSharpProjectItem") is not MenuItem ||
            window.FindName("GoToCSharpDefinitionItem") is not MenuItem { InputGestureText: "F12" })
            throw new InvalidOperationException("Builder should surface explicit project loading and the F12 definition command.");
        var viewport = ((FileDocumentView)tabs.SelectedContent).Viewport;
        var offsetAt = typeof(TextViewport).GetMethod("CSharpSourceOffsetAt", BindingFlags.Instance | BindingFlags.NonPublic);
        var hits = Enumerable.Range(30, 240).Select(x => (int?)offsetAt?.Invoke(viewport, [new Point(x, 12)])).ToArray();
        if (!hits.Contains(source.IndexOf("Trail", StringComparison.Ordinal)) || hits[^1] is not null)
            throw new InvalidOperationException("C# pointer hit testing must map past expanded tabs and reject trailing space.");
        if (roslynExecutable is null)
        {
            if (((MenuItem)window.FindName("LoadCSharpProjectItem")).IsEnabled)
                throw new InvalidOperationException("Unconfigured Roslyn must not allow project evaluation.");
            var folder = Directory.CreateDirectory(Path.Combine(root, "unapproved-csharp")).FullName;
            var unapprovedFile = Path.Combine(folder, "Example.cs");
            File.WriteAllText(unapprovedFile, "class Example { int Value => ; }");
            var opened = window.OpenStartupPath(folder);
            WaitFor(window, () => opened.IsCompleted);
            opened.GetAwaiter().GetResult();
            _ = window.OpenStartupPath(unapprovedFile);
            WaitFor(window, () => tabs.SelectedContent is FileDocumentView { Document: not null } &&
                Equals(((TabItem)tabs.SelectedItem).Tag, unapprovedFile));
            AssertNoCSharpSupport(window, (FileDocumentView)tabs.SelectedContent);
            WaitForWorkspaceExtensionScan(window);
            OpenWorkspaceExtensionFlyout(window);
            ToggleProvider(WorkspaceExtensionSwitch(window, "CSharp")).Toggle();
            AssertNoCSharpSupport(window, (FileDocumentView)tabs.SelectedContent);
            while (tabs.Items.Count != 0) CloseTab(window, (TabItem)tabs.Items[0]);
            Console.WriteLine("PASS C# commands preserve raw hit tests and block project loading until setup and folder approval");
            return;
        }
        var fixtureRoot = Directory.CreateDirectory(Path.Combine(root, "csharp-command-fixture")).FullName;
        // Other view checks author convention files in the same scratch root.
        File.WriteAllText(Path.Combine(fixtureRoot, "Directory.Build.props"), "<Project />");
        File.WriteAllText(Path.Combine(fixtureRoot, "Directory.Build.targets"), "<Project />");
        var (_, appPath, targetPath) = CSharpProjectChecks.CreateFixture(fixtureRoot);
        var late = Directory.CreateDirectory(Path.Combine(fixtureRoot, "Late")).FullName;
        var lateProject = Path.Combine(late, "Late.csproj");
        var latePath = Path.Combine(late, "Added.cs");
        Directory.CreateDirectory(Path.Combine(late, "TestResults"));
        var movingDirectory = Directory.CreateDirectory(Path.Combine(late, "MovedCode")).FullName;
        var outsideProject = Directory.CreateDirectory(Path.Combine(root, "OutsideCSharpWorkspace")).FullName;
        File.WriteAllText(Path.Combine(movingDirectory, "MovedHelper.cs"), "public class MovedHelper { public static int Number => 1; }");
        File.WriteAllText(lateProject, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        const string lateText = "public class Added { static int Value() => 1; static int Call() => Value(); }";
        File.WriteAllText(latePath, lateText);
        CSharpProjectChecks.RestoreAsync(late, lateProject).GetAwaiter().GetResult();
        var oldApproval = Directory.CreateDirectory(Path.Combine(root, "installed-roslyn", "workspace-extension-approvals"));
        var identity = MsBuildLocalFile.DirectoryIdentity(fixtureRoot) ?? throw new InvalidOperationException("Fixture identity missing.");
        File.WriteAllText(Path.Combine(oldApproval.FullName, $"{identity.Volume:x16}-{identity.High:x16}-{identity.Low:x16}.CSharp"), fixtureRoot);
        var query = window.OpenStartupPath(fixtureRoot);
        WaitFor(window, () => query.IsCompleted, timeoutMs: 60_000);
        query.GetAwaiter().GetResult();
        WaitForWorkspaceExtensionScan(window);
        OpenWorkspaceExtensionFlyout(window);
        var folderApproval = WorkspaceExtensionSwitch(window, "CSharp");
        var unload = (MenuItem)window.FindName("UnloadCSharpProjectItem");
        window.ConfigureRoslynExecutable(roslynExecutable);
        if (unload.IsEnabled || folderApproval.IsChecked != false)
            throw new InvalidOperationException("Setup must not launch Roslyn or reuse a legacy syntax-only folder approval.");
        var mapMenu = (MenuItem)window.FindName("ProjectWhiteboardItem");
        var resumeProject = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (whiteboardOnly) window.BeforeCSharpProjectLoad = (_, token) => resumeProject.Task.WaitAsync(token);
        ToggleProvider(folderApproval).Toggle();
        var heading = (TextBlock)window.FindName("CSharpResultsHeading");
        var message = (TextBlock)window.FindName("CSharpResultsMessage");
        if (whiteboardOnly)
        {
            try
            {
                mapMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, mapMenu));
                var waiting = (ProjectWhiteboardView)((TabItem)tabs.SelectedItem).Content;
                WaitFor(window, () => Visuals(waiting).OfType<TextBlock>().Any(text =>
                    text.Text.Contains("Waiting for the C# language server to load", StringComparison.Ordinal)));
                if (waiting.Graph is not null) throw new InvalidOperationException("Whiteboard showed cards while Roslyn was loading the project.");
            }
            finally { window.BeforeCSharpProjectLoad = null; resumeProject.TrySetResult(); }
        }
        WaitFor(window, () => heading.Text == "C# Project" && message.Text.StartsWith("Loaded Fixture.slnx", StringComparison.Ordinal), timeoutMs: 60_000);
        mapMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, mapMenu));
        var board = (ProjectWhiteboardView)((TabItem)tabs.SelectedItem).Content;
        WaitFor(window, () => board.Graph is not null);
        ClickMap("Consumer, Project");
        ClickMap("Open Consumer");
        WaitFor(window, () => board.Graph!.Children(board.Scope).Any(node => node.Name == "Usage.cs"));
        var usageCard = board.Graph!.Children(board.Scope).Single(node => node.Name == "Usage.cs");
        if (board.Graph.Children(usageCard.Id).Count != 0)
            throw new InvalidOperationException("Whiteboard must not index source before expanding a file.");
        ClickMap("Usage.cs, File");
        ClickMap("Open Usage.cs");
        try { WaitFor(window, () => board.Graph!.Children(usageCard.Id).Count != 0, timeoutMs: 15_000); }
        catch (InvalidOperationException error)
        {
            throw new InvalidOperationException("Whiteboard did not receive Roslyn symbols: " +
                string.Join(" | ", Visuals(board).OfType<TextBlock>().Select(text => text.Text)), error);
        }
        var usageType = board.Graph!.Nodes.Values.Single(node => node.Name == "Usage");
        foreach (var parent in Parents(usageType))
        {
            ClickMap($"{parent.Name}, Type");
            ClickMap($"Open {parent.Name}");
        }
        ClickMap("Usage, Type");
        if (whiteboardOnly) CheckWhiteboardWatcherReload();
        ClickMap("Open source: Usage.cs");
        var appText = File.ReadAllText(appPath);
        WaitFor(window, () => VisibleText(tabs) == appText);
        var appTab = (TabItem)tabs.SelectedItem;
        var appView = (FileDocumentView)appTab.Content;
        var sourceView = appView.Viewport;
        TextElement.SetForeground(sourceView, Brushes.Black);
        if (!((MenuItem)window.FindName("GoToCSharpDefinitionItem")).IsEnabled)
            throw new InvalidOperationException("A source tab opened from Whiteboard must offer C# commands in an approved workspace.");
        WaitFor(window, () => sourceView.RequestHover is not null && (SystemParameters.HighContrast || PaintsColor(sourceView)), timeoutMs: 30000);
        if (whiteboardOnly)
        {
            sourceView.PlaceCaret(appText.IndexOf("Here", StringComparison.Ordinal));
            for (var i = 0; i < "Here".Length; i++) sourceView.HandleEditingKey(Key.Right, ModifierKeys.Shift);
            sourceView.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice,
                new TextComposition(InputManager.Current, sourceView, "Renamed")) { RoutedEvent = TextCompositionManager.TextInputEvent });
            WaitFor(window, () => appView.IsDirty && appView.Document!.Text.Contains("Renamed", StringComparison.Ordinal));
            try
            {
                mapMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, mapMenu));
                while (board.Scope != usageCard.Id) ClickMap("Return to the previous view");
                WaitFor(window, () => board.Graph!.Nodes.Values.Any(node => node.Name.StartsWith("Renamed(", StringComparison.Ordinal)), timeoutMs: 30_000);
                var renamed = board.Graph!.Nodes.Values.Single(node => node.Name.StartsWith("Renamed(", StringComparison.Ordinal));
                foreach (var parent in Parents(renamed))
                {
                    ClickMap($"{parent.Name}, Type");
                    ClickMap($"Open {parent.Name}");
                }
                ClickMap($"{renamed.Name}, Function");
                ClickMap("Open source: Usage.cs");
                WaitFor(window, () => ReferenceEquals(tabs.SelectedItem, appTab) &&
                    sourceView.CaretOffset == appView.Document!.Text.IndexOf("Renamed", StringComparison.Ordinal));
                if (File.ReadAllText(appPath) != appText) throw new InvalidOperationException("Whiteboard saved the unsaved edit.");
            }
            finally { sourceView.HandleEditingKey(Key.Z, ModifierKeys.Control); }
            mapMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, mapMenu));
            WaitFor(window, () => board.Graph?.Children(usageType.Id).Any(node => node.Name.StartsWith("Here(", StringComparison.Ordinal)) == true);
            var retired = board.CaptureNavigationState()!;
            var heldReload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken heldToken = default;
            window.BeforeCSharpProjectLoad = (_, token) =>
            {
                heldToken = token;
                return heldReload.Task.WaitAsync(token);
            };
            try
            {
                File.AppendAllText(Path.Combine(fixtureRoot, "Fixture.slnx"), Environment.NewLine);
                WaitFor(window, () => heldToken.CanBeCanceled && board.Graph is null);
                ToggleProvider(folderApproval).Toggle();
                WaitFor(window, () => folderApproval.IsChecked == false && heldToken.IsCancellationRequested && !unload.IsEnabled);
                if (board.Graph is not null || board.CaptureNavigationState() is not null || board.CanRestoreNavigationState(retired))
                    throw new InvalidOperationException("Revoking during a reload must discard the suspended Whiteboard scene and history.");
            }
            finally { window.BeforeCSharpProjectLoad = null; heldReload.TrySetResult(); }
            Console.WriteLine("PASS Whiteboard loads Roslyn symbols on demand, jumps to an unsaved declaration and clears all cards on revoke");
            return;
        }

        void ClickMap(string name) => WhiteboardChecks.ClickBoardAction(board, name);
        void CheckWhiteboardWatcherReload()
        {
            var entry = Path.Combine(fixtureRoot, "Fixture.slnx");
            ClickMap("Open Usage");
            var here = board.Graph!.Children(board.Scope).Single(node => node.Name.StartsWith("Here(", StringComparison.Ordinal));
            ClickMap($"{here.Name}, Function");
            var hereCard = Visuals(board).OfType<Button>().Single(button => AutomationProperties.GetName(button) == $"{here.Name}, Function");
            var pinned = new Point(Canvas.GetLeft(hereCard) + 60, Canvas.GetTop(hereCard) + 60);
            if (!board.MoveCard(here.Id, pinned)) throw new InvalidOperationException("Could not pin the live Whiteboard card.");
            WaitFor(window, () => Visuals(board).OfType<Button>().Any(button => AutomationProperties.GetName(button) == $"{here.Name}, Function" &&
                Canvas.GetLeft(button) == pinned.X && Canvas.GetTop(button) == pinned.Y));
            ClickMap("Zoom in");
            var before = board.CaptureNavigationState()!;
            ClickMap("Return to the previous view");
            if (!PressMouseBack(board)) throw new InvalidOperationException("The fixture must establish Forward history before reload.");
            WaitFor(window, () => board.CaptureNavigationState()?.Scene == before.Scene && board.Scope == usageType.Id);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = false;
            window.BeforeCSharpProjectLoad = (path, token) =>
            {
                if (path != entry) return Task.CompletedTask;
                entered = true;
                return resume.Task.WaitAsync(token);
            };
            try
            {
                File.AppendAllText(entry, Environment.NewLine);
                WaitFor(window, () => entered);
                if (board.Graph is not null || Visuals(board).OfType<Button>().Any() ||
                    !Visuals(board).OfType<TextBlock>().Any(text => text.Text.Contains("Waiting for the C# language server to load", StringComparison.Ordinal)))
                    throw new InvalidOperationException("Watcher reload must show only the pending status while Roslyn is held.");
                var source = File.ReadAllText(appPath);
                File.WriteAllText(appPath, source.Insert(source.LastIndexOf('}'), "    int AfterReload() => 2;\n"));
            }
            finally { window.BeforeCSharpProjectLoad = null; resume.TrySetResult(); }
            WaitFor(window, () => board.Scope == usageType.Id && board.Graph?.Children(usageType.Id).Any(node =>
                node.Name.StartsWith("AfterReload(", StringComparison.Ordinal)) == true, timeoutMs: 30_000);
            if (board.CaptureNavigationState() is not { } after || after.Scene != before.Scene || !after.Trail.SequenceEqual(before.Trail) ||
                !Visuals(board).OfType<Button>().Any(button => AutomationProperties.GetName(button) == $"{here.Name}, Function" &&
                    Canvas.GetLeft(button) == pinned.X && Canvas.GetTop(button) == pinned.Y))
                throw new InvalidOperationException("Watcher reload must restore the scene, camera, selection, pins and breadcrumb trail.");
            if (!PressMouseButton(board, MouseButton.XButton2)) throw new InvalidOperationException("Watcher reload lost Whiteboard Forward history.");
            WaitFor(window, () => board.Scope == usageType.Parent);
            if (!PressMouseBack(board)) throw new InvalidOperationException("Watcher reload lost Whiteboard Back history.");
            WaitFor(window, () => board.CaptureNavigationState()?.Scene == before.Scene && board.Scope == usageType.Id);
            ClickMap("Return to the previous view");
            ClickMap("Usage, Type");
            Console.WriteLine("PASS Whiteboard watcher reload is status-only while pending and restores fresh symbols, layout, camera and navigation history");
        }
        IEnumerable<MapNode> Parents(MapNode node) => node.Parent is { } id && id != usageCard.Id
            ? Parents(board.Graph!.Nodes[id]).Append(board.Graph.Nodes[id]) : [];

        var symbol = appText.IndexOf("Value()", StringComparison.Ordinal);
        var hover = sourceView.RequestHover!(symbol + 1, default);
        WaitFor(window, () => hover.IsCompleted, timeoutMs: 15000);
        if (hover.GetAwaiter().GetResult()?.Documentation is not { } info ||
            !(info.Signature + info.Description).Contains("Value", StringComparison.Ordinal))
            throw new InvalidOperationException("Builder must surface Roslyn hover from the approved editor buffer.");
        CheckCSharpRefreshKeepsAnnotations(window, sourceView);
        sourceView.PlaceCaret(symbol);
        for (var index = 0; index < "Value".Length; index++) sourceView.HandleEditingKey(Key.Right, ModifierKeys.Shift);
        sourceView.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice,
            new TextComposition(InputManager.Current, sourceView, "Missing")) { RoutedEvent = TextCompositionManager.TextInputEvent });
        bool HasError() => Enumerable.Range(45, 420).Any(x => sourceView.WarningAt(new Point(x, 4 * 22 + 12))?.Contains("Missing", StringComparison.Ordinal) == true);
        try
        {
            WaitFor(window, HasError, timeoutMs: 20000);
            CheckCSharpRefreshKeepsAnnotations(window, sourceView, HasError);
            if (File.ReadAllText(appPath) != appText) throw new InvalidOperationException("Roslyn must analyze the unsaved buffer, not write it to disk.");
        }
        finally { sourceView.HandleEditingKey(Key.Z, ModifierKeys.Control); }
        WaitFor(window, () => VisibleText(tabs) == appText && !HasError(), timeoutMs: 20000);
        appView.CSharpOffset = appText.IndexOf("Value()", StringComparison.Ordinal);
        var go = (MenuItem)window.FindName("GoToCSharpDefinitionItem");
        go.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, go));
        var targetText = File.ReadAllText(targetPath);
        WaitFor(window, () => VisibleText(tabs) == targetText, timeoutMs: 30_000);
        if (tabs.SelectedItem is not TabItem { Tag: string selectedPath, Content: FileDocumentView { CSharpOffset: int targetOffset } } ||
            selectedPath != targetPath || targetOffset != targetText.IndexOf("Value()", StringComparison.Ordinal))
            throw new InvalidOperationException("Go to Definition should open the exact declaration in the referenced project.");

        var targetViewport = ((FileDocumentView)tabs.SelectedContent).Viewport;
        var localCall = targetText.LastIndexOf("Value()", StringComparison.Ordinal);
        targetViewport.PlaceCaret(localCall);
        go.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, go));
        const BindingFlags privateFields = BindingFlags.Instance | BindingFlags.NonPublic;
        var pendingQuery = typeof(MainWindow).GetField("csharpQuery", privateFields)!;
        WaitFor(window, () => targetViewport.CaretOffset == targetOffset && pendingQuery.GetValue(window) is null);
        var currentServer = typeof(MainWindow).GetField("csharpServer", privateFields)!.GetValue(window)!;
        var queryGate = (SemaphoreSlim)typeof(CSharpLanguageServer).GetField("documentOrder", privateFields)!.GetValue(currentServer)!;
        if (!queryGate.Wait(TimeSpan.FromSeconds(5))) throw new InvalidOperationException("Could not hold the next definition query.");
        try
        {
            go.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, go));
            var pending = ((CancellationTokenSource)pendingQuery.GetValue(window)!).Token;
            if (!PressMouseBack(targetViewport) || targetViewport.CaretOffset != localCall || !pending.IsCancellationRequested)
                throw new InvalidOperationException("Same-file Back must restore the call site and cancel a pending definition query.");
            if (((TextBlock)((FileDocumentView)tabs.SelectedContent).FindName("FileStatus")).Text.Contains("Go to Definition", StringComparison.Ordinal))
                throw new InvalidOperationException("Back must clear the canceled definition's status before another query can start.");
        }
        finally { queryGate.Release(); }
        if (!PressMouseBack(targetViewport) ||
            !ReferenceEquals(tabs.SelectedItem, appTab) || appView.CSharpOffset != appText.IndexOf("Value()", StringComparison.Ordinal))
            throw new InvalidOperationException("Mouse Back must return to the C# call site from a cross-file definition.");
        var boardTab = tabs.Items.OfType<TabItem>().Single(tab => tab.Content == board);
        var targetTab = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Tag, targetPath));
        tabs.SelectedItem = boardTab;
        var boardScope = board.Scope;
        tabs.SelectedItem = targetTab;
        WaitFor(window, () => VisibleText(tabs) == targetText);
        targetViewport.PlaceCaret(localCall);
        go.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, go));
        WaitFor(window, () => targetViewport.CaretOffset == targetOffset && pendingQuery.GetValue(window) is null);
        if (!PressAltArrow(targetViewport, Key.Left) || targetViewport.CaretOffset != localCall ||
            !PressAltArrow(targetViewport, Key.Left) || tabs.SelectedItem != boardTab || board.Scope != boardScope)
            throw new InvalidOperationException("Alt+Left must traverse the source jump, then the manual switch to the source tab.");
        if (!PressAltArrow(board, Key.Right) || tabs.SelectedItem != targetTab || targetViewport.CaretOffset != localCall ||
            !PressAltArrow(targetViewport, Key.Right) || targetViewport.CaretOffset != targetOffset)
            throw new InvalidOperationException("Alt+Right must replay the tab switch and then the source jump in order.");
        tabs.SelectedItem = appTab;
        var references = (MenuItem)window.FindName("FindCSharpReferencesItem");
        references.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, references));
        var locations = (ListBox)window.FindName("CSharpResultsList");
        WaitFor(window, () => heading.Text == "Find All References" && tabs.SelectedItem == window.FindName("CSharpResultsTab"), timeoutMs: 30_000);
        if (locations.Items.Count != 2)
            throw new InvalidOperationException($"Find All References should list both exact references: {message.Text}");
        var beforeRename = typeof(MainWindow).GetField("csharpServer", privateFields)!.GetValue(window);
        var note = Path.Combine(late, "README.md");
        var renamedNote = Path.Combine(late, "Renamed.md");
        var explorerFolder = (ExplorerFolder)typeof(MainWindow).GetField("workspaceFolder", privateFields)!.GetValue(window)!;
        var lateNode = explorerFolder.Children.Single(node => node.Entry?.Path == late);
        explorerFolder.Expand(lateNode);
        File.WriteAllText(note, "Not a C# project input");
        File.Move(note, renamedNote);
        WaitFor(window, () => lateNode.Children.Any(node => node.Entry?.Path == renamedNote));
        var debounce = Task.Delay(800);
        WaitFor(window, () => debounce.IsCompleted);
        if (!ReferenceEquals(beforeRename, typeof(MainWindow).GetField("csharpServer", privateFields)!.GetValue(window)) || locations.Items.Count != 2)
            throw new InvalidOperationException("Renaming an unrelated file must not restart Roslyn or erase references.");
        foreach (var hit in locations.Items)
        {
            if (hit!.GetType().GetProperty("DisplayPath")?.GetValue(hit) is not string hitPath ||
                !hitPath.StartsWith(targetPath + ":", StringComparison.Ordinal)) continue;
            locations.SelectedItem = hit;
            var open = (Button)window.FindName("OpenCSharpResultItem");
            ((IInvokeProvider)new ButtonAutomationPeer(open).GetPattern(PatternInterface.Invoke)).Invoke();
            break;
        }
        WaitFor(window, () => VisibleText(tabs) == targetText);
        var reference = locations.SelectedItem;
        if (!PressMouseBack(((FileDocumentView)tabs.SelectedContent).Viewport) || !ReferenceEquals(tabs.SelectedItem, window.FindName("CSharpResultsTab")) ||
            reference is null || !ReferenceEquals(locations.SelectedItem, reference))
            throw new InvalidOperationException("Mouse Back must return to the selected Find All References result.");
        // Roslyn currently sees this source as a loose file, not as part of the solution.
        var lateOpen = window.OpenStartupPath(latePath);
        WaitFor(window, () => lateOpen.IsCompleted);
        lateOpen.GetAwaiter().GetResult();
        var lateTab = (TabItem)tabs.SelectedItem;
        var lateView = (FileDocumentView)lateTab.Content;
        var lateViewport = lateView.Viewport;
        lateViewport.PlaceCaret(lateText.LastIndexOf("Value()", StringComparison.Ordinal));
        go.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, go));
        WaitFor(window, () => pendingQuery.GetValue(window) is null &&
            lateViewport.CaretOffset == lateText.IndexOf("Value()", StringComparison.Ordinal), timeoutMs: 30_000);
        WaitFor(window, () => lateViewport.RequestHover is not null);
        var highlights = typeof(TextViewport).GetField("highlights", privateFields)!;
        if (((HighlightSpan[])highlights.GetValue(lateViewport)!).Length != 0)
            throw new InvalidOperationException("The newly added source must reproduce definition navigation without syntax highlighting.");
        var entry = Path.Combine(fixtureRoot, "Fixture.slnx");
        var alternative = Path.Combine(fixtureRoot, "Alternative.slnx");
        File.WriteAllText(alternative, File.ReadAllText(entry));
        File.WriteAllText(entry, File.ReadAllText(entry).Replace("</Solution>",
            "<Project Path=\"Late/Late.csproj\" /></Solution>", StringComparison.Ordinal));
        var refreshTimer = (DispatcherTimer)typeof(MainWindow).GetField("csharpProjectRefresh", privateFields)!.GetValue(window)!;
        using (File.Open(entry, FileMode.Open, FileAccess.Read, FileShare.None))
            WaitFor(window, () => refreshTimer.IsEnabled && refreshTimer.Interval >= TimeSpan.FromSeconds(4) &&
                message.Text.StartsWith("Couldn’t reload", StringComparison.Ordinal), timeoutMs: 20_000);
        lateViewport.PlaceCaret(0);
        lateViewport.SetVerticalOffset(0);
        TextElement.SetForeground(lateViewport, Brushes.Black);
        WaitFor(window, () => ((HighlightSpan[])highlights.GetValue(lateViewport)!).Length > 0 &&
            (SystemParameters.HighContrast || PaintsColor(lateViewport)), timeoutMs: 30_000);
        if (tabs.SelectedItem != lateTab || !message.Text.StartsWith("Loaded Fixture.slnx", StringComparison.Ordinal))
            throw new InvalidOperationException("Automatic solution reload must leave the file tab selected.");

        var freshPath = Path.Combine(late, "TestResults", "Fresh.cs");
        const string freshText = "public class Fresh { static int Value() => Missing; static int Call() => Value();\n    static int Other() => MovedHelper.Number; }";
        File.WriteAllText(freshPath, freshText);
        var freshOpen = window.OpenStartupPath(freshPath);
        WaitFor(window, () => freshOpen.IsCompleted);
        freshOpen.GetAwaiter().GetResult();
        var freshTab = (TabItem)tabs.SelectedItem;
        var freshViewport = ((FileDocumentView)freshTab.Content).Viewport;
        TextElement.SetForeground(freshViewport, Brushes.Black);
        WaitFor(window, () => ((HighlightSpan[])highlights.GetValue(freshViewport)!).Length > 0 &&
            Enumerable.Range(45, 560).Any(x => freshViewport.WarningAt(new Point(x, 12))?.Contains("Missing", StringComparison.Ordinal) == true) &&
            (SystemParameters.HighContrast || PaintsColor(freshViewport)), timeoutMs: 30_000);
        if (tabs.SelectedItem != freshTab) throw new InvalidOperationException("Creating a source file must not take focus away from it.");
        var freshCall = freshText.LastIndexOf("Value()", StringComparison.Ordinal);
        var freshDefinition = freshText.IndexOf("Value()", StringComparison.Ordinal);
        var freshHover = freshViewport.RequestHover!(freshCall, default);
        WaitFor(window, () => freshHover.IsCompleted, timeoutMs: 15_000);
        if (freshHover.GetAwaiter().GetResult()?.Documentation.Signature?.Contains("Value", StringComparison.Ordinal) != true)
            throw new InvalidOperationException("Automatically indexed C# source must also have symbol hover.");
        freshViewport.PlaceCaret(freshCall);
        go.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, go));
        WaitFor(window, () => pendingQuery.GetValue(window) is null && freshViewport.CaretOffset == freshDefinition, timeoutMs: 30_000);
        if (!ReferenceEquals(locations.SelectedItem, reference) || locations.Items.Count != 2)
            throw new InvalidOperationException("Refreshing the project must retain the reference results and selection.");
        bool MissingMovedHelper() => Enumerable.Range(45, 500).Any(x =>
            freshViewport.WarningAt(new Point(x, 34))?.Contains("MovedHelper", StringComparison.Ordinal) == true);
        if (MissingMovedHelper()) throw new InvalidOperationException("Roslyn must resolve the included helper before it is moved.");
        Directory.Move(movingDirectory, Path.Combine(outsideProject, "MovedCode"));
        WaitFor(window, MissingMovedHelper, timeoutMs: 30_000);

        // A picker can be open while a background refresh starts. The eventual choice must win.
        var heldRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var originalReload = default(CancellationToken);
        window.BeforeCSharpProjectLoad = (path, token) =>
        {
            if (path != entry) return Task.CompletedTask;
            originalReload = token;
            return heldRefresh.Task.WaitAsync(token);
        };
        try
        {
            File.AppendAllText(entry, Environment.NewLine);
            WaitFor(window, () => originalReload.CanBeCanceled);
            var loadChoice = window.LoadTrustedCSharpProjectAsync(alternative);
            WaitFor(window, () => loadChoice.IsCompleted && message.Text.StartsWith("Loaded Alternative.slnx", StringComparison.Ordinal), timeoutMs: 60_000);
            loadChoice.GetAwaiter().GetResult();
            if (!originalReload.IsCancellationRequested)
                throw new InvalidOperationException("Explicit project selection must cancel an in-flight automatic refresh.");
        }
        finally
        {
            window.BeforeCSharpProjectLoad = null;
            heldRefresh.TrySetResult();
        }
        Console.WriteLine("PASS new C# project membership and files receive colors and diagnostics without manual reload");
        File.Delete(alternative);
        ToggleProvider(folderApproval).Toggle();
        WaitFor(window, () => !unload.IsEnabled && locations.Items.Count == 0);
        if (!tabs.Items.Contains(appTab)) throw new InvalidOperationException("Revoking C#/.NET must leave source tabs open.");
        appTab.IsSelected = true;
        WaitFor(window, () => VisibleText(tabs) == appText);
        AssertNoCSharpSupport(window, appView);
        ToggleProvider(folderApproval).Toggle();
        WaitFor(window, () => message.Text.StartsWith("Loaded Fixture.slnx", StringComparison.Ordinal), timeoutMs: 60_000);
        var restored = new MainWindow(Path.Combine(root, "installed-roslyn"));
        try
        {
            var reopened = restored.OpenStartupPath(fixtureRoot);
            WaitFor(restored, () => reopened.IsCompleted);
            reopened.GetAwaiter().GetResult();
            var restoredMessage = (TextBlock)restored.FindName("CSharpResultsMessage");
            WaitFor(restored, () => restoredMessage.Text.StartsWith("Loaded Fixture.slnx", StringComparison.Ordinal), timeoutMs: 60_000);
            ((ComboBox)window.FindName("CSharpExtensionMode")).SelectedIndex = 0;
            // Attempt an unrelated write from the stale second instance before its watcher runs.
            ((ComboBox)restored.FindName("JsonExtensionMode")).SelectedIndex = 0;
            var modes = File.ReadAllText(Path.Combine(root, "installed-roslyn", "extension-modes.json"));
            if (!modes.Contains("\"csharp-roslyn\":\"Disabled\"", StringComparison.Ordinal))
                throw new InvalidOperationException("An unrelated stale settings write must not restore Roslyn authorization.");
            WaitFor(restored, () => !((MenuItem)restored.FindName("UnloadCSharpProjectItem")).IsEnabled);
        }
        finally { restored.Close(); }
        while (tabs.Items.Count != 0) CloseTab(window, (TabItem)tabs.Items[0]);
        Console.WriteLine("PASS Roslyn setup does not grant trust; folder approval starts Roslyn, supports exact navigation, revokes, and persists across windows");
    }

    private static void CheckCSharpRefreshKeepsAnnotations(MainWindow window, TextViewport viewport, Func<bool>? hasDiagnostic = null)
    {
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var server = (CSharpLanguageServer)typeof(MainWindow).GetField("csharpServer", fields)!.GetValue(window)!;
        var requestGate = (SemaphoreSlim)typeof(CSharpLanguageServer).GetField("documentOrder", fields)!.GetValue(server)!;
        var refresh = (Action)typeof(CSharpLanguageServer).GetField("SemanticTokensRefreshRequested", fields)!.GetValue(server)!;
        var previousHover = viewport.RequestHover;
        var highlights = typeof(TextViewport).GetField("highlights", fields)!;
        var previousColors = (HighlightSpan[])highlights.GetValue(viewport)!;
        if (previousColors.Length == 0) throw new InvalidOperationException("The C# refresh fixture needs existing highlights.");
        if (!requestGate.Wait(TimeSpan.FromSeconds(5))) throw new InvalidOperationException("Could not hold Roslyn requests for the refresh fixture.");
        try
        {
            refresh();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            if (!ReferenceEquals(previousColors, highlights.GetValue(viewport)) || viewport.RequestHover != previousHover ||
                !SystemParameters.HighContrast && !PaintsColor(viewport) || hasDiagnostic?.Invoke() == false)
                throw new InvalidOperationException("A Roslyn refresh must keep existing annotations visible while the replacement is pending.");
        }
        finally { requestGate.Release(); }
        WaitFor(window, () => viewport.RequestHover is not null && viewport.RequestHover != previousHover &&
            (SystemParameters.HighContrast || PaintsColor(viewport)), timeoutMs: 30000);
        if (hasDiagnostic is not null)
        {
            if (!hasDiagnostic()) throw new InvalidOperationException("Replacement highlights and diagnostics must be published together.");
            Console.WriteLine("PASS Roslyn refresh keeps the previous annotations until the replacement arrives");
        }
    }

    private static void AssertNoCSharpSupport(MainWindow window, FileDocumentView view)
    {
        var viewport = view.Viewport;
        TextElement.SetForeground(viewport, Brushes.Black);
        if (PaintsColor(viewport) || viewport.RequestHover is not null ||
            Enumerable.Range(0, view.Document!.LineCount).Any(row => Enumerable.Range(45, 400).Any(x =>
                viewport.WarningAt(new Point(x, row * 22 + 12)) is not null)) ||
            ((MenuItem)window.FindName("GoToCSharpDefinitionItem")).IsEnabled)
            throw new InvalidOperationException("Inactive or unconfigured C# must not provide highlighting, diagnostics, hover, or navigation.");
    }

    private static void CheckMsBuild(MainWindow window, string root, string settings)
    {
        var path = Path.Combine(root, "Directory.Build.PROPS");
        const string source = "<Project Sdk=\"Microsoft.NET.Sdk\">\r\n\t<Target Name=\"Report\">\r\n\t\t<Message Text=\"Build $(Configuration)\" />\r\n\t</Target>\r\n</Project>";
        File.WriteAllText(path, source);
        window.OpenStartupPath(path);
        var tabs = (TabControl)window.FindName("DocumentTabs");
        var view = (FileDocumentView)tabs.SelectedContent;
        var viewport = (TextViewport)view.FindName("Viewport");
        TextElement.SetForeground(viewport, Brushes.Black);
        WaitFor(window, () => VisibleText(tabs) == source);
        if (window.FindName("MsBuildExtensionMode") is not ComboBox { SelectedIndex: 1 } toggle)
            throw new InvalidOperationException("Extensions should include an enabled-by-default MSBuild extension.");
        var file = (TabItem)tabs.SelectedItem;
        var projectPoint = new Point(60, 12);
        var messagePoint = new Point(120, 56);
        WaitFor(window, () => viewport.DocumentationAt(projectPoint) is not null &&
            (SystemParameters.HighContrast || PaintsColor(viewport)));
        var project = viewport.DocumentationAt(projectPoint)?.Documentation;
        var task = viewport.DocumentationAt(messagePoint)?.Documentation;
        if (project?.Link?.AbsoluteUri != "https://learn.microsoft.com/en-us/visualstudio/msbuild/project-element-msbuild" ||
            task?.Link?.AbsoluteUri != "https://learn.microsoft.com/en-us/visualstudio/msbuild/message-task" ||
            viewport.DocumentationAt(new Point(150, 12)) is not null)
            throw new InvalidOperationException("MSBuild hover should resolve specific articles at the painted element names only.");
        var attribute = Enumerable.Range(120, 100).Select(x => viewport.DocumentationAt(new Point(x, 56))?.Documentation)
            .FirstOrDefault(doc => doc?.Name == "Message.Text");
        if (attribute?.Link?.AbsoluteUri != "https://learn.microsoft.com/en-us/visualstudio/msbuild/message-task#parameters")
            throw new InvalidOperationException("The painted task parameter should link to its owning task's Parameters section.");
        Uri? opened = null;
        var card = DocumentationHover.CreateContent(attribute, uri => opened = uri);
        var body = (StackPanel)card.Child;
        var description = ((TextBlock)body.Children[1]).Text;
        var link = (Hyperlink)((TextBlock)body.Children[^1]).Inlines.FirstInline;
        if (description != attribute.Description || link.NavigateUri != attribute.Link || opened is not null)
            throw new InvalidOperationException("The documentation card should show a description followed by its link, without automatically navigating.");
        ((IInvokeProvider)new HyperlinkAutomationPeer(link).GetPattern(PatternInterface.Invoke)).Invoke();
        WaitFor(window, () => opened == attribute.Link);
        var property = Enumerable.Range(175, 250).Select(x => viewport.DocumentationAt(new Point(x, 56))?.Documentation)
            .FirstOrDefault(doc => doc?.Name == "$(Configuration)");
        if (property is null)
            throw new InvalidOperationException("Hovering the painted property reference should describe $(Configuration).");
        CheckMsBuildPropertySources(window, tabs, root);
        var menu = (MenuItem)window.FindName("ExtensionsItem");
        menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, menu));
        toggle.SelectedIndex = 0;
        var second = new MainWindow(settings);
        try
        {
            if (((ComboBox)second.FindName("MsBuildExtensionMode")).SelectedIndex != 0)
                throw new InvalidOperationException("The MSBuild toggle should persist.");
        }
        finally { second.Close(); }
        file.IsSelected = true;
        WaitFor(window, () => VisibleText(tabs) == source);
        if (PaintsColor(viewport) || viewport.DocumentationAt(projectPoint) is not null)
            throw new InvalidOperationException("Disabling MSBuild should restore plain source and clear the documentation ranges.");
        toggle.SelectedIndex = 1;
        WaitFor(window, () => viewport.DocumentationAt(projectPoint) is not null &&
            (SystemParameters.HighContrast || PaintsColor(viewport)));
        while (tabs.Items.Count != 0) CloseTab(window, (TabItem)tabs.Items[0]);
        Console.WriteLine("PASS MSBuild source highlighting, hover hit ranges, documentation link invocation, and persistent toggle");
    }

    private static void CheckMsBuildInlays(MainWindow window, string root)
    {
        var path = Path.Combine(root, "Inlays.csproj");
        const string source = "<Project Sdk=\"Microsoft.NET.Sdk\">\r\n  <PropertyGroup>\r\n    <TargetFramework>net10.0</TargetFramework>\r\n  </PropertyGroup>\r\n</Project>";
        File.WriteAllText(path, source);
        window.OpenStartupPath(path);
        var tabs = (TabControl)window.FindName("DocumentTabs");
        WaitFor(window, () => VisibleText(tabs) == source);
        var viewport = ((FileDocumentView)tabs.SelectedContent).Viewport;
        WaitFor(window, () => viewport.DocumentationAt(new Point(60, 12)) is not null);
        var inlay = new Point(65, 34);
        var tooltip = viewport.DocumentationAt(inlay)?.Documentation;
        if (tooltip is null || !tooltip.Description.Contains("before", StringComparison.Ordinal) ||
            viewport.ExtentHeight != 8 * 22)
            throw new InvalidOperationException("The SDK project must render separate implicit XML rows with hover details.");
        var sourceOnly = (ToggleButton)tabs.Template.FindName("MsBuildSourceOnly", tabs);
        var hints = (ToggleButton)tabs.Template.FindName("MsBuildInlays", tabs);
        foreach (var (button, name) in new[] { (sourceOnly, "Source only"), (hints, "Inlay hints") })
        {
            if (button.Content is not Canvas { Width: 16, Height: 16 } icon ||
                button.ActualWidth != 32 || button.ActualHeight != 28 ||
                button.ToolTip as string != name || new ToggleButtonAutomationPeer(button).GetName() != name ||
                icon.Children.Count != (button == hints ? 2 : 1) ||
                icon.Children.OfType<System.Windows.Shapes.Shape>().Any(shape => shape.Stroke is null || !Equals(shape.Stroke, button.Foreground)))
                throw new InvalidOperationException($"{name} must have a compact, themed icon with the original accessible name and tooltip.");
        }
        sourceOnly.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, sourceOnly));
        WaitFor(window, () => viewport.ExtentHeight == 5 * 22);
        if (VisibleText(tabs) != source || viewport.DocumentationAt(inlay)?.Documentation == tooltip ||
            sourceOnly.IsChecked != true || hints.IsChecked != false)
            throw new InvalidOperationException("Source only should hide inlays without changing the source text.");
        hints.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, hints));
        WaitFor(window, () => viewport.DocumentationAt(inlay)?.Documentation == tooltip);
        if (sourceOnly.IsChecked != false || hints.IsChecked != true)
            throw new InvalidOperationException("The two icon buttons must preserve mutually exclusive selection.");
        while (tabs.Items.Count != 0) CloseTab(window, (TabItem)tabs.Items[0]);
        Console.WriteLine("PASS MSBuild XML inlay rows, hover details, source-only view, and unchanged source");
    }

    private static void CheckMsBuildPropertySources(MainWindow window, TabControl tabs, string root)
    {
        var traceRoot = Directory.CreateDirectory(Path.Combine(root, "msbuild-trace")).FullName;
        var projectDir = Directory.CreateDirectory(Path.Combine(traceRoot, "app")).FullName;
        var project = Path.Combine(projectDir, "Sample.csproj");
        var props = Path.Combine(traceRoot, "shared #100%.props");
        var directoryProps = Path.Combine(traceRoot, "Directory.Build.props");
        var directoryTargets = Path.Combine(traceRoot, "Directory.Build.targets");
        var generated = Path.Combine(Directory.CreateDirectory(Path.Combine(projectDir, "obj")).FullName, "Sample.csproj.nuget.g.props");
        File.WriteAllText(project, "<Project Sdk='Microsoft.NET.Sdk'>\n<ImportGroup Condition=\"'$(Configuration)' == 'Release'\">" +
            "<Import Project='$(MSBuildThisFileDirectory)../shared #100%.props'/></ImportGroup>" +
            "<Import Project='$(UnknownPath)'/>\n<PropertyGroup><Result>&#36;&#40;BuildFlavor&#41;</Result></PropertyGroup></Project>");
        var importedText = "<Project>\n" + new string('\n', 45) +
            "<PropertyGroup><BuildFlavor>shared</BuildFlavor><Other>$(Result)</Other></PropertyGroup>\n" +
            "<Import Project='app/Sample.csproj'/></Project>";
        File.WriteAllText(props, importedText);
        File.WriteAllText(directoryProps, "<Project><PropertyGroup><BuildFlavor>default</BuildFlavor></PropertyGroup></Project>");
        File.WriteAllText(directoryTargets, "<Project><PropertyGroup><BuildFlavor>late</BuildFlavor></PropertyGroup></Project>");
        File.WriteAllText(generated, "<Project><PropertyGroup><BuildFlavor Condition=\"'$(BuildFlavor)' == ''\">generated</BuildFlavor></PropertyGroup></Project>");
        window.OpenStartupPath(project);
        WaitFor(window, () => VisibleText(tabs)?.Contains("BuildFlavor", StringComparison.Ordinal) == true);
        var viewport = ((FileDocumentView)tabs.SelectedContent).Viewport;
        ElementDocumentation? Hit(TextViewport target, double y, string name) => Enumerable.Range(40, 600)
            .Select(x => target.DocumentationAt(new Point(x, y))?.Documentation).FirstOrDefault(doc => doc?.Name == name);
        WaitFor(window, () => Hit(viewport, 100, "$(BuildFlavor)") is not null);
        var info = Hit(viewport, 100, "$(BuildFlavor)")!;
        if (info.Project != project || info.Sources is not { Length: 4 } definitions ||
            !definitions.Select(source => source.Value).Order().SequenceEqual(new[] { "default", "generated", "late", "shared" }) ||
            definitions.Single(source => source.Path == props) is not { Line: 47, Condition: "'$(Configuration)' == 'Release'" } ||
            !info.Description.Contains("could not be traced", StringComparison.Ordinal))
            throw new InvalidOperationException("Property hover should trace explicit, conventional and generated imports without evaluating conditions.");
        var card = DocumentationHover.CreateContent(info, _ => { }, viewport.RequestDefinition);
        if (card.Child is not ScrollViewer { Content: StackPanel sources, VerticalScrollBarVisibility: ScrollBarVisibility.Auto })
            throw new InvalidOperationException("A property card must keep all source links reachable in a bounded scroll area.");
        var sourceLink = sources.Children.OfType<TextBlock>().SelectMany(block => block.Inlines.OfType<Hyperlink>())
            .Single(link => ((Run)link.Inlines.FirstInline).Text.EndsWith("shared #100%.props:47", StringComparison.Ordinal));
        ((IInvokeProvider)new HyperlinkAutomationPeer(sourceLink).GetPattern(PatternInterface.Invoke)).Invoke();
        WaitFor(window, () => VisibleText(tabs) == importedText);
        var imported = ((FileDocumentView)tabs.SelectedContent).Viewport;
        WaitFor(window, () => imported.VerticalOffset > 0);
        var back = Hit(imported, 46 * 22 + 12 - imported.VerticalOffset, "$(Result)");
        WaitFor(window, () => (back = Hit(imported, 46 * 22 + 12 - imported.VerticalOffset, "$(Result)"))?.Sources?.Length == 1);
        if (back?.Project != project || back.Sources![0].Path != project)
            throw new InvalidOperationException("Following a source link must retain the originating project context.");
        Console.WriteLine("PASS cross-file MSBuild property provenance, raw entity hover, and in-app definition navigation");
    }

    private static void CheckJson(MainWindow window, string root, string settings)
    {
        var path = Path.Combine(root, "bad.JSON");
        const string text = "{\r\n\t\"猫😀\": true,\r\n\t\"n\": }";
        File.WriteAllText(path, text);
        window.OpenStartupPath(path);
        var tabs = (TabControl)window.FindName("DocumentTabs");
        var view = (FileDocumentView)tabs.SelectedContent;
        if (view.FindName("LanguageStatus") is not TextBlock status)
            throw new InvalidOperationException("JSON should display language diagnostics independently of file loading errors.");
        var viewport = (TextViewport)view.FindName("Viewport");
        TextElement.SetForeground(viewport, Brushes.Black);
        string? Diagnostic(int row) => Enumerable.Range(45, 200)
            .Select(x => viewport.WarningAt(new Point(x, row * 22 + 12))).FirstOrDefault(message => message is not null);
        WaitFor(window, () => status.Visibility == Visibility.Visible || Diagnostic(2) is not null);
        if (status.Visibility != Visibility.Collapsed || status.Text.Length != 0 || Diagnostic(2) is null || Diagnostic(1) is not null ||
            (!SystemParameters.HighContrast && !PaintsWarning(viewport, 2, error: true)))
            throw new InvalidOperationException("JSON syntax errors should paint a red inline squiggle with hover text on the affected row, without a footer.");
        if (VisibleText(tabs) != text || (!SystemParameters.HighContrast && !PaintsColor(viewport)))
            throw new InvalidOperationException("JSON should paint colored glyphs and preserve the original source text.");

        var file = (TabItem)tabs.SelectedItem;
        var menu = (MenuItem)window.FindName("ExtensionsItem");
        menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, menu));
        var toggle = (ComboBox)window.FindName("JsonExtensionMode");
        toggle.SelectedIndex = 0;
        if (status.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("Disabling JSON should immediately remove diagnostics from open documents.");
        var second = new MainWindow(settings);
        try
        {
            if (((ComboBox)second.FindName("JsonExtensionMode")).SelectedIndex != 0)
                throw new InvalidOperationException("The disabled JSON extension setting should survive a new window.");
        }
        finally { second.Close(); }
        file.IsSelected = true;
        WaitFor(window, () => VisibleText(tabs) == text);
        if (PaintsColor(viewport) || Diagnostic(2) is not null)
            throw new InvalidOperationException("Disabled JSON should paint plain text without diagnostics.");

        menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, menu));
        toggle.SelectedIndex = 1;
        file.IsSelected = true;
        WaitFor(window, () => Diagnostic(2) is not null &&
            (SystemParameters.HighContrast || PaintsWarning(viewport, 2, error: true)));
        var missing = Path.Combine(root, "missing-brace.json");
        File.WriteAllText(missing, "{\n  \"n\": 3\n");
        window.OpenStartupPath(missing);
        var missingView = (FileDocumentView)tabs.SelectedContent;
        viewport = missingView.Viewport;
        WaitFor(window, () => Diagnostic(2) is not null);
        if (missingView.LanguageStatus.Visibility != Visibility.Collapsed ||
            (!SystemParameters.HighContrast && !PaintsWarning(viewport, 2, error: true)))
            throw new InvalidOperationException("An end-of-file diagnostic should paint at its insertion point, even on an empty line.");

        var separator = Path.Combine(root, "invalid-separator.json");
        File.WriteAllText(separator, "[1,     \u20282]");
        window.OpenStartupPath(separator);
        viewport = ((FileDocumentView)tabs.SelectedContent).Viewport;
        WaitFor(window, () => Diagnostic(0) is not null);
        if (Diagnostic(1) is not null || (!SystemParameters.HighContrast && !PaintsWarning(viewport, 0, error: true)))
            throw new InvalidOperationException("A diagnostic on a nonpainting Unicode separator should paint at the end of the preceding row.");

        file.IsSelected = true;
        viewport = view.Viewport;
        viewport.PlaceCaret(text.Length - 1);
        viewport.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice,
            new TextComposition(InputManager.Current, viewport, "0")) { RoutedEvent = TextCompositionManager.TextInputEvent });
        WaitFor(window, () => VisibleText(tabs) == text.Insert(text.Length - 1, "0") && Diagnostic(2) is null);
        if (status.Visibility != Visibility.Collapsed || PaintsWarning(viewport, 2, error: true))
            throw new InvalidOperationException("Fixing the syntax should remove the JSON diagnostic.");
        viewport.HandleEditingKey(Key.Z, ModifierKeys.Control);
        WaitFor(window, () => VisibleText(tabs) == text && Diagnostic(2) is not null);
        while (tabs.Items.Count != 0) CloseTab(window, (TabItem)tabs.Items[0]);
        Console.WriteLine("PASS JSON inline squiggles and hover ranges, including EOF, edit/undo, colored glyphs, and persistent toggle");
    }

    private static bool PaintsColor(TextViewport viewport)
    {
        const int width = 250, height = 80;
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(viewport);
        var pixels = new byte[width * height * 4];
        bitmap.CopyPixels(pixels, width * 4, 0);
        for (var i = 0; i < pixels.Length; i += 4)
            if (pixels[i + 3] > 64 && Math.Abs(pixels[i] - pixels[i + 2]) > 20) return true;
        return false;
    }

    private static bool PaintsWarning(TextViewport viewport, int row, bool error = false)
    {
        const int width = 250;
        var height = (row + 1) * 22;
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(viewport);
        var pixels = new byte[width * height * 4];
        bitmap.CopyPixels(pixels, width * 4, 0);
        for (var i = (row * 22 + 18) * width * 4; i < pixels.Length; i += 4)
            if (pixels[i + 3] > 50 && pixels[i + 2] > pixels[i + 1] + 20 &&
                (error ? Math.Abs(pixels[i + 1] - pixels[i]) <= 20 : pixels[i + 1] > pixels[i] + 20)) return true;
        return false;
    }

    private static void CheckRetry(MainWindow window, string root)
    {
        var path = Path.Combine(root, "not-yet-created.txt");
        window.OpenStartupPath(path);
        var tabs = (TabControl)window.FindName("DocumentTabs");
        var view = (FileDocumentView)tabs.SelectedContent;
        var message = (TextBlock)view.FindName("Message");
        WaitFor(window, () => message.Visibility == Visibility.Visible && message.Text != "Opening file…");
        File.WriteAllText(path, "Now available");
        window.OpenStartupPath(path);
        WaitFor(window, () => VisibleText(tabs) == "Now available");
        if (tabs.Items.Count != 1 || tabs.SelectedContent != view)
            throw new InvalidOperationException("Retrying a failed open should reuse the same tab.");
        Console.WriteLine("PASS reopening a failed document retries the read in its existing tab");
    }

    private static void CheckRecent(MainWindow window, string root, string settings)
    {
        var reported = new List<(string Path, bool Folder)>();
        void Report(string path, bool folder) => reported.Add((path, folder));
        window.PathOpened += Report;
        var tabs = (TabControl)window.FindName("DocumentTabs");
        var folder = Directory.CreateDirectory(Path.Combine(root, "recent")).FullName;
        var executable = Path.Combine(AppContext.BaseDirectory, "Builder.exe");
        var fileTask = TaskbarRecents.CreateTask(executable, Path.Combine(folder, "file0.txt"), folder: false);
        var folderTask = TaskbarRecents.CreateTask(executable, folder, folder: true);
        if (!File.Exists(fileTask.IconResourcePath) || !File.Exists(folderTask.IconResourcePath) ||
            (fileTask.IconResourcePath, fileTask.IconResourceIndex) == (folderTask.IconResourcePath, folderTask.IconResourceIndex) ||
            fileTask.ApplicationPath != executable || folderTask.ApplicationPath != executable)
            throw new InvalidOperationException("Jump List entries should use distinct Windows file and folder icons while still targeting Builder.");
        var files = (MenuItem)window.FindName("OpenFileItem");
        var folders = (MenuItem)window.FindName("OpenFolderItem");
        for (var index = 0; index < 11; index++)
        {
            var path = Path.Combine(folder, $"file{index}.txt");
            File.WriteAllText(path, $"recent {index}");
            window.OpenStartupPath(path);
            WaitFor(window, () => VisibleText(tabs) == $"recent {index}");
        }
        window.OpenStartupPath(folder);
        WaitFor(window, () => (window.FindName("Explorer") as TreeView)?.Items.Count == 11);
        if (!reported.SequenceEqual(Enumerable.Range(0, 11).Select(index => (Path.Combine(folder, $"file{index}.txt"), false)).Append((folder, true))))
            throw new InvalidOperationException("The shell observer should receive successful opens in order with their correct types.");
        var entries = files.Items.OfType<MenuItem>().ToArray();
        if (entries.Length != 10 || !entries.Select(entry => entry.ToolTip).SequenceEqual(
                Enumerable.Range(1, 10).Reverse().Select(index => Path.Combine(folder, $"file{index}.txt"))) ||
            !folders.Items.OfType<MenuItem>().Any(entry => Equals(entry.ToolTip, folder)))
            throw new InvalidOperationException("The flyouts should list separate successful opens, newest first, capped at ten.");

        var peer = UIElementAutomationPeer.CreatePeerForElement(files);
        if (peer?.GetPattern(PatternInterface.Invoke) is not IInvokeProvider ||
            peer.GetPattern(PatternInterface.ExpandCollapse) is not IExpandCollapseProvider)
            throw new InvalidOperationException("Open File should expose both the picker action and the recents flyout.");
        foreach (var (parent, label) in new[] { (files, "Recent files"), (folders, "Recent folders") })
        {
            parent.ApplyTemplate();
            if (parent.Template.FindName("PART_RecentChevron", parent) is not Button button ||
                new ButtonAutomationPeer(button).GetName() != label)
                throw new InvalidOperationException("The recents chevron should be a separately clickable and named button.");
            CheckPickerDivider(parent, button);
            CheckChevronWhenExpanded(parent, label);
        }
        ICommand? invoked = null;
        ExecutedRoutedEventHandler interceptPicker = (_, e) =>
        {
            invoked = e.Command;
            e.Handled = true; // Observe actual command routing without displaying a modal picker.
        };
        CommandManager.AddPreviewExecutedHandler(window, interceptPicker);
        try
        {
            foreach (var parent in new[] { files, folders })
            {
                invoked = null;
                ((IInvokeProvider)UIElementAutomationPeer.CreatePeerForElement(parent).GetPattern(PatternInterface.Invoke)).Invoke();
                WaitFor(window, () => invoked == parent.Command);
            }
        }
        finally { CommandManager.RemovePreviewExecutedHandler(window, interceptPicker); }

        ((IInvokeProvider)new MenuItemAutomationPeer(entries[^1]).GetPattern(PatternInterface.Invoke)).Invoke();
        WaitFor(window, () => VisibleText(tabs) == "recent 1" && Equals(((MenuItem)files.Items[0]).ToolTip, Path.Combine(folder, "file1.txt")));

        var reopened = new MainWindow(settings);
        try
        {
            var restored = (MenuItem)reopened.FindName("OpenFileItem");
            if (restored.Items.Count != 10 || !Equals(((MenuItem)restored.Items[0]).ToolTip, Path.Combine(folder, "file1.txt")))
                throw new InvalidOperationException("Recent items should survive a new window without duplicates.");
        }
        finally { reopened.Close(); }
        window.PathOpened -= Report;
        Console.WriteLine("PASS recent files and folders, inset divider pixels, split menu automation, quick reopen and persistence");
    }

    private static void CheckChevronWhenExpanded(MenuItem templateSource, string label)
    {
        var row = new RecentPickerMenuItem { Style = templateSource.Style, Header = templateSource.Header, Tag = label };
        row.Items.Add(new MenuItem { Header = "Fixture" });
        using var host = new HwndSource(new HwndSourceParameters("Builder menu automation fixture", 240, 34)
        {
            WindowStyle = unchecked((int)0x80000000) // Hidden WS_POPUP; never take desktop focus.
        });
        host.RootVisual = row;
        row.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        row.ApplyTemplate();
        // Exercise the loaded menu item's expanded peer without showing a popup on the desktop.
        ((Popup)row.Template.FindName("PART_Popup", row)).IsOpen = false;
        var peer = UIElementAutomationPeer.CreatePeerForElement(row);
        AutomationPeer? Chevron() => peer.GetChildren()?.SingleOrDefault(child => child.GetName() == label);
        if (Chevron()?.GetPattern(PatternInterface.Invoke) is not IInvokeProvider invoke)
            throw new InvalidOperationException("A closed picker should expose the recents chevron.");
        invoke.Invoke();
        row.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        if (!row.IsSubmenuOpen || Chevron()?.GetPattern(PatternInterface.Invoke) is not IInvokeProvider invokeAgain)
            throw new InvalidOperationException("An expanded picker should still expose its recents chevron.");
        invokeAgain.Invoke();
        row.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        if (!row.IsSubmenuOpen)
            throw new InvalidOperationException("Invoking the expanded chevron should keep its submenu open.");
    }

    private static void CheckPickerDivider(MenuItem picker, Button chevron)
    {
        foreach (var width in new[] { 200, 240 })
        {
            var size = new Size(width, 34);
            picker.Measure(size);
            picker.Arrange(new Rect(size));
            picker.UpdateLayout();
            var action = (FrameworkElement)picker.Template.FindName("PART_PickerAction", picker);
            var edge = chevron.TranslatePoint(new Point(), picker).X;
            var boundary = (int)edge;
            var mid = (int)picker.ActualHeight / 2;
            var bitmap = new RenderTargetBitmap(width, (int)picker.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(picker);
            byte AlphaAt(int x, int y)
            {
                var pixel = new byte[4];
                bitmap.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
                return pixel[3];
            }
            int EdgeAlpha(int y) => AlphaAt(boundary, y) + AlphaAt(boundary + 1, y);
            if (EdgeAlpha(mid - 4) < 64 || EdgeAlpha(mid) < 64 || EdgeAlpha(mid + 4) < 64 ||
                AlphaAt(boundary + 2, mid) != 0 || EdgeAlpha(0) != 0 || EdgeAlpha(bitmap.PixelHeight - 1) != 0)
                throw new InvalidOperationException("Each recents button should paint a narrow inset divider at its left edge.");
            var actionEnd = action.TranslatePoint(new Point(action.ActualWidth, 0), picker).X;
            var hit = VisualTreeHelper.HitTest(chevron, new Point(0.5, chevron.ActualHeight / 2));
            if (Math.Abs(actionEnd - edge) > 0.01 || Math.Abs(chevron.ActualHeight - action.ActualHeight) > 0.01 || hit is null)
                throw new InvalidOperationException($"The divider should mark the shared edge without taking space from either click target (picker ends at {actionEnd}, chevron begins at {edge}, hit: {hit is not null}).");
        }
    }

    private static void CheckPickerHover(MenuItem menu)
    {
        // Drive the template's input states without moving the user's cursor or showing a popup.
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var mouseOver = (DependencyPropertyKey)typeof(UIElement).GetField("IsMouseOverPropertyKey", flags)!.GetValue(null)!;
        var highlighted = (DependencyPropertyKey)typeof(MenuItem).GetField("IsHighlightedPropertyKey", flags)!.GetValue(null)!;
        var size = new Size(240, 34);
        RenderTargetBitmap Render(FrameworkElement surface)
        {
            if (!surface.IsLoaded)
            {
                surface.Measure(size);
                surface.Arrange(new Rect(size));
            }
            surface.UpdateLayout();
            // The native host is sized in device pixels, but WPF lays out in DIPs.
            // Render the actual row at 96 DPI so the translated DIP points map directly to bitmap pixels.
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(surface.ActualWidth), (int)Math.Ceiling(surface.ActualHeight),
                96, 96, PixelFormats.Pbgra32);
            bitmap.Render(surface);
            return bitmap;
        }

        static uint Sample(RenderTargetBitmap bitmap, Point point)
        {
            if (point.X < 0 || point.X >= bitmap.PixelWidth || point.Y < 0 || point.Y >= bitmap.PixelHeight)
                throw new InvalidOperationException($"The hover sample at {point} must lie inside the rendered row.");
            var pixel = new byte[4];
            bitmap.CopyPixels(new Int32Rect((int)point.X, (int)point.Y, 1, 1), pixel, 4, 0);
            return BitConverter.ToUInt32(pixel);
        }

        (uint Action, uint Chevron) SamplePicker(RecentPickerMenuItem picker, FrameworkElement? host = null)
        {
            var surface = host ?? picker;
            var bitmap = Render(surface);
            var action = (FrameworkElement)picker.Template.FindName("PART_PickerAction", picker);
            var chevron = (FrameworkElement)picker.Template.FindName("PART_RecentChevron", picker);
            // Sample inside each hit target, away from the text, divider, glyph, and rounded corners.
            return (SampleTarget(action, new Point(20, 5)), SampleTarget(chevron, new Point(12, 5)));

            uint SampleTarget(FrameworkElement target, Point point)
            {
                if (point.X >= target.ActualWidth || point.Y >= target.ActualHeight)
                    throw new InvalidOperationException($"The hover sample must lie inside {target.Name}.");
                return Sample(bitmap, target.TranslatePoint(point, surface));
            }
        }

        var about = menu.Items.OfType<MenuItem>().Single(item => AutomationProperties.GetAutomationId(item) == "AboutItem");
        about.SetValue(highlighted, true);
        var aboutPoint = new Point(180, 5);
        var hover = Sample(Render(about), aboutPoint);
        about.ClearValue(highlighted);
        if (hover == Sample(Render(about), aboutPoint))
            throw new InvalidOperationException("The Fluent About Builder highlight must paint a visible background.");

        foreach (var picker in menu.Items.OfType<RecentPickerMenuItem>())
        {
            picker.ApplyTemplate();
            var action = (FrameworkElement)picker.Template.FindName("PART_PickerAction", picker);
            var chevron = (Button)picker.Template.FindName("PART_RecentChevron", picker);
            var idle = SamplePicker(picker);
            action.SetValue(mouseOver, true);
            var painted = SamplePicker(picker);
            if (painted != (hover, idle.Chevron))
                throw new InvalidOperationException($"{picker.Header} should match About Builder's hover background on its picker action only (action: {painted.Action:X8}, About: {hover:X8}, chevron: {painted.Chevron:X8}, idle chevron: {idle.Chevron:X8}).");
            action.ClearValue(mouseOver);
            picker.SetValue(highlighted, true);
            chevron.SetValue(mouseOver, true);
            if (SamplePicker(picker) != (idle.Action, hover))
                throw new InvalidOperationException($"{picker.Header} should switch the hover background to its chevron only.");
            chevron.ClearValue(mouseOver);
            if (SamplePicker(picker) != (hover, idle.Chevron))
                throw new InvalidOperationException($"{picker.Header} should retain its keyboard highlight without pointer input.");
            picker.ClearValue(highlighted);
            if (SamplePicker(picker) != idle)
                throw new InvalidOperationException($"{picker.Header} should clear its hover background when no longer highlighted.");
        }

        // WPF coerces IsSubmenuOpen to false unless the item is loaded.
        var rows = new StackPanel { Width = 208 }; // Layout width in DIPs, independent of monitor scale.
        var pickers = menu.Items.OfType<RecentPickerMenuItem>().Select(source =>
            new RecentPickerMenuItem { Style = source.Style, Header = source.Header, Tag = source.Tag }).ToArray();
        foreach (var picker in pickers) rows.Children.Add(picker);
        using var host = new HwndSource(new HwndSourceParameters("Builder menu hover fixture", 208, 68)
        {
            WindowStyle = unchecked((int)0x80000000) // Hidden WS_POPUP; never take desktop focus.
        });
        host.SizeToContent = SizeToContent.WidthAndHeight; // Fit both WPF rows at the host's actual DPI.
        host.RootVisual = rows;
        rows.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        foreach (var (previous, next) in new[] { (pickers[0], pickers[1]), (pickers[1], pickers[0]) })
        {
            var previousChevron = (Button)previous.Template.FindName("PART_RecentChevron", previous);
            var nextChevron = (Button)next.Template.FindName("PART_RecentChevron", next);
            // Keep the test off the desktop while driving the real submenu-open state.
            ((Popup)previous.Template.FindName("PART_Popup", previous)).IsOpen = false;
            var previousIdle = SamplePicker(previous, rows);
            var nextIdle = SamplePicker(next, rows);
            previous.IsSubmenuOpen = true;
            previous.SetValue(highlighted, true);
            previousChevron.SetValue(mouseOver, true);
            var painted = SamplePicker(previous, rows);
            if (painted != (previousIdle.Action, hover))
                throw new InvalidOperationException($"{previous.Header} should highlight only its hovered chevron while its flyout is open " +
                    $"(action: {painted.Action:X8}, idle action: {previousIdle.Action:X8}, chevron: {painted.Chevron:X8}, About: {hover:X8}; " +
                    $"row width: {previous.ActualWidth}, chevron x: {previousChevron.TranslatePoint(new Point(), previous).X}, " +
                    $"DPI scale: {VisualTreeHelper.GetDpi(previous).DpiScaleX}).");

            // WPF transfers IsHighlighted immediately but keeps the old flyout open during the hover delay.
            previousChevron.ClearValue(mouseOver);
            previous.SetValue(highlighted, false);
            next.SetValue(highlighted, true);
            nextChevron.SetValue(mouseOver, true);
            if (!previous.IsSubmenuOpen)
                throw new InvalidOperationException("The hover fixture must keep the old flyout logically open during the handoff.");
            var oldPaint = SamplePicker(previous, rows);
            var newPaint = SamplePicker(next, rows);
            if (oldPaint != previousIdle || newPaint != (nextIdle.Action, hover))
                throw new InvalidOperationException($"Moving from {previous.Header} to {next.Header} should highlight only the new chevron while the old flyout awaits dismissal " +
                    $"(previous: {oldPaint.Action:X8}/{oldPaint.Chevron:X8}, next: {newPaint.Action:X8}/{newPaint.Chevron:X8}, About: {hover:X8}).");
            previous.IsSubmenuOpen = false;
            previous.ClearValue(highlighted);
            nextChevron.ClearValue(mouseOver);
            next.ClearValue(highlighted);
        }
        Console.WriteLine("PASS both picker actions and chevrons paint independent Fluent hover backgrounds");
    }

    private static void CheckFileMenuOrder(MainWindow window)
    {
        var menu = (MenuItem)window.FindName("FileMenu");
        var view = (MenuItem)window.FindName("ViewMenu");
        if (ItemsControl.ItemsControlFromItemContainer(menu) is not Menu titleMenu ||
            !titleMenu.Items.Cast<object>().SequenceEqual(new object[] { menu, view }))
            throw new InvalidOperationException("Expected only File and View in the title-bar menu.");
        if (view.Items.OfType<MenuItem>().SingleOrDefault(item => AutomationProperties.GetAutomationId(item) == "CodeMenu")
                is not MenuItem code ||
            !new[] { "LoadCSharpProjectItem", "UnloadCSharpProjectItem", "GoToCSharpDefinitionItem",
                     "FindCSharpReferencesItem", "ShowCSharpInfoItem", "ShowCSharpDiagnosticsItem",
                     "GoToPowerShellDefinitionItem", "GoToRustDefinitionItem" }.All(name => code.Items.Contains(window.FindName(name))))
            throw new InvalidOperationException("Expected the existing code commands under View > Code.");
        Console.WriteLine("PASS File and View are the only top-level menus; code commands remain under View");
        var commands = menu.Items.OfType<MenuItem>().Take(3).ToArray();
        if (commands.Length != 3 || !Equals(commands[0].Header, "_New File") ||
            AutomationProperties.GetAutomationId(commands[1]) != "OpenFileItem" ||
            commands[1].Command != MainWindow.OpenFileCommand || commands[1].InputGestureText != "Ctrl+O" ||
            AutomationProperties.GetAutomationId(commands[2]) != "OpenFolderItem" ||
            commands[2].Command != MainWindow.OpenFolderCommand || commands[2].InputGestureText != "Ctrl+Shift+O")
            throw new InvalidOperationException("File should list New File above both existing Open commands.");
        var tabs = (TabControl)window.FindName("DocumentTabs");
        var count = tabs.Items.Count;
        ((IInvokeProvider)new MenuItemAutomationPeer(commands[0]).GetPattern(PatternInterface.Invoke)!).Invoke();
        WaitFor(window, () => tabs.Items.Count == count + 1);
        if (tabs.SelectedItem is not TabItem { Tag: null, Header: "Untitled-1", Content: FileDocumentView { Document.Text: "", IsDirty: false } draft } ||
            draft.Viewport.ReplaceText is null)
            throw new InvalidOperationException("New File must select a blank, editable document without a file path.");
        if (!ApplicationCommands.Save.CanExecute(null, window))
            throw new InvalidOperationException("An untitled document should be savable even when still empty.");
        CloseTab(window, (TabItem)tabs.SelectedItem);
        Console.WriteLine("PASS File > New File opens a blank editor above the existing Open commands");
    }

    private static void CheckNewFileTabBar(MainWindow window)
    {
        var tabs = (TabControl)window.FindName("DocumentTabs");
        WaitFor(window, () => tabs.ActualWidth > 0);
        if (tabs.Template.FindName("EmptyTabBarSpace", tabs) is not Border { ContextMenu: { } menu } space ||
            menu.Items.OfType<MenuItem>().SingleOrDefault() is not MenuItem { Header: "_New File" } newFile)
            throw new InvalidOperationException("The empty document tab bar needs its own New File context menu.");
        CheckHitTarget();
        menu.PlacementTarget = space;
        ((IInvokeProvider)new MenuItemAutomationPeer(newFile).GetPattern(PatternInterface.Invoke)!).Invoke();
        WaitFor(window, () => tabs.SelectedItem is TabItem { Tag: null, Content: FileDocumentView { Document.Text: "" } });
        var first = (TabItem)tabs.SelectedItem;
        CheckHitTarget();

        var single = Press(space, 1);
        Press(first, 2);
        if (single.Handled || tabs.Items.Count != 1)
            throw new InvalidOperationException("A single click on the strip or a double-click on a tab must not open a document.");
        var doubleClick = Press(space, 2);
        if (!doubleClick.Handled || tabs.Items.Count != 2 || tabs.SelectedItem is not TabItem { Tag: null,
                Content: FileDocumentView { Document.Text: "", IsDirty: false } } second ||
            ReferenceEquals(second, first) || Equals(first.Header, second.Header))
            throw new InvalidOperationException("Double-clicking blank strip space must select a distinct new document.");
        CloseTab(window, second);
        CloseTab(window, first);
        WaitFor(window, () => tabs.Items.IsEmpty);
        CheckHitTarget();
        Console.WriteLine("PASS empty tab strip hit-testing, New File context menu, and double-click routing");

        void CheckHitTarget()
        {
            var shell = (UIElement)window.Content;
            var point = space.TranslatePoint(new Point(space.ActualWidth / 2, space.ActualHeight / 2), shell);
            var hit = VisualTreeHelper.HitTest(shell, point)?.VisualHit;
            if (space.ActualWidth <= 0 || space.ActualHeight <= 0 || hit != space)
                throw new InvalidOperationException($"The blank strip must be hit-testable with or without tabs; size {space.RenderSize}, hit {hit} at {point}.");
        }

        static MouseButtonEventArgs Press(UIElement target, int count)
        {
            var press = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = UIElement.MouseLeftButtonDownEvent };
            typeof(MouseButtonEventArgs).GetProperty(nameof(MouseButtonEventArgs.ClickCount))!.SetValue(press, count);
            target.RaiseEvent(press);
            return press;
        }
    }

    private static void CheckSaveUntitled(MainWindow window, string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "save-untitled")).FullName;
        var existing = Path.Combine(folder, "existing.txt");
        var destination = Path.Combine(folder, "saved.txt");
        File.WriteAllText(existing, "keep me");
        MainWindow.NewFileCommand.Execute(null, window);
        var tabs = (TabControl)window.FindName("DocumentTabs");
        var tab = (TabItem)tabs.SelectedItem;
        var view = (FileDocumentView)tab.Content;
        var name = (string)tab.Header;
        const string text = "draft 🌱\r\n";
        string? selectedPath = null;
        window.PickNewFilePathForTests = proposedName => proposedName == name ? selectedPath :
            throw new InvalidOperationException("The picker should suggest the untitled tab’s current name.");
        try
        {
            if (view.Viewport.ReplaceText?.Invoke(0, 0, text) != true || !view.IsDirty)
                throw new InvalidOperationException("Typing in an untitled editor must mark the draft dirty.");
            window.ConfirmUnsavedForTests = title => title == name ? MessageBoxResult.Yes : MessageBoxResult.Cancel;
            CloseTab(window, tab);
            WaitFor(window, () => view.PendingSave is null && ApplicationCommands.Save.CanExecute(null, window));
            if (!tabs.Items.Contains(tab) || !view.IsDirty || view.Document?.Text != text || tab.Tag is not null)
                throw new InvalidOperationException("Canceling the first save during close must preserve the untitled draft.");

            selectedPath = existing;
            Save();
            if (!view.IsDirty || tab.Tag is not null || File.ReadAllText(existing) != "keep me" ||
                !Directory.GetFiles(folder).SequenceEqual([existing]))
                throw new InvalidOperationException("A first save must not replace an existing file or leave a temporary file.");

            selectedPath = destination;
            Save();
            if (view.IsDirty || !Equals(tab.Tag, destination) || !Equals(tab.Header, "saved.txt") ||
                File.ReadAllText(destination) != text || view.Document?.HasSameFileIdentity(Builder.Core.TextDocument.Open(destination)) != true)
                throw new InvalidOperationException("The first save must turn the same tab into a clean file-backed document.");
            _ = window.OpenStartupPath(destination);
            if (tabs.Items.Count != 1 || tabs.SelectedItem != tab)
                throw new InvalidOperationException("Reopening the saved path must reuse its tab.");
            if (view.Viewport.ReplaceText?.Invoke(0, 5, "saved again") != true)
                throw new InvalidOperationException("The saved tab must still accept edits.");
            Save();
            if (view.IsDirty || File.ReadAllText(destination) != "saved again 🌱\r\n")
                throw new InvalidOperationException("Subsequent saves must use the normal file-backed save path.");
            Console.WriteLine("PASS untitled draft survives canceled and conflicting saves, then saves in place and supports subsequent edits");
        }
        finally
        {
            window.PickNewFilePathForTests = null;
            window.ConfirmUnsavedForTests = _ => MessageBoxResult.No;
            if (tabs.Items.Contains(tab)) CloseTab(window, tab);
            window.ConfirmUnsavedForTests = null;
        }

        void Save()
        {
            ApplicationCommands.Save.Execute(null, window);
            WaitFor(window, () => view.PendingSave is null);
        }
    }

    private static void CheckExtensions(MainWindow window, TabControl tabs, TabItem firstTab, TabItem secondTab)
    {
        if (window.FindName("ViewMenu") is not MenuItem viewMenu ||
            window.FindName("ExtensionsItem") is not MenuItem item || !viewMenu.Items.Contains(item))
            throw new InvalidOperationException("Expected Extensions under the top-level View menu.");

        var explorer = (TreeView)window.FindName("Explorer");

        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
        if (tabs.SelectedItem is not TabItem { Header: "Extensions" } extensions || tabs.Items.Count != 3 ||
            explorer.Visibility != Visibility.Visible)
            throw new InvalidOperationException("Extensions should open as a tab alongside the files and keep Explorer visible.");

        if (window.FindName("JsonExtensionMode") is not ComboBox { SelectedIndex: 1 } toggle)
            throw new InvalidOperationException("Expected the JSON mode dropdown to preserve folder approvals by default.");
        if (new ComboBoxAutomationPeer(toggle).GetName() != "JSON mode")
            throw new InvalidOperationException("The JSON mode must have an accessible name.");

        var page = (FrameworkElement)extensions.Content;
        var icon = (Image)window.FindName("JsonExtensionIcon");
        var name = (TextBlock)window.FindName("JsonExtensionName");
        var badge = (TextBlock)window.FindName("JsonExtensionBadge");
        foreach (var width in new[] { 1000, 600 })
        {
            WaitFor(window, () => toggle.ActualWidth > 0, width);
            double Left(FrameworkElement element) => element.TranslatePoint(new Point(), page).X;
            if (icon.Source is null || name.Text != "JSON" || badge.Text != "Built in" ||
                Left(icon) + icon.ActualWidth > Left(name) || Left(badge) + badge.ActualWidth > Left(toggle))
                throw new InvalidOperationException("Expected the Brace Pair icon, name, badge, and mode in that order.");
        }

        var iconSource = icon.Source;
        var originalNameLeft = name.TranslatePoint(new Point(), page).X;
        icon.SetCurrentValue(Image.SourceProperty, null);
        WaitFor(window, () => icon.Visibility == Visibility.Collapsed && name.TranslatePoint(new Point(), page).X < originalNameLeft, 600);
        icon.SetCurrentValue(Image.SourceProperty, iconSource);
        Console.WriteLine("PASS Extensions list layout, accessible mode dropdown, and collapsed artwork slot");

        CloseTab(window, extensions);
        if (tabs.Items.Count != 2 || tabs.SelectedItem != secondTab || !tabs.Items.Contains(firstTab))
            throw new InvalidOperationException("Closing the selected tab should fall back to its neighbor without closing files.");
        Console.WriteLine("PASS View → Extensions shares the document tabs and closes independently");
    }

    private static void CloseTab(MainWindow window, TabItem tab)
    {
        var close = FindVisual<Button>(tab);
        if (close is null || AutomationProperties.GetName(close) != $"Close {tab.Header}")
        {
            WaitFor(window, () => (close = FindVisual<Button>(tab)) is not null &&
                AutomationProperties.GetName(close) == $"Close {tab.Header}");
        }
        var label = ((DockPanel)VisualTreeHelper.GetParent(close!)).Children.OfType<TextBlock>().Single();
        if (close!.TranslatePoint(new Point(0, 0), tab).X < label.TranslatePoint(new Point(label.ActualWidth, 0), tab).X)
            throw new InvalidOperationException("The close button should be to the right of the tab title.");
        close.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, close));
    }

    private static string? VisibleText(TabControl tabs)
    {
        var viewport = FindVisual<TextViewport>(tabs);
        return viewport is null ? null :
            (UIElementAutomationPeer.CreatePeerForElement(viewport)?.GetPattern(PatternInterface.Value) as IValueProvider)?.Value;
    }

    private static IEnumerable<DependencyObject> Visuals(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (var descendant in Visuals(child)) yield return descendant;
        }
    }

    private static T? FindVisual<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if ((child as T ?? FindVisual<T>(child)) is { } found) return found;
        }
        return null;
    }

    private static void WaitFor(MainWindow window, Func<bool> condition, double width = 1000, int timeoutMs = 5000)
    {
        var layout = (FrameworkElement)window.Content;
        var size = new Size(width, 650);
        var end = Environment.TickCount64 + timeoutMs;
        do
        {
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            layout.Measure(size);
            layout.Arrange(new Rect(size));
            layout.UpdateLayout();
            if (condition()) return;
            Thread.Sleep(10);
        } while (Environment.TickCount64 < end);
        throw new InvalidOperationException("Timed out waiting for the document tab layout or file content.");
    }
}
