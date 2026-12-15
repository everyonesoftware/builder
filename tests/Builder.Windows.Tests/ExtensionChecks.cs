using System.Diagnostics;
using System.Globalization;
using System.IO;
using Builder.Core;
using Builder.Windows.Extensions;

internal static class ExtensionChecks
{
    internal static void Run(string root)
    {
        CheckMsBuildAnalysis();
        CheckMsBuildAttributes();
        var hook = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Builder.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true
        };
        hook.ArgumentList.Add("--veloapp-install");
        hook.ArgumentList.Add("0.1.0");
        using (var app = Process.Start(hook) ?? throw new InvalidOperationException("Builder's installer hook did not start."))
        {
            if (!app.WaitForExit(5000))
            {
                app.Kill();
                throw new InvalidOperationException("Builder's installer hook must exit without creating the desktop app.");
            }
            if (app.ExitCode != 0)
                throw new InvalidOperationException($"Builder's installer hook exited with code {app.ExitCode}.");
        }
        Console.WriteLine("PASS Builder's Velopack startup hook exits successfully before the UI");

        var path = Path.Combine(root, "valid #100%.json");
        var source = "{\r\t\"name\": \"猫\u2028😀\",\r\t\"value\": -1e2, \"flag\": null}";
        File.WriteAllText(path, source);
        using (var client = new JsonExtensionClient())
        using (var worker = Process.GetProcessById(client.ProcessId))
        {
            var analysis = client.AnalyzeAsync(path, TextDocument.Open(path), CancellationToken.None).GetAwaiter().GetResult();
            if (analysis.Diagnostic is not null || worker.Id == Environment.ProcessId || worker.HasExited ||
                !analysis.Highlights.Select(token => source.Substring(token.Start, token.Length)).SequenceEqual(
                    ["\"name\"", "\"猫\u2028😀\"", "\"value\"", "-1e2", "\"flag\"", "null"]))
                throw new InvalidOperationException("The packaged worker should parse valid JSON and report UTF-16 token ranges.");

            var invalidPath = Path.Combine(root, "invalid.json");
            File.WriteAllText(invalidPath, "{\r\"猫😀\": /* comment */ 1}");
            var invalid = client.AnalyzeAsync(invalidPath, TextDocument.Open(invalidPath), CancellationToken.None).GetAwaiter().GetResult();
            if (invalid.Diagnostic?.StartsWith("JSON · 2:8 ·", StringComparison.Ordinal) != true)
                throw new InvalidOperationException($"JSON should reject comments at the UTF-16 column after non-ASCII text; got {invalid.Diagnostic}.");

            client.Dispose();
            if (!worker.WaitForExit(5000)) throw new InvalidOperationException("Stopping the extension did not stop its worker.");
        }

        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Builder.Windows.Tests.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardInput = true
        };
        info.ArgumentList.Add("--extension-host");
        info.ArgumentList.Add(path);
        using var host = Process.Start(info) ?? throw new InvalidOperationException("The extension host did not start.");
        try
        {
            var pid = host.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
            if (!int.TryParse(pid, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                throw new InvalidOperationException("The host did not report a live worker process.");
            using var worker = Process.GetProcessById(id);
            host.Kill();
            if (!host.WaitForExit(5000) || !worker.WaitForExit(5000))
                throw new InvalidOperationException("Terminating the host must also stop its extension worker.");
        }
        finally { if (!host.HasExited) host.Kill(); }
        Console.WriteLine("PASS separate JSON worker, valid JSON highlighting, worker disposal, and abrupt host termination");
    }

    private static void CheckMsBuildAnalysis()
    {
        const string source = "<?xml version=\"1.0\"?>\r<!-- <Target/> -->\r\n" +
            "<m:Project xmlns:m=\"http://schemas.microsoft.com/developer/msbuild/2003\">\n" +
            "<m:PropertyGroup><m:Target>🐱\u2028$([System.String]::Copy('a(b)'))</m:Target></m:PropertyGroup>\r" +
            "<m:ItemDefinitionGroup><m:ClCompile><m:WarningLevel>Level4</m:WarningLevel></m:ClCompile></m:ItemDefinitionGroup>\n" +
            "<m:UsingTask><m:Task><![CDATA[<Target/>]]></m:Task></m:UsingTask>\n" +
            "<m:Target><m:CL/><m:Custom><m:Output/></m:Custom><Other xmlns=\"urn:foreign\"/></m:Target></m:Project>";
        var analysis = MsBuildAnalysis.Parse(source, CancellationToken.None);
        var highlights = analysis.Highlights;
        if (highlights.Length == 0 || highlights[0].Start != 0 ||
            highlights.Zip(highlights.Skip(1)).Any(pair => pair.First.Start + pair.First.Length > pair.Second.Start) ||
            !highlights.Select(token => source.Substring(token.Start, token.Length)).Contains("$([System.String]::Copy('a(b)'))") ||
            !highlights.Select(token => source.Substring(token.Start, token.Length)).Contains("<!-- <Target/> -->"))
            throw new InvalidOperationException("MSBuild should return sorted raw UTF-16 highlights for XML and build expressions.");

        string[] Pages(string element) => analysis.Hovers
            .Where(span => source.Substring(span.Start, span.Length) == element)
            .Select(span => span.Documentation.Link.Segments[^1]).ToArray();
        if (!Pages("m:Target").SequenceEqual(["property-element-msbuild", "property-element-msbuild", "target-element-msbuild", "target-element-msbuild"]) ||
            !Pages("m:Task").SequenceEqual(["taskbody-element-msbuild", "taskbody-element-msbuild"]) ||
            !Pages("m:Custom").SequenceEqual(["task-element-msbuild", "task-element-msbuild"]) ||
            !Pages("m:Output").SequenceEqual(["output-element-msbuild"]) ||
            Pages("Other").Length != 0 ||
            !Pages("m:CL").SequenceEqual(["cl-task"]) ||
            !Pages("m:ClCompile").SequenceEqual(["itemdefinitiongroup-element-msbuild", "itemdefinitiongroup-element-msbuild"]))
            throw new InvalidOperationException("MSBuild documentation should follow element context, including legacy namespaces, task declarations, and C++ tasks.");

        if (MsBuildAnalysis.Parse("<!DOCTYPE Project SYSTEM 'file:///no-access'><Project/>", CancellationToken.None).Highlights.Length != 0 ||
            MsBuildAnalysis.Parse("<Project xmlns='urn:foreign'><Target/></Project>", CancellationToken.None).Highlights.Length != 0 ||
            MsBuildAnalysis.Parse("<Project><Target/><Import", CancellationToken.None).Hovers.Length != 2 ||
            !MsBuildAnalysis.Supports("C:/test/build.CSPROJ.user") || !MsBuildAnalysis.Supports("C:/test/work.vcxproj") ||
            !MsBuildAnalysis.Supports("C:/test/Microsoft.Common.tasks") || MsBuildAnalysis.Supports("C:/test/project.xml"))
            throw new InvalidOperationException("MSBuild should analyze the valid prefix of incomplete projects without processing DTDs or unrelated files.");
        var sdk = MsBuildAnalysis.Parse("<Project Sdk='Microsoft.NET.Sdk'><PropertyGroup><TargetFramework>net10.0</TargetFramework>" +
            "<PackageReference>NotAnItem</PackageReference></PropertyGroup><ItemGroup><PackageReference Include='Example'/></ItemGroup></Project>", CancellationToken.None);
        if (!sdk.Hovers.Where(span => span.Documentation.Name == "TargetFramework").Select(span => span.Documentation.Link.Fragment)
                .SequenceEqual(["#targetframework", "#targetframework"]) ||
            !sdk.Hovers.Where(span => span.Documentation.Name == "PackageReference").Select(span => span.Documentation.Link.Fragment)
                .SequenceEqual(["", "", "#packagereference"]))
            throw new InvalidOperationException("Documented .NET SDK names should link to their own section only in the matching element context.");
        const string escapedExpression = "$([System.String]::Copy(&quot;a)b&quot;))";
        const string escapedMarkers = "&#36;&#40;Configuration&#41;";
        var specialized = $"<Project><Target><Message Text=\"{escapedExpression} {escapedMarkers}\"/><Copy/></Target>" +
            "<UsingTask TaskName='Custom.Message' AssemblyFile='Custom.dll' Override='true'/></Project>";
        var declared = MsBuildAnalysis.Parse(specialized, CancellationToken.None);
        var tokens = declared.Highlights.Select(token => specialized.Substring(token.Start, token.Length)).ToArray();
        if (!tokens.Contains(escapedExpression) || !tokens.Contains(escapedMarkers))
            throw new InvalidOperationException("XML entities should participate in MSBuild expressions while highlights retain the full raw source span.");
        if (declared.Hovers.Single(span => span.Documentation.Name == "Message").Documentation.Link.Segments[^1] != "task-element-msbuild" ||
            declared.Hovers.Single(span => span.Documentation.Name == "Copy").Documentation.Link.Segments[^1] != "copy-task")
            throw new InvalidOperationException("A local task declaration should suppress only the matching built-in task article regardless of declaration order.");
        Console.WriteLine("PASS MSBuild project detection, contextual documentation, raw UTF-16 ranges, and DTD rejection");
    }

    private static void CheckMsBuildAttributes()
    {
        const string source = "<Project Sdk='Microsoft.NET.Sdk' xmlns:x='urn:other'>\r\n" +
            "<ItemGroup><PackageReference Include='Example' Version='1.2' x:Include='foreign'/></ItemGroup>\r\n" +
            "<Target Name='Report' Condition=\"'$(Configuration)' != ''\"><Message Text='Hello' Importance='high' Unknown='x'/>" +
            "<Copy SourceFiles='@(Files)'/></Target></Project>";
        var hovers = MsBuildAnalysis.Parse(source, CancellationToken.None).Hovers;
        ElementDocumentation? At(string token) => hovers.Where(span => span.Start == source.IndexOf(token, StringComparison.Ordinal))
            .Select(span => span.Documentation).SingleOrDefault();
        if (At("Sdk=")?.Link.Fragment != "#attributes" || At("Include=")?.Link.Segments[^1] != "item-element-msbuild" ||
            At("Version=")?.Link.Fragment != "#packagereference" || At("Importance=")?.Link.Fragment != "#parameters" ||
            At("SourceFiles=")?.Link.Segments[^1] != "copy-task" || At("Name=")?.Description.Contains("target", StringComparison.Ordinal) != true ||
            At("x:Include=") is not null || At("Unknown=") is not null || At("'Hello'") is not null)
            throw new InvalidOperationException("MSBuild attribute hovers should return contextual official documentation only on documented attribute names.");
        var shadow = MsBuildAnalysis.Parse("<Project><Target Name='T'><Message Text='x' Condition='true'/></Target>" +
            "<UsingTask TaskName='Custom.Message' AssemblyFile='Custom.dll'/></Project>", CancellationToken.None);
        if (shadow.Hovers.Any(span => span.Documentation.Name.Contains("Text", StringComparison.Ordinal)) ||
            !shadow.Hovers.Any(span => span.Documentation.Name.Contains("Condition", StringComparison.Ordinal)))
            throw new InvalidOperationException("A locally declared task should not inherit built-in task parameter documentation.");
        Console.WriteLine("PASS MSBuild attribute names, contextual documentation links, and custom task isolation");
    }

    internal static void HoldWorker(string path)
    {
        using var client = new JsonExtensionClient();
        client.AnalyzeAsync(path, TextDocument.Open(path), CancellationToken.None).GetAwaiter().GetResult();
        Console.WriteLine(client.ProcessId.ToString(CultureInfo.InvariantCulture));
        Console.ReadLine();
    }
}
