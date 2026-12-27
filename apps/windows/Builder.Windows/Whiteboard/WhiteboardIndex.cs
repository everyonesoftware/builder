using System.IO;
using System.Xml;
using System.Xml.Linq;
using Builder.Windows.Extensions;

namespace Builder.Windows;

internal static class WhiteboardIndex
{
    private const int MaxEntries = 40000, MaxProjects = 96, MaxSources = 2000, MaxFileBytes = 512 * 1024;
    private const int MaxNodes = 18000, MaxEdges = 36000;
    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
        { ".git", ".vs", "bin", "obj", "node_modules", "vendor", "packages", "artifacts", "TestResults" };

    private sealed class Project(string path, XElement xml, XElement? defaults)
    {
        internal string Path { get; } = path;
        // Discovery order changes when a project is created or deleted; scene identity must not.
        internal string Id { get; } = "project:" + path;
        internal string Name { get; } = System.IO.Path.GetFileNameWithoutExtension(path);
        internal XElement Xml { get; } = xml;
        internal string? Property(string name) => WhiteboardIndex.Property(Xml, name) ?? WhiteboardIndex.Property(defaults, name);
        internal bool IsTestProject => bool.TryParse(Property("IsTestProject"), out var declared) ? declared
            : Name.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase);

    }

    internal sealed record Overview(WhiteboardGraph Graph, IReadOnlyDictionary<string, XElement> XmlInputs,
        Func<string, CancellationToken, WhiteboardGraph> ReadProject)
    {
        internal WhiteboardGraph IndexProject(string id, CancellationToken token) => ReadProject(id, token);
    }

    internal static Overview ScanProjects(WhiteboardWorkspace workspace, CancellationToken token, Overview? previous = null) =>
        new ScanSession(workspace, token).ReadProjects(previous?.XmlInputs);

    internal static bool AffectsMap(string relativePath, bool structural)
    {
        var parts = relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        // A structural event can represent a whole subtree, even when the path is now gone.
        return (IsMapInput(parts[^1]) || (structural && !IgnoreDirectory(parts[^1]))) &&
            !parts.Take(parts.Length - 1).Any(IgnoreDirectory);
    }

    private static bool IgnoreDirectory(string name) => IgnoredDirectories.Contains(name) || name.StartsWith('.');
    private static bool IsMapInput(string name) => Extension(name, ".cs") || Extension(name, ".csproj") || name == "Directory.Build.props";

    private sealed class ScanSession(WhiteboardWorkspace workspace, CancellationToken token)
    {
        private readonly string root = workspace.Root;
        private readonly Dictionary<string, MapNode> nodes = new(StringComparer.Ordinal);
        private readonly Dictionary<MapEdge, int> edges = [];
        private readonly HashSet<string> lockedPaths = new(StringComparer.Ordinal);
        private readonly Dictionary<string, XElement> xmlInputs = new(StringComparer.Ordinal);
        private bool partial;

        internal Overview ReadProjects(IReadOnlyDictionary<string, XElement>? previous)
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
                if (ReadXml(path, previous) is not { } xml || xml.Name.LocalName != "Project") continue;
                var directory = Path.GetDirectoryName(path)!;
                XElement? defaults = null;
                for (var parent = directory; Within(root, parent); parent = Path.GetDirectoryName(parent)!)
                {
                    var candidate = Path.Combine(parent, "Directory.Build.props");
                    if (!props.TryGetValue(candidate, out defaults)) props[candidate] = defaults = discovered.Contains(candidate) ? ReadXml(candidate, previous) : null;
                    if (defaults is not null || parent == root) break;
                }
                var project = new Project(path, xml, defaults);
                projects.Add(path, project);
                AddProject(project);
            }
            if (manifests.Length > MaxProjects) partial = true;
            foreach (var project in projects.Values)
                AddReferences(project, projects);
            var graph = Snapshot(projects.Count);
            var byId = projects.Values.ToDictionary(p => p.Id, StringComparer.Ordinal);
            // A discovered manifest is a source ownership boundary even when it cannot produce a card.
            var projectDirectories = manifests.Select(p => Path.GetDirectoryName(p)!).ToHashSet(StringComparer.Ordinal);
            var sourcePaths = paths.Where(p => Extension(p, ".cs")).ToArray();
            return new(graph, xmlInputs, (id, cancellation) => new ScanSession(graph.Workspace.Fork(), cancellation)
                .ReadSources(graph, sourcePaths, byId[id], projectDirectories));
        }

        private WhiteboardGraph ReadSources(WhiteboardGraph overview, string[] paths, Project project, HashSet<string> projectDirectories)
        {
            token.ThrowIfCancellationRequested();
            using (workspace.Pin(root)) { }
            foreach (var node in overview.Nodes.Values) Add(node);
            foreach (var edge in overview.Edges) edges.Add(edge with { Count = 1 }, edge.Count);
            partial = overview.Notice is not null;
            lockedPaths.UnionWith(overview.LockedPaths);
            var projectDirectory = Path.GetDirectoryName(project.Path)!;
            var count = 0;
            foreach (var path in paths)
            {
                token.ThrowIfCancellationRequested();
                if (project.Property("EnableDefaultCompileItems")?.Equals("false", StringComparison.OrdinalIgnoreCase) == true)
                {
                    partial = true;
                    break;
                }
                var owner = Path.GetDirectoryName(path)!;
                if (!Within(projectDirectory, owner)) continue;
                while (owner != projectDirectory && !projectDirectories.Contains(owner)) owner = Path.GetDirectoryName(owner)!;
                if (owner != projectDirectory) continue;
                if (count == MaxSources) { partial = true; break; }
                try
                {
                    using var stream = workspace.OpenForScan(path);
                    if (stream.Length > MaxFileBytes) { partial = true; continue; }
                    Add(new(FileId(project.Id, path), project.Id, Path.GetFileName(path), MapKind.File,
                        Path.GetRelativePath(projectDirectory, path), new(path)));
                    count++;
                }
                catch (Exception error) when (MainWindow.IsFileError(error)) { NoteReadFailure(path, error); }
            }
            return Snapshot(overview.Nodes.Count - 1);
        }

        private WhiteboardGraph Snapshot(int projectCount)
        {
            token.ThrowIfCancellationRequested();
            using (workspace.Pin(root)) { } // Don't publish an earlier snapshot into a replacement workspace.
            return new(new Dictionary<string, MapNode>(nodes, StringComparer.Ordinal), edges.Select(pair => pair.Key with { Count = pair.Value }).OrderBy(e => e.From, StringComparer.Ordinal).ThenBy(e => e.To, StringComparer.Ordinal)
                .ThenBy(e => e.Verb, StringComparer.Ordinal).ToArray(), projectCount == 0
                    ? "No C# project files found in this folder."
                    : partial ? "Partial map: some files, references, or scan limits prevented complete coverage." : null, workspace)
                { LockedPaths = lockedPaths };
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
                            if (!IgnoreDirectory(entry.Name) &&
                                MsBuildLocalFile.DirectoryIdentity(entry.FullName) is { } child)
                            {
                                workspace.Directories.Add(entry.FullName, child);
                                pending.Push(entry.FullName);
                            }
                        }
                        else if (IsMapInput(entry.Name))
                            discovered.Add(entry.FullName);
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { partial = true; }
            }
            return Ordered();
            string[] Ordered() => discovered.Order(StringComparer.Ordinal).ToArray();
        }

        private XElement? ReadXml(string path, IReadOnlyDictionary<string, XElement>? previous)
        {
            try
            {
                using var file = workspace.OpenForScan(path);
                if (file.Length > MaxFileBytes) { partial = true; return null; }
                using var reader = XmlReader.Create(file, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxFileBytes });
                return xmlInputs[path] = XElement.Load(reader);
            }
            catch (Exception error) when (error is IOException or XmlException or UnauthorizedAccessException)
            {
                NoteReadFailure(path, error);
                if (error is MsBuildLocalFile.SharingViolationException && previous?.TryGetValue(path, out var saved) == true)
                    return xmlInputs[path] = saved;
                return null;
            }
        }

        private void AddProject(Project project)
        {
            var target = project.Property("TargetFramework") ?? project.Property("TargetFrameworks") ?? "C# project";
            Add(new(project.Id, WhiteboardGraph.Root, project.Name, MapKind.Project, target + " · " + Path.GetRelativePath(root, project.Path), new(project.Path))
                { IsTestProject = project.IsTestProject });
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

        private void NoteReadFailure(string path, Exception error)
        {
            if (error is MsBuildLocalFile.SharingViolationException) lockedPaths.Add(path);
            partial = true;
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

    internal static string FileId(string projectId, string path) => projectId + ":file:" + path;

    private static string? Property(XElement? xml, string name) => xml?.Elements().Where(g => g.Name.LocalName == "PropertyGroup" && g.Attribute("Condition") is null)
        .SelectMany(g => g.Elements()).Where(e => e.Name.LocalName == name && e.Attribute("Condition") is null)
        .Select(e => e.Value.Trim()).LastOrDefault(v => v.Length > 0 && !v.Contains('$'));

    private static bool Extension(string path, string suffix) => Path.GetExtension(path).Equals(suffix, StringComparison.OrdinalIgnoreCase);
    private static bool Within(string root, string path) => path == root || path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    private static bool LiteralPath(string value) => value.IndexOfAny(['$', '%', '@', '*', '?', ';', ':']) < 0;

}