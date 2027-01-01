using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Builder.Windows;

public partial class MainWindow
{
    private enum ExtensionMode { Disabled, FolderApproval, AlwaysEnabled }
    private static readonly string[] ExtensionModeLabels = ["Disabled", "Folder approval", "Always enabled"];
    private Dictionary<string, ExtensionMode> extensionModes = [];
    private Dictionary<string, ExtensionMode>? extensionModeUndo;
    private Dictionary<string, ComboBox> extensionModeControls = [];
    private string extensionModesFile = "";
    private string? extensionModesSnapshot;
    private bool syncingExtensionModes;
    internal Func<bool>? ConfirmAlwaysEnabledGo { get; set; }
    internal Func<bool>? ConfirmAlwaysEnabledProjectServer { get; set; }

    private static string ExtensionModeKey(string language) => language switch
    {
        WorkspaceLanguage.WebScript => "web-script",
        var id when id == projectLanguage => BuiltInExtensions.ProjectServer.ModeKey,
        WorkspaceLanguage.PowerShell => "powershell-editor-services",
        _ => BuiltInExtensions.SnapshotServers.FirstOrDefault(extension => extension.Id == language)
            ?.ModeKey ?? language.ToLowerInvariant()
    };

    private ExtensionMode ModeFor(string language) => extensionModes.GetValueOrDefault(language, ExtensionMode.FolderApproval);
    private bool ExtensionEnabled(string language) => ModeFor(language) != ExtensionMode.Disabled;

    private void InitializeExtensionModes(string settingsDirectory)
    {
        extensionModesFile = Path.Combine(settingsDirectory, "extension-modes.json");
        try
        {
            extensionModesSnapshot = ReadExtensionModesSnapshot();
            extensionModes = DecodeExtensionModes(extensionModesSnapshot);
        }
        catch (Exception error) when (IsFileError(error) || error is JsonException)
        {
            ExtensionSettingsError.Text = "Couldn’t read the extension modes. Using the previous extension defaults.";
            extensionModes = DecodeExtensionModes(null);
        }
        foreach (var entry in workspaceLanguages)
        {
            var control = (ComboBox)FindName($"{entry.Language}ExtensionMode");
            extensionModeControls.Add(entry.Language, control);
            HookModeControl(control, mode => ChangeExtensionMode(entry.Language, mode));
        }
        HookModeControl(ExtensionModeMaster, mode => ChangeExtensionMode(null, mode));
        SyncExtensionModeControls();
        AutomationProperties.SetItemStatus(ExtensionModeHelp, "Collapsed");
        ExtensionModeHelpPopup.CustomPopupPlacementCallback = (popup, target, _) =>
        [
            new(new Point(target.Width - popup.Width, target.Height + 5), PopupPrimaryAxis.Horizontal),
            new(new Point(target.Width - popup.Width, -popup.Height - 5), PopupPrimaryAxis.Horizontal)
        ];

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || !ExtensionModeHelpPopup.IsOpen) return;
            ExtensionModeHelpPopup.IsOpen = false;
            ExtensionModeHelp.Focus();
            e.Handled = true;
        };
        PreviewMouseDown += (_, e) =>
        {
            if (ExtensionModeHelpPopup.IsOpen && !IsWithin(e.OriginalSource as DependencyObject, ExtensionModeHelp) && !ExtensionModeHelpCard.IsMouseOver)
                ExtensionModeHelpPopup.IsOpen = false;
        };
        Deactivated += (_, _) => ExtensionModeHelpPopup.IsOpen = false;
        LocationChanged += (_, _) => ExtensionModeHelpPopup.IsOpen = false;
        SizeChanged += (_, _) => ExtensionModeHelpPopup.IsOpen = false;
        ExtensionsScroll.ScrollChanged += (_, e) =>
        {
            if (e.VerticalChange != 0) ExtensionModeHelpPopup.IsOpen = false;
        };
        ExtensionsPage.Unloaded += (_, _) => ExtensionModeHelpPopup.IsOpen = false;
    }

    private string? ReadExtensionModesSnapshot()
    {
        try { return File.ReadAllText(extensionModesFile); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private Dictionary<string, ExtensionMode> DecodeExtensionModes(string? snapshot)
    {
        var saved = snapshot is null ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(snapshot);
        return workspaceLanguages.ToDictionary(entry => entry.Language, entry => ReadMode(saved, entry.Language));
    }

    private ExtensionMode ReadMode(Dictionary<string, string>? saved, string language)
    {
        var oldKey = language == WorkspaceLanguage.WebScript ? "web-script" : language.ToString().ToLowerInvariant();
        var value = saved?.GetValueOrDefault(ExtensionModeKey(language));
        if ((language == projectLanguage || language == WorkspaceLanguage.PowerShell) && value is null && saved?.GetValueOrDefault(oldKey) == "Disabled")
            value = "Disabled";
        return value switch
        {
            "Disabled" => ExtensionMode.Disabled,
            "Folder approval" => ExtensionMode.FolderApproval,
            "Always enabled" => ExtensionMode.AlwaysEnabled,
            _ => File.Exists(Path.Combine(Path.GetDirectoryName(extensionModesFile)!, $"{oldKey}-extension.disabled"))
                ? ExtensionMode.Disabled : ExtensionMode.FolderApproval
        };
    }

    private ExtensionMode? DurableProjectServerMode() => DurableExtensionMode(projectLanguage);

    private ExtensionMode? DurableExtensionMode(string language)
    {
        try
        {
            var snapshot = ReadExtensionModesSnapshot();
            return ReadMode(snapshot is null ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(snapshot), language);
        }
        catch (Exception error) when (IsFileError(error) || error is JsonException) { return null; }
    }

    private FileStream LockExtensionModeStore()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(extensionModesFile)!);
        return new(extensionModesFile + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private void RefreshExternalExtensionModes(bool onlyProjectServer = false)
    {
        Dictionary<string, ExtensionMode> next;
        string? snapshot;
        try
        {
            snapshot = ReadExtensionModesSnapshot();
            next = DecodeExtensionModes(snapshot);
        }
        catch (Exception error) when (IsFileError(error) || error is JsonException) { return; }
        if (onlyProjectServer)
        {
            var projectExtension = next[projectLanguage];
            if (ModeFor(projectLanguage) == projectExtension) return;
            // Its authorization is shared live. Other extension controls retain their
            // window state until a stale write is rejected and the full file reloaded.
            next = new(extensionModes) { [projectLanguage] = projectExtension };
            snapshot = extensionModesSnapshot;
        }
        var changed = PublishExtensionModes(next, snapshot, bulk: false);
        ApplyExtensionModeChanges(changed);
    }

    private static bool IsWithin(DependencyObject? node, DependencyObject ancestor)
    {
        for (; node is not null; node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
            if (node == ancestor) return true;
        return false;
    }

    private void HookModeControl(ComboBox control, Action<ExtensionMode> commit)
    {
        control.ItemsSource = ExtensionModeLabels;
        control.SelectionChanged += (_, _) => { if (!control.IsDropDownOpen) Apply(); };
        control.DropDownClosed += (_, _) => Apply();
        void Apply()
        {
            if (!syncingExtensionModes && control.SelectedIndex >= 0) commit((ExtensionMode)control.SelectedIndex);
        }
    }

    private void SyncExtensionModeControls()
    {
        syncingExtensionModes = true;
        try
        {
            foreach (var (language, control) in extensionModeControls) control.SelectedIndex = (int)ModeFor(language);
            var counts = ExtensionModeLabels.Select((_, index) => extensionModes.Values.Count(mode => (int)mode == index)).ToArray();
            var common = Array.IndexOf(counts, extensionModes.Count);
            ExtensionModeMaster.SelectedIndex = common;
            ExtensionModeMixed.Visibility = common < 0 ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetItemStatus(ExtensionModeMaster, common < 0 ? "Mixed" : ExtensionModeLabels[common]);
            ExtensionModeSummary.Text = common < 0
                ? $"Mixed · {counts[0]} disabled · {counts[1]} with folder approval · {counts[2]} always"
                : $"All {extensionModes.Count} · {ExtensionModeLabels[common]}";
            AnnounceWorkspaceExtensionUpdate(ExtensionModeSummary);
            UndoExtensionModes.Visibility = extensionModeUndo is null ? Visibility.Collapsed : Visibility.Visible;
        }
        finally { syncingExtensionModes = false; }
    }

    private void ChangeExtensionMode(string? language, ExtensionMode mode)
    {
        var next = new Dictionary<string, ExtensionMode>(extensionModes);
        foreach (var key in extensionModes.Keys)
            if (language is null || language == key) next[key] = mode;
        SaveExtensionModes(next, bulk: language is null);
    }

    private void UndoExtensionModeChange(object sender, RoutedEventArgs e)
    {
        if (extensionModeUndo is { } previous && SaveExtensionModes(previous, bulk: false)) ExtensionModeMaster.Focus();
    }

    private bool SaveExtensionModes(Dictionary<string, ExtensionMode> next, bool bulk)
    {
        var changed = workspaceLanguages.Where(entry => ModeFor(entry.Language) != next[entry.Language]).ToArray();
        if (changed.Length == 0) return false;
        var expected = extensionModesSnapshot;
        var alwaysGo = ModeFor(WorkspaceLanguage.Go) != ExtensionMode.AlwaysEnabled && next[WorkspaceLanguage.Go] == ExtensionMode.AlwaysEnabled;
        var alwaysProject = ModeFor(projectLanguage) != ExtensionMode.AlwaysEnabled && next[projectLanguage] == ExtensionMode.AlwaysEnabled;
        var alwaysPowerShell = ModeFor(WorkspaceLanguage.PowerShell) != ExtensionMode.AlwaysEnabled && next[WorkspaceLanguage.PowerShell] == ExtensionMode.AlwaysEnabled;
        var alwaysSnapshot = snapshotLanguages.Where(language =>
            ModeFor(language.Id) != ExtensionMode.AlwaysEnabled &&
            next[language.Id] == ExtensionMode.AlwaysEnabled).ToArray();
        if (alwaysGo || alwaysProject || alwaysPowerShell || alwaysSnapshot.Length > 0)
        {
            SyncExtensionModeControls();
            var names = string.Join(", ", new[] { alwaysGo ? "Go" : null, alwaysProject ? projectExtension.Name : null, alwaysPowerShell ? "PowerShell" : null }
                .OfType<string>().Concat(alwaysSnapshot.Select(language => language.Name)));
            var consequences = (alwaysGo ? "Go runs your Go toolchain. Standalone Go files still require separate approval.\n\n" : "") +
                (alwaysProject ? $"{projectExtension.TrustHint}\n\n" : "") +
                (alwaysPowerShell ? $"{WorkspacePowerShellTrustHint} Standalone files still require separate approval.\n\n" : "") +
                string.Concat(alwaysSnapshot.Select(language => $"{language.Extension.TrustHint} " +
                    $"Standalone {language.Name} files still require separate approval.\n\n"));
            var confirm = alwaysGo ? ConfirmAlwaysEnabledGo : alwaysProject ? ConfirmAlwaysEnabledProjectServer : alwaysPowerShell ? ConfirmAlwaysEnabledPowerShell : ConfirmAlwaysEnabledSnapshotServer;
            if (!(confirm?.Invoke() ?? MessageBox.Show(this,
                $"Always enable {names} for opened folders?\n\n{consequences}Builder will use installed tools in matching folders without asking for folder approval. Choose Always enabled only if you trust the folders you open.",
                $"Always enable {names}", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)) return false;
        }
        var temporary = extensionModesFile + $".{Guid.NewGuid():N}.tmp";
        var stale = false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(extensionModesFile)!);
            var payload = JsonSerializer.Serialize(next.ToDictionary(pair =>
                ExtensionModeKey(pair.Key), pair => ExtensionModeLabels[(int)pair.Value]));
            File.WriteAllText(temporary, payload);
            // The worker holds this same lock from its final policy check through process creation.
            // Do not wait for a server to stop while holding it (startup also holds the server lock).
            lock (goLaunchPolicyLock)
            {
                using var transaction = LockExtensionModeStore();
                stale = expected != extensionModesSnapshot || expected != ReadExtensionModesSnapshot() ||
                    DurableProjectServerMode() is { } durable && durable != ModeFor(projectLanguage);
                if (!stale)
                {
                    File.Move(temporary, extensionModesFile, overwrite: true);
                    changed = PublishExtensionModes(next, payload, bulk);
                }
            }
        }
        catch (Exception error) when (IsFileError(error))
        {
            ExtensionSettingsError.Text = "Couldn’t save the extension modes.";
            AnnounceWorkspaceExtensionUpdate(ExtensionSettingsError);
            SyncExtensionModeControls();
            return false;
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (IsFileError(error)) { }
        }

        if (stale)
        {
            RefreshExternalExtensionModes();
            SyncExtensionModeControls();
            ExtensionSettingsError.Text = "Extension modes changed in another window. Review the current settings and try again.";
            AnnounceWorkspaceExtensionUpdate(ExtensionSettingsError);
            return false;
        }
        ExtensionSettingsError.Text = "";
        ApplyExtensionModeChanges(changed);
        return true;
    }

    private WorkspaceLanguageInfo[] PublishExtensionModes(Dictionary<string, ExtensionMode> next, string? snapshot, bool bulk)
    {
        lock (goLaunchPolicyLock)
        {
            var changed = workspaceLanguages.Where(entry => ModeFor(entry.Language) != next[entry.Language]).ToArray();
            if (ModeFor(WorkspaceLanguage.Go) != next[WorkspaceLanguage.Go]) workspaceGoApproval = null;
            if (ModeFor(projectLanguage) != next[projectLanguage]) projectServerGrant = null;
            extensionModeUndo = bulk ? extensionModes : null;
            extensionModes = next;
            extensionModesSnapshot = snapshot;
            return changed;
        }
    }

    private void ApplyExtensionModeChanges(WorkspaceLanguageInfo[] changed)
    {
        SyncExtensionModeControls();
        CloseWorkspaceExtensionPopup();
        foreach (var entry in changed)
        {
            if (entry.Language == WorkspaceLanguage.Go) ApplyGoMode();
            else
            {
                if (!ExtensionEnabled(entry.Language) &&
                    BuiltInExtensions.Documents.FirstOrDefault(extension => extension.Id == entry.Language) is { } stopped)
                    StopAnalyzer(stopped);
                if (entry.Language == projectLanguage)
                {
                    ResetProjectFolder();
                    RestoreProjectFolder(useInventory: true);
                }
                if (entry.Language == WorkspaceLanguage.PowerShell)
                {
                    StopPowerShellServers(resetConsent: true);
                    RestorePowerShellFolder();
                }
                if (SnapshotLanguageNamed(entry.Language) is { } snapshot)
                {
                    StopSnapshotSessions(snapshot);
                    RestoreSnapshotFolder(snapshot);
                }
                RefreshWorkspaceExtensionDocuments(entry);
            }
        }
        RenderWorkspaceExtensions();
    }

    private void ToggleExtensionModeHelp(object sender, RoutedEventArgs e) => ExtensionModeHelpPopup.IsOpen = !ExtensionModeHelpPopup.IsOpen;

    private void ExtensionModeHelpOpened(object sender, EventArgs e)
    {
        AutomationProperties.SetItemStatus(ExtensionModeHelp, "Expanded");
        AnnounceWorkspaceExtensionUpdate(ExtensionModeDefinitions);
    }

    private void ExtensionModeHelpClosed(object sender, EventArgs e) => AutomationProperties.SetItemStatus(ExtensionModeHelp, "Collapsed");
}