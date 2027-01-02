using System.IO;
using System.Reflection;
using System.Windows.Controls;
using Builder.Extensions.Api;
using Builder.Extensions.Lsp;
using Builder.Windows;

internal static partial class DocumentViews
{
    // The Go extension's state in the shared snapshot host.
    private static object GoLanguage(MainWindow window) =>
        ((Array)typeof(MainWindow)
            .GetField("snapshotLanguages", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(window)!).Cast<object>().Single(language => (string)Member(language, "Id")! == "Go");

    private static object? Member(object target, string name) =>
        target.GetType().GetProperty(name) is { } property
            ? property.GetValue(target) : target.GetType().GetField(name)!.GetValue(target);

    // The folder's session, including one that has stopped with a problem.
    private static object? GoFolderSession(MainWindow window) => Member(GoLanguage(window), "Workspace");

    // The folder's session while it has nothing to report.
    private static object? GoSession(MainWindow window, string folder) =>
        GoFolderSession(window) is { } session && Member(session, "Problem") is null &&
        (string)Member(Member(session, "Scope")!, "Root")! == folder ? session : null;

    private static ISnapshotLanguageServer? GoServer(object session) =>
        (ISnapshotLanguageServer?)Member(session, "Server");

    private static bool TryMove(string from, string to)
    {
        try
        {
            Directory.Move(from, to);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    // The host keeps an approved folder and its parents in place while a server starts on it.
    private static void CheckApprovedGoProcessBoundary(string folder)
    {
        var parent = Directory.CreateDirectory(
            Path.Combine(Path.GetDirectoryName(folder)!, "pinned-go-parent"));
        var pinned = parent.CreateSubdirectory("workspace").FullName;
        File.WriteAllText(Path.Combine(pinned, "main.go"), "package main\n");
        var window = new MainWindow(Path.Combine(folder, "pinned-go-settings"));
        try
        {
            var inspected = false;
            Builder.Extensions.Go.GoExtension.DiscoverTools = _ => (GoProcessFixture(), GoProcessFixture());
            window.ConfirmAlwaysEnabledSnapshotServer = () => true;
            ((ComboBox)window.FindName("GoExtensionMode")).SelectedIndex = 2;
            window.AfterSnapshotWorkspaceLaunch = () =>
            {
                if (TryMove(parent.FullName, parent.FullName + "-moved"))
                    throw new InvalidOperationException("Go must guard workspace ancestors while starting.");
                inspected = true;
            };
            var open = window.OpenStartupPath(pinned);
            WaitFor(window, () => open.IsCompleted);
            WaitFor(window, () => GoFolderSession(window) is { } session &&
                Member(session, "Problem") is not null);
            if (!inspected)
                throw new InvalidOperationException("Go didn't launch from the pinned folder: " +
                    Member(GoFolderSession(window)!, "Problem"));
        }
        finally { window.Close(); }
    }
}
