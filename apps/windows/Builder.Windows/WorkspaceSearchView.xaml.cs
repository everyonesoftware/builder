using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Builder.Core;

namespace Builder.Windows;

public partial class WorkspaceSearchView : UserControl
{
    private readonly ObservableCollection<ResultRow> matches = [];
    private readonly Dictionary<string, ResultGroup> contentGroups = new(StringComparer.Ordinal);
    private readonly ResultGroup filenameGroup = new("Filenames", isFilenames: true);
    private string groupedQuery = "";
    private readonly Func<string, SearchMode, Action<IReadOnlyList<SearchHit>>, SearchDiagnostics, CancellationToken, Task<SearchSummary>> search;
    private SearchDiagnostics? diagnostics;
    internal Action<string> WriteDiagnosticsClipboard { get; set; } = text => Clipboard.SetText(text);
    private CancellationTokenSource? running;
    private double scrollOffset;
    private int filenames, lines;
    private bool disposed;
    private bool openDocumentsOnly;
    internal long CriteriaRevision { get; private set; }

    internal event Action<string>? TitleChanged;
    internal event Action? BackRequested;
    internal event Action? RefreshRequested;
    internal event Func<SearchHit, string, Task>? ResultRequested;

    internal WorkspaceSearchView(Func<string, SearchMode, Action<IReadOnlyList<SearchHit>>, SearchDiagnostics, CancellationToken, Task<SearchSummary>> search)
    {
        this.search = search;
        InitializeComponent();
        var groups = new ListCollectionView(matches);
        groups.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ResultRow.Group)));
        SearchResults.ItemsSource = groups;
        ClearSearch.IsEnabled = false;
        Loaded += (_, _) => Dispatcher.InvokeAsync(RestoreScroll, DispatcherPriority.Loaded);
    }

    internal void SetScope(string? root, bool refresh)
    {
        contentGroups.Clear();
        openDocumentsOnly = root is null;
        var name = Path.GetFileName(root);
        SearchScope.Text = root is null ? "Scope: Open documents" : "Folder: " + (string.IsNullOrEmpty(name) ? root : name);
        SearchScope.ToolTip = root;
        if (refresh) Refresh();
    }

    internal void FocusQuery(bool select)
    {
        SearchQuery.Focus();
        if (select) SearchQuery.SelectAll();
    }

    internal void DisposeSearch()
    {
        disposed = true;
        running?.Cancel();
    }

    internal void ShowSearchMessage(string text) => SetStatus(text);

    private void CriteriaChanged(object sender, RoutedEventArgs e)
    {
        if (SearchResults is null) return; // Initial checked state during XAML construction.
        var query = SearchQuery.Text;
        TitleChanged?.Invoke(query.Length == 0 ? "New Search" : query == query.Trim() ? "Search: " + query : $"Search: “{query}”");
        ClearSearch.IsEnabled = SearchQuery.Text.Length != 0;
        SearchPlaceholder.Visibility = ClearSearch.IsEnabled ? Visibility.Collapsed : Visibility.Visible;
        Refresh();
    }

    private async void Refresh()
    {
        if (disposed) return;
        CriteriaRevision++;
        running?.Cancel();
        running = null;
        scrollOffset = 0;
        FindResultScroll()?.ScrollToTop();
        matches.Clear();
        filenames = lines = 0;
        var query = SearchQuery.Text;
        if (groupedQuery != query)
        {
            groupedQuery = query;
            contentGroups.Clear();
        }
        if (query.Length == 0)
        {
            diagnostics = null;
            CopySearchDiagnostics.IsEnabled = false;
            SetStatus("Type to search filenames or text.");
            return;
        }

        var mode = FilenameMatches.IsChecked == true ? SearchMode.Filenames
            : ContentMatches.IsChecked == true ? SearchMode.Contents : SearchMode.All;
        var trace = diagnostics = new(mode, query.Length);
        CopySearchDiagnostics.IsEnabled = true;
        using var request = new CancellationTokenSource();
        running = request;
        var token = request.Token;
        SetStatus("Searching…", announce: false);
        try
        {
            await Task.Delay(145, token);
            var summary = await search(query, mode, batch =>
            {
                if (running != request || token.IsCancellationRequested) return;
                foreach (var hit in batch)
                {
                    if (hit.Line is null) filenames++; else lines++;
                    matches.Add(new(hit, query, openDocumentsOnly, GroupFor(hit)));
                }
                if (SearchResults.SelectedIndex < 0) SelectVisibleResult(0, 1, scroll: false);
                SetStatus(Counts(mode) + " · Searching…", announce: false);
            }, trace, token);
            trace.Finish("completed", summary);
            if (running != request || token.IsCancellationRequested) return;
            var status = matches.Count == 0 ? (summary.Skipped > 0 ? "No matches in files that could be searched." : "No matches.")
                : Counts(mode);
            if (summary.Skipped > 0) status += $" · {summary.Skipped:N0} unreadable or unsupported items";
            if (summary.Truncated) status += " · Result limit reached. Narrow your search.";
            SetStatus(status);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { trace.Finish("canceled"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            trace.Finish("failed");
            if (running == request && !token.IsCancellationRequested) SetStatus($"Couldn’t complete search. {error.Message}");
        }
        finally { if (running == request) running = null; }
    }

    private string Counts(SearchMode mode)
    {
        var names = $"{filenames:N0} filename {(filenames == 1 ? "match" : "matches")}";
        var text = $"{lines:N0} matching {(lines == 1 ? "line" : "lines")}";
        return mode switch { SearchMode.Filenames => names, SearchMode.Contents => text, _ => names + " · " + text };
    }

    private void SetStatus(string text, bool announce = true)
    {
        SearchStatus.Text = text;
        if (announce && IsVisible && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            UIElementAutomationPeer.CreatePeerForElement(SearchStatus)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void ClearQuery(object sender, RoutedEventArgs e) { SearchQuery.Clear(); SearchQuery.Focus(); }
    private void CopyDiagnostics(object sender, RoutedEventArgs e)
    {
        if (diagnostics is null) return;
        try { WriteDiagnosticsClipboard(diagnostics.Export()); }
        catch (ExternalException) { SetStatus("Clipboard unavailable. Try copying diagnostics again."); }
    }
    private void RefreshQuery(object sender, RoutedEventArgs e) => RefreshFromDisk();

    private void RefreshFromDisk()
    {
        RefreshRequested?.Invoke();
        Refresh();
    }

    private ResultGroup GroupFor(SearchHit hit)
    {
        if (hit.Line is null) return filenameGroup;
        if (!contentGroups.TryGetValue(hit.Path, out var group))
            contentGroups.Add(hit.Path, group = new(openDocumentsOnly ? hit.Path : hit.RelativePath));
        return group;
    }

    private void GroupToggled(object sender, RoutedEventArgs e)
    {
        if (sender is not Expander { DataContext: CollectionViewGroup { Name: ResultGroup group } } expander || !ReferenceEquals(e.Source, expander)) return;
        group.IsExpanded = expander.IsExpanded;
        if (!group.IsExpanded && SearchResults.SelectedItem is ResultRow selected && ReferenceEquals(selected.Group, group))
            SelectVisibleResult(SearchResults.SelectedIndex + 1, 1, scroll: false, fallBack: true);
    }

    private void SelectVisibleResult(int start, int direction, bool scroll, bool fallBack = false)
    {
        int Find(int index, int step)
        {
            for (; index >= 0 && index < SearchResults.Items.Count; index += step)
                if (SearchResults.Items[index] is ResultRow { Group.IsExpanded: true }) return index;
            return -1;
        }
        var index = Find(start, direction);
        if (index < 0 && fallBack) index = Find(start - direction, -direction);
        if (index < 0 && !fallBack) return;
        SearchResults.SelectedIndex = index;
        if (scroll && index >= 0) SearchResults.ScrollIntoView(SearchResults.SelectedItem);
    }

    private void ResultSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SearchResults.SelectedItem is ResultRow { Group.IsExpanded: false })
        {
            SelectVisibleResult(SearchResults.SelectedIndex + 1, 1, scroll: false, fallBack: true);
            return;
        }
        OpenSearchResult.IsEnabled = SearchResults.SelectedItem is ResultRow;
    }

    private async Task OpenResultAsync(ResultRow? row)
    {
        if (row is { Group.IsExpanded: true } && ResultRequested is { } open) await open(row.Hit, SearchQuery.Text);
    }

    private async void OpenWithButton(object sender, RoutedEventArgs e) => await OpenResultAsync(SearchResults.SelectedItem as ResultRow);

    private async void OpenWithPointer(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject element && ItemsControl.ContainerFromElement(SearchResults, element) is ListBoxItem { Content: ResultRow row })
            await OpenResultAsync(row);
    }

    private async void HandleKeys(object sender, KeyEventArgs e)
    {
        if (e.KeyboardDevice.Modifiers != ModifierKeys.None) return;
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            BackRequested?.Invoke();
        }
        else if (e.Key == Key.F5)
        {
            e.Handled = true;
            RefreshFromDisk();
        }
        else if (e.Key == Key.Enter && (SearchQuery.IsKeyboardFocusWithin || e.OriginalSource is ListBoxItem || e.OriginalSource == SearchResults))
        {
            e.Handled = true;
            await OpenResultAsync(SearchResults.SelectedItem as ResultRow);
        }
        // With focus in the list, let the native ListBox move focus and selection together.
        else if (SearchQuery.IsKeyboardFocusWithin && e.Key is Key.Up or Key.Down && SearchResults.Items.Count > 0)
        {
            e.Handled = true;
            var delta = e.Key == Key.Down ? 1 : -1;
            var start = SearchResults.SelectedIndex < 0 ? (delta > 0 ? 0 : SearchResults.Items.Count - 1) : SearchResults.SelectedIndex + delta;
            SelectVisibleResult(start, delta, scroll: true);
        }
    }

    private void TrackScroll(object sender, ScrollChangedEventArgs e)
    {
        if (IsVisible && e.ViewportHeight > 0 && e.VerticalChange != 0) scrollOffset = e.VerticalOffset;
    }

    private void RestoreScroll() => FindResultScroll()?.ScrollToVerticalOffset(scrollOffset);

    private ScrollViewer? FindResultScroll() => FindScroll(SearchResults);

    private static ScrollViewer? FindScroll(DependencyObject element)
    {
        if (element is ScrollViewer scroll) return scroll;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            if (FindScroll(VisualTreeHelper.GetChild(element, i)) is { } child) return child;
        return null;
    }

    private sealed class ResultGroup(string label, bool isFilenames = false)
    {
        public string Label { get; } = label;
        public bool IsFilenames { get; } = isFilenames;
        public bool IsExpanded { get; set; } = true;
    }

    private sealed class ResultRow
    {
        public ResultRow(SearchHit hit, string query, bool openDocumentsOnly, ResultGroup group)
        {
            Hit = hit;
            Group = group;
            DisplayPath = openDocumentsOnly ? hit.Path : hit.RelativePath;
            var name = Path.GetFileName(hit.RelativePath);
            var text = hit.Line is null ? name : hit.Text;
            var index = hit.Line is null ? name.IndexOf(query, StringComparison.OrdinalIgnoreCase) : hit.SnippetColumn;
            if (index >= 0 && index < text.Length)
            {
                var length = Math.Min(hit.Line is null ? query.Length : hit.Length, text.Length - index);
                // Preserve the visible match in narrow panes; the tooltip retains the full snippet.
                var start = Math.Max(0, index - 12);
                if (start > 0 && char.IsLowSurrogate(text[start])) start--;
                Before = (start > 0 || hit.Line is not null && hit.Column > hit.SnippetColumn ? "…" : "") + text[start..index];
                Match = text.Substring(index, length);
                After = text[(index + length)..];
            }
            else Before = text;
            Detail = Path.GetDirectoryName(DisplayPath) is { Length: > 0 } directory ? directory : "Folder root";
        }

        public SearchHit Hit { get; }
        private string DisplayPath { get; }
        public ResultGroup Group { get; }
        public string Prefix => Hit.Line is { } line ? (line + 1).ToString() : "▤";
        public string FontName => Hit.Line is null ? "Segoe UI" : "Consolas";
        public string AccessibleName => Hit.Line is { } line ? $"{DisplayPath}, line {line + 1}: {Hit.Text}" : DisplayPath;
        public string Detail { get; }
        public Visibility DetailVisibility => Hit.Line is null ? Visibility.Visible : Visibility.Collapsed;
        public string Before { get; } = "";
        public string Match { get; } = "";
        public string After { get; } = "";
    }
}