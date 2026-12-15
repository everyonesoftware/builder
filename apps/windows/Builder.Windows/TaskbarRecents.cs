using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Shell;

namespace Builder.Windows;

internal static class TaskbarRecents
{
    internal static void Enable(Application app) => TryShell(() => JumpList.SetJumpList(app, new JumpList([], true, false)));

    internal static void Add(string path, bool folder) => TryShell(() =>
    {
        if (Environment.ProcessPath is { } executable)
            JumpList.AddToRecentCategory(CreateTask(executable, path, folder));
    });

    // Use a Shell link to Builder, not a raw file/folder destination. This opens
    // arbitrary file types in Builder and doesn't send folder entries to Explorer.
    internal static JumpTask CreateTask(string executable, string path, bool folder)
    {
        var title = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        // A terminal backslash (e.g. a drive root) must be doubled before the closing quote.
        var trailingSlashes = path.Length - path.TrimEnd('\\').Length;
        var task = new JumpTask
        {
            ApplicationPath = executable,
            Arguments = $"\"{path}{new string('\\', trailingSlashes)}\"",
            Title = string.IsNullOrEmpty(title) ? path : title,
            Description = path
        };
        var icon = new StockIconInfo { Size = (uint)Marshal.SizeOf<StockIconInfo>() };
        if (SHGetStockIconInfo(folder ? StockIcon.Folder : StockIcon.Document, IconLocation, ref icon) >= 0 &&
            !string.IsNullOrEmpty(icon.Path))
        {
            task.IconResourcePath = icon.Path;
            task.IconResourceIndex = icon.ResourceIndex;
        }
        return task;
    }

    private const uint IconLocation = 0;

    private enum StockIcon
    {
        Document = 0, // SIID_DOCNOASSOC
        Folder = 3    // SIID_FOLDER
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StockIconInfo
    {
        public uint Size;
        public nint IconHandle;
        public int SystemImageIndex;
        public int ResourceIndex;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Path;
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetStockIconInfo(StockIcon id, uint flags, ref StockIconInfo info);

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
