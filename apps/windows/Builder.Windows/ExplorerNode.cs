using System.ComponentModel;
using Builder.Core;

namespace Builder.Windows;

internal sealed class ExplorerNode : INotifyPropertyChanged
{
    private ExplorerNode[] children = [];

    public ExplorerNode(FolderEntry entry) : this(entry.Name, entry.Path)
    {
        Entry = entry;
        if (entry.CanExpand) children = [Note("Loading…")];
    }

    private ExplorerNode(string label, string? tooltip) => (Label, Tooltip) = (label, tooltip);

    public FolderEntry? Entry { get; }
    public string Label { get; }
    public string? Tooltip { get; }
    public string Icon => Entry switch { { IsFolder: true } => "\uE8B7", not null => "\uE7C3", _ => "" };
    public bool Expanded { get; set; }
    public bool LoadStarted { get; set; }

    public ExplorerNode[] Children
    {
        get => children;
        set
        {
            children = value;
            PropertyChanged?.Invoke(this, new(nameof(Children)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public static ExplorerNode Note(string label, string? tooltip = null) => new(label, tooltip);
}