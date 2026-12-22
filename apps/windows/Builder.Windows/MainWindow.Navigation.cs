using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Builder.Windows;

public partial class MainWindow
{
    private const int MaxNavigationStops = 100;
    private sealed record NavigationStop(TabItem Tab, TextViewport.NavigationPosition? Position, ProjectWhiteboardView.SourceCamera? Camera);
    private readonly List<NavigationStop> navigationBack = [];
    private readonly List<NavigationStop> navigationForward = [];

    private void RememberNavigationOrigin()
    {
        navigationForward.Clear();
        if (CaptureNavigationStop() is { } origin) PushNavigationStop(navigationBack, origin);
    }

    private NavigationStop? CaptureNavigationStop()
    {
        if (DocumentTabs.SelectedItem is not TabItem tab) return null;
        var position = (tab.Content as FileDocumentView)?.Viewport.CaptureNavigationPosition();
        var camera = (tab.Content as ProjectWhiteboardView)?.CaptureSourceCamera();
        return new(tab, position, camera);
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
        // Whiteboard owns Back on its canvas and toolbar for breadcrumb navigation.
        if (e.ChangedButton == MouseButton.XButton1 && DocumentTabs.SelectedContent is not ProjectWhiteboardView)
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
        var current = CaptureNavigationStop();
        while (history.Count > 0)
        {
            var stop = history[^1];
            history.RemoveAt(history.Count - 1);
            if (stop == current) continue;

            if (current is not null) PushNavigationStop(forward ? navigationBack : navigationForward, current);
            // A same-tab return doesn't invalidate a query's selected-document check.
            EndCSharpQuery();
            ++searchNavigation;
            ActivateTab(stop.Tab);
            var viewport = (stop.Tab.Content as FileDocumentView)?.Viewport;
            if (stop.Position is { } position && viewport is not null)
            {
                DocumentTabs.UpdateLayout();
                viewport.RestoreNavigationPosition(position);
            }
            if (stop.Camera is { } camera && stop.Tab.Content is ProjectWhiteboardView board)
            {
                DocumentTabs.UpdateLayout();
                board.RestoreSourceCamera(camera);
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
