using System.Collections.ObjectModel;
using Builder.Core;

namespace Builder.Windows;

internal sealed class ExplorerNode
{
    public ExplorerNode(FolderEntry entry) : this(entry.Name, entry.Path)
    {
        Entry = entry;
        if (entry.CanExpand) Children.Add(Note("Loading…"));
    }

    private ExplorerNode(string label, string? tooltip) => (Label, Tooltip) = (label, tooltip);

    public FolderEntry? Entry { get; }
    public string Label { get; }
    public string? Tooltip { get; }
    public string Icon => Entry switch { { IsFolder: true } => "\uE8B7", not null => "\uE7C3", _ => "" };
    public bool Expanded { get; set; }
    public ObservableCollection<ExplorerNode> Children { get; } = [];

    public static ExplorerNode Note(string label, string? tooltip = null) => new(label, tooltip);
}