using System.IO;
using System.Runtime.Versioning;
using System.Text;
using System.Xml;
using Builder.Core;
using Builder.Extensions.Files;

namespace Builder.Extensions.MSBuild;

// Collects candidate assignments, not evaluated values. No SDK resolution, restore or task execution.
[SupportedOSPlatform("windows")]
internal sealed class MsBuildPropertyGraph(string sourcePath, TextDocument source, CancellationToken cancellation)
{
    private const int MaxFiles = 48, MaxVisits = 80, MaxDepth = 16, MaxOperations = 8192;
    private const int MaxPreview = 320;
    private const int MaxProjectCandidates = 6;
    private readonly Dictionary<string, ParsedFile?> files = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LocalFile.Identity> identities = new(StringComparer.Ordinal);
    private int remainingCharacters = 8 * 1024 * 1024;

    private sealed record ParsedFile(Operation[] Operations, bool Incomplete);
    private sealed record Operation(string Role, string Name, string? Condition, int Line, string Value, bool InTarget = false);
    private sealed record Frame(string? Role, string? Condition, bool InTarget, bool InChoice);
    private sealed record WalkResult(HashSet<string> Reached, Dictionary<string, List<MsBuildPropertySource>> Sources, bool Incomplete, bool ValidEntry);

    internal MsBuildPropertyTrace Trace(string? preferredProject, string[] openProjects)
    {
        if (MsBuildAnalysis.IsProject(sourcePath)) return ToTrace(sourcePath, Walk(sourcePath, project: true));
        using var current = LocalFile.TryOpen(sourcePath, out var sourceIdentity);
        if (preferredProject is not null)
        {
            var preferred = Walk(preferredProject, project: true);
            if (ContainsSource(preferred)) return ToTrace(preferredProject, preferred);
        }

        string? matchingProject = null;
        WalkResult? matchingWalk = null;
        var uncertain = openProjects.Length > MaxProjectCandidates;
        foreach (var project in openProjects.Take(MaxProjectCandidates))
        {
            var walk = Walk(project, project: true);
            if (!ContainsSource(walk)) { uncertain |= walk.Incomplete; continue; }
            if (matchingWalk is not null)
                return ToTrace(null, Walk(sourcePath, project: false), "Multiple open projects include this file. Showing a standalone trace; follow a definition from a project to use its context.");
            (matchingProject, matchingWalk) = (project, walk);
        }
        if (uncertain)
            return ToTrace(null, Walk(sourcePath, project: false), "Project context could not be determined. Showing a standalone trace.");
        if (matchingWalk is not null) return ToTrace(matchingProject, matchingWalk);
        return ToTrace(null, Walk(sourcePath, project: false), "Standalone trace; no open project context was confirmed.");

        bool ContainsSource(WalkResult walk) => walk.ValidEntry && (walk.Reached.Contains(sourcePath) ||
            (sourceIdentity is { } id && walk.Reached.Any(path => identities.TryGetValue(path, out var match) && match == id)));
    }

    private static MsBuildPropertyTrace ToTrace(string? project, WalkResult walk, string? note = null)
    {
        if (project is not null)
            note = JoinNote(note, "Directory and NuGet files are convention-based candidates; SDK imports are not traced.");
        if (walk.Incomplete) note = JoinNote(note, "Some imports or file contents could not be traced.");
        return new(project, note, walk.Sources);
    }

    private WalkResult Walk(string entry, bool project)
    {
        var reached = new HashSet<string>(StringComparer.Ordinal);
        var active = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<(string, string?)>();
        var sources = new Dictionary<string, List<MsBuildPropertySource>>(StringComparer.OrdinalIgnoreCase);
        var operations = 0;
        var incomplete = false;
        var entryDirectory = Path.GetDirectoryName(entry)!;
        var validEntry = Read(entry) is { Incomplete: false };
        var conventions = project && validEntry && IsLocalPath(entry);
        if (conventions)
        {
            DirectoryFile("Directory.Build.props");
            GeneratedFile(".props");
        }
        Visit(entry, null, 0);
        if (conventions)
        {
            GeneratedFile(".targets");
            DirectoryFile("Directory.Build.targets");
        }
        return new(reached, sources, incomplete, validEntry);

        void DirectoryFile(string name)
        {
            for (var directory = entryDirectory; directory is not null; directory = Path.GetDirectoryName(directory))
            {
                cancellation.ThrowIfCancellationRequested();
                var path = Path.Combine(directory, name);
                if (Read(path) is null) continue;
                Visit(path, "Standard directory import (if enabled)", 0);
                break;
            }
        }

        void GeneratedFile(string extension)
        {
            var path = Path.Combine(entryDirectory, "obj", Path.GetFileName(entry) + ".nuget.g" + extension);
            if (Read(path) is not null) Visit(path, "NuGet-generated imports enabled at the default obj path", 0);
        }

        void Visit(string path, string? inherited, int depth)
        {
            cancellation.ThrowIfCancellationRequested();
            if (active.Contains(path)) { incomplete = true; return; }
            if (depth >= MaxDepth || visited.Count >= MaxVisits || operations >= MaxOperations) { incomplete = true; return; }
            if (!visited.Add((path, inherited))) return;
            var file = Read(path);
            if (file is null) { incomplete = true; return; }
            reached.Add(path);
            incomplete |= file.Incomplete;
            active.Add(path);
            foreach (var operation in file.Operations)
            {
                cancellation.ThrowIfCancellationRequested();
                if (++operations > MaxOperations) { incomplete = true; break; }
                var condition = Combine(inherited, operation.Condition);
                if (operation.Role == "Property")
                {
                    if (!sources.TryGetValue(operation.Name, out var list)) sources[operation.Name] = list = [];
                    list.Add(new(path, operation.Line, operation.Value, condition, operation.InTarget));
                }
                else if (ResolveImport(path, project ? entry : null, operation.Value) is { } imported)
                    Visit(imported, condition, depth + 1);
                else incomplete = true;
            }
            active.Remove(path);
        }
    }

    private ParsedFile? Read(string path)
    {
        if (files.TryGetValue(path, out var previous)) return previous;
        var current = path == sourcePath;
        if (!current && (files.Count >= MaxFiles || remainingCharacters <= 0)) return null;
        try
        {
            if (current) return files[path] = source.HasLongLines ? null : Parse(source);
            using var stream = LocalFile.TryOpen(path, out var identity);
            if (stream is null) return null;
            var document = TextDocument.ReadForAnalysis(stream, cancellation);
            if ((remainingCharacters -= document.Text.Length) < 0) return null;
            if (identity is { } id) identities[path] = id;
            return files[path] = Parse(document);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return files[path] = null;
        }
    }

    private ParsedFile? Parse(TextDocument document)
    {
        var operations = new List<Operation>();
        var frames = new Stack<Frame>();
        var rawLine = 1;
        var lineStart = 0;
        string? projectNamespace = null;
        Operation? assignment = null;
        var preview = new StringBuilder();
        var previewClipped = false;
        using var reader = XmlReader.Create(new StringReader(document.Text), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = document.Text.Length,
        });
        var location = (IXmlLineInfo)reader;
        try
        {
            while (reader.Read())
            {
                cancellation.ThrowIfCancellationRequested();
                if (reader.Depth >= 128 || operations.Count >= MaxOperations) return new([.. operations], true);
                if (reader.NodeType == XmlNodeType.Element)
                {
                    if (projectNamespace is null)
                    {
                        if (reader.LocalName != "Project" || reader.NamespaceURI is not ("" or "http://schemas.microsoft.com/developer/msbuild/2003")) return null;
                        projectNamespace = reader.NamespaceURI;
                    }
                    frames.TryPeek(out var parent);
                    var role = reader.NamespaceURI == projectNamespace ? MsBuildAnalysis.RoleFor(reader.Depth, parent?.Role, reader.LocalName) : null;
                    var condition = Combine(parent?.Condition, role is null ? null : reader.GetAttribute("Condition"));
                    if (role == "Otherwise") condition = Combine(condition, "Otherwise branch");
                    var inTarget = role == "Target" || parent?.InTarget == true;
                    if (inTarget && role == "Target") condition = Combine(condition, $"Target {Clip(reader.GetAttribute("Name") ?? "(unnamed)")}");
                    if (!reader.IsEmptyElement) frames.Push(new(role, condition, inTarget, parent?.InChoice == true || role == "Choose"));
                    if (role == "Import")
                    {
                        var expression = reader.GetAttribute("Sdk") is null ? reader.GetAttribute("Project") : null;
                        operations.Add(new(role, "", condition, 0, expression ?? ""));
                    }
                    if (role != "Property") continue;
                    while (rawLine < location.LineNumber)
                    {
                        lineStart += document.Text.AsSpan(lineStart).IndexOfAny('\r', '\n') + 1;
                        if (document.Text[lineStart - 1] == '\r' && lineStart < document.Text.Length && document.Text[lineStart] == '\n') lineStart++;
                        rawLine++;
                    }
                    var line = document.GetPosition(lineStart + location.LinePosition - 1).Line + 1;
                    if (parent?.InChoice == true) condition = Combine(condition, "Choose branch (order not evaluated)");
                    var property = new Operation(role, reader.LocalName, condition, line, "", inTarget);
                    if (reader.IsEmptyElement) operations.Add(property);
                    else { assignment = property; preview.Clear(); previewClipped = false; }
                }
                else if (reader.NodeType == XmlNodeType.EndElement)
                {
                    if (frames.Pop().Role == "Property" && assignment is not null)
                    {
                        operations.Add(assignment with { Value = preview.ToString().Trim() + (previewClipped ? "…" : "") });
                        assignment = null;
                    }
                }
                else if (assignment is not null && frames.TryPeek(out var frame) && frame.Role == "Property" &&
                    reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace)
                {
                    var value = reader.Value.AsSpan();
                    var length = Math.Min(value.Length, MaxPreview - preview.Length);
                    preview.Append(value[..length]);
                    previewClipped |= length < value.Length;
                }
            }
        }
        catch (XmlException) { return projectNamespace is null ? null : new([.. operations], true); }
        return projectNamespace is null ? null : new([.. operations], false);
    }

    private static string? ResolveImport(string containingFile, string? project, string expression)
    {
        if (expression.Length is 0 or > 1024 || !IsLocalPath(containingFile)) return null;
        var directory = Path.GetDirectoryName(containingFile)!;
        var path = expression.Trim().Replace("$(MSBuildThisFileDirectory)", Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            .Replace("$(MSBuildThisFileFullPath)", containingFile, StringComparison.OrdinalIgnoreCase);
        if (project is not null)
            path = path.Replace("$(MSBuildProjectDirectory)", Path.GetDirectoryName(project)!, StringComparison.OrdinalIgnoreCase)
                .Replace("$(MSBuildProjectFullPath)", project, StringComparison.OrdinalIgnoreCase);
        if (path.Length == 0 || path.Contains("$(", StringComparison.Ordinal) || path.Contains("@(", StringComparison.Ordinal) ||
            path.Contains("%(", StringComparison.Ordinal) || path.IndexOfAny(['*', '?', ';', '\0']) >= 0) return null;
        try
        {
            var full = Path.GetFullPath(path, directory);
            return MsBuildAnalysis.Supports(full) && IsLocalPath(full) ? full : null;
        }
        catch (Exception error) when (error is IOException or ArgumentException or NotSupportedException) { return null; }
    }

    private static bool IsLocalPath(string path) => LocalFile.IsLocalPath(path);

    private static string Clip(string text) => text.Length <= MaxPreview ? text : text[..MaxPreview] + "…";
    private static string? Combine(string? outer, string? inner) => string.IsNullOrWhiteSpace(inner) ? outer :
        outer is null ? Clip(inner) : Clip($"{outer}  AND  {Clip(inner)}");
    private static string JoinNote(string? first, string next) => first is null ? next : first + " " + next;
}
