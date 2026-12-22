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

    internal sealed record Overview(WhiteboardGraph Graph, Func<CancellationToken, WhiteboardGraph> IndexSources);

    internal static Overview ScanProjects(WhiteboardWorkspace workspace, CancellationToken token) => new ScanSession(workspace, token).ReadProjects();

    private sealed class ScanSession(WhiteboardWorkspace initialWorkspace, CancellationToken initialToken)
    {
        private readonly string root = initialWorkspace.Root;
        private WhiteboardWorkspace workspace = initialWorkspace;
        private CancellationToken token = initialToken;
        private readonly Dictionary<string, MapNode> nodes = new(StringComparer.Ordinal);
        private readonly Dictionary<MapEdge, int> edges = [];
        private bool partial;

        internal Overview ReadProjects()
        {
            using (workspace.Pin(root)) { }
            Add(new(WhiteboardGraph.Root, null, Path.GetFileName(root) is { Length: > 0 } name ? name : root,
                MapKind.Workspace, "C# projects and their declared project references. Double-click a project to see its source files."));
            var paths = Discover();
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
                AddProject(project);
            }
            if (manifests.Length > MaxProjects) partial = true;
            foreach (var project in projects.Values)
                AddReferences(project, projects);
            var graph = Snapshot(projects.Count);
            return new(graph, cancellation => ReadSources(paths, projects.Values, cancellation));
        }

        // The view consumes this continuation once. Only the source pass mutates this session after publication.
        private WhiteboardGraph ReadSources(string[] paths, IReadOnlyCollection<Project> projects, CancellationToken cancellation)
        {
            token = cancellation;
            token.ThrowIfCancellationRequested();
            workspace = workspace.Fork(); // Keep manifest source jumps on the published snapshot while this pass writes file identities.
            using (workspace.Pin(root)) { }
            var projectDirectories = projects.GroupBy(p => Path.GetDirectoryName(p.Path)!, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
            AddSources(paths, projectDirectories);
            foreach (var project in projects) Compile(project, []);
            foreach (var project in projects) IndexSymbols(project, calls: false);
            foreach (var project in projects) IndexSymbols(project, calls: true);
            return Snapshot(projects.Count);
        }

        private WhiteboardGraph Snapshot(int projectCount)
        {
            token.ThrowIfCancellationRequested();
            using (workspace.Pin(root)) { } // Don't publish an earlier snapshot into a replacement workspace.
            return new(new Dictionary<string, MapNode>(nodes, StringComparer.Ordinal), edges.Select(pair => pair.Key with { Count = pair.Value }).OrderBy(e => e.From, StringComparer.Ordinal).ThenBy(e => e.To, StringComparer.Ordinal)
                .ThenBy(e => e.Verb, StringComparer.Ordinal).ToArray(), projectCount == 0
                    ? "No C# project files found in this folder."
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
                        else if (Extension(entry.Name, ".cs") || Extension(entry.Name, ".csproj") || entry.Name == "Directory.Build.props")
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
                return XElement.Load(reader);
            }
            catch (Exception error) when (error is IOException or XmlException or UnauthorizedAccessException) { partial = true; return null; }
        }

        private void AddProject(Project project)
        {
            var target = project.Property("TargetFramework") ?? project.Property("TargetFrameworks") ?? "C# project";
            Add(new(project.Id, WhiteboardGraph.Root, project.Name, MapKind.Project, target + " · " + Path.GetRelativePath(root, project.Path), new(project.Path)));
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
                        if (owner.Property("EnableDefaultCompileItems")?.Equals("false", StringComparison.OrdinalIgnoreCase) != true)
                        {
                            owner.Trees.Add(tree);
                            Add(new(FileId(owner, path), owner.Id, Path.GetFileName(path), MapKind.File,
                                Path.GetRelativePath(Path.GetDirectoryName(owner.Path)!, path), new(path)));
                        }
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
                var root = (CompilationUnitSyntax)tree.GetRoot(token);
                var firstGlobal = root.Members.OfType<GlobalStatementSyntax>().FirstOrDefault();
                var topLevel = firstGlobal is null ? null : TopLevel(project, firstGlobal, compilation.GetEntryPoint(token)?.ContainingType);
                var topLevelOwner = topLevel is null ? null : nodes.GetValueOrDefault(topLevel)?.Parent;
                foreach (var syntax in root.DescendantNodes())
                {
                    token.ThrowIfCancellationRequested();
                    if (!calls)
                    {
                        if (syntax is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax && semantic.GetDeclaredSymbol(syntax, token) is INamedTypeSymbol type)
                            EnsureType(type, project, tree);
                        else if (syntax is BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax && semantic.GetDeclaredSymbol(syntax, token) is IMethodSymbol method)
                            EnsureMethod(method, project, tree, TopLevelOwner(syntax));
                    }
                    else if (syntax is InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax)
                    {
                        if (semantic.GetSymbolInfo(syntax, token).Symbol is not IMethodSymbol target) continue;
                        var source = syntax.Ancestors().FirstOrDefault(n => n is BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax or GlobalStatementSyntax or BaseTypeDeclarationSyntax);
                        var caller = source switch
                        {
                            GlobalStatementSyntax => topLevel,
                            BaseTypeDeclarationSyntax declaration when semantic.GetDeclaredSymbol(declaration, token) is INamedTypeSymbol owner => TypeId(owner, tree),
                            not null when semantic.GetDeclaredSymbol(source, token) is IMethodSymbol method => EnsureMethod(method, project, tree, TopLevelOwner(source)),
                            _ => null,
                        };
                        if (caller is null) continue;
                        target = (target.ReducedFrom ?? target).OriginalDefinition;
                        var id = MethodId(target.PartialImplementationPart ?? target);
                        if (nodes.ContainsKey(id)) Link(caller, id, "Calls");
                        else if (target.ContainingType is { } targetType) Link(caller, TypeId(targetType, DeclarationTree(target, tree)), "Uses type");
                    }
                    else if (syntax is BaseTypeDeclarationSyntax { BaseList: { } bases } && semantic.GetDeclaredSymbol(syntax, token) is INamedTypeSymbol type)
                    {
                        var from = TypeId(type, tree);
                        foreach (var entry in bases.Types)
                            if (semantic.GetTypeInfo(entry.Type, token).Type is INamedTypeSymbol parent)
                                Link(from, TypeId(parent, tree), type.TypeKind != TypeKind.Interface && parent.TypeKind == TypeKind.Interface ? "Implements" : "Inherits");
                    }
                    else if (syntax is SimpleNameSyntax or ElementAccessExpressionSyntax or ElementBindingExpressionSyntax or ImplicitElementAccessSyntax)
                    {
                        var referenced = semantic.GetSymbolInfo(syntax, token).Symbol;
                        var target = referenced switch
                        {
                            INamedTypeSymbol named => named,
                            IAliasSymbol { Target: INamedTypeSymbol alias } => alias,
                            IMethodSymbol method when syntax is SimpleNameSyntax name && !IsInvokedName(name) => (method.ReducedFrom ?? method).ContainingType,
                            IPropertySymbol or IFieldSymbol or IEventSymbol => referenced.ContainingType,
                            _ => null,
                        };
                        if (target?.ContainingAssembly?.Name != project.Assembly) continue;
                        var owner = semantic.GetEnclosingSymbol(syntax.SpanStart, token);
                        var containing = owner as INamedTypeSymbol ?? owner?.ContainingType;
                        var declaration = syntax.FirstAncestorOrSelf<MemberDeclarationSyntax>(n => n is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax);
                        if (declaration is not null && semantic.GetDeclaredSymbol(declaration, token) is INamedTypeSymbol declared) containing = declared;
                        var from = containing is null ? null : TypeId(containing, tree);
                        if (syntax.FirstAncestorOrSelf<UsingDirectiveSyntax>() is not null || syntax.FirstAncestorOrSelf<AttributeListSyntax>()?.Target?.Identifier.ValueText is "assembly" or "module")
                            from = FileId(project, tree.FilePath);
                        if (topLevel is not null && syntax.FirstAncestorOrSelf<GlobalStatementSyntax>() is not null)
                        {
                            var local = syntax.FirstAncestorOrSelf<LocalFunctionStatementSyntax>();
                            from = local is not null && semantic.GetDeclaredSymbol(local, token) is IMethodSymbol method
                                ? SymbolId(method) : topLevel;
                        }
                        var targetTree = referenced is IMethodSymbol member ? DeclarationTree(member.ReducedFrom ?? member, tree) :
                            referenced is IPropertySymbol or IFieldSymbol or IEventSymbol ? DeclarationTree(referenced, tree) : tree;
                        var to = TypeId(target, targetTree);
                        if (from is not null && from != to) Link(from, to, "Uses type");
                    }
                }

                string? TopLevelOwner(SyntaxNode syntax) => topLevelOwner is not null && syntax is LocalFunctionStatementSyntax &&
                    syntax.FirstAncestorOrSelf<GlobalStatementSyntax>() is not null ? topLevelOwner : null;
            }
        }

        private string TopLevel(Project project, GlobalStatementSyntax syntax, INamedTypeSymbol? program)
        {
            var hasDeclaredProgram = program is not null && program.DeclaringSyntaxReferences.Any(reference => reference.SyntaxTree == syntax.SyntaxTree && reference.GetSyntax(token) is BaseTypeDeclarationSyntax);
            var parent = hasDeclaredProgram ? EnsureType(program!, project, syntax.SyntaxTree) : FileId(project, syntax.SyntaxTree.FilePath) + ":top-level";
            if (!hasDeclaredProgram)
                Add(new(parent, FileId(project, syntax.SyntaxTree.FilePath), "Top-level code", MapKind.Type, "Top-level C# code", Source(syntax.GetLocation())));
            var id = FileId(project, syntax.SyntaxTree.FilePath) + ":entry";
            Add(new(id, parent, "Top-level statements", MapKind.Function, "Synthesized entry point", Source(syntax.GetLocation())));
            return id;
        }

        private string EnsureType(INamedTypeSymbol type, Project project, SyntaxTree tree)
        {
            var id = TypeId(type, tree);
            if (nodes.ContainsKey(id)) return id;
            var source = Source(type.Locations.FirstOrDefault(l => l.SourceTree == tree && l.IsInSource));
            if (source is null) return id;
            Add(new(id, FileId(project, source.Path), type.Name, MapKind.Type, type.ToDisplayString(), source));
            if (type.ContainingType is { } container) Link(EnsureType(container, project, tree), id, "Contains type");
            return id;
        }

        private string EnsureMethod(IMethodSymbol method, Project project, SyntaxTree tree, string? owner)
        {
            var id = MethodId(method);
            if (nodes.ContainsKey(id)) return id;
            var parent = owner ?? EnsureType(method.ContainingType, project, tree);
            Add(new(id, parent, Signature(method), MapKind.Function, method.ContainingType.ToDisplayString(), Source(method.Locations.FirstOrDefault(l => l.IsInSource))));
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

    private static string FileId(Project project, string path) => project.Id + ":file:" + path;

    private static SyntaxTree DeclarationTree(ISymbol member, SyntaxTree fallback) =>
        member.OriginalDefinition.Locations.FirstOrDefault(l => l.IsInSource)?.SourceTree ?? fallback;

    private static string TypeId(INamedTypeSymbol type, SyntaxTree tree)
    {
        type = type.OriginalDefinition;
        var id = SymbolId(type);
        // A partial type has one card per declaring file. A bare reference prefers the
        // local declaration; outside those files, use Roslyn's first declaration.
        var primary = type.Locations.FirstOrDefault(l => l.IsInSource)?.SourceTree;
        return primary != tree && type.Locations.Any(l => l.SourceTree == tree) ? id + ":part:" + tree.FilePath : id;
    }

    private static string MethodId(IMethodSymbol method) => SymbolId(method) + (method.PartialDefinitionPart is null ? "" : ":implementation");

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
        for (var type = symbol as INamedTypeSymbol ?? symbol.ContainingType; type is not null; type = type.ContainingType)
            if (type.IsFileLocal) { declaration = null; break; }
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
    private static bool IsInvokedName(SimpleNameSyntax name)
    {
        var expression = name.Parent switch
        {
            MemberAccessExpressionSyntax access when access.Name == name => (ExpressionSyntax)access,
            MemberBindingExpressionSyntax binding => binding,
            _ => name,
        };
        return expression.Parent is InvocationExpressionSyntax invocation && invocation.Expression == expression;
    }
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
