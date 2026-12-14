namespace Builder.Core;

public sealed record FolderEntry(string Path, string Name, bool IsFolder, bool CanExpand);

public static class FolderTree
{
    public static FolderEntry[] ReadChildren(string path, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var children = new List<FolderEntry>();
        foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos("*", new EnumerationOptions
        {
            AttributesToSkip = 0,
            IgnoreInaccessible = false,
        }))
        {
            cancellation.ThrowIfCancellationRequested();
            var attributes = entry.Attributes;
            var folder = (attributes & FileAttributes.Directory) != 0;
            children.Add(new(entry.FullName, entry.Name, folder, folder && (attributes & FileAttributes.ReparsePoint) == 0));
        }
        children.Sort(static (left, right) =>
        {
            var kind = right.IsFolder.CompareTo(left.IsFolder);
            if (kind != 0) return kind;
            var name = StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
            return name != 0 ? name : StringComparer.Ordinal.Compare(left.Name, right.Name);
        });
        return children.ToArray();
    }
}