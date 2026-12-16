using System.Diagnostics;
using System.IO;
using Builder.Windows.Extensions;

internal static class CSharpProjectChecks
{
    internal static void Check(string root) => CheckAsync(root).GetAwaiter().GetResult();

    // Pass a fresh disposable directory. The fixture is restored but neither project is built.
    internal static (string EntryPath, string UsePath, string DefinitionPath) CreateFixture(string root) =>
        CreateFixtureAsync(root).GetAwaiter().GetResult();

    private static async Task<(string EntryPath, string UsePath, string DefinitionPath)> CreateFixtureAsync(string root)
    {
        root = Path.GetFullPath(root);
        var library = Path.Combine(root, "Library");
        var consumer = Path.Combine(root, "Consumer");
        Directory.CreateDirectory(library);
        Directory.CreateDirectory(consumer);
        const string start = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>";
        var libProject = Path.Combine(library, "Library.csproj");
        var appProject = Path.Combine(consumer, "Consumer.csproj");
        const string sharedItem = "<Compile Include=\"../Shared.cs\" Link=\"Shared.cs\" />";
        File.WriteAllText(libProject, start + $"<ItemGroup>{sharedItem}</ItemGroup></Project>");
        File.WriteAllText(appProject, start + $"<ItemGroup>{sharedItem}<ProjectReference Include=\"../Library/Library.csproj\" /></ItemGroup></Project>");
        File.WriteAllText(Path.Combine(root, "Shared.cs"), "namespace Fixture; internal class Shared {}\n");
        File.WriteAllText(Path.Combine(root, "Fixture.slnx"), "<Solution><Project Path=\"Consumer/Consumer.csproj\" /><Project Path=\"Library/Library.csproj\" /></Solution>");
        File.WriteAllText(Path.Combine(root, "Fixture.sln"), """
            Microsoft Visual Studio Solution File, Format Version 12.00
            Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Consumer", "Consumer\Consumer.csproj", "{F06E5538-407F-4A4A-9733-0627C1338C04}"
            EndProject
            Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Library", "Library\Library.csproj", "{C4FC2753-C958-412C-A756-82D17289FA2D}"
            EndProject
            Global
            EndGlobal
            """);
        var libFile = Path.Combine(library, "Gadget.cs");
        File.WriteAllText(libFile, "namespace Fixture;\npublic static class Gadget\n{\n    public static int Value() => 1;\n    public static int Value(int ignored) => 2;\n    public static int InLibrary() => Value();\n}\n");
        var appFile = Path.Combine(consumer, "Usage.cs");
        File.WriteAllText(appFile, "namespace Fixture;\nclass Usage\n{\n\n    int Here() => Gadget.Value();\n}\n");

        // Restore explicitly in the trusted fixture, not in the production service.
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var restore = new ProcessStartInfo("dotnet") { WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var arg in new[] { "restore", appProject, "-p:NuGetAudit=false", "--ignore-failed-sources" }) restore.ArgumentList.Add(arg);
        using var process = Process.Start(restore) ?? throw new InvalidOperationException("Failed to start fixture restore.");
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"C# project: fixture restore failed: {await output.ConfigureAwait(false)} {await error.ConfigureAwait(false)}");
        return (appProject, appFile, libFile);
    }

    private static async Task CheckAsync(string root)
    {
        var fixture = Path.Combine(root, $"csharp-project-{Guid.NewGuid():N}");
        try
        {
            var (appProject, appFile, libFile) = await CreateFixtureAsync(fixture).ConfigureAwait(false);
            var shared = Path.Combine(fixture, "Shared.cs");
            const string buffer = "namespace Fixture;\nclass Usage\n{\n    int Here() => Gadget.Value();\n    int OtherOverload() => Gadget.Value(1);\n    int Error() => Missing();\n}\n";
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            using var project = await CSharpProject.OpenAsync(appProject, timeout.Token).ConfigureAwait(false);
            var value = buffer.IndexOf("Value()", StringComparison.Ordinal) + 2;
            var definition = await project.QueryAsync(appFile, buffer, value, CSharpProjectAction.Definition, timeout.Token).ConfigureAwait(false);
            Require(definition.Locations is [{ Line: 4, Column: 23 } target] && target.Path == libFile,
                $"active buffer should resolve across ProjectReference to Gadget.cs:4:23 ({definition.Message}; {string.Join(", ", definition.Locations.AsEnumerable())}; {project.Warning})");
            Require(project.Warning is null, $"fully restored fixture should load without warnings ({project.Warning})");

            var references = await project.QueryAsync(appFile, buffer, value, CSharpProjectAction.References, timeout.Token).ConfigureAwait(false);
            var hits = references.Locations.Select(hit => (hit.Path, hit.Line, hit.Column)).ToHashSet();
            Require(hits.SetEquals([(appFile, 4, 26), (libFile, 6, 38)]),
                $"references should include only the bound overload's two uses ({string.Join(", ", hits)})");

            var info = await project.QueryAsync(appFile, buffer, value, CSharpProjectAction.Info, timeout.Token).ConfigureAwait(false);
            Require(info.Message == "Fixture.Gadget.Value()" && info.Locations.Length == 0, $"info should identify the selected method ({info.Message})");
            var diagnostics = await project.QueryAsync(appFile, buffer, 0, CSharpProjectAction.Diagnostics, timeout.Token).ConfigureAwait(false);
            Require(diagnostics.Locations is [{ Line: 6, Column: 20 } errorLocation] && errorLocation.Path == appFile && errorLocation.Label.Contains("CS0103", StringComparison.Ordinal),
                $"diagnostics should describe the active buffer only ({string.Join(", ", diagnostics.Locations.AsEnumerable())})");

            var mapped = await project.QueryAsync(appFile, "#line 200 \"fiction.cs\"\n" + buffer, 0, CSharpProjectAction.Diagnostics, timeout.Token).ConfigureAwait(false);
            Require(mapped.Locations is [{ Line: 7, Column: 20 } physical] && physical.Path == appFile,
                "diagnostics must use the physical source position, not a #line mapping");

            const string generatorInput = "using System.Text.RegularExpressions;\npartial class Use { [GeneratedRegex(\"a\")] private static partial Regex Pattern(); }";
            var generation = await project.QueryAsync(appFile, generatorInput, 0, CSharpProjectAction.Diagnostics, timeout.Token).ConfigureAwait(false);
            Require(generation.Locations.Any(hit => hit.Label.Contains("CS8795", StringComparison.Ordinal)),
                "the SDK's regular expression generator must not fill in the missing partial method");

            var unresolvedBuffer = buffer.Replace("Value()", "Value(true)", StringComparison.Ordinal);
            var unresolved = await project.QueryAsync(appFile, unresolvedBuffer, value, CSharpProjectAction.Definition, timeout.Token).ConfigureAwait(false);
            Require(unresolved.Locations.Length == 0 && unresolved.Message == "No resolved symbol at this position.", "an unresolved overload must not be treated as a definition");

            foreach (var extension in new[] { ".sln", ".slnx" })
            {
                using var solution = await CSharpProject.OpenAsync(Path.Combine(fixture, "Fixture" + extension), timeout.Token).ConfigureAwait(false);
                var fromSolution = await solution.QueryAsync(appFile, buffer, value, CSharpProjectAction.Definition, timeout.Token).ConfigureAwait(false);
                Require(fromSolution.Locations.SequenceEqual(definition.Locations), $"{extension} should resolve the same definition ({solution.Warning}; {fromSolution.Message})");
                var ambiguous = await solution.QueryAsync(shared, File.ReadAllText(shared), 36, CSharpProjectAction.Info, timeout.Token).ConfigureAwait(false);
                Require(ambiguous.Locations.Length == 0 && ambiguous.Message?.Contains("more than one", StringComparison.Ordinal) == true,
                    "linked files must not silently choose a project context");
            }
            Require(!Directory.EnumerateFiles(fixture, "*.dll", SearchOption.AllDirectories).Any(), "the fixture must remain unbuilt after analysis");
        }
        finally { if (Directory.Exists(fixture)) Directory.Delete(fixture, recursive: true); }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"C# project: {message}");
    }
}
