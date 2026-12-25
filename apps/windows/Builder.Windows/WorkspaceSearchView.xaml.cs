using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Builder.Core;

namespace Builder.Windows;

public partial class WorkspaceSearchView : UserControl
{
    private static readonly TimeSpan PublishBudget = TimeSpan.FromMilliseconds(4);
    private readonly VisibleRows matches = new();
    private readonly Dictionary<string, ResultGroup> contentGroups = new(StringComparer.Ordinal);
    private string groupedQuery = "";
    private readonly Func<string, SearchMode, Func<IReadOnlyList<SearchHit>, int, int>, SearchDiagnostics, CancellationToken, Task<SearchSummary>> search;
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

    internal WorkspaceSearchView(Func<string, SearchMode, Func<IReadOnlyList<SearchHit>, int, int>, SearchDiagnostics, CancellationToken, Task<SearchSummary>> search)
    {
        this.search = search;
        InitializeComponent();
        SearchResults.ItemsSource = matches;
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

    internal void FocusQuery() => SearchQuery.Focus();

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
        else
        {
            foreach (var group in contentGroups.Values) group.Rows.Clear();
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
            var summary = await search(query, mode, (batch, index) =>
            {
                if (running != request || token.IsCancellationRequested) return batch.Count;
                var started = Stopwatch.GetTimestamp();
                ResultGroup? changedGroup = null;
                do
                {
                    var hit = batch[index++];
                    if (hit.Line is null)
                    {
                        if (filenames++ == 0) matches.Add(new ResultGroup("Filenames", isFilenames: true));
                        matches.Add(new ResultRow(hit, query, openDocumentsOnly, null));
                        continue;
                    }
                    lines++;
                    var group = GroupFor(hit);
                    if (changedGroup is not null && changedGroup != group) changedGroup.NotifyCount();
                    changedGroup = group;
                    var first = group.Rows.Count == 0;
                    var row = new ResultRow(hit, query, openDocumentsOnly, group);
                    group.Rows.Add(row);
                    if (first) matches.Add(group);
                    if (group.IsExpanded) matches.Add(row);
                } while (index < batch.Count && Stopwatch.GetElapsedTime(started) < PublishBudget);
                changedGroup?.NotifyCount();
                if (SearchResults.SelectedIndex < 0) SelectVisibleResult(0, 1, scroll: false);
                SetStatus(Counts(mode) + " · Searching…", announce: false);
                return index;
            }, trace, token);
            trace.Finish("completed", summary);
            if (running != request || token.IsCancellationRequested) return;
            var status = filenames + lines == 0 ? (summary.Skipped > 0 ? "No matches in files that could be searched." : "No matches.")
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
        if (!contentGroups.TryGetValue(hit.Path, out var group))
            contentGroups.Add(hit.Path, group = new(openDocumentsOnly ? hit.Path : hit.RelativePath, expansionChanged: UpdateGroupVisibility));
        return group;
    }

    private void UpdateGroupVisibility(ResultGroup group)
    {
        var index = matches.IndexOf(group);
        if (index < 0 || group.IsFilenames) return;
        var scroll = FindResultScroll();
        var offset = scroll?.VerticalOffset ?? scrollOffset;
        var selected = SearchResults.SelectedItem;
        var focusInList = SearchResults.IsKeyboardFocusWithin;
        var focused = Keyboard.FocusedElement as DependencyObject;
        var focusedRow = focused is not null && ItemsControl.ContainerFromElement(SearchResults, focused) is ListBoxItem container
            ? container.Content : null;
        var hiddenSelection = !group.IsExpanded && selected is ResultRow row && row.Group == group;
        matches.SetGroupVisibility(index + 1, group);
        if (!hiddenSelection) SearchResults.SelectedItem = selected;
        else
        {
            SelectVisibleResult(index + 1, 1, scroll: false, fallBack: true);
            if (SearchResults.SelectedIndex < 0) SearchResults.SelectedItem = group;
        }
        scroll?.ScrollToVerticalOffset(offset);
        if (focusInList)
        {
            // The selected hit may be offscreen in a different file. Restore the disclosure's
            // focus independently, unless its collapse removed the selected hit.
            var target = hiddenSelection ? SearchResults.SelectedItem : focusedRow;
            if (target is null || !matches.Contains(target)) target = group;
            if (hiddenSelection) SearchResults.ScrollIntoView(target);
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (IsVisible && (SearchResults.IsKeyboardFocusWithin || Keyboard.FocusedElement is null ||
                    ReferenceEquals(Keyboard.FocusedElement, focused)) &&
                    SearchResults.ItemContainerGenerator.ContainerFromItem(target) is ListBoxItem item)
                {
                    if (target is ResultGroup && FindVisual<ToggleButton>(item) is { } disclosure) disclosure.Focus();
                    else item.Focus();
                }
            }, DispatcherPriority.Loaded);
        }
    }

    private void SelectVisibleResult(int start, int direction, bool scroll, bool fallBack = false)
    {
        int Find(int index, int step)
        {
            for (; index >= 0 && index < SearchResults.Items.Count; index += step)
                if (SearchResults.Items[index] is ResultRow) return index;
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
        OpenSearchResult.IsEnabled = SearchResults.SelectedItem is ResultRow;
    }

    private async Task OpenResultAsync(ResultRow? row)
    {
        if (row is not null && row.Group?.IsExpanded != false && ResultRequested is { } open) await open(row.Hit, SearchQuery.Text);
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
        else if (e.Key is Key.Enter or Key.Space && e.OriginalSource is ListBoxItem { Content: ResultGroup { IsFilenames: false } group })
        {
            e.Handled = true;
            group.IsExpanded = !group.IsExpanded;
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

    private ScrollViewer? FindResultScroll() => FindVisual<ScrollViewer>(SearchResults);

    private static T? FindVisual<T>(DependencyObject element) where T : DependencyObject
    {
        if (element is T match) return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            if (FindVisual<T>(VisualTreeHelper.GetChild(element, i)) is { } child) return child;
        return null;
    }

    private sealed class VisibleRows : ObservableCollection<object>
    {
        // WPF's default list view does not accept multi-item Add/Remove notifications.
        // Disclosure changes use one reset; streaming only appends and never resets the view.
        public void SetGroupVisibility(int start, ResultGroup group)
        {
            for (var i = 0; i < group.Rows.Count; i++)
                if (group.IsExpanded) Items.Insert(start + i, group.Rows[i]);
                else Items.RemoveAt(start);
            OnPropertyChanged(new(nameof(Count)));
            OnPropertyChanged(new("Item[]"));
            OnCollectionChanged(new(NotifyCollectionChangedAction.Reset));
        }
    }

    private sealed class ResultGroup(string label, bool isFilenames = false, Action<ResultGroup>? expansionChanged = null) : INotifyPropertyChanged
    {
        private bool expanded = true;
        public string Label { get; } = label;
        public string AccessibleName => Label;
        public string CountText => $"Matching lines: {Rows.Count:N0}";
        public int Count => Rows.Count;
        public bool IsHeader => true;
        public bool IsFilenames { get; } = isFilenames;
        public bool IsExpanded
        {
            get => expanded;
            set
            {
                if (expanded == value) return;
                expanded = value;
                expansionChanged?.Invoke(this);
                PropertyChanged?.Invoke(this, new(nameof(IsExpanded)));
            }
        }
        public List<ResultRow> Rows { get; } = [];
        public event PropertyChangedEventHandler? PropertyChanged;

        public void NotifyCount()
        {
            PropertyChanged?.Invoke(this, new(nameof(Count)));
            PropertyChanged?.Invoke(this, new(nameof(CountText)));
        }
    }

    private sealed class ResultRow
    {
        public ResultRow(SearchHit hit, string query, bool openDocumentsOnly, ResultGroup? group)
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
        public ResultGroup? Group { get; }
        public bool IsHeader => false;
        public bool IsFilenames => false;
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