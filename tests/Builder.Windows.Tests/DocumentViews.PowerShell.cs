using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Builder.Extensions.Files;
using Builder.Extensions.Lsp;
using Builder.Windows;
using Builder.Windows.Extensions;

internal static partial class DocumentViews
{
    private static bool AnalysisSettled(MainWindow window, TabItem tab) =>
        new[] { "pendingAnalysis", "pendingEditAnalysis" }.All(name =>
            !((System.Collections.IDictionary)typeof(MainWindow).GetField(name,
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic)!.GetValue(window)!).Contains(tab));

    private static void CheckPowerShellSetupReview(MainWindow window, string root, string settings)
    {
        Task.Run(() => PowerShellLspChecks.VerifyRejectedDownloadsAsync(root)).GetAwaiter().GetResult();
        var dialog = window.CreateSnapshotSetupDialog("PowerShell");
        try
        {
            if (dialog.FindName("Install") is not Button { Content: "Install" } ||
                Directory.Exists(Path.Combine(settings, "tools", "powershell")))
                throw new InvalidOperationException("Reviewing PowerShell setup must not install anything.");
        }
        finally { dialog.Close(); }
    }

    private static void CheckPowerShellPlainText(MainWindow window, string root)
    {
        const string source = "function Get-Trail { param($Name); $Name }\nGet-Trail -Name 'peak'\n";
        var path = Path.Combine(root, "plain.ps1");
        File.WriteAllText(path, source);
        var tabs = (TabControl)window.FindName("DocumentTabs");
        _ = window.OpenStartupPath(path);
        WaitFor(window, () => VisibleText(tabs) == source);
        var tab = (TabItem)tabs.SelectedItem;
        var view = (FileDocumentView)tab.Content;
        var action = (Button)view.FindName("ExtensionFileAction");
        WaitFor(window, () => action.Content is "Enable PowerShell for this file…");
        window.ConfirmStandaloneFile = () => true;
        action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, action));
        // Approval finds that the tools are missing and offers setup.
        WaitFor(window, () => action.Content is "Set up PowerShell…" && AnalysisSettled(window, tab));
        window.ConfirmStandaloneFile = null;
        var viewport = view.Viewport;
        TextElement.SetForeground(viewport, Brushes.Black);
        var call = source.LastIndexOf("Get-Trail", StringComparison.Ordinal);
        viewport.PlaceCaret(call);
        var definition = (MenuItem)window.FindName("GoToPowerShellDefinitionItem");
        definition.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, definition));
        if (viewport.CaretOffset != call || (!SystemParameters.HighContrast && PaintsColor(viewport)))
            throw new InvalidOperationException("PowerShell must be plain text without Microsoft tools; F12 must not use a fallback parser.");
        var mode = (ComboBox)window.FindName("PowerShellExtensionMode");
        mode.SelectedIndex = 0;
        if (action.Visibility != Visibility.Collapsed || VisibleText(tabs) != source || definition.IsEnabled)
            throw new InvalidOperationException("Disabled PowerShell must leave the file open as plain text with no extension actions.");
        mode.SelectedIndex = 1;
        CloseTab(window, tab);
        Console.WriteLine("PASS PowerShell opens as plain text before setup and when disabled");
    }

    private static void CheckLivePowerShell(string root)
    {
        var settings = Path.Combine(root, "installed-powershell");
        Task.Run(() => PowerShellLspChecks.InstallAndVerifyAsync(settings, root)).GetAwaiter().GetResult();
        var workspace = Directory.CreateDirectory(Path.Combine(root, "PowerShell editor fixture")).FullName;
        PowerShellLspChecks.EnableCaseSensitivity(workspace);
        var path = Path.Combine(workspace, "Trail.ps1");
        const string source = PowerShellLspChecks.Source;
        File.WriteAllText(path, source);
        var approval = Directory.CreateDirectory(Path.Combine(settings, "workspace-extension-approvals")).FullName;
        var identity = LocalFile.DirectoryIdentity(workspace)!.Value;
        File.WriteAllText(Path.Combine(approval, $"{identity.Volume:x16}-{identity.High:x16}-{identity.Low:x16}.PowerShell"), workspace);
        File.WriteAllText(Path.Combine(settings, "extension-modes.json"), "{\"powershell\":\"Always enabled\"}");
        var window = new MainWindow(settings);
        var alias = Path.Combine(workspace, "TRAIL.ps1");
        var sessions = new HashSet<ISnapshotLanguageServer>();
        FileDocumentView? edited = null;
        try
        {
            if (window.FindName("PowerShellExtensionMode") is not ComboBox { SelectedIndex: 1 })
                throw new InvalidOperationException("A legacy PowerShell Always preference must not grant PSES execution.");
            var tabs = (TabControl)window.FindName("DocumentTabs");
            _ = window.OpenStartupPath(path);
            WaitFor(window, () => VisibleText(tabs) == source);
            var view = (FileDocumentView)tabs.SelectedContent;
            var action = (Button)view.FindName("ExtensionFileAction");
            WaitFor(window, () => action.Content is "Enable PowerShell for this file…");
            TextElement.SetForeground(view.Viewport, Brushes.Black);
            if (!SystemParameters.HighContrast && PaintsColor(view.Viewport))
                throw new InvalidOperationException("Installed PowerShell must remain plain text before approval.");
            var declined = false;
            window.ConfirmStandaloneFile = () => { declined = true; return false; };
            action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            WaitFor(window, () => declined);
            if (window.SnapshotServerFor(path) is not null)
                throw new InvalidOperationException("Standalone decline must not launch PSES.");
            window.ConfirmStandaloneFile = () => true;
            action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            WaitFor(window, () => window.SnapshotServerFor(path)?.ProcessId is not null, timeoutMs: 40_000);
            var standalone = window.SnapshotServerFor(path)!;
            sessions.Add(standalone);

            _ = window.OpenStartupPath(workspace);
            WaitForWorkspaceExtensionScan(window);
            WaitFor(window, () => standalone.Completion.IsCompleted);
            var launcher = (Button)window.FindName("WorkspaceExtensionsLauncher");
            launcher.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, launcher));
            var toggle = WorkspaceExtensionSwitch(window, "PowerShell");
            if (toggle.IsChecked != false || window.SnapshotServerFor(path) is not null)
                throw new InvalidOperationException("Neither a legacy syntax-only grant nor standalone consent authorizes the workspace.");
            CloseTab(window, (TabItem)tabs.SelectedItem);
            ToggleProvider(toggle).Toggle();
            WaitFor(window, () => toggle.IsChecked == true);
            try { WaitFor(window, () => window.SnapshotServerFor(path)?.ProcessId is not null, timeoutMs: 40_000); }
            catch (InvalidOperationException error) { throw new InvalidOperationException("Approving a PowerShell folder must launch its server without a source tab.", error); }
            var warmed = window.SnapshotServerFor(path)!;
            sessions.Add(warmed);
            var reopenedWindow = new MainWindow(settings);
            ISnapshotLanguageServer? restored = null;
            try
            {
                _ = reopenedWindow.OpenStartupPath(workspace);
                WaitFor(reopenedWindow, () => (restored = reopenedWindow.SnapshotServerFor(path))?.ProcessId is not null, timeoutMs: 40_000);
                if (((TabControl)reopenedWindow.FindName("DocumentTabs")).Items.Count != 0)
                    throw new InvalidOperationException("Restoring folder approval must not open a source tab.");
            }
            finally
            {
                reopenedWindow.Close();
                restored?.Completion.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            }
            _ = window.OpenStartupPath(path);
            WaitFor(window, () => VisibleText(tabs) == source);
            view = (FileDocumentView)tabs.SelectedContent;
            var viewport = view.Viewport;
            TextElement.SetForeground(viewport, Brushes.Black);
            bool Rule() => Enumerable.Range(45, 225).Any(x => viewport.WarningAt(new Point(x, 2 * 22 + 12))?.Contains(PowerShellLspChecks.RuleText, StringComparison.Ordinal) == true);
            WaitFor(window, Rule, timeoutMs: 40_000);
            if (!SystemParameters.HighContrast && !PaintsColor(viewport))
                throw new InvalidOperationException("PSES semantic token colors did not paint.");
            var server = window.SnapshotServerFor(path) ?? throw new InvalidOperationException("Expected an approved PSES workspace server.");
            if (server != warmed) throw new InvalidOperationException("The first document must reuse the PowerShell folder worker.");
            sessions.Add(server);
            viewport.PlaceCaret(source.IndexOf("Get-Trail -Name", StringComparison.Ordinal));
            var definition = (MenuItem)window.FindName("GoToPowerShellDefinitionItem");
            definition.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, definition));
            WaitFor(window, () => viewport.CaretOffset == source.IndexOf("Get-Trail", StringComparison.Ordinal));
            viewport.PlaceCaret(source.Length);
            viewport.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice,
                new TextComposition(InputManager.Current, viewport, "Write-Output $unused")) { RoutedEvent = TextCompositionManager.TextInputEvent });
            edited = view;
            // Wait for the completed overlay, not the immediate stale-diagnostic clear.
            WaitFor(window, () => view.IsDirty && AnalysisSettled(window, (TabItem)tabs.SelectedItem) &&
                ReferenceEquals(window.SnapshotServerFor(path), server) && !Rule(), timeoutMs: 40_000);
            if (File.ReadAllText(path) != source) throw new InvalidOperationException("LSP analysis saved the draft.");
            viewport.HandleEditingKey(Key.Z, ModifierKeys.Control);
            WaitFor(window, Rule, timeoutMs: 40_000);
            var owner = (TabItem)tabs.SelectedItem;
            var padding = string.Concat(Enumerable.Repeat(new string(' ', 79) + "\n", 512 * 1024 / 80 + 1));
            if (viewport.ReplaceText?.Invoke(source.Length, 0, padding) != true)
                throw new InvalidOperationException("The oversized PowerShell edit must still fit the editor's input budget.");
            try
            {
                if (!view.IsDirty || definition.IsEnabled) throw new InvalidOperationException("F12 must immediately disable on an oversized edit.");
                definition.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, definition));
            }
            finally { viewport.ReplaceText!.Invoke(source.Length, padding.Length, ""); }
            WaitFor(window, Rule, timeoutMs: 40_000);
            server = window.SnapshotServerFor(path)!;
            sessions.Add(server);

            const string aliasText = "function Get-Peak {}\nGet-Peak\n";
            File.WriteAllText(alias, aliasText);
            _ = window.OpenStartupPath(alias);
            WaitFor(window, () => VisibleText(tabs) == aliasText);
            var other = (TabItem)tabs.SelectedItem;
            var otherView = (FileDocumentView)other.Content;
            var status = (TextBlock)otherView.FindName("LanguageStatus");
            if (ReferenceEquals(owner, other) || !tabs.Items.Contains(owner))
                throw new InvalidOperationException("Case-distinct PowerShell files must retain separate editor tabs.");
            WaitFor(window, () => status.Text.Contains("differs only by case", StringComparison.Ordinal));
            CloseTab(window, owner);
            WaitFor(window, () => AnalysisSettled(window, other) && status.Visibility == Visibility.Collapsed, timeoutMs: 40_000);
            otherView.Viewport.PlaceCaret(aliasText.LastIndexOf("Get-Peak", StringComparison.Ordinal));
            definition.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, definition));
            WaitFor(window, () => otherView.Viewport.CaretOffset == aliasText.IndexOf("Get-Peak", StringComparison.Ordinal));
            ToggleProvider(toggle).Toggle();
            WaitFor(window, () => toggle.IsChecked == false && server.Completion.IsCompleted);
            if (window.SnapshotServerFor(alias) is not null || definition.IsEnabled || VisibleText(tabs) != aliasText)
                throw new InvalidOperationException("Revocation must retire PSES without closing the remaining source tab.");
            var nestedRoot = Directory.CreateDirectory(Path.Combine(root, "Nested PowerShell workspace")).FullName;
            var nested = Directory.CreateDirectory(Path.Combine(nestedRoot, "scripts")).FullName;
            var nestedScript = Path.Combine(nested, "Trail.ps1");
            File.WriteAllText(nestedScript, source);
            var finishScan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var alwaysWindow = new MainWindow(settings) { ConfirmAlwaysEnabledSnapshotServer = () => true };
            try
            {
                alwaysWindow.AfterFirstWorkspaceExtensionMatch = (match, token) =>
                {
                    if (match == nestedScript) finishScan.Task.WaitAsync(token).GetAwaiter().GetResult();
                };
                ((ComboBox)alwaysWindow.FindName("PowerShellExtensionMode")).SelectedIndex = 2;
                _ = alwaysWindow.OpenStartupPath(nestedRoot);
                try { WaitFor(alwaysWindow, () => alwaysWindow.SnapshotServerFor(nestedScript)?.ProcessId is not null, timeoutMs: 40_000); }
                catch (InvalidOperationException error) { throw new InvalidOperationException("The first nested PowerShell match must start Always mode before inventory completes.", error); }
                sessions.Add(alwaysWindow.SnapshotServerFor(nestedScript)!);
            }
            finally
            {
                finishScan.TrySetResult();
                alwaysWindow.Close();
            }
            Console.WriteLine("PASS native PowerShell folder startup on approval, reopen and first nested match, worker reuse, consent migration, revocation, unsaved diagnostics, F12 and case-sensitive tabs");
        }
        finally
        {
            if (edited?.IsDirty == true) edited.Viewport.HandleEditingKey(Key.Z, ModifierKeys.Control);
            foreach (var candidate in new[] { path, alias })
                if (window.SnapshotServerFor(candidate) is { } running) sessions.Add(running);
            window.Close();
            Task.WhenAll(sessions.Select(session => session.Completion)).WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            // A window closed while its server was starting releases the folder on the UI thread.
            foreach (var folder in new[] { workspace, Path.Combine(root, "Nested PowerShell workspace") })
                WaitFor(window, () =>
                {
                    try
                    {
                        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
                        return true;
                    }
                    catch (IOException) { return false; }
                });
        }
    }
}
