using Builder.Extensions.CSharp;
using System.IO;

internal static class InstalledRoslyn
{
    // Copies this account's Roslyn into the test's settings, so that a live run downloads it only
    // when Builder hasn't installed the version the tests want. The original is only read.
    internal static void CopyTo(string settingsDirectory)
    {
        var account = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Everyone Software", "Builder");
        // Discovery looks only for the pinned version.
        if (RoslynToolchain.Discover(account) is not { } executable)
        {
            Console.WriteLine($"Roslyn {RoslynToolchain.Version} isn't installed; downloading it.");
            return;
        }
        var source = Path.GetDirectoryName(Path.GetDirectoryName(executable)!)!;
        var target = Path.Combine(settingsDirectory, "tools", "roslyn", RoslynToolchain.Version);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var copy = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy);
        }
        Console.WriteLine($"Using a copy of the installed Roslyn {RoslynToolchain.Version}.");
    }
}
