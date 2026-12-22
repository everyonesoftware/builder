using System.Diagnostics;
using System.IO;

internal static class CSharpProjectChecks
{
    // Pass a disposable directory. Restore the fixture explicitly; don't build it.
    internal static (string EntryPath, string UsePath, string DefinitionPath) CreateFixture(string root)
        => CreateFixtureAsync(root).GetAwaiter().GetResult();

    private static async Task<(string EntryPath, string UsePath, string DefinitionPath)> CreateFixtureAsync(string root)
    {
        var library = Path.Combine(root, "Library");
        var consumer = Path.Combine(root, "Consumer");
        Directory.CreateDirectory(library);
        Directory.CreateDirectory(consumer);
        const string start = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>";
        File.WriteAllText(Path.Combine(library, "Library.csproj"), start + "</Project>");
        var appProject = Path.Combine(consumer, "Consumer.csproj");
        File.WriteAllText(appProject, start + "<ItemGroup><ProjectReference Include=\"../Library/Library.csproj\" /></ItemGroup></Project>");
        File.WriteAllText(Path.Combine(root, "Fixture.slnx"), "<Solution><Project Path=\"Consumer/Consumer.csproj\" /><Project Path=\"Library/Library.csproj\" /></Solution>");
        var libFile = Path.Combine(library, "Gadget.cs");
        File.WriteAllText(libFile, "namespace Fixture;\npublic static class Gadget\n{\n    public static int Value() => 1;\n    public static int Value(int ignored) => 2;\n    public static int InLibrary() => Value();\n}\n");
        var appFile = Path.Combine(consumer, "Usage.cs");
        File.WriteAllText(appFile, "namespace Fixture;\nclass Usage\n{\n\n    int Here() => Gadget.Value();\n}\n");

        await RestoreAsync(root, appProject).ConfigureAwait(false);
        return (appProject, appFile, libFile);
    }

    internal static async Task RestoreAsync(string root, string project)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var restore = new ProcessStartInfo("dotnet") { WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var arg in new[] { "restore", project, "-p:NuGetAudit=false", "--ignore-failed-sources" }) restore.ArgumentList.Add(arg);
        using var process = Process.Start(restore) ?? throw new InvalidOperationException("Failed to start fixture restore.");
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"C# project: fixture restore failed: {await output.ConfigureAwait(false)} {await error.ConfigureAwait(false)}");
    }
}
