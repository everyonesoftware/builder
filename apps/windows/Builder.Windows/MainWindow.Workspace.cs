using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Controls;

namespace Builder.Windows;

public partial class MainWindow
{
    private sealed record WorkspaceSession(string? Folder, string[]? Files, string? ActiveFile);
    private readonly string sessionPath;

    internal Task RestoreWorkspaceAsync(string? startupPath)
    {
        var saved = ReadWorkspace();
        var startupFolder = Directory.Exists(startupPath) ? startupPath : null;
        var startupFile = startupPath is not null && startupFolder is null ? NormalizeFilePath(startupPath) : null;
        var loads = new List<Task>();

        if (startupFolder is not null) loads.Add(OpenFolderAsync(startupFolder));
        else if (saved?.Folder is { } folder && IsSavedPath(folder)) loads.Add(OpenFolderAsync(folder, restoring: true));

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
        var files = DocumentTabs.Items.OfType<TabItem>().Select(tab => tab.Tag).OfType<string>().Where(IsSavedPath).ToArray();
        var session = new WorkspaceSession(workspacePath, files, (DocumentTabs.SelectedItem as TabItem)?.Tag as string);
        var temporary = sessionPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(sessionPath)!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(session));
            File.Move(temporary, sessionPath, overwrite: true);
        }
        catch (Exception error) when (IsFileError(error))
        {
            Debug.WriteLine(error);
            try { File.Delete(temporary); }
            catch (Exception cleanupError) when (IsFileError(cleanupError)) { Debug.WriteLine(cleanupError); }
        }
    }
}
