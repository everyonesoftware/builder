using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Builder.Windows;

public partial class MainWindow
{
    private const int MaxNavigationStops = 100;
    private sealed record NavigationStop(TabItem Tab, TextViewport.NavigationPosition? Position, ProjectWhiteboardView.NavigationState? Board);
    private readonly List<NavigationStop> navigationBack = [];
    private readonly List<NavigationStop> navigationForward = [];

    private void RememberNavigationOrigin()
    {
        if (DocumentTabs.SelectedItem is TabItem tab) RememberNavigationOrigin(tab);
    }

    private void RememberNavigationOrigin(TabItem tab)
    {
        navigationForward.Clear();
        PushNavigationStop(navigationBack, CaptureNavigationStop(tab));
    }

    private static NavigationStop CaptureNavigationStop(TabItem tab)
    {
        var position = (tab.Content as FileDocumentView)?.Viewport.CaptureNavigationPosition();
        var board = (tab.Content as ProjectWhiteboardView)?.CaptureNavigationState();
        return new(tab, position, board);
    }

    private static void PushNavigationStop(List<NavigationStop> history, NavigationStop stop)
    {
        if (history.Count > 0 && history[^1] == stop) return;
        if (history.Count == MaxNavigationStops) history.RemoveAt(0);
        history.Add(stop);
    }

    private void RemoveNavigationStops(Predicate<NavigationStop> match)
    {
        navigationBack.RemoveAll(match);
        navigationForward.RemoveAll(match);
    }

    private void NavigateOnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.XButton1)
            e.Handled = NavigateHistory(forward: false);
        else if (e.ChangedButton == MouseButton.XButton2)
            e.Handled = NavigateHistory(forward: true);
    }

    private void NavigateOnKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is not (Key.Left or Key.Right) || e.KeyboardDevice.Modifiers != ModifierKeys.Alt) return;
        e.Handled = NavigateHistory(forward: key == Key.Right);
    }

    private bool NavigateHistory(bool forward)
    {
        var history = forward ? navigationForward : navigationBack;
        var current = DocumentTabs.SelectedItem is TabItem tab ? CaptureNavigationStop(tab) : null;
        while (history.Count > 0)
        {
            var stop = history[^1];
            history.RemoveAt(history.Count - 1);
            var board = stop.Tab.Content as ProjectWhiteboardView;
            if (stop == current || (stop.Board is { } snapshot && board?.CanRestoreNavigationState(snapshot) != true)) continue;

            if (current is not null) PushNavigationStop(forward ? navigationBack : navigationForward, current);
            // A same-tab return doesn't invalidate a query's selected-document check.
            EndProjectQuery();
            StopRequest(ref snapshotDefinition);
            ++searchNavigation;
            (DocumentTabs.SelectedContent as ProjectWhiteboardView)?.CancelSource();
            ActivateTab(stop.Tab);
            var viewport = (stop.Tab.Content as FileDocumentView)?.Viewport;
            if (stop.Position is { } position && viewport is not null)
            {
                DocumentTabs.UpdateLayout();
                viewport.RestoreNavigationPosition(position);
            }
            if (stop.Board is { } state && board is not null)
            {
                DocumentTabs.UpdateLayout();
                board.RestoreNavigationState(state);
                return true;
            }
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (!stop.Tab.IsSelected) return;
                if (viewport?.IsVisible == true) viewport.Focus();
                else stop.Tab.Focus();
            }, DispatcherPriority.Input);
            return true;
        }
        return false;
    }
}
