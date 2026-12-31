using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
    private const int MaxItems = 60000, MaxLinks = 36000;
    private const long MaxCacheLength = 64 * 1024 * 1024;
    private static readonly CSharpParseOptions Parsing = new(LanguageVersion.Preview, DocumentationMode.None);
    // What a file declares depends on the code reading it, so a rebuilt extension starts over.
    private static readonly string CacheVersion =
        typeof(CSharpCodeStructure).Module.ModuleVersionId + " " +
        typeof(CSharpSyntaxTree).Module.ModuleVersionId;
    private static readonly JsonSerializerOptions CacheFormat = new()
        { RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true };

    private readonly object gate = new();
    private readonly CancellationTokenSource disposed = new();
    private readonly Dictionary<string, string> unsaved = new(StringComparer.Ordinal);
    // Only the build task touches these, and builds never overlap.
    private readonly Dictionary<string, Source> read = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Declared> declared = new(StringComparer.Ordinal);
    // The declarations of files as saved on disk, which outlive the session in the cache file.
    private Dictionary<string, Cached>? stored;
    private bool storedChanged;
    private string? cacheFile;
    private WorkspaceFiles? listing;
    // What the next build has to look at: the whole folder, or just these files.
    private readonly HashSet<string> changed = new(StringComparer.Ordinal);
    private bool rescan = true;
    private IExtensionWorkspace? folder;
    private IExtensionGrant? grant;
    // What callers wait for, and the work queue, which goes on to save the cache after that.
    private Task latest = Task.CompletedTask, work = Task.CompletedTask;
    private bool queued;
    private int retrySeconds = 1;
    private volatile Model model = Model.Empty;

    public event Action? ModelChanged;

    // How many times a project's declarations were worked out from its source.
    internal int Declarations { get; private set; }

    // Completes once there is nothing left to do, including what callers don't wait for.
    internal Task Settled { get { lock (gate) return work; } }

    private sealed record Project(CodeGroup Group, List<CodeGroup> Namespaces, List<CodeItem> Items, List<CodeLink> Links);
    // A file's text as last read, a hash of it, and the parsed form once something has needed it.
    private sealed record Source(string Text, string Hash, SyntaxTree? Tree = null);
    // A project's declarations, and the path and content of each file they came from.
    private sealed record Declared(string[] Inputs, Project Project, bool Partial);
    private sealed record Cached(string[] Inputs, List<CodeGroup> Namespaces, List<CodeItem> Items,
        List<CodeLink> Links);
    private sealed record Cache(string Version, Dictionary<string, Cached> Projects);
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

    public void Start(IExtensionWorkspace folder, IExtensionGrant grant, string? cacheFile = null)
    {
        this.cacheFile = cacheFile;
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
            var ready = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            latest = ready.Task;
            work = work.ContinueWith(_ => Work(ready), CancellationToken.None,
                TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    private void Work(TaskCompletionSource ready)
    {
        try { Update(); }
        catch (Exception error)
        {
            ready.SetException(error);
            return;
        }
        ready.SetResult();
        if (disposed.IsCancellationRequested || !grant!.IsGranted) return;
        SaveCache();
        ParseAhead(disposed.Token);
        if (Declarations == 0) WarmUp(disposed.Token);
    }

    // What each type stores, and which other types of the project it mentions.
    private static void LinkTypes(Project project, CSharpCompilation compilation,
        List<SyntaxTree> trees, Dictionary<INamedTypeSymbol, string> types, ref bool partial,
        CancellationToken token)
    {
        // Binding method bodies is slow, so a name that only one type here has means that type.
        var named = types.Keys.ToLookup(type => (type.Name, type.Arity));
        var links = new HashSet<CodeLink>();
        foreach (var tree in trees)
        {
            var semantics = compilation.GetSemanticModel(tree);
            var root = tree.GetRoot(token);
            foreach (var node in root.DescendantNodes())
            {
                token.ThrowIfCancellationRequested();
                switch (node)
                {
                    case FieldDeclarationSyntax field when !field.Modifiers.Any(
                        modifier => modifier.IsKind(SyntaxKind.StaticKeyword) ||
                            modifier.IsKind(SyntaxKind.ConstKeyword)):
                        Stores(field, field.Declaration.Type);
                        break;
                    case PropertyDeclarationSyntax property when IsStored(property):
                        Stores(property, property.Type);
                        break;
                    case RecordDeclarationSyntax { ParameterList: { } parameters }:
                        foreach (var parameter in parameters.Parameters)
                            if (parameter.Type is { } type) Stores(node, type);
                        break;
                    case SimpleNameSyntax name when Mentioned(name) is { } to:
                        if (Owner(name) is { } from && from != to)
                            Link(from, to, CodeLinkKind.Uses);
                        break;
                }
            }

            string? Owner(SyntaxNode node) =>
                node.FirstAncestorOrSelf<MemberDeclarationSyntax>(member =>
                    member is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax)
                    is { } declaration &&
                semantics.GetDeclaredSymbol(declaration, token) is INamedTypeSymbol type &&
                types.TryGetValue(type, out var id) ? id : null;

            // The type of this project that a name written in the code stands for, if any.
            string? Mentioned(SimpleNameSyntax name)
            {
                var text = name.Identifier.ValueText;
                if (name.Parent is AttributeSyntax) text += "Attribute";
                var candidates = named[(text, name.Arity)];
                if (!candidates.Any()) return null;
                // Only where a type can be written, including before a static member.
                if (!SyntaxFacts.IsInNamespaceOrTypeContext(name) &&
                    name.Parent is not AttributeSyntax &&
                    !(name.Parent is MemberAccessExpressionSyntax access &&
                        access.Expression == name))
                    return null;
                if (name.Parent is QualifiedNameSyntax or AliasQualifiedNameSyntax ||
                    candidates.Skip(1).Any())
                    return Target(name);
                return types[candidates.First()];
            }

            string? Target(ExpressionSyntax name)
            {
                var info = semantics.GetSymbolInfo(name, token);
                var symbol = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
                var type = symbol switch
                {
                    INamedTypeSymbol found => found,
                    IAliasSymbol alias => alias.Target as INamedTypeSymbol,
                    // An attribute's name binds to its constructor.
                    IMethodSymbol { MethodKind: MethodKind.Constructor } made =>
                        made.ContainingType,
                    _ => null,
                };
                return type is not null && types.TryGetValue(type.OriginalDefinition, out var id)
                    ? id : null;
            }

            void Stores(SyntaxNode member, TypeSyntax type)
            {
                if (Owner(member) is not { } from) return;
                switch (type)
                {
                    case ArrayTypeSyntax array: Stores(member, array.ElementType); return;
                    case NullableTypeSyntax nullable: Stores(member, nullable.ElementType); return;
                    case TupleTypeSyntax tuple:
                        foreach (var element in tuple.Elements) Stores(member, element.Type);
                        return;
                }
                var simple = type switch
                {
                    QualifiedNameSyntax qualified => qualified.Right,
                    AliasQualifiedNameSyntax qualified => qualified.Name,
                    _ => type as SimpleNameSyntax,
                };
                if (simple is not null && Mentioned(simple) is { } to)
                {
                    Link(from, to, CodeLinkKind.HasField);
                    return;
                }
                // A collection from outside the project holds its arguments. A delegate doesn't.
                if (simple is GenericNameSyntax generic && generic.Identifier.ValueText is not
                    ("Func" or "Action" or "Predicate" or "Comparison" or "Converter"
                        or "EventHandler"))
                    foreach (var argument in generic.TypeArgumentList.Arguments)
                        Stores(member, argument);
            }
        }
        if (links.Count > MaxLinks) partial = true;
        project.Links.AddRange(links.OrderBy(link => link.FromId, StringComparer.Ordinal)
            .ThenBy(link => link.ToId, StringComparer.Ordinal).ThenBy(link => link.Kind)
            .Take(MaxLinks));

        void Link(string from, string to, CodeLinkKind kind) => links.Add(new(from, to, kind));

        // An automatic property keeps a value of its own.
        static bool IsStored(PropertyDeclarationSyntax property) =>
            property.Parent is not InterfaceDeclarationSyntax &&
            !property.Modifiers.Any(modifier => modifier.IsKind(SyntaxKind.StaticKeyword) ||
                modifier.IsKind(SyntaxKind.AbstractKeyword) ||
                modifier.IsKind(SyntaxKind.ExternKeyword) ||
                modifier.IsKind(SyntaxKind.PartialKeyword)) &&
            property.AccessorList is { } accessors && accessors.Accessors.All(accessor =>
                accessor is { Body: null, ExpressionBody: null });
    }

    // The first binding in a process is slow. A start from the cache hasn't done one yet.
    private static void WarmUp(CancellationToken token)
    {
        var tree = CSharpSyntaxTree.ParseText(
            "namespace N { class C : System.IDisposable { int f; void M(int a) { } } "
                + "enum E { V } }",
            Parsing, cancellationToken: CancellationToken.None);
        var count = 0;
        var partial = false;
        var project = new Project(new("warm", null, "warm", "", ""), [], [], []);
        if (!token.IsCancellationRequested)
            Declare(project, [tree], ref count, ref partial, CancellationToken.None);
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
        var fetched = Fetch(sources, edits, dirty, projectDirectories, token);
        stored ??= LoadCache();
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
            var paths = new List<string>();
            var inputs = new List<string>();
            var onDisk = true;
            foreach (var source in sources.Where(source => Owner(source, directory, projectDirectories) == directory))
            {
                token.ThrowIfCancellationRequested();
                if (paths.Count == MaxSourcesPerProject || sourceCount == MaxSources)
                {
                    partial = true;
                    break;
                }
                if (Read(source, edits, fetched, dirty, ref locked, ref partial, token)
                    is not { } current)
                    continue;
                paths.Add(source);
                inputs.Add(source + "|" + current.Hash);
                onDisk &= !edits.ContainsKey(source);
                sourceCount++;
            }
            var id = project.Group.Id;
            // Unchanged files declare what they did before; don't parse and bind them again.
            var known = declared.TryGetValue(id, out var last) && !last.Partial &&
                last.Inputs.SequenceEqual(inputs) ? last.Project
                : stored.TryGetValue(id, out var saved) && saved.Inputs.SequenceEqual(inputs)
                    ? new Project(project.Group, saved.Namespaces, saved.Items, saved.Links) : null;
            var truncated = false;
            if (known is not null && itemCount + known.Items.Count <= MaxItems)
            {
                project = known with { Group = project.Group };
                projects[id] = project;
                itemCount += project.Items.Count;
            }
            else
            {
                var trees = paths.Select(path => Parse(path, token)).ToList();
                Declare(project, trees, ref itemCount, ref truncated, token);
                Declarations++;
                partial |= truncated;
            }
            declared[id] = new([.. inputs], project, truncated);
            if (onDisk && !truncated &&
                !(stored.TryGetValue(id, out var kept) && kept.Inputs.SequenceEqual(inputs)))
            {
                stored[id] = new([.. inputs], project.Namespaces, project.Items, project.Links);
                storedChanged = true;
            }
        }

        var groups = projects.Values.Select(project => project.Group).ToArray();
        var notice = groups.Length == 0 ? "No C# project files found in this folder."
            : partial ? "Partial map: some files, references, or scan limits prevented complete coverage." : null;
        foreach (var gone in declared.Keys.Except(projects.Keys, StringComparer.Ordinal).ToArray())
            declared.Remove(gone);
        foreach (var gone in stored.Keys.Except(projects.Keys, StringComparer.Ordinal).ToArray())
            storedChanged |= stored.Remove(gone);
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
        read[path] = new(text, "");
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

    // Reading is most of the work when declarations are cached, so do it in parallel up front.
    private IReadOnlyDictionary<string, string> Fetch(string[] sources,
        Dictionary<string, string> edits, HashSet<string> dirty, HashSet<string> projectDirectories, CancellationToken token)
    {
        var fetched = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var wanted = sources.Where(path => !edits.ContainsKey(path) &&
            (dirty.Contains(path) || !read.ContainsKey(path)) &&
            projectDirectories.Any(directory =>
                Owner(path, directory, projectDirectories) == directory))
            .Take(MaxSources).ToArray();
        if (wanted.Length < 2) return fetched;
        try
        {
            Parallel.ForEach(wanted, new ParallelOptions { CancellationToken = token }, path =>
            {
                using var source = folder!.HoldSource(path, MaxFileLength, token);
                if (source is not null) fetched[path] = source.Text;
            });
        }
        // Report a failure the same way as when one file is read at a time.
        catch (AggregateException error) when (error.InnerExceptions is [var first, ..])
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(first);
        }
        return fetched;
    }

    private Source? Read(string path, Dictionary<string, string> edits,
        IReadOnlyDictionary<string, string> fetched, HashSet<string> dirty, ref bool locked,
        ref bool partial, CancellationToken token)
    {
        var cached = read.TryGetValue(path, out var saved) && saved.Hash.Length != 0;
        if (!edits.TryGetValue(path, out var text))
        {
            if (cached && !dirty.Contains(path)) return saved;
            if (!fetched.TryGetValue(path, out text) &&
                (text = Text(path, ref locked, ref partial, token)) is null)
            {
                read.Remove(path);
                return null;
            }
        }
        if (cached && saved!.Text == text) return saved;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.Unicode.GetBytes(text)));
        return read[path] = new(text, hash);
    }

    private SyntaxTree Parse(string path, CancellationToken token)
    {
        var source = read[path];
        if (source.Tree is { } parsed) return parsed;
        var tree = CSharpSyntaxTree.ParseText(source.Text, Parsing, path, cancellationToken: token);
        read[path] = source with { Tree = tree };
        return tree;
    }

    // Cached projects weren't parsed. Doing it while idle keeps the first edit quick.
    private void ParseAhead(CancellationToken token)
    {
        var unparsed = read.Where(pair => pair.Value.Tree is null && pair.Value.Hash.Length != 0);
        foreach (var path in unparsed.Select(pair => pair.Key).ToArray())
        {
            lock (gate) if (queued || token.IsCancellationRequested) return;
            Parse(path, CancellationToken.None);
        }
    }

    private Dictionary<string, Cached> LoadCache()
    {
        var empty = new Dictionary<string, Cached>(StringComparer.Ordinal);
        if (cacheFile is null) return empty;
        try
        {
            using var file = File.OpenRead(cacheFile);
            if (file.Length > MaxCacheLength) return empty;
            var cache = JsonSerializer.Deserialize<Cache>(file, CacheFormat);
            if (cache?.Version != CacheVersion) return empty;
            foreach (var (id, project) in cache.Projects) empty[id] = project;
        }
        // A missing or damaged cache only costs the time to read the source again.
        catch (Exception error)
            when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return empty;
    }

    private void SaveCache()
    {
        if (cacheFile is null || stored is null || !storedChanged || !grant!.IsGranted) return;
        var temporary = cacheFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!);
            using (var file = File.Create(temporary))
                JsonSerializer.Serialize(file, new Cache(CacheVersion, stored), CacheFormat);
            File.Move(temporary, cacheFile, overwrite: true);
            storedChanged = false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temporary); }
            catch (Exception other) when (other is IOException or UnauthorizedAccessException) { }
        }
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
        LinkTypes(project, compilation, trees, types, ref partial, token);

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
