using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Builder.Windows;

public partial class MainWindow
{
    private const int RecentLimit = 10;
    private sealed record RecentPaths(string[] Files, string[] Folders);
    private RecentPaths recent = new([], []);
    private string recentPath = "";
    internal event Action<string, bool>? PathOpened;

    private void InitializeRecentItems(string settingsDirectory)
    {
        recentPath = Path.Combine(settingsDirectory, "recent-paths.json");
        try
        {
            if (File.Exists(recentPath) && JsonSerializer.Deserialize<RecentPaths>(File.ReadAllText(recentPath)) is { } saved)
                recent = new(CleanRecent(saved.Files), CleanRecent(saved.Folders));
        }
        catch (Exception error) when (IsFileError(error) || error is JsonException)
        {
            Debug.WriteLine(error);
        }
        PopulateRecentMenu(OpenFileItem, recent.Files, folder: false);
        PopulateRecentMenu(OpenFolderItem, recent.Folders, folder: true);
    }

    private static string[] CleanRecent(string[]? paths) => (paths ?? [])
        .Where(path => !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path))
        .Distinct(StringComparer.Ordinal).Take(RecentLimit).ToArray();

    private void RememberRecent(string path, bool folder)
    {
        PathOpened?.Invoke(path, folder);
        var previous = folder ? recent.Folders : recent.Files;
        if (previous.FirstOrDefault() == path) return;
        var updated = CleanRecent([path, .. previous]);
        recent = folder ? recent with { Folders = updated } : recent with { Files = updated };
        PopulateRecentMenu(folder ? OpenFolderItem : OpenFileItem, updated, folder);
        // Replace the history only after a complete write so a failed write does not truncate it.
        var temporary = recentPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(recentPath)!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(recent));
            File.Move(temporary, recentPath, overwrite: true);
        }
        catch (Exception error) when (IsFileError(error))
        {
            Debug.WriteLine(error);
            try { File.Delete(temporary); }
            catch (Exception cleanupError) when (IsFileError(cleanupError)) { Debug.WriteLine(cleanupError); }
        }
    }

    private void PopulateRecentMenu(MenuItem menu, string[] paths, bool folder)
    {
        menu.Items.Clear();
        if (paths.Length == 0)
        {
            menu.Items.Add(new MenuItem { Header = folder ? "No recent folders" : "No recent files", IsEnabled = false });
            return;
        }
        var style = (Style)FindResource("RecentPathMenuItem");
        var template = (DataTemplate)FindResource("RecentPathHeader");
        foreach (var path in paths)
        {
            var name = Path.GetFileName(path);
            var entry = new MenuItem
            {
                Header = new RecentPathLabel(string.IsNullOrEmpty(name) ? path : name, Path.GetDirectoryName(path) ?? "",
                    folder ? "\uE8B7" : "\uE7C3"),
                HeaderTemplate = template, Style = style, ToolTip = path
            };
            AutomationProperties.SetName(entry, path);
            entry.Click += async (_, _) =>
            {
                if (folder) await OpenFolderAsync(path);
                else await OpenFileAsync(path);
            };
            menu.Items.Add(entry);
        }
    }

    private sealed record RecentPathLabel(string Name, string Parent, string Glyph);
}
