using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.Versioning;
using Builder.Core;
using Builder.Extensions.Files;
using Builder.Extensions.Json;
using Builder.Extensions.Lsp;
using Builder.Extensions.MSBuild;
using ElementDocumentation = Builder.Extensions.MSBuild.ElementDocumentation;
using Builder.Windows;
using Builder.Windows.Extensions;
using ExtensionApi = Builder.Extensions.Api;

internal static class ExtensionChecks
{
    internal static void Run(string root)
    {
        CheckMsBuildAnalysis();
        CheckMsBuildAttributes();
        CheckMsBuildContexts(root);
        CheckLocalFiles(root);
        CheckMsBuildInlayXml();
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

        CheckJsonWorker(root);
    }

    internal static void CheckJsonWorker(string root)
    {
        var server = typeof(JsonLanguageServer).Assembly;
        var transport = typeof(LspConnection).Assembly;
        var api = typeof(ExtensionApi.IAsyncSourceAnalysisExtension).Assembly;
        if (typeof(JsonSourceAnalysisExtension).Assembly != server || typeof(LspSourceAnalysis).Assembly != transport ||
            !transport.GetReferencedAssemblies().Any(reference => reference.Name == api.GetName().Name) ||
            api.GetReferencedAssemblies().Any(reference => reference.Name?.StartsWith("Builder", StringComparison.Ordinal) == true))
            throw new InvalidOperationException("The portable LSP adapter must depend on the extension API, not the other way around.");
        if (server.GetName().Name != "Builder.Extensions.Json" || transport.GetName().Name != "Builder.Extensions.Lsp" ||
            new[] { server, transport }.Any(assembly =>
                !assembly.GetCustomAttributes(typeof(TargetFrameworkAttribute), false).Cast<TargetFrameworkAttribute>()
                    .Any(attribute => attribute.FrameworkName == ".NETCoreApp,Version=v10.0") ||
                assembly.GetReferencedAssemblies().Any(reference => reference.Name is "Builder" or "Builder.Core" or
                    "PresentationCore" or "PresentationFramework" or "WindowsBase")))
            throw new InvalidOperationException("JSON and shared LSP framing must live in separate, platform-neutral assemblies without editor dependencies.");

        var path = Path.Combine(root, "valid #100%.json");
        var source = "{\r\t\"name\": \"猫\u2028😀\",\r\t\"value\": -1e2, \"flag\": null}";
        File.WriteAllText(path, "{}");
        using (var client = new JsonExtensionClient(new ExtensionProcess(JsonExtension.Worker)))
        using (var worker = Process.GetProcessById(client.ProcessId))
        {
            ExtensionApi.IAsyncSourceAnalysisExtension extension = client;
            // Deliberately differ from the contents on disk: the worker receives the live snapshot.
            var snapshot = new ExtensionDocumentSnapshot(path, source);
            var analysis = extension.AnalyzeAsync(snapshot, CancellationToken.None).GetAwaiter().GetResult();
            if (analysis is null || analysis.Diagnostics.Count != 0 ||
                worker.Id == Environment.ProcessId || worker.HasExited ||
                !analysis.Highlights.Select(token => (source.Substring(token.Start, token.Length), token.Kind)).SequenceEqual(
                    [("\"name\"", ExtensionApi.SourceHighlightKind.Key), ("\"猫\u2028😀\"", ExtensionApi.SourceHighlightKind.QuotedValue),
                     ("\"value\"", ExtensionApi.SourceHighlightKind.Key), ("-1e2", ExtensionApi.SourceHighlightKind.PlainValue),
                     ("\"flag\"", ExtensionApi.SourceHighlightKind.Key), ("null", ExtensionApi.SourceHighlightKind.Keyword)]))
                throw new InvalidOperationException("JSON must return the real worker's UTF-16 token ranges through the public extension API.");

            var invalidPath = Path.Combine(root, "invalid.json");
            const string invalidSource = "{\r\n\"猫\u2028😀\": /* comment */ 1}";
            File.WriteAllText(invalidPath, invalidSource);
            var invalid = extension.AnalyzeAsync(new ExtensionDocumentSnapshot(invalidPath, invalidSource), CancellationToken.None).GetAwaiter().GetResult();
            if (invalid?.Diagnostics is not [{ Length: 1, IsError: true } diagnostic] || diagnostic.Message.Length == 0 ||
                diagnostic.Start != invalidSource.IndexOf('/', StringComparison.Ordinal))
                throw new InvalidOperationException("JSON should mark the exact UTF-16 range of the comment opener after non-ASCII text.");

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
        Console.WriteLine("PASS JSON source analysis API receives live snapshots and returns UTF-16 annotations; worker disposal and abrupt host termination");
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

        string?[] Pages(string element) => analysis.Hovers
            .Where(span => source.Substring(span.Start, span.Length) == element)
            .Select(span => span.Documentation.Link?.Segments[^1]).ToArray();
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
        if (!sdk.Hovers.Where(span => span.Documentation.Name == "TargetFramework").Select(span => span.Documentation.Link?.Fragment)
                .SequenceEqual(["#targetframework", "#targetframework"]) ||
            !sdk.Hovers.Where(span => span.Documentation.Name == "PackageReference").Select(span => span.Documentation.Link?.Fragment)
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
        if (declared.Hovers.Single(span => span.Documentation.Name == "Message").Documentation.Link?.Segments[^1] != "task-element-msbuild" ||
            declared.Hovers.Single(span => span.Documentation.Name == "Copy").Documentation.Link?.Segments[^1] != "copy-task")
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
        if (At("Sdk=")?.Link?.Fragment != "#attributes" || At("Include=")?.Link?.Segments[^1] != "item-element-msbuild" ||
            At("Version=")?.Link?.Fragment != "#packagereference" || At("Importance=")?.Link?.Fragment != "#parameters" ||
            At("SourceFiles=")?.Link?.Segments[^1] != "copy-task" || At("Name=")?.Description.Contains("target", StringComparison.Ordinal) != true ||
            At("x:Include=") is not null || At("Unknown=") is not null || At("'Hello'") is not null)
            throw new InvalidOperationException("MSBuild attribute hovers should return contextual official documentation only on documented attribute names.");
        var shadow = MsBuildAnalysis.Parse("<Project><Target Name='T'><Message Text='x' Condition='true'/></Target>" +
            "<UsingTask TaskName='Custom.Message' AssemblyFile='Custom.dll'/></Project>", CancellationToken.None);
        if (shadow.Hovers.Any(span => span.Documentation.Name.Contains("Text", StringComparison.Ordinal)) ||
            !shadow.Hovers.Any(span => span.Documentation.Name.Contains("Condition", StringComparison.Ordinal)))
            throw new InvalidOperationException("A locally declared task should not inherit built-in task parameter documentation.");
        Console.WriteLine("PASS MSBuild attribute names, contextual documentation links, and custom task isolation");
    }

    private static void CheckMsBuildContexts(string root)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, "trace-contexts")).FullName;
        var shared = Path.Combine(directory, "Shared.props");
        var first = Path.Combine(directory, "First.csproj");
        var second = Path.Combine(directory, "Second.csproj");
        File.WriteAllText(shared, "<Project><PropertyGroup><Own>$(Hint)</Own></PropertyGroup></Project>");
        File.WriteAllText(first, "<Project><Import Project='Shared.props'/><PropertyGroup><Hint>first</Hint></PropertyGroup></Project>");
        File.WriteAllText(second, "<Project><Import Project='Shared.props'/><PropertyGroup><Hint>second</Hint></PropertyGroup></Project>");
        var document = TextDocument.Open(shared);
        var ambiguous = new MsBuildPropertyGraph(shared, document, default).Trace(null, [first, second]);
        var explicitContext = new MsBuildPropertyGraph(shared, document, default).Trace(second, [first, second]);
        if (ambiguous.Project is not null || ambiguous.Sources.ContainsKey("Hint") ||
            !ambiguous.Sources.ContainsKey("Own") || ambiguous.Note?.Contains("Multiple open projects", StringComparison.Ordinal) != true ||
            explicitContext.Project != second || explicitContext.Sources["hint"].Single().Value != "second")
            throw new InvalidOperationException("Shared MSBuild files should not mix assignments from different projects.");
        var only = new MsBuildPropertyGraph(shared, document, default).Trace(null, [first]);
        if (only.Project != first || only.Sources["Hint"].Single().Value != "first")
            throw new InvalidOperationException("A shared file opened directly should identify its matching open project.");
        var unrelated = Enumerable.Range(0, 5).Select(i => Path.Combine(directory, $"Unrelated{i}.csproj")).ToArray();
        foreach (var path in unrelated) File.WriteAllText(path, "<Project/>");
        var skipped = new MsBuildPropertyGraph(shared, document, default).Trace(null, [first, .. unrelated, second]);
        if (skipped.Project is not null || skipped.Sources.ContainsKey("Hint"))
            throw new InvalidOperationException("A bounded search must not claim a unique project while candidates remain unchecked.");
        var alias = Path.ChangeExtension(shared, ".PROPS");
        if (File.Exists(alias) && new MsBuildPropertyGraph(alias, TextDocument.Open(alias), default).Trace(null, [first]).Project != first)
            throw new InvalidOperationException("A case-only spelling of the same file must retain its project context.");
        File.WriteAllText(second, "<!DOCTYPE Project SYSTEM 'file:///no-access'><Project><Import Project='Shared.props'/></Project>");
        if (new MsBuildPropertyGraph(shared, document, default).Trace(second, []).Project is not null)
            throw new InvalidOperationException("A rejected project must not supply a shared file's project context.");
        var convention = Path.Combine(directory, "Directory.Build.props");
        File.WriteAllText(convention, "<Project><PropertyGroup><Convention>test</Convention></PropertyGroup></Project>");
        var rejected = new MsBuildPropertyGraph(convention, TextDocument.Open(convention), default).Trace(second, [second]);
        if (rejected.Project is not null)
            throw new InvalidOperationException("A rejected entry project cannot confer context through adjacent convention files.");
        var oversized = Path.Combine(directory, "Long.props");
        File.WriteAllText(oversized, $"<Project><PropertyGroup><LongLineValue>{new string('x', 33_000)}</LongLineValue></PropertyGroup></Project>");
        File.WriteAllText(first, "<Project><Import Project='Long.props'/><Import Project='Shared.props'/></Project>");
        var trace = new MsBuildPropertyGraph(shared, document, default).Trace(first, []);
        if (!trace.Sources.ContainsKey("Own") || trace.Sources.ContainsKey("LongLineValue"))
            throw new InvalidOperationException("MSBuild must skip over-limit imported source without losing the remaining graph.");
        Console.WriteLine("PASS standalone, unique, ambiguous, and explicit MSBuild project contexts");
    }

    private static void CheckMsBuildInlayXml()
    {
        const string source = "<Project\r\n Sdk='Microsoft.NET.Sdk' Label='a > b'>\r\n  <PropertyGroup />\r\n</Project>";
        var hints = MsBuildAnalysis.Parse(source, default, path: "Sample.csproj").Inlays;
        if (hints is not [var props, var compile, var targets] ||
            props.Xml != "<Import Project=\"Sdk.props\" Sdk=\"Microsoft.NET.Sdk\" />" ||
            props.Offset != source.IndexOf("'>", StringComparison.Ordinal) + 1 || props.BeforeLine ||
            !compile.Xml.StartsWith("<Compile Include=\"**/*$(DefaultLanguageSourceExtension)\"", StringComparison.Ordinal) ||
            !targets.BeforeLine || targets.Offset != source.IndexOf("</Project>", StringComparison.Ordinal) ||
            targets.Xml != "<Import Project=\"Sdk.targets\" Sdk=\"Microsoft.NET.Sdk\" />")
            throw new InvalidOperationException("Inlays must carry literal XML and anchor to the true opening and closing tags.");
        foreach (var unsupported in new[] { "<Project/>", "<Project Sdk='A;B'/>", "<Project Sdk='A/1.2.3'/>", "<Project Sdk='$(Sdk)'/>", "<Project Sdk='Microsoft.NET.Sdk'>" })
            if (MsBuildAnalysis.Parse(unsupported, default, path: "Sample.csproj").Inlays.Length != 0)
                throw new InvalidOperationException("Inlays should not infer unknown or incomplete SDK forms.");
        foreach (var separator in new[] { '\u0085', '\u2028', '\u2029' })
        {
            var split = $"<Project Sdk='Microsoft.NET.Sdk'><PropertyGroup/>{separator}</Project>";
            if (MsBuildAnalysis.Parse(split, default, path: "Sample.csproj").Inlays.Last().BeforeLine != true)
                throw new InvalidOperationException("The targets inlay must precede its closing tag when a Unicode separator starts a display line.");
        }
        Console.WriteLine("PASS exact SDK import XML, default compile rule, true tag anchors, and unsupported forms");
    }

    private static void CheckLocalFiles(string root)
    {
        var real = Directory.CreateDirectory(Path.Combine(root, "real-msbuild-import")).FullName;
        var junction = Path.Combine(root, "redirected-msbuild-import");
        var path = Path.Combine(real, "Defaults.props");
        const string source = "<Project><PropertyGroup><LocalDefault>value</LocalDefault></PropertyGroup></Project>";
        File.WriteAllText(path, source);
        var command = new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{junction}\" \"{real}\"")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
        };
        using var process = Process.Start(command) ?? throw new InvalidOperationException("Couldn't create the junction fixture.");
        if (!process.WaitForExit(5000)) { process.Kill(); throw new InvalidOperationException("Junction fixture creation timed out."); }
        if (process.ExitCode != 0) throw new InvalidOperationException("Junction fixture creation failed.");
        try
        {
            var linkedFile = Path.Combine(junction, "Defaults.props");
            if (TextDocument.Open(linkedFile).Text != source || LocalSource.ReadDefinition(path, default).Text != source)
                throw new InvalidOperationException("The junction fixture and the direct local definition must both be readable by their permitted routes.");
            using var implicitOpen = LocalFile.TryOpen(linkedFile, out _);
            if (implicitOpen is not null) throw new InvalidOperationException("MSBuild must not implicitly traverse a directory junction.");
            try
            {
                LocalSource.ReadDefinition(linkedFile, default);
                throw new InvalidOperationException("Navigating from a source link must not traverse a directory junction.");
            }
            catch (IOException) { }
        }
        finally { Directory.Delete(junction); }
        Console.WriteLine("PASS MSBuild local handle reads and junction rejection for implicit imports and source links");
    }

    internal static void HoldWorker(string path)
    {
        using var client = new JsonExtensionClient(new ExtensionProcess(JsonExtension.Worker));
        client.AnalyzeAsync(new ExtensionDocumentSnapshot(path, TextDocument.Open(path).Text), CancellationToken.None).GetAwaiter().GetResult();
        Console.WriteLine(client.ProcessId.ToString(CultureInfo.InvariantCulture));
        Console.ReadLine();
    }
}
