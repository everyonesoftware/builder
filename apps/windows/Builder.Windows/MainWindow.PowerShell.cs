using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Builder.Windows.Extensions;

namespace Builder.Windows;

public partial class MainWindow
{
    private string powerShellDisabledFile = "";
    private bool powerShellEnabled;

    private void InitializePowerShell(string settingsDirectory)
    {
        powerShellDisabledFile = Path.Combine(settingsDirectory, "powershell-extension.disabled");
        powerShellEnabled = !File.Exists(powerShellDisabledFile);
        PowerShellExtensionEnabled.IsChecked = powerShellEnabled;
        PowerShellExtensionEnabled.Checked += ChangePowerShellExtension;
        PowerShellExtensionEnabled.Unchecked += ChangePowerShellExtension;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.F12 || Keyboard.Modifiers != ModifierKeys.None || SelectedPowerShellView() is null) return;
            e.Handled = true;
            if (!e.IsRepeat) JumpToPowerShellDefinition();
        };
    }

    private FileDocumentView? SelectedPowerShellView() => powerShellEnabled &&
        DocumentTabs.SelectedItem is TabItem { Tag: string path, Content: FileDocumentView { Document: not null } view } &&
        PowerShellAnalysis.Supports(path) && WorkspaceAllows(WorkspaceLanguage.PowerShell, path) ? view : null;

    private void RefreshPowerShellCommands() => GoToPowerShellDefinitionItem.IsEnabled = SelectedPowerShellView() is not null;

    private void GoToPowerShellDefinition(object sender, RoutedEventArgs e) => JumpToPowerShellDefinition();

    private void JumpToPowerShellDefinition()
    {
        if (SelectedPowerShellView() is not { } view || view.PowerShellDefinitions is not { } definitions) return;
        var offset = view.Viewport.CaretOffset;
        foreach (var definition in definitions)
        {
            if (offset < definition.Start) return;
            if (offset >= definition.Start + definition.Length) continue;
            view.Viewport.PlaceCaret(definition.Destination);
            view.Viewport.Focus();
            return;
        }
    }

    private void ChangePowerShellExtension(object sender, RoutedEventArgs e)
    {
        var enable = PowerShellExtensionEnabled.IsChecked == true;
        if (enable == powerShellEnabled) return;
        try { StoreExtensionSetting(powerShellDisabledFile, enable); }
        catch (Exception error) when (IsFileError(error))
        {
            PowerShellExtensionEnabled.IsChecked = powerShellEnabled;
            ExtensionSettingsError.Text = "Couldn’t save the PowerShell extension setting.";
            return;
        }
        powerShellEnabled = enable;
        RefreshPowerShellCommands();
        ExtensionSettingsError.Text = "";
        foreach (var (path, tab) in fileTabs)
        {
            if (!PowerShellAnalysis.Supports(path) || tab.Content is not FileDocumentView view) continue;
            if (enable) AnalyzePowerShell(path, tab, view);
            else
            {
                CancelAnalysis(tab);
                view.ShowPowerShell(null);
            }
        }
    }

    private async void AnalyzePowerShell(string path, TabItem tab, FileDocumentView view)
    {
        if (!powerShellEnabled || !PowerShellAnalysis.Supports(path) || !WorkspaceAllows(WorkspaceLanguage.PowerShell, path) || view.Document is not { } document || pendingAnalysis.ContainsKey(tab)) return;
        if (document.Text.Length > PowerShellAnalysis.MaxSourceLength)
        {
            view.ShowPowerShell(null, "This file exceeds the PowerShell syntax analysis limit.");
            return;
        }
        var request = new CancellationTokenSource();
        pendingAnalysis.Add(tab, request);
        var cancellation = request.Token;
        try
        {
            var result = await PowerShellWorker.AnalyzeAsync(document.Text, cancellation);
            if (!cancellation.IsCancellationRequested)
                view.ShowPowerShell(result, result is null ? "PowerShell syntax analysis exceeded its budget." : null);
        }
        catch (Exception error) when (error is Win32Exception or IOException or JsonException or InvalidOperationException or OperationCanceledException)
        {
            if (!cancellation.IsCancellationRequested) view.ShowPowerShell(null, "PowerShell syntax analysis unavailable.");
        }
        finally
        {
            if (pendingAnalysis.TryGetValue(tab, out var current) && ReferenceEquals(current, request))
            {
                pendingAnalysis.Remove(tab);
                request.Dispose();
            }
        }
    }
}
