using System.Xml;
using System.Xml.Linq;
using Builder.Extensions.Api;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Builder.Extensions.CSharp;

/// <summary>
/// Projects, namespaces, types and members, read from project files and source text. It never evaluates,
/// restores or builds anything, so unusual build settings (conditions, imports, globs) aren't reflected.
/// </summary>
internal sealed class CSharpCodeStructure : ICodeStructureProvider
{
    private const int MaxEntries = 40000, MaxProjects = 96, MaxSourcesPerProject = 2000, MaxSources = 8000, MaxFileLength = 512 * 1024;
    private const int MaxItems = 60000;
    private static readonly CSharpParseOptions Parsing = new(LanguageVersion.Preview, DocumentationMode.None);

    private readonly object gate = new();
    private readonly CancellationTokenSource disposed = new();
    private readonly Dictionary<string, string> unsaved = new(StringComparer.Ordinal);
    // Only the build task touches these, and builds never overlap.
    private readonly Dictionary<string, (string Text, SyntaxTree? Tree)> read = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Declared> declared = new(StringComparer.Ordinal);
    private WorkspaceFiles? listing;
    // What the next build has to look at: the whole folder, or just these files.
    private readonly HashSet<string> changed = new(StringComparer.Ordinal);
    private bool rescan = true;
    private IExtensionWorkspace? folder;
    private IExtensionGrant? grant;
    private Task latest = Task.CompletedTask;
    private bool queued;
    private int retrySeconds = 1;
    private volatile Model model = Model.Empty;

    public event Action? ModelChanged;

    private sealed record Project(CodeGroup Group, List<CodeGroup> Namespaces, List<CodeItem> Items, List<CodeLink> Links);
    // A project's declarations, and the parsed files they came from.
    private sealed record Declared(SyntaxTree[] Trees, Project Project, bool Partial);
    private sealed record Model(CodeGroupDetail Top, IReadOnlyDictionary<string, Project> Projects)
    {
        internal static readonly Model Empty = new(new([], [], [], null), new Dictionary<string, Project>());

        internal bool SameAs(Model other) => Same(Top, other.Top) && Projects.Count == other.Projects.Count &&
            Projects.All(pair => other.Projects.TryGetValue(pair.Key, out var project) &&
                pair.Value.Namespaces.SequenceEqual(project.Namespaces) && pair.Value.Items.SequenceEqual(project.Items) &&
                pair.Value.Links.SequenceEqual(project.Links));

        private static bool Same(CodeGroupDetail a, CodeGroupDetail b) =>
            a.Notice == b.Notice && a.Groups.SequenceEqual(b.Groups) && a.Links.SequenceEqual(b.Links);
    }

    public void Start(IExtensionWorkspace folder, IExtensionGrant grant)
    {
        this.folder = folder;
        this.grant = grant;
        Invalidate();
    }

    public void FilesChanged(IReadOnlyList<string> paths)
    {
        lock (gate)
        {
            if (paths.Count == 0) rescan = true;
            foreach (var path in paths)
            {
                if (folder?.Resolve(path) is { } full) changed.Add(full);
                else rescan = true;
            }
        }
        Invalidate();
    }

    public void DocumentChanged(string path, string? text)
    {
        if (folder?.Resolve(path) is not { } full || !CSharpProjectFiles.IsSource(full)) return;
        lock (gate)
        {
            if (text is null) { if (!unsaved.Remove(full)) return; }
            else
            {
                if (unsaved.TryGetValue(full, out var previous) && previous == text) return;
                unsaved[full] = text;
            }
            changed.Add(full);
        }
        Invalidate();
    }

    public async Task<CodeGroupDetail> ListGroupsAsync(CancellationToken cancellation) => (await CurrentAsync(cancellation)).Top;

    public async Task<CodeGroupDetail?> DescribeGroupAsync(string groupId, CancellationToken cancellation)
    {
        var current = await CurrentAsync(cancellation);
        return current.Projects.TryGetValue(groupId, out var project)
            ? new(project.Namespaces, project.Items, project.Links, current.Top.Notice) : null;
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed.IsCancellationRequested) return;
            disposed.Cancel();
            unsaved.Clear();
        }
        model = Model.Empty;
    }

    private async Task<Model> CurrentAsync(CancellationToken cancellation)
    {
        Task pending;
        lock (gate) pending = latest;
        await pending.WaitAsync(cancellation).ConfigureAwait(false);
        return grant?.IsGranted == true && !disposed.IsCancellationRequested ? model : Model.Empty;
    }

    private void Invalidate()
    {
        lock (gate)
        {
            if (queued || folder is null || disposed.IsCancellationRequested) return;
            queued = true;
            latest = latest.ContinueWith(_ => Update(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    private void Update()
    {
        Dictionary<string, string> edits;
        HashSet<string> dirty;
        bool everything;
        var token = disposed.Token;
        if (token.IsCancellationRequested || !grant!.IsGranted) return;
        lock (gate)
        {
            queued = false;
            edits = new(unsaved, StringComparer.Ordinal);
            dirty = new(changed, StringComparer.Ordinal);
            everything = rescan;
            changed.Clear();
            rescan = false;
        }
        var locked = false;
        Model next;
        try { next = Build(edits, everything, dirty, ref locked, token); }
        catch (OperationCanceledException) { return; }
        // In particular, a replaced folder must not keep exposing the old model.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            read.Clear();
            declared.Clear();
            listing = null;
            lock (gate) rescan = true;
            next = Model.Empty with { Top = new([], [], [], "Couldn’t read this folder. Reopen it to try again.") };
        }
        var differs = false;
        grant.TryUse(() =>
        {
            differs = !next.SameAs(model);
            model = next;
        });
        if (differs && !token.IsCancellationRequested) ModelChanged?.Invoke();
        if (!locked) { retrySeconds = 1; return; }
        // Releasing a sharing lock may not produce a change notification.
        var delay = TimeSpan.FromSeconds(retrySeconds);
        retrySeconds = Math.Min(retrySeconds * 2, 30);
        _ = Task.Delay(delay, token).ContinueWith(_ => FilesChanged([]), token,
            TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
    }

    // Whether the changes can add or remove files, rather than only alter ones already listed.
    private bool NeedsListing(IEnumerable<string> paths, IReadOnlyList<string> listed)
    {
        var known = listed.ToHashSet(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            var relative = Path.GetRelativePath(folder!.Root, path);
            if (!CSharpProjectFiles.AffectsStructure(relative, structural: true)) continue;
            if (known.Contains(path))
            {
                if (!File.Exists(path)) return true;
            }
            // A new input, a directory that arrived, or a directory that left with inputs in it.
            else if (Directory.Exists(path) ||
                CSharpProjectFiles.IsStructureInput(Path.GetFileName(path)) && File.Exists(path) ||
                listed.Any(file => file.StartsWith(path + Path.DirectorySeparatorChar,
                    StringComparison.Ordinal))) return true;
        }
        return false;
    }

    private Model Build(Dictionary<string, string> edits, bool everything, HashSet<string> dirty,
        ref bool locked, CancellationToken token)
    {
        using var root = folder!.HoldRoot();
        if (everything || listing is null || NeedsListing(dirty, listing.Paths))
        {
            // A moved or replaced directory can bring different files under names already read.
            if (!everything && listing is not null) everything = dirty.Any(Directory.Exists);
            listing = folder.ListFiles(CSharpProjectFiles.IsStructureInput,
                CSharpProjectFiles.SkipDirectory, MaxEntries, token);
            foreach (var gone in read.Keys.Except(listing.Paths, StringComparer.Ordinal).ToArray())
                read.Remove(gone);
        }
        var partial = !listing.Complete;
        // Forget what changed, so that it's read again. Everything else is used as last read.
        if (everything) dirty.UnionWith(read.Keys);

        var manifests = listing.Paths.Where(CSharpProjectFiles.IsProject).ToArray();
        var props = new Dictionary<string, XElement?>(StringComparer.Ordinal);
        var found = new Dictionary<string, (string Path, XElement Xml, XElement? Defaults)>(StringComparer.Ordinal);
        foreach (var path in manifests.Take(MaxProjects))
        {
            if (Xml(path, dirty, ref locked, ref partial, token) is not { } xml ||
                xml.Name.LocalName != "Project") continue;
            XElement? defaults = null;
            for (var parent = Path.GetDirectoryName(path)!; parent.Length >= folder.Root.Length; parent = Path.GetDirectoryName(parent)!)
            {
                var candidate = Path.Combine(parent, "Directory.Build.props");
                if (!props.TryGetValue(candidate, out defaults))
                    props[candidate] = defaults = listing.Paths.Contains(candidate)
                        ? Xml(candidate, dirty, ref locked, ref partial, token) : null;
                if (defaults is not null || parent == folder.Root) break;
            }
            found.Add(path, (path, xml, defaults));
        }
        if (manifests.Length > MaxProjects) partial = true;

        // A discovered manifest is a source ownership boundary even when it cannot produce a group.
        var projectDirectories = manifests.Select(path => Path.GetDirectoryName(path)!).ToHashSet(StringComparer.Ordinal);
        var sources = listing.Paths.Where(CSharpProjectFiles.IsSource).ToArray();
        var projects = new Dictionary<string, Project>(StringComparer.Ordinal);
        var links = new List<CodeLink>();
        int sourceCount = 0, itemCount = 0;
        foreach (var (path, xml, defaults) in found.Values)
        {
            token.ThrowIfCancellationRequested();
            string? Setting(string name) => Property(xml, name) ?? Property(defaults, name);
            var name = Path.GetFileNameWithoutExtension(path);
            var test = bool.TryParse(Setting("IsTestProject"), out var marked) ? marked
                : name.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase);
            var target = Setting("TargetFramework") ?? Setting("TargetFrameworks");
            var relative = Path.GetRelativePath(folder.Root, path);
            var project = new Project(new("project:" + path, null, name, test ? "C# test project" : "C# project",
                target is null ? relative : target + " · " + relative, new(path), test), [], [], []);
            projects.Add(project.Group.Id, project);
            AddReferences(path, xml, found.ContainsKey, links, ref partial);

            if (Setting("EnableDefaultCompileItems")?.Equals("false", StringComparison.OrdinalIgnoreCase) == true)
            {
                partial = true;
                continue;
            }
            var directory = Path.GetDirectoryName(path)!;
            var trees = new List<SyntaxTree>();
            foreach (var source in sources.Where(source => Owner(source, directory, projectDirectories) == directory))
            {
                token.ThrowIfCancellationRequested();
                if (trees.Count == MaxSourcesPerProject || sourceCount == MaxSources) { partial = true; break; }
                if (Tree(source, edits, dirty, ref locked, ref partial, token) is not { } tree)
                    continue;
                trees.Add(tree);
                sourceCount++;
            }
            // Unchanged files declare what they did before, so binding them again is wasted work.
            if (declared.TryGetValue(project.Group.Id, out var last) && !last.Partial &&
                itemCount + last.Project.Items.Count <= MaxItems && last.Trees.SequenceEqual(trees))
            {
                projects[project.Group.Id] = last.Project with { Group = project.Group };
                itemCount += last.Project.Items.Count;
                continue;
            }
            var truncated = false;
            Declare(project, trees, ref itemCount, ref truncated, token);
            partial |= truncated;
            declared[project.Group.Id] = new([.. trees], project, truncated);
        }

        var groups = projects.Values.Select(project => project.Group).ToArray();
        var notice = groups.Length == 0 ? "No C# project files found in this folder."
            : partial ? "Partial map: some files, references, or scan limits prevented complete coverage." : null;
        foreach (var gone in declared.Keys.Except(projects.Keys, StringComparer.Ordinal).ToArray())
            declared.Remove(gone);
        return new(new(groups, [], links.Distinct().ToArray(), notice), projects);
    }

    private static string? Owner(string source, string directory, HashSet<string> projectDirectories)
    {
        var owner = Path.GetDirectoryName(source)!;
        if (!owner.StartsWith(directory, StringComparison.Ordinal) ||
            owner.Length != directory.Length && owner[directory.Length] != Path.DirectorySeparatorChar) return null;
        while (owner != directory && !projectDirectories.Contains(owner)) owner = Path.GetDirectoryName(owner)!;
        return owner;
    }

    private static void AddReferences(string path, XElement xml, Func<string, bool> known, List<CodeLink> links, ref bool partial)
    {
        foreach (var group in xml.Elements().Where(e => e.Name.LocalName == "ItemGroup"))
        foreach (var item in group.Elements().Where(e => e.Name.LocalName == "ProjectReference"))
        {
            var include = ((string?)item.Attribute("Include"))?.Trim();
            if (string.IsNullOrEmpty(include)) continue;
            if (group.Attribute("Condition") is null && item.Attribute("Condition") is null &&
                include.IndexOfAny(['$', '%', '@', '*', '?', ';', ':']) < 0)
            {
                try
                {
                    var target = Path.GetFullPath(include, Path.GetDirectoryName(path)!);
                    if (known(target))
                    {
                        links.Add(new("project:" + path, "project:" + target, CodeLinkKind.References));
                        continue;
                    }
                }
                catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { }
            }
            partial = true;
        }
    }

    // Returns the current text, or the last text read while another program has the file locked.
    private string? Text(string path, ref bool locked, ref bool partial, CancellationToken token)
    {
        using (var source = folder!.HoldSource(path, MaxFileLength, token))
            if (source is not null) return source.Text;
        try { using var held = folder.HoldFile(path); }
        catch (IOException)
        {
            locked = partial = true;
            return read.TryGetValue(path, out var saved) ? saved.Text : null;
        }
        partial = true;
        return null;
    }

    private XElement? Xml(string path, HashSet<string> dirty, ref bool locked, ref bool partial,
        CancellationToken token)
    {
        var text = !dirty.Contains(path) && read.TryGetValue(path, out var saved) ? saved.Text
            : Text(path, ref locked, ref partial, token);
        if (text is null)
        {
            read.Remove(path);
            return null;
        }
        read[path] = (text, null);
        try
        {
            using var reader = XmlReader.Create(new StringReader(text),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            return XElement.Load(reader);
        }
        catch (XmlException)
        {
            partial = true;
            return null;
        }
    }

    private SyntaxTree? Tree(string path, Dictionary<string, string> edits, HashSet<string> dirty,
        ref bool locked, ref bool partial, CancellationToken token)
    {
        var cached = read.TryGetValue(path, out var saved) && saved.Tree is not null;
        if (!edits.TryGetValue(path, out var text))
        {
            if (cached && !dirty.Contains(path)) return saved.Tree;
            if ((text = Text(path, ref locked, ref partial, token)) is null)
            {
                read.Remove(path);
                return null;
            }
        }
        if (cached && saved.Text == text) return saved.Tree;
        var tree = CSharpSyntaxTree.ParseText(text, Parsing, path, cancellationToken: token);
        read[path] = (text, tree);
        return tree;
    }

    private static string? Property(XElement? xml, string name) => xml?.Elements()
        .Where(g => g.Name.LocalName == "PropertyGroup" && g.Attribute("Condition") is null)
        .SelectMany(g => g.Elements()).Where(e => e.Name.LocalName == name && e.Attribute("Condition") is null)
        .Select(e => e.Value.Trim()).LastOrDefault(v => v.Length > 0 && !v.Contains('$'));

    // A compilation without references is enough to bind the names a project declares itself.
    private static void Declare(Project project, List<SyntaxTree> trees, ref int count, ref bool partial, CancellationToken token)
    {
        var compilation = CSharpCompilation.Create(null, trees); // A file name needn't be a valid assembly name.
        var types = new Dictionary<INamedTypeSymbol, string>(SymbolEqualityComparer.Default);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var namespaces = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tree in trees)
        {
            var semantics = compilation.GetSemanticModel(tree);
            foreach (var declaration in tree.GetRoot(token).DescendantNodes(node => node is not (BlockSyntax or ArrowExpressionClauseSyntax))
                .OfType<MemberDeclarationSyntax>())
            {
                if (declaration is not (BaseTypeDeclarationSyntax or DelegateDeclarationSyntax) ||
                    semantics.GetDeclaredSymbol(declaration, token) is not INamedTypeSymbol type) continue;
                if (!types.TryGetValue(type, out var id))
                {
                    if (count == MaxItems) { partial = true; return; }
                    var parent = type.ContainingType is { } outer && types.TryGetValue(outer, out var outerId) ? outerId : Namespace(type);
                    id = project.Group.Id + ":type:" + type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + "`" + type.Arity;
                    if (!ids.Add(id)) continue;
                    types.Add(type, id);
                    var shortName = type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
                    if (type.ContainingType is not null) shortName = shortName[(shortName.LastIndexOf('.') + 1)..];
                    var (kind, location) = Declaration(declaration);
                    project.Items.Add(new(id, parent, shortName, CodeItemShape.Type, kind, "", location));
                    count++;
                }
                if (declaration is TypeDeclarationSyntax container) Members(container, id, ref count, ref partial);
                else if (declaration is EnumDeclarationSyntax values)
                    foreach (var value in values.Members) Add(value, id, value.Identifier, "", CodeItemShape.Member, "Enum value", ref count, ref partial);
            }
        }
        foreach (var (type, id) in types.OrderBy(pair => pair.Value, StringComparer.Ordinal))
        {
            if (type.BaseType is { } parent && types.TryGetValue(parent.OriginalDefinition, out var parentId))
                project.Links.Add(new(id, parentId, CodeLinkKind.Inherits));
            foreach (var contract in type.Interfaces)
                if (types.TryGetValue(contract.OriginalDefinition, out var contractId))
                    project.Links.Add(new(id, contractId, type.TypeKind == TypeKind.Interface ? CodeLinkKind.Inherits : CodeLinkKind.Implements));
        }

        string Namespace(INamedTypeSymbol type)
        {
            if (type.ContainingNamespace is not { IsGlobalNamespace: false } space) return project.Group.Id;
            var name = space.ToDisplayString();
            var id = project.Group.Id + ":namespace:" + name;
            if (namespaces.Add(id)) project.Namespaces.Add(new(id, project.Group.Id, name, "Namespace", ""));
            return id;
        }

        void Members(TypeDeclarationSyntax type, string id, ref int count, ref bool partial)
        {
            foreach (var member in type.Members)
                switch (member)
                {
                    case MethodDeclarationSyntax method:
                        Add(method, id, method.Identifier, Parameters(method.ParameterList), CodeItemShape.Function, "Method", ref count, ref partial);
                        break;
                    case ConstructorDeclarationSyntax constructor:
                        Add(constructor, id, constructor.Identifier, Parameters(constructor.ParameterList), CodeItemShape.Function, "Constructor", ref count, ref partial);
                        break;
                    case PropertyDeclarationSyntax property:
                        Add(property, id, property.Identifier, "", CodeItemShape.Member, "Property", ref count, ref partial);
                        break;
                    case EventDeclarationSyntax declared:
                        Add(declared, id, declared.Identifier, "", CodeItemShape.Member, "Event", ref count, ref partial);
                        break;
                    case BaseFieldDeclarationSyntax field:
                        foreach (var variable in field.Declaration.Variables)
                            Add(variable, id, variable.Identifier, "", CodeItemShape.Member,
                                field is EventFieldDeclarationSyntax ? "Event" : "Field", ref count, ref partial);
                        break;
                }
        }

        void Add(SyntaxNode node, string parent, SyntaxToken identifier, string parameters, CodeItemShape shape, string kind,
            ref int count, ref bool partial)
        {
            if (identifier.ValueText.Length == 0) return;
            if (count == MaxItems) { partial = true; return; }
            var name = identifier.ValueText + parameters;
            // Position changes when unrelated declarations are edited, so it isn't part of the identity.
            var id = parent + ":member:" + name;
            for (var i = 2; !ids.Add(id); i++) id = parent + ":member:" + name + ":" + i;
            project.Items.Add(new(id, parent, name, shape, kind, "", Location(identifier)));
            count++;
        }

        static string Parameters(ParameterListSyntax list) =>
            "(" + string.Join(", ", list.Parameters.Select(p => p.Type?.ToString() ?? p.Identifier.ValueText)) + ")";

        static CodeLocation Location(SyntaxToken token)
        {
            var span = token.GetLocation().GetLineSpan();
            return new(span.Path, span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1);
        }

        static (string Kind, CodeLocation Location) Declaration(MemberDeclarationSyntax declaration) => declaration switch
        {
            ClassDeclarationSyntax c => ("Class", Location(c.Identifier)),
            StructDeclarationSyntax s => ("Struct", Location(s.Identifier)),
            InterfaceDeclarationSyntax i => ("Interface", Location(i.Identifier)),
            RecordDeclarationSyntax r => (r.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword) ? "Record struct" : "Record", Location(r.Identifier)),
            EnumDeclarationSyntax e => ("Enum", Location(e.Identifier)),
            DelegateDeclarationSyntax d => ("Delegate", Location(d.Identifier)),
            var other => ("Type", Location(other.GetFirstToken())),
        };
    }
}
