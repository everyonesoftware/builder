using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Builder.Extensions.Rust;
using Builder.Windows;
using Builder.Windows.Extensions;

internal static partial class DocumentViews
{
    internal static void CheckRustExtension(string root, bool live = false)
    {
        var settings = Path.Combine(root, "rust-extension-settings");
        if (live)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            Task.Run(() => RustToolchain.InstallAsync(settings, timeout.Token)).GetAwaiter().GetResult();
        }
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            try
            {
                var window = new MainWindow(settings);
                try { CheckRustRegistration(window, root, live); }
                finally { window.Close(); }
            }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }

    private static void CheckRustRegistration(MainWindow window, string root, bool live)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "Rust extension fixture")).FullName;
        var sourceDirectory = Directory.CreateDirectory(Path.Combine(folder, "src")).FullName;
        File.WriteAllText(Path.Combine(folder, "Cargo.toml"), "[workspace]\n[package]\nname = \"builder-rust-fixture\"\nversion = \"0.1.0\"\nedition = \"2024\"\n");
        const string source = "pub fn trail_distance() -> u32 { 42 }\n";
        var file = Path.Combine(sourceDirectory, "lib.rs");
        File.WriteAllText(file, source);
        var opening = window.OpenStartupPath(folder);
        WaitFor(window, () => opening.IsCompleted);
        opening.GetAwaiter().GetResult();
        WaitForWorkspaceExtensionScan(window);
        if (window.FindName("RustExtensionMode") is not ComboBox { SelectedIndex: 1 })
            throw new InvalidOperationException("Rust must be registered in View → Extensions with folder approval as the default.");
        OpenWorkspaceExtensionFlyout(window);
        var approval = WorkspaceExtensionSwitch(window, "Rust");
        if (approval.IsChecked != false)
            throw new InvalidOperationException("Detecting a Cargo folder must not grant Rust approval.");
        var tabs = (TabControl)window.FindName("DocumentTabs");
        if (live)
        {
            if (window.SnapshotServerFor(file) is not null || tabs.Items.Count != 0)
                throw new InvalidOperationException("Installing rust-analyzer must not start a folder session or open a tab.");
            ToggleProvider(approval).Toggle();
            WaitFor(window, () => window.SnapshotServerFor(file)?.ProcessId is not null, timeoutMs: 45_000);
            if (tabs.Items.Count != 0)
                throw new InvalidOperationException("Approving a Rust folder must start analysis without opening a source tab.");
            var server = window.SnapshotServerFor(file)!;
            ToggleProvider(approval).Toggle();
            WaitFor(window, () => window.SnapshotServerFor(file) is null && server.Completion.IsCompleted, timeoutMs: 15_000);
            Console.WriteLine("PASS real Rust workspace worker starts without tabs and exits on revocation");
        }
        _ = window.OpenStartupPath(file);
        WaitFor(window, () => VisibleText(tabs) == source);
        if (File.ReadAllText(file) != source)
            throw new InvalidOperationException("Opening an unapproved Rust file changed its disk contents.");
        Console.WriteLine("PASS Rust appears in Extensions, detects Cargo folders, and leaves unapproved source readable");
        CheckRustAncestorApproval(window, root);
        if (live)
        {
            CheckCaseSensitiveVerifiedSourcePaths(root);
            CheckRustFinalLaunchScope(window, root);
            CheckLiveStandaloneRust(window, root, tabs);
        }
    }

    private static void CheckCaseSensitiveVerifiedSourcePaths(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "Rust case-sensitive paths")).FullName;
        PowerShellLspChecks.EnableCaseSensitivity(folder);
        var first = Path.Combine(folder, "helper.rs");
        var second = Path.Combine(folder, "Helper.rs");
        File.WriteAllText(first, "fn first() {}\n");
        File.WriteAllText(second, "fn second() {}\n");
        var (firstPath, firstDocument) = VerifiedSourcePath.Read(first, default);
        var (secondPath, secondDocument) = VerifiedSourcePath.Read(second, default);
        if (firstPath != first || secondPath != second || firstDocument.HasSameFileIdentity(secondDocument) ||
            firstDocument.Text == secondDocument.Text)
            throw new InvalidOperationException("Rust overlay paths conflated distinct Windows files that differ only in casing.");
        Console.WriteLine("PASS Rust source paths preserve distinct files in a Windows case-sensitive directory");

        var saved = Path.Combine(root, "Rust replaced.rs");
        var alias = Path.Combine(root, "RUST replaced.rs");
        File.WriteAllText(saved, firstDocument.Text);
        var draft = Builder.Core.TextDocument.Open(alias);
        File.Move(saved, Path.Combine(root, "Rust original.rs"));
        File.WriteAllText(saved, draft.Text);
        if (VerifiedSourcePath.ResolveOverlay(alias, draft, default) is not null)
            throw new InvalidOperationException("A stale casing alias claimed the overlay for a replacement file with identical text.");
    }

    private static void CheckRustAncestorApproval(MainWindow window, string root)
    {
        var parent = Directory.CreateDirectory(Path.Combine(root, "Rust unapproved parent")).FullName;
        var folder = Directory.CreateDirectory(Path.Combine(parent, "member")).FullName;
        File.WriteAllText(Path.Combine(parent, "Cargo.toml"), "[workspace]\nmembers = [\"member\"]\n");
        File.WriteAllText(Path.Combine(folder, "Cargo.toml"), "[package]\nname = \"member\"\nversion = \"0.1.0\"\n");
        var opening = window.OpenStartupPath(folder);
        WaitFor(window, () => opening.IsCompleted);
        opening.GetAwaiter().GetResult();
        WaitForWorkspaceExtensionScan(window);
        OpenWorkspaceExtensionFlyout(window);
        ToggleProvider(WorkspaceExtensionSwitch(window, "Rust")).Toggle();
        var retry = (Button)window.FindName("RetryWorkspaceRust");
        WaitFor(window, () => retry.Visibility == Visibility.Visible);
        if (!Equals(retry.Content, "Retry Rust"))
            throw new InvalidOperationException("Approving a Cargo member must reject its unapproved parent before even checking Rust setup.");
        Console.WriteLine("PASS approving a Rust member does not approve the parent Cargo workspace");
    }

    private static void CheckRustFinalLaunchScope(MainWindow window, string root)
    {
        var parent = Directory.CreateDirectory(Path.Combine(root, "Rust queued workspace")).FullName;
        var folder = Directory.CreateDirectory(Path.Combine(parent, "project")).FullName;
        var source = Path.Combine(Directory.CreateDirectory(Path.Combine(folder, "src")).FullName, "lib.rs");
        const string text = "pub fn scope() { trails::distance(); }\n";
        File.WriteAllText(source, text);
        var dependency = Directory.CreateDirectory(Path.Combine(folder, "trails", "src")).FullName;
        var target = Path.Combine(dependency, "lib.rs");
        const string declaration = "pub fn distance() -> u32 { 42 }\n";
        File.WriteAllText(target, declaration);
        File.WriteAllText(Path.Combine(folder, "Cargo.toml"), "[workspace]\nmembers = ['trails']\n[package]\nname = 'scope'\nversion = '0.1.0'\nedition = '2021'\n[dependencies]\ntrails = { path = 'trails' }\n");
        File.WriteAllText(Path.Combine(dependency, "..", "Cargo.toml"), "[package]\nname = 'trails'\nversion = '0.1.0'\nedition = '2021'\n");
        var config = Directory.CreateDirectory(Path.Combine(parent, ".cargo")).FullName;
        var opening = window.OpenStartupPath(Path.Combine(parent, "PROJECT"));
        WaitFor(window, () => opening.IsCompleted);
        opening.GetAwaiter().GetResult();
        WaitForWorkspaceExtensionScan(window);
        OpenWorkspaceExtensionFlyout(window);
        var gateVisits = 0;
        window.AfterSnapshotWorkspaceLaunch = () =>
        {
            File.WriteAllText(Path.Combine(parent, "Cargo.toml"), "invalid manifest [");
            File.WriteAllText(Path.Combine(config, "config.toml"), "invalid config [");
            Interlocked.Increment(ref gateVisits);
        };
        try
        {
            ToggleProvider(WorkspaceExtensionSwitch(window, "Rust")).Toggle();
            WaitFor(window, () => Volatile.Read(ref gateVisits) == 1 && window.SnapshotServerFor(source)?.ProcessId is not null, timeoutMs: 45_000);
            var tabs = (TabControl)window.FindName("DocumentTabs");
            _ = window.OpenStartupPath(source);
            WaitFor(window, () => VisibleText(tabs) == text);
            var sourceTab = (TabItem)tabs.SelectedItem;
            var viewport = ((FileDocumentView)sourceTab.Content).Viewport;
            WaitFor(window, () => viewport.RequestHover is not null, timeoutMs: 30_000);
            viewport.PlaceCaret(text.IndexOf("distance", StringComparison.Ordinal));
            var definition = (MenuItem)window.FindName("GoToRustDefinitionItem");
            definition.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, definition));
            WaitFor(window, () => ((TabItem)tabs.SelectedItem).Tag is string path && path == target, timeoutMs: 15_000);
            var targetTab = (TabItem)tabs.SelectedItem;
            var targetView = (FileDocumentView)targetTab.Content;
            var targetViewport = targetView.Viewport;
            var declarationOffset = declaration.IndexOf("distance", StringComparison.Ordinal);
            if (targetViewport.CaretOffset != declarationOffset)
                throw new InvalidOperationException("Cross-crate definition did not place the caret in the previously closed file.");
            WaitFor(window, () => targetViewport.RequestHover is not null, timeoutMs: 15_000);

            const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
            var pendingDefinition = typeof(MainWindow).GetField("snapshotDefinition", privateInstance)!;
            var analysisRequests = (System.Collections.IDictionary)typeof(MainWindow).GetField("pendingAnalysis", privateInstance)!.GetValue(window)!;
            const string prefix = "/* move the declaration */ ";
            targetViewport.PlaceCaret(0);
            targetViewport.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice,
                new TextComposition(InputManager.Current, targetViewport, prefix)) { RoutedEvent = TextCompositionManager.TextInputEvent });
            try
            {
                if (targetView.Document?.Text != prefix + declaration)
                    throw new InvalidOperationException("The Rust target edit did not reach the live document.");
                // Hold the real unsaved edit in the editor without publishing the debounced overlay.
                typeof(MainWindow).GetMethod("CancelEditAnalysis", privateInstance)!.Invoke(window, [targetTab]);
                var before = targetViewport.CaretOffset;
                tabs.SelectedItem = sourceTab;
                PressF12();
                if (pendingDefinition.GetValue(window) is null)
                    throw new InvalidOperationException("The unpublished-target definition request did not start.");
                WaitFor(window, () => pendingDefinition.GetValue(window) is null, timeoutMs: 15_000);
                if (tabs.SelectedItem != sourceTab || targetViewport.CaretOffset != before)
                    throw new InvalidOperationException("Rust F12 applied stale coordinates to an unpublished destination edit.");

                typeof(MainWindow).GetMethod("AnalyzeSnapshot", privateInstance)!.Invoke(window, [target, targetTab, targetView]);
                WaitFor(window, () => targetViewport.RequestHover is not null, timeoutMs: 15_000);
                PressF12();
                WaitFor(window, () => tabs.SelectedItem == targetTab, timeoutMs: 15_000);
                if (targetViewport.CaretOffset != prefix.Length + declarationOffset || File.ReadAllText(target) != declaration)
                    throw new InvalidOperationException("Rust F12 did not land on the moved declaration in the stabilized unsaved buffer.");
            }
            finally { targetViewport.HandleEditingKey(Key.Z, ModifierKeys.Control); }
            Console.WriteLine("PASS native Rust F12 rejects an unpublished destination edit and lands after synchronization");

            CloseTab(window, targetTab);
            var alternateTarget = Path.Combine(folder, "TRAILS", "src", "LIB.rs");
            if (!Builder.Core.TextDocument.Open(alternateTarget).HasSameFileIdentity(Builder.Core.TextDocument.Open(target)))
                throw new InvalidOperationException("The Rust alias fixture must address the same Windows file.");
            _ = window.OpenStartupPath(alternateTarget);
            WaitFor(window, () => VisibleText(tabs) == declaration);
            var aliasTab = (TabItem)tabs.SelectedItem;
            var aliasViewport = ((FileDocumentView)aliasTab.Content).Viewport;
            if (!Equals(aliasTab.Tag, alternateTarget))
                throw new InvalidOperationException("The editor must retain the alternative spelling for this fixture.");
            WaitFor(window, () => aliasViewport.RequestHover is not null, timeoutMs: 15_000);
            var previousHover = aliasViewport.RequestHover;
            aliasViewport.PlaceCaret(0);
            aliasViewport.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice,
                new TextComposition(InputManager.Current, aliasViewport, prefix)) { RoutedEvent = TextCompositionManager.TextInputEvent });
            try
            {
                if (((FileDocumentView)aliasTab.Content).Document?.Text != prefix + declaration)
                    throw new InvalidOperationException("The alias fixture's edit did not reach the editor.");
                WaitFor(window, () => aliasViewport.RequestHover is { } hover && hover != previousHover, timeoutMs: 15_000);
                JumpToAlias();
                _ = window.OpenStartupPath(target);
                WaitFor(window, () => VisibleText(tabs) == declaration && tabs.SelectedItem != aliasTab);
                var duplicate = (TabItem)tabs.SelectedItem;
                WaitFor(window, () => !analysisRequests.Contains(duplicate), timeoutMs: 15_000);
                JumpToAlias(); // Opening the exact spelling must not replace the alias owner's overlay.
                CloseTab(window, duplicate);
                JumpToAlias(); // Closing a non-owning alias must not remove the owner's overlay.
            }
            finally { aliasViewport.HandleEditingKey(Key.Z, ModifierKeys.Control); }
            CloseTab(window, aliasTab);
            tabs.SelectedItem = sourceTab;
            PressF12();
            WaitFor(window, () => pendingDefinition.GetValue(window) is null, timeoutMs: 15_000);
            if (tabs.SelectedItem is not TabItem { Tag: string reopened, Content: FileDocumentView reopenedView } ||
                reopened != target || reopenedView.Viewport.CaretOffset != declarationOffset)
                throw new InvalidOperationException("Closing the alias owner did not retire its overlay and restore the disk definition.");
            Console.WriteLine("PASS native Rust F12 reuses the Windows casing-alias overlay at the unsaved declaration");

            void JumpToAlias()
            {
                tabs.SelectedItem = sourceTab;
                var tabCount = tabs.Items.Count;
                aliasViewport.PlaceCaret(0);
                PressF12();
                WaitFor(window, () => pendingDefinition.GetValue(window) is null, timeoutMs: 15_000);
                if (tabs.SelectedItem != aliasTab || tabs.Items.Count != tabCount ||
                    aliasViewport.CaretOffset != prefix.Length + declarationOffset || File.ReadAllText(target) != declaration)
                    throw new InvalidOperationException("Rust F12 did not reuse the verified casing-alias tab at its unsaved declaration.");
            }

            void PressF12()
            {
                using var inputSource = new HwndSource(new HwndSourceParameters("Rust definition key test"));
                var key = new KeyEventArgs(new PlainKeyboard(), inputSource, Environment.TickCount, Key.F12)
                    { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                window.RaiseEvent(key);
                if (!key.Handled) throw new InvalidOperationException("The Rust F12 shortcut was not handled.");
            }
        }
        finally { window.AfterSnapshotWorkspaceLaunch = null; }
        Console.WriteLine("PASS late parent Cargo files do not affect live Windows cross-crate navigation");
    }

    private sealed class PlainKeyboard() : KeyboardDevice(InputManager.Current)
    {
        protected override KeyStates GetKeyStatesFromSystem(Key key) => KeyStates.None;
    }

    private static void CheckLiveStandaloneRust(MainWindow window, string root, TabControl tabs)
    {
        var parent = Directory.CreateDirectory(Path.Combine(root, "Rust loose-file parent")).FullName;
        File.WriteAllText(Path.Combine(parent, "Cargo.toml"), "[workspace]\n");
        var folder = Directory.CreateDirectory(Path.Combine(parent, "loose")).FullName;
        var path = Path.Combine(folder, "Standalone.rs");
        const string source = "fn trail_distance() -> u32 { 42 }\nfn main() { let _ = trail_distance(); }\n";
        File.WriteAllText(path, source);
        var opening = window.OpenStartupPath(folder);
        WaitFor(window, () => opening.IsCompleted);
        opening.GetAwaiter().GetResult();
        WaitForWorkspaceExtensionScan(window);
        OpenWorkspaceExtensionFlyout(window);
        ToggleProvider(WorkspaceExtensionSwitch(window, "Rust")).Toggle();
        _ = window.OpenStartupPath(path);
        WaitFor(window, () => VisibleText(tabs) == source);
        var tab = (TabItem)tabs.SelectedItem;
        var view = (FileDocumentView)tab.Content;
        var viewport = view.Viewport;
        TextElement.SetForeground(viewport, Brushes.Black);
        var enable = (Button)view.FindName("ExtensionFileAction");
        WaitFor(window, () => Equals(enable.Content, "Enable Rust for this file…"));
        window.ConfirmStandaloneFile = () => false;
        enable.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, enable));
        if (window.SnapshotServerFor(path) is not null || !Equals(enable.Content, "Enable Rust for this file…"))
            throw new InvalidOperationException("Folder approval alone must not run rust-analyzer for an in-folder loose source.");
        window.ConfirmStandaloneFile = () => true;
        enable.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, enable));
        WaitFor(window, () => viewport.RequestHover is not null && (SystemParameters.HighContrast || PaintsColor(viewport)), timeoutMs: 30_000);
        var call = source.LastIndexOf("trail_distance", StringComparison.Ordinal);
        var hover = viewport.RequestHover!(call, default);
        WaitFor(window, () => hover.IsCompleted, timeoutMs: 15_000);
        if (hover.GetAwaiter().GetResult()?.Documentation.Description.Contains("u32", StringComparison.Ordinal) != true)
            throw new InvalidOperationException("Native Rust hover did not describe the declaration.");
        viewport.PlaceCaret(call);
        var definition = (MenuItem)window.FindName("GoToRustDefinitionItem");
        definition.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, definition));
        WaitFor(window, () => viewport.CaretOffset == source.IndexOf("trail_distance", StringComparison.Ordinal), timeoutMs: 15_000);
        viewport.PlaceCaret(source.IndexOf("42", StringComparison.Ordinal));
        for (var i = 0; i < 2; i++) viewport.HandleEditingKey(Key.Right, ModifierKeys.Shift);
        viewport.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice,
            new TextComposition(InputManager.Current, viewport, "let _ = ;")) { RoutedEvent = TextCompositionManager.TextInputEvent });
        try
        {
            WaitFor(window, () => view.IsDirty && Enumerable.Range(0, 24).Any(y => Enumerable.Range(0, 600).Any(x =>
                viewport.WarningAt(new Point(x, y)) is not null)), timeoutMs: 20_000);
            if (File.ReadAllText(path) != source) throw new InvalidOperationException("Native Rust diagnostics saved an unsaved edit.");
        }
        finally { viewport.HandleEditingKey(Key.Z, ModifierKeys.Control); }
        var server = window.SnapshotServerFor(path)!;
        CloseTab(window, tab);
        WaitFor(window, () => server.Completion.IsCompleted, timeoutMs: 15_000);
        Console.WriteLine("PASS native standalone Rust highlighting, hover, F12, unsaved diagnostics and cleanup");
    }
}
