using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Threading;
using Builder.Core;

namespace Builder.Windows;

internal sealed class ExplorerFolder : IDisposable
{
    private sealed record Branch(string Path, ObservableCollection<ExplorerNode> Children);
    private sealed record Snapshot(Branch Branch, FolderEntry[]? Entries, Exception? Error);

    private static readonly TimeSpan BatchDelay = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);
    private const int ScanAll = 1;
    private const int RestartContentsWatch = 2;
    private const int RestartParentWatch = 4;
    private const int MaxChangedPaths = 256;
    private readonly Branch root;
    private readonly string? parentPath;
    private readonly Dispatcher dispatcher;
    private readonly DispatcherTimer timer;
    private readonly Action<Action> applyChanges;
    private readonly Action<ExplorerFolder, bool, bool> onInventoryChanged;
    private readonly CancellationTokenSource lifetime = new();
    private readonly object batchLock = new();
    private readonly Dictionary<string, Branch> branches = new(StringComparer.Ordinal);
    private readonly HashSet<Branch> needsRead = [];
    private readonly HashSet<Branch> failed = [];
    private FileSystemWatcher? watcher;
    private FileSystemWatcher? parentWatcher;
    private HashSet<string> changedPaths = new(StringComparer.Ordinal);
    private int pending;
    private bool inventoryChanged;
    private bool whiteboardChanged;
    private bool reading;
    private bool disposed;

    public ExplorerFolder(string path, Dispatcher dispatcher, Action<Action> applyChanges, Action<ExplorerFolder, bool, bool> onInventoryChanged)
    {
        root = new(path, [ExplorerNode.Note("Loading…")]);
        branches.Add(path, root);
        parentPath = Path.GetDirectoryName(path);
        this.dispatcher = dispatcher;
        this.applyChanges = applyChanges;
        this.onInventoryChanged = onInventoryChanged;
        timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher);
        timer.Tick += RefreshOnTick;
    }

    private long searchRevision;
    private long inventoryRevision;

    public ObservableCollection<ExplorerNode> Children => root.Children;
    internal long SearchRevision => Interlocked.Read(ref searchRevision);
    internal long InventoryRevision => Interlocked.Read(ref inventoryRevision);
    internal bool CanCacheSearchFiles => WatchersReady;

    public Task<Exception?> OpenAsync() => RefreshAsync([root]);

    public void Expand(ExplorerNode node)
    {
        if (disposed || node.Entry is not { CanExpand: true } entry) return;
        if (Path.GetDirectoryName(entry.Path) is not { } parent || !branches.TryGetValue(parent, out var listing) ||
            !listing.Children.Contains(node)) return;
        var branch = new Branch(entry.Path, node.Children);
        if (!branches.TryAdd(entry.Path, branch)) return;
        needsRead.Add(branch);
        ScheduleNext();
    }

    private FileSystemWatcher? StartWatch(string directory, string? rootName)
    {
        FileSystemWatcher? watch = null;
        try
        {
            // One subtree watch avoids holding handles to expanded directories, which can prevent moves on Windows.
            watch = new FileSystemWatcher(directory)
            {
                IncludeSubdirectories = rootName is null,
                NotifyFilter = rootName is null
                    ? NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Attributes | NotifyFilters.LastWrite
                    : NotifyFilters.DirectoryName
            };
            if (rootName is null)
            {
                watch.Created += OnChange;
                watch.Deleted += OnChange;
                watch.Renamed += OnChange;
                watch.Changed += OnChange;
                watch.Error += (_, e) => QueueRefresh(e.GetException() is InternalBufferOverflowException ? ScanAll : RestartContentsWatch);
            }
            else
            {
                // Changes to the root entry itself are reported by its parent, not its subtree watch.
                watch.Filter = rootName;
                watch.Created += OnRootChange;
                watch.Deleted += OnRootChange;
                watch.Renamed += OnRootChange;
                watch.Error += (_, e) => QueueRefresh(e.GetException() is InternalBufferOverflowException ? RestartContentsWatch : RestartParentWatch);
            }
            watch.EnableRaisingEvents = true;
            return watch;
        }
        catch (Exception error) when (IsFolderError(error))
        {
            watch?.Dispose();
            return null;
        }
    }

    private void OnChange(object sender, FileSystemEventArgs e)
    {
        var oldPath = (e as RenamedEventArgs)?.OldFullPath;
        var structural = e.ChangeType != WatcherChangeTypes.Changed;
        var inventory = structural &&
            (AffectsInventory(e.FullPath) || (oldPath is not null && AffectsInventory(oldPath)));
        var whiteboard = WhiteboardIndex.AffectsMap(Path.GetRelativePath(root.Path, e.FullPath), structural) ||
            (oldPath is not null && WhiteboardIndex.AffectsMap(Path.GetRelativePath(root.Path, oldPath), structural));
        QueueRefresh(0, e.FullPath, oldPath, inventory, whiteboard);
    }

    private bool AffectsInventory(string path)
    {
        // The extension scan excludes .git directories. Ignore their contents, but
        // keep moves into/out of that tree and all ordinary Explorer notifications.
        var relative = path.AsSpan(root.Path.Length).TrimStart(Path.DirectorySeparatorChar);
        return !relative.StartsWith(".git\\", StringComparison.OrdinalIgnoreCase) &&
            !relative.Contains("\\.git\\", StringComparison.OrdinalIgnoreCase);
    }

    private void OnRootChange(object sender, FileSystemEventArgs e) => QueueRefresh(RestartContentsWatch);

    private void QueueRefresh(int change, string? path = null, string? oldPath = null, bool inventory = false, bool whiteboard = false)
    {
        Interlocked.Increment(ref searchRevision);
        bool schedule;
        lock (batchLock)
        {
            whiteboardChanged |= whiteboard || change != 0;
            if (inventory || change != 0)
            {
                inventoryChanged = true;
                Interlocked.Increment(ref inventoryRevision);
            }
            schedule = pending == 0 && changedPaths.Count == 0;
            pending |= change;
            if (pending == 0)
            {
                if (path is not null) changedPaths.Add(path);
                if (oldPath is not null) changedPaths.Add(oldPath);
                if (changedPaths.Count > MaxChangedPaths) pending = ScanAll;
            }
            if (pending != 0) changedPaths.Clear();
        }
        if (schedule) _ = dispatcher.InvokeAsync(ScheduleNext, DispatcherPriority.Background);
    }

    private void ScheduleNext()
    {
        if (disposed || reading) return;
        bool dirty;
        lock (batchLock) dirty = pending != 0 || changedPaths.Count != 0;
        var delay = needsRead.Count != 0 || dirty ? BatchDelay : RetryDelay;
        if (delay == RetryDelay && WatchersReady && failed.Count == 0) return;
        if (timer.IsEnabled && timer.Interval == delay) return;
        timer.Stop();
        timer.Interval = delay;
        timer.Start();
    }

    internal bool WatchersReady => watcher is not null && (parentPath is null || parentWatcher is not null);

    private async void RefreshOnTick(object? sender, EventArgs e)
    {
        timer.Stop();
        int change;
        bool updateInventory, updateWhiteboard;
        HashSet<string> paths;
        lock (batchLock)
        {
            change = pending;
            updateInventory = inventoryChanged;
            updateWhiteboard = whiteboardChanged;
            paths = changedPaths;
            pending = 0;
            inventoryChanged = false;
            whiteboardChanged = false;
            changedPaths = new(StringComparer.Ordinal);
        }
        if ((change & RestartParentWatch) != 0) StopWatch(ref parentWatcher);
        if ((change & (RestartContentsWatch | RestartParentWatch)) != 0 || (parentPath is not null && parentWatcher is null))
            StopWatch(ref watcher);

        var targets = new HashSet<Branch>(needsRead);
        targets.UnionWith(failed);
        needsRead.Clear();
        if (change != 0 || !WatchersReady) targets.UnionWith(branches.Values);
        else foreach (var path in paths)
        {
            if (Path.GetDirectoryName(path) is { } parent && branches.TryGetValue(parent, out var listing))
                targets.Add(listing);
            // A moved-in directory can have exactly the same name as the one that moved out.
            // Re-read only its already loaded subtree, keeping any rows still present.
            if (branches.ContainsKey(path))
                foreach (var branch in branches.Values)
                    if (branch.Path == path || branch.Path.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                        targets.Add(branch);
        }
        var recoveringWatch = !WatchersReady;
        if (updateInventory || updateWhiteboard) onInventoryChanged(this, updateInventory, updateWhiteboard);
        await RefreshAsync(targets.OrderBy(branch => branch.Path.Length).ToArray());
        if (!disposed && recoveringWatch && WatchersReady)
        {
            Interlocked.Increment(ref inventoryRevision);
            onInventoryChanged(this, true, true);
        }
    }

    private async Task<Exception?> RefreshAsync(Branch[] targets)
    {
        var token = lifetime.Token;
        reading = true;
        try
        {
            // Install watches before the snapshot; events during the read are retained for the next batch.
            if (parentPath is not null && parentWatcher is null)
                await StartWatchAsync(parentPath, Path.GetFileName(root.Path), token);
            if (watcher is null) await StartWatchAsync(root.Path, null, token);
            if (targets.Length == 0) return null;
            var snapshots = await Task.Run(() => Array.ConvertAll(targets, branch => Read(branch, token)), token);
            token.ThrowIfCancellationRequested();
            Exception? rootError = null;
            applyChanges(() =>
            {
                foreach (var snapshot in snapshots)
                {
                    var branch = snapshot.Branch;
                    if (!branches.TryGetValue(branch.Path, out var current) || !ReferenceEquals(current, branch)) continue;
                    if (snapshot.Entries is { } entries)
                    {
                        failed.Remove(branch);
                        Reconcile(branch.Children, entries);
                    }
                    else
                    {
                        failed.Add(branch);
                        // Keep the last good listing through a transient read failure.
                        if (snapshot.Error is DirectoryNotFoundException || (branch.Children.Count == 1 && branch.Children[0].Entry is null))
                            ShowNote(branch.Children, "Cannot read folder", snapshot.Error?.Message);
                        if (branch == root)
                        {
                            rootError = snapshot.Error;
                            if (rootError is DirectoryNotFoundException) StopWatch(ref watcher);
                        }
                    }
                }
            });
            return rootError;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
        finally
        {
            reading = false;
            ScheduleNext();
        }
    }

    private async Task StartWatchAsync(string directory, string? rootName, CancellationToken token)
    {
        var watch = await Task.Run(() => StartWatch(directory, rootName), token);
        if (token.IsCancellationRequested)
        {
            watch?.Dispose();
            token.ThrowIfCancellationRequested();
        }
        if (rootName is null) watcher = watch;
        else parentWatcher = watch;
    }

    private static Snapshot Read(Branch branch, CancellationToken token)
    {
        try { return new(branch, FolderTree.ReadChildren(branch.Path, token), null); }
        catch (Exception error) when (IsFolderError(error)) { return new(branch, null, error); }
    }

    private void Reconcile(ObservableCollection<ExplorerNode> children, FolderEntry[] entries)
    {
        if (entries.Length == 0)
        {
            ShowNote(children, "Empty folder");
            return;
        }
        // Existing entries have the same relative sort order in every snapshot. Removing only
        // absent entries and inserting only new ones keeps WPF's surviving containers intact.
        var present = entries.ToHashSet();
        for (var i = children.Count - 1; i >= 0; i--)
            if (children[i].Entry is { } entry && !present.Contains(entry)) RemoveAt(children, i);

        for (var i = 0; i < entries.Length; i++)
            if (i == children.Count || children[i].Entry != entries[i])
                children.Insert(i, new ExplorerNode(entries[i]));

        if (children.Count > entries.Length) children.RemoveAt(entries.Length); // Loading, empty, or error note.
    }

    private void ShowNote(ObservableCollection<ExplorerNode> children, string label, string? tooltip = null)
    {
        if (children.Count == 1 && children[0] is { Entry: null } note && note.Label == label && note.Tooltip == tooltip) return;
        children.Add(ExplorerNode.Note(label, tooltip));
        for (var i = children.Count - 2; i >= 0; i--) RemoveAt(children, i);
    }

    private void RemoveAt(ObservableCollection<ExplorerNode> children, int index)
    {
        Forget(children[index]);
        children.RemoveAt(index);
    }

    private void Forget(ExplorerNode node)
    {
        if (node.Entry is not { CanExpand: true } entry || !branches.Remove(entry.Path, out var branch)) return;
        needsRead.Remove(branch);
        failed.Remove(branch);
        foreach (var child in branch.Children) Forget(child);
    }

    private static bool IsFolderError(Exception error) => error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private static void StopWatch(ref FileSystemWatcher? watch)
    {
        watch?.Dispose();
        watch = null;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        timer.Stop();
        lifetime.Cancel();
        lifetime.Dispose();
        StopWatch(ref watcher);
        StopWatch(ref parentWatcher);
    }
}
