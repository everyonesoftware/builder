using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Shell;

namespace Builder.Windows;

internal static class TaskbarRecents
{
    internal static void Enable(Application app) => TryShell(() => JumpList.SetJumpList(app, new JumpList([], true, false)));

    internal static void Add(string path) => TryShell(() =>
    {
        if (Environment.ProcessPath is { } executable)
            JumpList.AddToRecentCategory(CreateTask(executable, path));
    });

    // Use a Shell link to Builder, not a raw file/folder destination. This opens
    // arbitrary file types in Builder and doesn't send folder entries to Explorer.
    internal static JumpTask CreateTask(string executable, string path)
    {
        var title = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        // A terminal backslash (e.g. a drive root) must be doubled before the closing quote.
        var trailingSlashes = path.Length - path.TrimEnd('\\').Length;
        return new JumpTask
        {
            ApplicationPath = executable,
            Arguments = $"\"{path}{new string('\\', trailingSlashes)}\"",
            Title = string.IsNullOrEmpty(title) ? path : title,
            Description = path
        };
    }

    private static void TryShell(Action action)
    {
        try { action(); }
        catch (Exception error) when (error is COMException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            // Shell policy and availability must not affect opening files or folders.
            Debug.WriteLine(error);
        }
    }
}
