using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;

namespace Builder.Windows;

public partial class MainWindow
{
    private sealed record WorkspaceSession(string? Folder, string[]? Files, string? ActiveFile);
    private enum FolderFailureKind { Open, Restore, Save }
    private sealed record FolderFailure(string Path, FolderFailureKind Kind);
    private readonly string sessionPath;
    private readonly string lastFolderPath;
    private FolderFailure? folderFailure;
    private FolderFailure? pendingFolderRetry;

    internal Task RestoreWorkspaceAsync(string? startupPath)
    {
        var saved = ReadWorkspace();
        var startupFolder = Directory.Exists(startupPath) ? startupPath : null;
        var startupFile = startupPath is not null && startupFolder is null ? NormalizeFilePath(startupPath) : null;
        var loads = new List<Task>();

        if (startupFolder is not null) loads.Add(OpenFolderAsync(startupFolder));
        else if (ReadLastFolder(saved?.Folder) is { } folder) loads.Add(OpenFolderAsync(folder, restoring: true));

        // Each open creates its tab before awaiting the file read, so completion order cannot reorder tabs.
        foreach (var file in (saved?.Files ?? []).Where(IsSavedPath).Distinct(StringComparer.Ordinal))
            loads.Add(OpenFileAsync(file, restoring: NormalizeFilePath(file) != startupFile));

        if ((startupFile ?? saved?.ActiveFile) is { } active && fileTabs.TryGetValue(active, out var tab))
            ActivateTab(tab);
        else if (startupFile is not null)
            loads.Add(OpenFileAsync(startupFile));

        return Task.WhenAll(loads);
    }

    private static bool IsSavedPath(string? path) => !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path);

    private string? ReadLastFolder(string? legacyFolder)
    {
        try
        {
            using var stream = new FileStream(lastFolderPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var folder = JsonSerializer.Deserialize<string>(stream);
            return IsSavedPath(folder) ? folder : null;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return IsSavedPath(legacyFolder) ? legacyFolder : null;
        }
        catch (Exception error) when (IsFileError(error) || error is JsonException)
        {
            Debug.WriteLine(error);
            return null;
        }
    }

    private WorkspaceSession? ReadWorkspace()
    {
        try
        {
            return File.Exists(sessionPath) ? JsonSerializer.Deserialize<WorkspaceSession>(File.ReadAllText(sessionPath)) : null;
        }
        catch (Exception error) when (IsFileError(error) || error is JsonException)
        {
            Debug.WriteLine(error);
            return null;
        }
    }

    private void SaveWorkspace()
    {
        // A definition link uses a stricter reader than an explicit file open. Do not turn it into
        // a normal automatic file open on restart, including failed definition attempts.
        var files = DocumentTabs.Items.OfType<TabItem>().Where(tab => tab.Content is FileDocumentView { DefinitionOnly: false })
            .Select(tab => tab.Tag).OfType<string>().Where(IsSavedPath).ToArray();
        var active = (DocumentTabs.SelectedItem as TabItem)?.Tag as string;
        // Preserve the legacy fallback until an explicit folder open saves the independent setting.
        // A closing window must never publish its live Explorer root, even if it restored successfully.
        var session = new WorkspaceSession(ReadWorkspace()?.Folder, files, files.Contains(active, StringComparer.Ordinal) ? active : null);
        WriteWorkspaceSetting(sessionPath, session);
    }

    private static bool WriteWorkspaceSetting<T>(string path, T value)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(value));
            File.Move(temporary, path, overwrite: true);
            return true;
        }
        catch (Exception error) when (IsFileError(error))
        {
            Debug.WriteLine(error);
            try { File.Delete(temporary); }
            catch (Exception cleanupError) when (IsFileError(cleanupError)) { Debug.WriteLine(cleanupError); }
            return false;
        }
    }

    private void ShowFolderFailure(string path, FolderFailureKind kind, bool retrying = false)
    {
        folderFailure = new(path, kind);
        WorkspaceFolderNoticePath.Text = path;
        WorkspaceFolderNoticeTitle.Text = kind == FolderFailureKind.Save ? "Folder not remembered" : "Folder unavailable";
        WorkspaceFolderNoticeMessage.Text = kind switch
        {
            FolderFailureKind.Save => "Builder couldn’t save this folder for next launch.",
            _ when retrying => "The folder is still unavailable.",
            FolderFailureKind.Restore => "Builder couldn’t reopen this folder.",
            _ => "Builder couldn’t open this folder."
        };
        UpdateWorkspaceFolderNotice();
        UIElementAutomationPeer.CreatePeerForElement(WorkspaceFolderNoticeMessage)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void UpdateWorkspaceFolderNotice()
    {
        WorkspaceFolderNotice.Visibility = folderFailure is null ? Visibility.Collapsed : Visibility.Visible;
        RetryWorkspaceFolder.Visibility = folderFailure is { Kind: not FolderFailureKind.Save } ? Visibility.Visible : Visibility.Collapsed;
        OpenEmptyWorkspaceFolder.Visibility = workspaceFolder is null && folderFailure is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void RetryWorkspaceFolder_Click(object sender, RoutedEventArgs e)
    {
        // Saving again requires a new explicit open, not a stale warning in another window.
        if (folderFailure is not { Kind: not FolderFailureKind.Save } failure || ReferenceEquals(pendingFolderRetry, failure)) return;
        await OpenFolderAsync(failure.Path, failure.Kind == FolderFailureKind.Restore, retry: failure);
    }

    private void DismissWorkspaceFolderNotice_Click(object sender, RoutedEventArgs e) => ClearWorkspaceFolderNotice();

    private void ClearWorkspaceFolderNotice()
    {
        var moveFocus = WorkspaceFolderNotice.IsKeyboardFocusWithin;
        folderFailure = null;
        UpdateWorkspaceFolderNotice();
        if (moveFocus) Keyboard.Focus(workspaceFolder is null ? OpenEmptyWorkspaceFolder : Explorer);
    }
}
