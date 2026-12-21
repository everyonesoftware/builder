using System.IO;
using System.Runtime.InteropServices;
using System.Xml;
using System.Xml.Linq;
using Builder.Core;
using Builder.Windows.Extensions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Builder.Windows;

internal static class WhiteboardIndex
{
    private const int MaxEntries = 40000, MaxProjects = 96, MaxSources = 2000, MaxFileBytes = 512 * 1024;
    private const long MaxSourceBytes = 24 * 1024 * 1024;
    private const int MaxNodes = 18000, MaxEdges = 36000;
    private static readonly SymbolDisplayFormat ParameterDisplay = SymbolDisplayFormat.MinimallyQualifiedFormat;
    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
        { ".git", ".vs", "bin", "obj", "node_modules", "vendor", "packages", "artifacts", "TestResults" };
    private static readonly Lazy<MetadataReference[]> Framework = new(FrameworkReferences);
    private static readonly CSharpParseOptions ParseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
    private const string Libraries = "group:libraries", Dependencies = "group:dependencies", Development = "group:development";

    private sealed class Project(string path, string key, XElement xml, XElement? defaults)
    {
        internal string Path { get; } = path;
        internal string Id { get; } = "project:" + key;
        internal string Assembly { get; } = "WhiteboardProject" + key;
        internal string Name { get; } = System.IO.Path.GetFileNameWithoutExtension(path);
        internal XElement Xml { get; } = xml;
        internal string? Property(string name) => WhiteboardIndex.Property(Xml, name) ?? WhiteboardIndex.Property(defaults, name);
        internal bool Executable => Property("OutputType")?.ToUpperInvariant() switch
        {
            "EXE" or "WINEXE" => true,
            null => ((string?)Xml.Attribute("Sdk"))?.Equals("Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase) == true,
            _ => false,
        };
        internal HashSet<Project> References { get; } = [];
        internal HashSet<Project> CompilationReferences { get; } = [];
        internal List<SyntaxTree> Trees { get; } = [];
        internal CSharpCompilation? Compilation { get; set; }
    }

    internal static WhiteboardGraph Scan(WhiteboardWorkspace workspace, CancellationToken token) => new ScanSession(workspace, token).Run();

    private sealed class ScanSession(WhiteboardWorkspace workspace, CancellationToken token)
    {
        private readonly string root = workspace.Root;
        private readonly Dictionary<string, MapNode> nodes = new(StringComparer.Ordinal);
        private readonly Dictionary<MapEdge, int> edges = [];
        private readonly Dictionary<string, Project> byAssembly = new(StringComparer.Ordinal);
        private bool partial;

        internal WhiteboardGraph Run()
        {
            using (workspace.Pin(root)) { }
            Add(new(WhiteboardGraph.Root, null, Path.GetFileName(root) is { Length: > 0 } name ? name : root,
                MapKind.Workspace, "Runnable .NET projects and declared Compose services. This is a static map, not a live deployment or execution trace."));
            var paths = Discover();
            var hasServices = AddCompose(paths);
            var manifests = paths.Where(p => Extension(p, ".csproj")).ToArray();
            var projects = new Dictionary<string, Project>(StringComparer.Ordinal);
            var props = new Dictionary<string, XElement?>(StringComparer.Ordinal);
            foreach (var path in manifests.Take(MaxProjects))
            {
                token.ThrowIfCancellationRequested();
                if (ReadXml(path) is not { } xml || xml.Name.LocalName != "Project") continue;
                var directory = Path.GetDirectoryName(path)!;
                XElement? defaults = null;
                for (var parent = directory; Within(root, parent); parent = Path.GetDirectoryName(parent)!)
                {
                    var candidate = Path.Combine(parent, "Directory.Build.props");
                    if (!props.TryGetValue(candidate, out defaults)) props[candidate] = defaults = discovered.Contains(candidate) ? ReadXml(candidate) : null;
                    if (defaults is not null || parent == root) break;
                }
                var project = new Project(path, projects.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), xml, defaults);
                projects.Add(path, project);
                byAssembly.Add(project.Assembly, project);
                AddProject(project);
            }
            if (manifests.Length > MaxProjects) partial = true;
            foreach (var project in projects.Values)
                AddReferences(project, projects);
            var projectDirectories = projects.Values.GroupBy(p => Path.GetDirectoryName(p.Path)!, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
            AddSources(paths, projectDirectories);
            foreach (var project in projects.Values) Compile(project, []);
            foreach (var project in projects.Values) IndexSymbols(project, calls: false);
            foreach (var project in projects.Values) IndexSymbols(project, calls: true);
            using (workspace.Pin(root)) { } // Don't publish an earlier snapshot into a replacement workspace.
            return new(nodes, edges.Select(pair => pair.Key with { Count = pair.Value }).OrderBy(e => e.From, StringComparer.Ordinal).ThenBy(e => e.To, StringComparer.Ordinal)
                .ThenBy(e => e.Verb, StringComparer.Ordinal).ToArray(), projects.Count == 0 && !hasServices
                    ? "No C# projects or base Compose services found in this folder."
                    : partial ? "Partial map: some files, references, or scan limits prevented complete coverage." : null, workspace);
        }

        private readonly HashSet<string> discovered = new(StringComparer.Ordinal);

        private string[] Discover()
        {
            var pending = new Stack<string>();
            pending.Push(root);
            var seen = 0;
            while (pending.TryPop(out var directory))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using var pin = workspace.Pin(directory);
                    foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos("*", new EnumerationOptions
                    {
                        AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device,
                        IgnoreInaccessible = false,
                    }))
                    {
                        token.ThrowIfCancellationRequested();
                        if (++seen > MaxEntries) { partial = true; return Ordered(); }
                        if (entry is DirectoryInfo)
                        {
                            if (!IgnoredDirectories.Contains(entry.Name) && !entry.Name.StartsWith('.') &&
                                MsBuildLocalFile.DirectoryIdentity(entry.FullName) is { } child)
                            {
                                workspace.Directories.Add(entry.FullName, child);
                                pending.Push(entry.FullName);
                            }
                        }
                        else if (Extension(entry.Name, ".cs") || Extension(entry.Name, ".csproj") || entry.Name == "Directory.Build.props" || IsBaseCompose(entry.Name))
                            discovered.Add(entry.FullName);
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { partial = true; }
            }
            return Ordered();
            string[] Ordered() => discovered.Order(StringComparer.Ordinal).ToArray();
        }

        private XElement? ReadXml(string path)
        {
            try
            {
                using var file = workspace.OpenForScan(path);
                if (file.Length > MaxFileBytes) { partial = true; return null; }
                using var reader = XmlReader.Create(file, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxFileBytes });
                return XElement.Load(reader, LoadOptions.SetLineInfo);
            }
            catch (Exception error) when (error is IOException or XmlException or UnauthorizedAccessException) { partial = true; return null; }
        }

        private bool AddCompose(string[] paths)
        {
            var found = false;
            var files = paths.Where(IsBaseCompose).ToArray();
            if (files.Length > 24) partial = true;
            foreach (var path in files.Take(24))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using var file = workspace.OpenForScan(path);
                    if (file.Length > MaxFileBytes) { partial = true; continue; }
                    var services = WhiteboardCompose.Read(TextDocument.Read(file, token).Text, token);
                    var serviceNames = services.Select(service => service.Name).ToHashSet(StringComparer.Ordinal);
                    var relative = Path.GetRelativePath(root, path);
                    string Id(string name) => $"compose:{relative}:{name}";
                    foreach (var service in services)
                        Add(new(Id(service.Name), WhiteboardGraph.Root, service.Name, MapKind.Service, "Compose · " + relative,
                            new(path, Math.Max(1, service.Line), Math.Max(1, service.Column))));
                    foreach (var service in services)
                        foreach (var dependency in service.Dependencies)
                            if (serviceNames.Contains(dependency)) Link(Id(service.Name), Id(dependency), "Depends on (Compose)");
                    found |= services.Length != 0;
                }
                catch (Exception error) when (MainWindow.IsFileError(error) || error is FormatException or YamlDotNet.Core.YamlException)
                { partial = true; }
            }
            return found;
        }

        private void AddProject(Project project)
        {
            var target = project.Property("TargetFramework") ?? project.Property("TargetFrameworks") ?? "C# project";
            var name = project.Property("AssemblyName") ?? project.Name;
            var test = project.Property("IsTestProject")?.Equals("true", StringComparison.OrdinalIgnoreCase) == true ||
                Path.GetRelativePath(root, project.Path).Split(Path.DirectorySeparatorChar).SkipLast(1).Contains("tests", StringComparer.OrdinalIgnoreCase);
            if (test) Add(new(Development, WhiteboardGraph.Root, "Test projects", MapKind.Group, "Inferred from project metadata or the tests folder."));
            var parent = project.Executable ? "run:" + project.Id : test ? Development : Libraries;
            if (project.Executable) Add(new(parent, test ? Development : WhiteboardGraph.Root, name, MapKind.Executable, $"Inferred executable · {target}"));
            else if (!test) Add(new(parent, WhiteboardGraph.Root, "Library projects", MapKind.Group, "Projects without a declared runnable output."));
            Add(new(project.Id, parent, project.Name, MapKind.Project, target, new(project.Path)));
            if (project.Property("UseWPF")?.Equals("true", StringComparison.OrdinalIgnoreCase) == true)
                Link(project.Id, Platform("Windows Desktop", "WPF and Windows Desktop APIs"), "Targets WPF");
            Link(project.Id, Platform(".NET", "Framework APIs resolved against Builder’s local .NET runtime."), "Targets .NET");
        }

        private void AddReferences(Project project, IReadOnlyDictionary<string, Project> projects)
        {
            foreach (var group in project.Xml.Elements().Where(e => e.Name.LocalName == "ItemGroup"))
            foreach (var item in group.Elements())
            {
                token.ThrowIfCancellationRequested();
                var include = ((string?)item.Attribute("Include"))?.Trim();
                if (string.IsNullOrEmpty(include)) continue;
                var conditional = group.Attribute("Condition") is not null || item.Attribute("Condition") is not null;
                if (item.Name.LocalName == "ProjectReference")
                {
                    if (!conditional && LiteralPath(include))
                    {
                        try
                        {
                            var path = Path.GetFullPath(include, Path.GetDirectoryName(project.Path)!);
                            if (projects.TryGetValue(path, out var target))
                            {
                                if (!item.Elements().Any(e => e.Name.LocalName == "ReferenceOutputAssembly" && e.Value.Equals("false", StringComparison.OrdinalIgnoreCase)))
                                    project.References.Add(target);
                                Link(project.Id, target.Id, "References");
                                continue;
                            }
                        }
                        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { }
                    }
                    partial = true;
                }
                else if (item.Name.LocalName is "PackageReference" or "FrameworkReference" && LiteralPath(include))
                {
                    var version = (string?)item.Attribute("Version") ?? item.Elements().FirstOrDefault(e => e.Name.LocalName == "Version")?.Value;
                    var qualifier = conditional ? " · conditional declaration" : "";
                    if (item.Name.LocalName == "PackageReference")
                    {
                        var id = "package:" + include.ToUpperInvariant() + ":" + version;
                        DependencyGroup();
                        Add(new(id, Dependencies, include, MapKind.Package, $"NuGet declaration{(string.IsNullOrWhiteSpace(version) ? "" : " · " + version)}. Package binaries and internals aren’t indexed."));
                        var location = (IXmlLineInfo)item;
                        var declaration = $"{id}:{project.Id}:{location.LineNumber}:{location.LinePosition}";
                        Add(new(declaration, id, project.Name, MapKind.Declaration, "Declared by " + project.Name + qualifier,
                            new(project.Path, Math.Max(1, location.LineNumber), Math.Max(1, location.LinePosition))));
                        Link(declaration, project.Id, "Declared by");
                        Link(project.Id, id, "Declares package" + qualifier);
                    }
                    else Link(project.Id, Platform(include, "Framework reference declared in project metadata."), "Declares framework" + qualifier);
                }
            }
        }

        private void AddSources(string[] paths, Dictionary<string, Project[]> directories)
        {
            var count = 0;
            long bytes = 0;
            foreach (var path in paths.Where(p => Extension(p, ".cs")))
            {
                token.ThrowIfCancellationRequested();
                Project[]? owners = null;
                for (var directory = Path.GetDirectoryName(path)!; Within(root, directory); directory = Path.GetDirectoryName(directory)!)
                    if (directories.TryGetValue(directory, out owners) || directory == root) break;
                if (owners is null) continue;
                if (count >= MaxSources || bytes >= MaxSourceBytes) { partial = true; break; }
                try
                {
                    using var stream = workspace.OpenForScan(path);
                    if (stream.Length > MaxFileBytes || bytes + stream.Length > MaxSourceBytes) { partial = true; continue; }
                    bytes += stream.Length;
                    count++;
                    var source = TextDocument.Read(stream, token).Text;
                    var tree = CSharpSyntaxTree.ParseText(source, ParseOptions, path, cancellationToken: token);
                    // Default SDK directory ownership only; project item globs and conditional compilation aren't evaluated.
                    foreach (var owner in owners)
                    {
                        if (owner.Property("EnableDefaultCompileItems")?.Equals("false", StringComparison.OrdinalIgnoreCase) != true) owner.Trees.Add(tree);
                        else partial = true;
                    }
                }
                catch (Exception error) when (MainWindow.IsFileError(error)) { partial = true; }
            }
        }

        private CSharpCompilation? Compile(Project project, HashSet<Project> path)
        {
            token.ThrowIfCancellationRequested();
            if (project.Compilation is not null) return project.Compilation;
            if (!path.Add(project)) { partial = true; return null; }
            foreach (var dependency in project.References)
                if (Compile(dependency, path) is not null)
                {
                    if (dependency.CompilationReferences.Contains(project)) { partial = true; continue; }
                    project.CompilationReferences.Add(dependency);
                    project.CompilationReferences.UnionWith(dependency.CompilationReferences);
                }
            path.Remove(project);
            var refs = Framework.Value.Concat(project.CompilationReferences.Select(p => p.Compilation!.ToMetadataReference()));
            IEnumerable<SyntaxTree> trees = project.Trees;
            if (project.Property("ImplicitUsings") is { } implicitUsings &&
                (implicitUsings.Equals("enable", StringComparison.OrdinalIgnoreCase) || implicitUsings.Equals("true", StringComparison.OrdinalIgnoreCase)))
                trees = trees.Append(CSharpSyntaxTree.ParseText("global using System; global using System.Collections.Generic; global using System.IO; global using System.Linq; global using System.Net.Http; global using System.Threading; global using System.Threading.Tasks;", ParseOptions, cancellationToken: token));
            return project.Compilation = CSharpCompilation.Create(project.Assembly, trees, refs,
                new CSharpCompilationOptions(project.Executable ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary));
        }

        private void IndexSymbols(Project project, bool calls)
        {
            if (project.Compilation is not { } compilation) return;
            foreach (var tree in project.Trees)
            {
                token.ThrowIfCancellationRequested();
                var semantic = compilation.GetSemanticModel(tree);
                foreach (var syntax in tree.GetRoot(token).DescendantNodes(n => n is not (AttributeListSyntax or UsingDirectiveSyntax)))
                {
                    token.ThrowIfCancellationRequested();
                    if (!calls)
                    {
                        if (syntax is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax && semantic.GetDeclaredSymbol(syntax, token) is INamedTypeSymbol type)
                            EnsureType(type, project);
                        else if (syntax is BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax && semantic.GetDeclaredSymbol(syntax, token) is IMethodSymbol method)
                            EnsureMethod(method, project);
                    }
                    else if (syntax is InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax)
                    {
                        if (semantic.GetSymbolInfo(syntax, token).Symbol is not IMethodSymbol target) continue;
                        var source = syntax.Ancestors().FirstOrDefault(n => n is BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax or GlobalStatementSyntax);
                        var caller = source switch
                        {
                            GlobalStatementSyntax global => TopLevel(project, global),
                            not null when semantic.GetDeclaredSymbol(source, token) is IMethodSymbol method => EnsureMethod(method, project),
                            _ => null,
                        };
                        if (caller is null) continue;
                        target = (target.ReducedFrom ?? target).OriginalDefinition;
                        var id = SymbolId(target);
                        if (nodes.ContainsKey(id)) Link(caller, id, "Calls");
                        else if (target.ContainingAssembly is { } assembly && !byAssembly.ContainsKey(assembly.Name))
                            Link(caller, PlatformMethod(target, assembly.Name), "Calls");
                    }
                    else if (syntax is BaseTypeDeclarationSyntax && semantic.GetDeclaredSymbol(syntax, token) is INamedTypeSymbol type)
                    {
                        var from = SymbolId(type);
                        if (type.BaseType is { } parent && nodes.ContainsKey(SymbolId(parent))) Link(from, SymbolId(parent), "Inherits");
                        foreach (var contract in type.Interfaces)
                            if (nodes.ContainsKey(SymbolId(contract))) Link(from, SymbolId(contract), type.TypeKind == TypeKind.Interface ? "Inherits" : "Implements");
                    }
                }
            }
        }

        private string TopLevel(Project project, GlobalStatementSyntax syntax)
        {
            var parent = project.Id + ":top-level";
            Add(new(parent, project.Id, Path.GetFileName(syntax.SyntaxTree.FilePath), MapKind.Type, "Top-level C# code"));
            var id = parent + ":entry";
            Add(new(id, parent, "Top-level statements", MapKind.Function, "Synthesized entry point", Source(syntax.GetLocation())));
            return id;
        }

        private string EnsureType(INamedTypeSymbol type, Project project)
        {
            var id = SymbolId(type);
            if (nodes.ContainsKey(id)) return id;
            var parent = type.ContainingType is { } container ? EnsureType(container, project) : project.Id;
            Add(new(id, parent, type.Name, MapKind.Type, type.ToDisplayString(), Source(type.Locations.FirstOrDefault(l => l.IsInSource))));
            return id;
        }

        private string EnsureMethod(IMethodSymbol method, Project project)
        {
            var id = SymbolId(method);
            if (nodes.ContainsKey(id)) return id;
            var parent = EnsureType(method.ContainingType, project);
            Add(new(id, parent, Signature(method), MapKind.Function, method.ContainingType.ToDisplayString(), Source(method.Locations.FirstOrDefault(l => l.IsInSource))));
            return id;
        }

        private string PlatformMethod(IMethodSymbol target, string assembly)
        {
            var desktop = assembly is "PresentationCore" or "PresentationFramework" or "WindowsBase" or "System.Xaml" or "WindowsFormsIntegration" or "System.Windows.Forms";
            var group = Platform(desktop ? "Windows Desktop" : ".NET", desktop ? "WPF and Windows Desktop APIs" : "Framework APIs resolved against Builder’s local .NET runtime.");
            var type = target.ContainingType;
            var typeId = "api:" + SymbolId(type);
            Add(new(typeId, group, type.Name, MapKind.Api, type.ToDisplayString() + " · " + assembly));
            var id = "api:" + SymbolId(target);
            Add(new(id, typeId, Signature(target), MapKind.Api, type.ToDisplayString()));
            return id;
        }

        private void DependencyGroup() => Add(new(Dependencies, WhiteboardGraph.Root, "External dependencies", MapKind.Group, "Read-only packages and platform APIs."));
        private string Platform(string name, string detail)
        {
            DependencyGroup();
            var id = "platform:" + name;
            Add(new(id, Dependencies, name, MapKind.Platform, detail));
            return id;
        }

        private void Add(MapNode node)
        {
            if (nodes.ContainsKey(node.Id)) return;
            if (nodes.Count >= MaxNodes || node.Parent is not null && !nodes.ContainsKey(node.Parent)) { partial = true; return; }
            nodes.Add(node.Id, node);
        }

        private void Link(string from, string to, string verb)
        {
            if (!nodes.ContainsKey(from) || !nodes.ContainsKey(to)) return;
            var edge = new MapEdge(from, to, verb);
            if (edges.TryGetValue(edge, out var count))
            {
                // Each resolved invocation is a distinct call site. Declaration and hierarchy passes may revisit the same relation.
                if (verb == "Calls") edges[edge] = count + 1;
                return;
            }
            if (edges.Count >= MaxEdges) { partial = true; return; }
            edges.Add(edge, 1);
        }
    }

    private static MapSource? Source(Location? location)
    {
        if (location is null || !location.IsInSource) return null;
        var span = location.GetLineSpan(); // Physical file, not a project-supplied #line path.
        return new(span.Path, span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1);
    }

    private static string SymbolId(ISymbol symbol)
    {
        symbol = symbol.OriginalDefinition;
        var location = symbol.Locations.FirstOrDefault(l => l.IsInSource);
        var declaration = symbol is IMethodSymbol { MethodKind: MethodKind.LocalFunction } ? null : symbol.GetDocumentationCommentId();
        return symbol.ContainingAssembly?.Name + ":" + (declaration ?? $"{symbol.Kind}:{location?.SourceTree?.FilePath}:{location?.SourceSpan.Start}:{symbol.Name}");
    }

    private static string Signature(IMethodSymbol method) =>
        (method.MethodKind is MethodKind.Constructor or MethodKind.StaticConstructor ? method.ContainingType.Name : method.Name) +
        (method.Arity == 0 ? "" : "<" + string.Join(", ", method.TypeParameters.Select(p => p.Name)) + ">") +
        "(" + string.Join(", ", method.Parameters.Select(p => (p.RefKind == RefKind.None ? "" : p.RefKind.ToString().ToLowerInvariant() + " ") + p.Type.ToDisplayString(ParameterDisplay))) + ")";

    private static string? Property(XElement? xml, string name) => xml?.Elements().Where(g => g.Name.LocalName == "PropertyGroup" && g.Attribute("Condition") is null)
        .SelectMany(g => g.Elements()).Where(e => e.Name.LocalName == name && e.Attribute("Condition") is null)
        .Select(e => e.Value.Trim()).LastOrDefault(v => v.Length > 0 && !v.Contains('$'));

    private static bool Extension(string path, string suffix) => Path.GetExtension(path).Equals(suffix, StringComparison.OrdinalIgnoreCase);
    private static bool IsBaseCompose(string path) => ComposeAnalysis.Supports(path) && !Path.GetFileNameWithoutExtension(path).EndsWith(".override", StringComparison.OrdinalIgnoreCase);
    private static bool Within(string root, string path) => path == root || path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    private static bool LiteralPath(string value) => value.IndexOfAny(['$', '%', '@', '*', '?', ';', ':']) < 0;

    private static MetadataReference[] FrameworkReferences()
    {
        var runtime = Path.TrimEndingDirectorySeparator(RuntimeEnvironment.GetRuntimeDirectory());
        var desktop = Path.GetDirectoryName(typeof(System.Windows.Window).Assembly.Location);
        var trusted = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        return trusted.Where(file => Path.GetDirectoryName(file) is { } directory &&
            (directory.Equals(runtime, StringComparison.OrdinalIgnoreCase) || desktop is not null && directory.Equals(desktop, StringComparison.OrdinalIgnoreCase) && !directory.Equals(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(file => (MetadataReference)MetadataReference.CreateFromFile(file)).ToArray();
    }
}
