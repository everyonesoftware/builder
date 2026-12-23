using System.IO;
using Builder.Core;
using Builder.Windows.Extensions;

namespace Builder.Windows;

internal enum MapKind { Workspace, Project, File, Type, Function }

internal sealed record MapSource(string Path, int Line = 1, int Column = 1);
internal sealed record MapNode(string Id, string? Parent, string Name, MapKind Kind, string Detail, MapSource? Source = null)
{
    internal bool IsTestProject { get; init; }
    public override string ToString() => Name;
}
internal sealed record MapEdge(string From, string To, string Verb, int Count = 1)
{
    internal const string HasField = "Has field";
}
internal sealed record WhiteboardGraph(IReadOnlyDictionary<string, MapNode> Nodes, IReadOnlyList<MapEdge> Edges, string? Notice, WhiteboardWorkspace Workspace)
{
    internal const string Root = "workspace";
    internal IReadOnlySet<string> LockedPaths { get; init; } = new HashSet<string>();
    internal IReadOnlyDictionary<string, (string Text, long Bytes)> SourceInputs { get; init; } =
        new Dictionary<string, (string, long)>();
    internal IReadOnlyList<MapNode> Children(string id) => Nodes.Values.Where(n => n.Parent == id).ToArray();
}

internal sealed class WhiteboardWorkspace(string root, MsBuildLocalFile.Identity identity)
{
    private readonly Dictionary<string, MsBuildLocalFile.Identity> files = new(StringComparer.Ordinal);
    internal string Root => root;
    internal Dictionary<string, MsBuildLocalFile.Identity> Directories { get; } = new(StringComparer.Ordinal) { [root] = identity };

    internal WhiteboardWorkspace Fork()
    {
        var copy = new WhiteboardWorkspace(root, identity);
        foreach (var (path, id) in Directories) copy.Directories[path] = id;
        foreach (var (path, id) in files) copy.files.Add(path, id);
        return copy;
    }

    internal IDisposable Pin(string directory)
    {
        var pin = MsBuildLocalFile.PinDirectoryPath(directory, Directories[directory]);
        if (MsBuildLocalFile.DirectoryIdentity(root) == identity) return pin;
        pin.Dispose();
        throw new IOException("The whiteboard workspace was replaced. Reopen the folder to index it again.");
    }

    internal FileStream OpenForScan(string path)
    {
        using var pin = Pin(Path.GetDirectoryName(path)!);
        var stream = MsBuildLocalFile.TryOpen(path, out var file, ignoreCase: false, reportSharingViolation: true);
        if (stream is not null && file is { } id)
        {
            files[path] = id;
            return stream;
        }
        stream?.Dispose();
        throw new IOException("This file is no longer a regular file in the whiteboard workspace.");
    }

    internal TextDocument ReadSource(MapSource source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!files.TryGetValue(source.Path, out var expected)) throw new IOException("This file was not indexed.");
        using var pin = Pin(Path.GetDirectoryName(source.Path)!);
        using var stream = MsBuildLocalFile.TryOpen(source.Path, out var actual, ignoreCase: false);
        if (stream is null || actual != expected) throw new IOException("This file has been replaced.");
        return TextDocument.Read(stream, token);
    }
}
