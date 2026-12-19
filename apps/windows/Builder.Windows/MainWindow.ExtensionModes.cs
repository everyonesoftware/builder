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
    private Dictionary<WorkspaceLanguage, ExtensionMode> extensionModes = [];
    private Dictionary<WorkspaceLanguage, ExtensionMode>? extensionModeUndo;
    private Dictionary<WorkspaceLanguage, ComboBox> extensionModeControls = [];
    private string extensionModesFile = "";
    private bool syncingExtensionModes;
    internal Func<bool>? ConfirmAlwaysEnabledGo { get; set; }

    private ExtensionMode ModeFor(WorkspaceLanguage language) => extensionModes.GetValueOrDefault(language, ExtensionMode.FolderApproval);
    private bool ExtensionEnabled(WorkspaceLanguage language) => ModeFor(language) != ExtensionMode.Disabled;

    private void InitializeExtensionModes(string settingsDirectory)
    {
        extensionModesFile = Path.Combine(settingsDirectory, "extension-modes.json");
        Dictionary<string, string>? saved = null;
        try
        {
            if (File.Exists(extensionModesFile))
                saved = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(extensionModesFile));
        }
        catch (Exception error) when (IsFileError(error) || error is JsonException)
        {
            ExtensionSettingsError.Text = "Couldn’t read the extension modes. Using the previous extension defaults.";
        }
        foreach (var entry in workspaceLanguages)
        {
            var id = entry.Language == WorkspaceLanguage.WebScript ? "web-script" : entry.Language.ToString().ToLowerInvariant();
            var legacy = File.Exists(Path.Combine(settingsDirectory, $"{id}-extension.disabled"))
                ? ExtensionMode.Disabled : ExtensionMode.FolderApproval;
            extensionModes.Add(entry.Language, saved?.GetValueOrDefault(id) switch
            {
                "Disabled" => ExtensionMode.Disabled,
                "Folder approval" => ExtensionMode.FolderApproval,
                "Always enabled" => ExtensionMode.AlwaysEnabled,
                _ => legacy
            });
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

    private void ChangeExtensionMode(WorkspaceLanguage? language, ExtensionMode mode)
    {
        var next = new Dictionary<WorkspaceLanguage, ExtensionMode>(extensionModes);
        foreach (var key in extensionModes.Keys)
            if (language is null || language == key) next[key] = mode;
        SaveExtensionModes(next, bulk: language is null);
    }

    private void UndoExtensionModeChange(object sender, RoutedEventArgs e)
    {
        if (extensionModeUndo is { } previous && SaveExtensionModes(previous, bulk: false)) ExtensionModeMaster.Focus();
    }

    private bool SaveExtensionModes(Dictionary<WorkspaceLanguage, ExtensionMode> next, bool bulk)
    {
        var changed = workspaceLanguages.Where(entry => ModeFor(entry.Language) != next[entry.Language]).ToArray();
        if (changed.Length == 0) return false;
        if (ModeFor(WorkspaceLanguage.Go) != ExtensionMode.AlwaysEnabled && next[WorkspaceLanguage.Go] == ExtensionMode.AlwaysEnabled)
        {
            SyncExtensionModeControls();
            if (!(ConfirmAlwaysEnabledGo?.Invoke() ?? MessageBox.Show(this,
                "Always enable Go for opened folders?\n\nGo runs your Go toolchain. Builder will use installed Go tools in matching folders without asking for folder approval. Choose Always enabled only if you trust the folders you open. Standalone files still require separate approval.",
                "Always enable Go", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)) return false;
        }
        var temporary = extensionModesFile + $".{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(extensionModesFile)!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(next.ToDictionary(pair =>
                pair.Key == WorkspaceLanguage.WebScript ? "web-script" : pair.Key.ToString().ToLowerInvariant(), pair => ExtensionModeLabels[(int)pair.Value])));
            // The worker holds this same lock from its final policy check through process creation.
            // Do not wait for a server to stop while holding it (startup also holds the server lock).
            lock (goLaunchPolicyLock)
            {
                File.Move(temporary, extensionModesFile, overwrite: true);
                if (ModeFor(WorkspaceLanguage.Go) != next[WorkspaceLanguage.Go]) workspaceGoApproval = null;
                extensionModeUndo = bulk ? extensionModes : null;
                extensionModes = next;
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

        ExtensionSettingsError.Text = "";
        SyncExtensionModeControls();
        CloseWorkspaceExtensionPopup();
        foreach (var entry in changed)
        {
            if (entry.Language == WorkspaceLanguage.Go) ApplyGoMode();
            else
            {
                if (entry.Language == WorkspaceLanguage.Json && !jsonEnabled) StopJsonWorker();
                if (entry.Language == WorkspaceLanguage.CSharp && !csharpEnabled)
                {
                    ReleaseCSharpProject();
                    ShowCSharpResult("C# Project", "C#/.NET is disabled.", []);
                }
                RefreshWorkspaceExtensionDocuments(entry);
            }
        }
        RenderWorkspaceExtensions();
        return true;
    }

    private void ToggleExtensionModeHelp(object sender, RoutedEventArgs e) => ExtensionModeHelpPopup.IsOpen = !ExtensionModeHelpPopup.IsOpen;

    private void ExtensionModeHelpOpened(object sender, EventArgs e)
    {
        AutomationProperties.SetItemStatus(ExtensionModeHelp, "Expanded");
        AnnounceWorkspaceExtensionUpdate(ExtensionModeDefinitions);
    }

    private void ExtensionModeHelpClosed(object sender, EventArgs e) => AutomationProperties.SetItemStatus(ExtensionModeHelp, "Collapsed");
}
