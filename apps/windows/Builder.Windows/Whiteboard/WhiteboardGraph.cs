using Builder.Extensions.Api;

namespace Builder.Windows;

// Workspace is the folder itself, Project a top-level group and Group anything nested that holds other things.
internal enum MapKind { Workspace, Project, Group, Type, Function, Member }

internal sealed record MapNode(string Id, string? Parent, string Name, MapKind Kind, string Detail, CodeLocation? Source = null)
{
    /// <summary>The extension's own word for this, such as "C# project".</summary>
    internal string Label { get; init; } = Kind.ToString();
    internal bool IsTestProject { get; init; }
    internal ExtensionIcon? Icon { get; init; }
    public override string ToString() => Name;
}
internal sealed record MapEdge(string From, string To, string Verb, int Count = 1)
{
    internal const string HasField = "Has field";
    internal const string UsesType = "Uses type";
}

// The drawable form of what a code structure provider returned.
internal sealed record WhiteboardGraph(IReadOnlyDictionary<string, MapNode> Nodes, IReadOnlyList<MapEdge> Edges, string? Notice)
{
    internal const string Root = "workspace";

    internal static WhiteboardGraph Create(string name, CodeGroupDetail top, CodeGroupDetail? detail = null)
    {
        var nodes = new Dictionary<string, MapNode>(StringComparer.Ordinal)
        {
            [Root] = new(Root, null, name, MapKind.Workspace, "Double-click a card to look inside it."),
        };
        foreach (var group in top.Groups.Concat(detail?.Groups ?? []))
            nodes.TryAdd(group.Id, new(group.Id, group.ParentId ?? Root, group.Name,
                group.ParentId is null ? MapKind.Project : MapKind.Group, group.Detail, group.Source)
                {
                    Label = group.Kind, IsTestProject = group.IsTest,
                    Icon = group.IsTest ? null : top.GroupIcon ?? detail?.GroupIcon,
                });
        foreach (var item in detail?.Items ?? [])
            nodes.TryAdd(item.Id, new(item.Id, item.ParentId, item.Name, item.Shape switch
            {
                CodeItemShape.Type => MapKind.Type,
                CodeItemShape.Function => MapKind.Function,
                _ => MapKind.Member,
            }, item.Detail, item.Source)
                { Label = item.Kind, Icon = detail?.KindIcons?.GetValueOrDefault(item.Kind) });
        var edges = top.Links.Concat(detail?.Links ?? []).Where(link => nodes.ContainsKey(link.FromId) && nodes.ContainsKey(link.ToId))
            .Select(link => new MapEdge(link.FromId, link.ToId, link.Kind switch
            {
                CodeLinkKind.HasField => MapEdge.HasField,
                CodeLinkKind.Uses => MapEdge.UsesType,
                _ => link.Kind.ToString(),
            }))
            .OrderBy(e => e.From, StringComparer.Ordinal).ThenBy(e => e.To, StringComparer.Ordinal).ThenBy(e => e.Verb, StringComparer.Ordinal)
            .ToArray();
        return new(nodes, edges, top.Notice);
    }

    internal bool SameAs(WhiteboardGraph other) => Notice == other.Notice && Edges.SequenceEqual(other.Edges) &&
        Nodes.Count == other.Nodes.Count && Nodes.Values.All(node => other.Nodes.TryGetValue(node.Id, out var same) && node == same);

    internal IReadOnlyList<MapNode> Children(string id) => Nodes.Values.Where(n => n.Parent == id).ToArray();
}
