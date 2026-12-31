using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Builder.Core;
using Builder.Extensions.Files;
using Builder.Windows.Extensions;

namespace Builder.Windows;

public partial class MainWindow
{
    public static RoutedCommand NewSearchTabCommand { get; } = new();

    private readonly SemaphoreSlim searchWorkers = new(2);
    private TabItem? lastFileTab;
    private long searchNavigation;
    private SearchCatalogCache searchCatalog = new();

    private sealed class SearchCatalogCache
    {
        internal (long Revision, SearchCatalog Catalog)? Entry;
    }

    private void InitializeSearch()
    {
        NewSearchItem.CommandTarget = this;
        CommandBindings.Add(new(NewSearchTabCommand, (_, _) => CreateSearch()));
        InputBindings.Add(new KeyBinding(ApplicationCommands.Find, Key.F, ModifierKeys.Control));
        CommandBindings.Add(new(ApplicationCommands.Find, (_, _) =>
        {
            if (DocumentTabs.SelectedContent is FileDocumentView { Document.HasLongLines: true } view) view.ShowFileFind();
        }, (_, e) =>
        {
            e.CanExecute = DocumentTabs.SelectedContent is FileDocumentView { Document.HasLongLines: true };
            e.Handled = true;
        }));
    }

    private void CreateSearch()
    {
        var view = new WorkspaceSearchView(SearchWorkspaceAsync);
        view.SetScope(workspacePath, refresh: false);
        var tab = new TabItem
        {
            Header = "New Search", HeaderTemplate = (DataTemplate)FindResource("SearchTabHeader"), Content = view,
        };
        AutomationProperties.SetName(tab, "New Search");
        view.TitleChanged += title =>
        {
            tab.Header = title;
            AutomationProperties.SetName(tab, title);
        };
        view.BackRequested += ReturnFromSearch;
        view.RefreshRequested += () => searchCatalog = new();
        view.ResultRequested += (hit, query) => OpenSearchResultAsync(tab, view, hit, query);
        ActivateTab(tab);
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (tab.IsSelected) view.FocusQuery();
        }, DispatcherPriority.Input);
    }

    private void ReturnFromSearch()
    {
        var destination = lastFileTab is { } previous && DocumentTabs.Items.Contains(previous) ? previous
            : DocumentTabs.Items.OfType<TabItem>().LastOrDefault(tab => tab.Content is not WorkspaceSearchView);
        if (destination is null) { ViewMenu.Focus(); return; }
        ActivateTab(destination);
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!destination.IsSelected) return;
            if (destination.Content is FileDocumentView view && view.Viewport.IsVisible) view.Viewport.Focus();
            else destination.Focus();
        }, DispatcherPriority.Input);
    }

    private void RefreshSearchScope()
    {
        searchCatalog = new();
        foreach (var tab in DocumentTabs.Items.OfType<TabItem>())
            if (tab.Content is WorkspaceSearchView search) search.SetScope(workspacePath, refresh: true);
    }

    private async Task<SearchSummary> SearchWorkspaceAsync(string query, SearchMode mode, Func<IReadOnlyList<SearchHit>, int, int> publish,
        SearchDiagnostics trace, CancellationToken cancellation)
    {
        var folder = workspaceFolder;
        var root = workspacePath;
        var cache = searchCatalog;
        var canCache = folder?.CanCacheSearchFiles == true;
        var buffers = new Dictionary<string, TextDocument>(StringComparer.Ordinal);
        foreach (var (path, tab) in fileTabs)
            if (tab.Content is FileDocumentView { Document: { } document }) buffers.Add(path, document);
        trace.Begin(root is null ? "open-documents" : "folder", buffers.Count);

        await searchWorkers.WaitAsync(cancellation);
        try
        {
            return await Task.Run(() =>
            {
                cancellation.ThrowIfCancellationRequested();
                var revision = folder?.SearchRevision;
                SearchCatalog? files = null;
                if (canCache)
                    lock (cache)
                        if (cache.Entry is { } entry && entry.Revision == revision) files = entry.Catalog;
                trace.CatalogStarted(files is not null ? "hit" : canCache ? "miss" : "unavailable");
                if (files is null)
                {
                    files = WorkspaceSearch.FindFiles(root, buffers.Keys, cancellation, ReadSearchDocument);
                    if (canCache && revision is { } stable && stable == folder!.SearchRevision)
                        lock (cache)
                            if (stable == folder.SearchRevision) cache.Entry = (stable, files);
                }
                trace.ScanStarted(files);
                return WorkspaceSearch.Search(files, buffers, query, mode, batch =>
                {
                    // Backpressure: at most one batch per worker can be awaiting presentation.
                    var queuedAt = Stopwatch.GetTimestamp();
                    for (var index = 0; index < batch.Count;)
                    {
                        var start = index;
                        index = Dispatcher.InvokeAsync(() =>
                        {
                            cancellation.ThrowIfCancellationRequested();
                            var next = publish(batch, start);
                            trace.SliceShown(batch, start, next, queuedAt);
                            return next;
                        }, DispatcherPriority.Background, cancellation).Task.GetAwaiter().GetResult();
                    }
                }, cancellation, (path, token) =>
                {
                    var started = Stopwatch.GetTimestamp();
                    int? characters = null;
                    try
                    {
                        var document = ReadSearchDocument(path, token);
                        characters = document.Text.Length;
                        return document;
                    }
                    finally { if (!token.IsCancellationRequested) trace.ReadFinished(SearchDiagnostics.Elapsed(started), characters); }
                });
            }, cancellation);
        }
        finally { searchWorkers.Release(); }
    }

    private async Task OpenSearchResultAsync(TabItem origin, WorkspaceSearchView search, SearchHit hit, string query)
    {
        if (!origin.IsSelected) return;
        var navigation = ++searchNavigation;
        var criteria = search.CriteriaRevision;
        var scope = workspaceFolder;
        TextDocument? verified = null;
        if (!fileTabs.TryGetValue(hit.Path, out var existing) || existing.Content is not FileDocumentView { Document: not null })
        {
            try { verified = await Task.Run(() => ReadSearchDocument(hit.Path, default)); }
            catch (Exception error) when (IsFileError(error))
            {
                if (StillCurrent()) search.ShowSearchMessage("Couldn’t open that result. Run the search again for updated results.");
                return;
            }
        }
        if (!StillCurrent()) return;
        var destination = hit.Path;
        if (verified is not null && !fileTabs.ContainsKey(destination))
        {
            foreach (var (path, candidate) in fileTabs)
                if (string.Equals(path, hit.Path, StringComparison.OrdinalIgnoreCase) &&
                    candidate.Content is FileDocumentView { Document: { } current } && verified.HasSameFileIdentity(current))
                {
                    destination = path;
                    break;
                }
        }
        await OpenFileAsync(destination, verifiedSearchDocument: verified, fromSearch: true);
        if (!fileTabs.TryGetValue(destination, out var tab)) return;
        if (!tab.IsSelected || navigation != searchNavigation || tab.Content is not FileDocumentView { Document: { } document } view) return;

        // A search result is a snapshot. Never highlight the old column if the source changed.
        int? offset = null;
        if (hit.Line is { } line)
        {
            if (line < 0 || line >= document.LineCount || !SearchMatchStillAt(document.GetLine(line), hit, query))
                search.ShowSearchMessage("That match moved. Run the search again for updated results.");
            else offset = document.GetLineStart(line) + hit.Column;
        }
        if (offset is not null && view.Mode == MarkdownViewMode.Preview) view.SetMarkdownMode(MarkdownViewMode.Source);
        await Dispatcher.InvokeAsync(() =>
        {
            if (!tab.IsSelected || navigation != searchNavigation || !ReferenceEquals(document, view.Document)) return;
            if (offset is { } start) view.Viewport.SelectSearchMatch(start, hit.Length);
            if (view.Viewport.IsVisible) view.Viewport.Focus(); else tab.Focus();
        }, DispatcherPriority.Loaded);

        bool StillCurrent() => origin.IsSelected && navigation == searchNavigation && criteria == search.CriteriaRevision &&
            ReferenceEquals(scope, workspaceFolder);
    }

    private static TextDocument ReadSearchDocument(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Use the same non-redirected handle for eligibility, decoding, and the document opened from a hit.
        using var stream = LocalFile.TryOpen(path, out _, ignoreCase: false) ??
            throw new IOException("Search reads require a regular file on a local fixed drive.");
        return TextDocument.Read(stream, token);
    }

    private static bool SearchMatchStillAt(ReadOnlySpan<char> line, SearchHit hit, string query) =>
        hit.Column >= 0 && hit.Length == query.Length && hit.Column <= line.Length - hit.Length &&
        line.Slice(hit.Column, hit.Length).Equals(query, StringComparison.OrdinalIgnoreCase);
}
