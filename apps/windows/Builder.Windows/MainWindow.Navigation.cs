using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Builder.Windows;

public partial class MainWindow
{
    private const int MaxNavigationStops = 100;
    private sealed record NavigationStop(TabItem Tab, TextViewport.NavigationPosition? Position, ProjectWhiteboardView.SourceCamera? Camera);
    private readonly List<NavigationStop> navigationBack = [];

    private void RememberNavigationOrigin()
    {
        if (DocumentTabs.SelectedItem is not TabItem tab) return;
        var position = (tab.Content as FileDocumentView)?.Viewport.CaptureNavigationPosition();
        var camera = (tab.Content as ProjectWhiteboardView)?.CaptureSourceCamera();
        var stop = new NavigationStop(tab, position, camera);
        if (navigationBack.Count > 0 && navigationBack[^1] == stop) return;
        if (navigationBack.Count == MaxNavigationStops) navigationBack.RemoveAt(0);
        navigationBack.Add(stop);
    }

    private void NavigateBackOnMouseDown(object sender, MouseButtonEventArgs e)
    {
        // Whiteboard owns Back on its canvas and toolbar for breadcrumb navigation.
        if (e.ChangedButton != MouseButton.XButton1 || DocumentTabs.SelectedContent is ProjectWhiteboardView) return;
        while (navigationBack.Count > 0)
        {
            var stop = navigationBack[^1];
            navigationBack.RemoveAt(navigationBack.Count - 1);
            var viewport = (stop.Tab.Content as FileDocumentView)?.Viewport;
            if (stop.Tab.IsSelected && stop.Position == viewport?.CaptureNavigationPosition()) continue;

            e.Handled = true;
            // A same-tab return doesn't invalidate a query's selected-document check.
            EndCSharpQuery();
            ++searchNavigation;
            ActivateTab(stop.Tab);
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
            return;
        }
    }
}
