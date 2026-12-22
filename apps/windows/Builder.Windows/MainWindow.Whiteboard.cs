using System.Windows;
using System.Windows.Controls;
using Builder.Windows.Extensions;

namespace Builder.Windows;

public partial class MainWindow
{
    private static readonly DependencyPropertyKey WhiteboardTabActionsPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(WhiteboardTabActions), typeof(FrameworkElement), typeof(MainWindow), new PropertyMetadata(null));
    public static readonly DependencyProperty WhiteboardTabActionsProperty = WhiteboardTabActionsPropertyKey.DependencyProperty;
    public FrameworkElement? WhiteboardTabActions => (FrameworkElement?)GetValue(WhiteboardTabActionsProperty);

    private MsBuildLocalFile.Identity? whiteboardFolderIdentity;
    private ProjectWhiteboardView? ActiveWhiteboard => DocumentTabs.Items.OfType<TabItem>()
        .Select(tab => tab.Content).OfType<ProjectWhiteboardView>().FirstOrDefault();

    private void ShowProjectWhiteboard(object sender, RoutedEventArgs e)
    {
        if (DocumentTabs.Items.OfType<TabItem>().FirstOrDefault(tab => tab.Content is ProjectWhiteboardView) is { } existing)
        {
            OpenToolTab(existing);
            return;
        }

        var view = new ProjectWhiteboardView();
        var tab = new TabItem
        {
            Header = "Project Whiteboard", HeaderTemplate = (DataTemplate)FindResource("DocumentTabHeader"), Content = view,
        };
        view.Navigating += () => { if (tab.IsSelected) RememberNavigationOrigin(tab); };
        view.SourceRequested += async (source, graph, token) =>
        {
            if (!tab.IsSelected) return;
            try
            {
                var snapshot = await Task.Run(() => graph.Workspace.ReadSource(source, token), token);
                if (!StillCurrent()) return;
                var destination = source.Path;
                if (fileTabs.TryGetValue(destination, out var exact))
                {
                    if (exact.Content is FileDocumentView { Document: { } open } && !snapshot.HasSameFileIdentity(open))
                    {
                        view.ShowSourceError();
                        return;
                    }
                }
                else
                {
                    foreach (var (path, candidate) in fileTabs)
                    {
                        // A case-insensitive spelling is not enough on Windows directories that enable case sensitivity.
                        if (!string.Equals(path, destination, StringComparison.OrdinalIgnoreCase) ||
                            candidate.Content is not FileDocumentView { Document: { } document } || !snapshot.HasSameFileIdentity(document)) continue;
                        destination = path;
                        break;
                    }
                }
                if (fileTabs.TryGetValue(destination, out var existing) &&
                    existing.Content is FileDocumentView { Document: { } buffer } && buffer.Text != snapshot.Text)
                {
                    // The map's coordinates come from saved source, not the live editor buffer.
                    RememberNavigationOrigin();
                    ActivateTab(existing);
                    return;
                }
                await OpenFileAsync(destination, sourceLine: source.Line, sourceColumn: source.Column, verifiedSearchDocument: snapshot);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (IsFileError(error))
            {
                if (StillCurrent()) view.ShowSourceError();
            }
            // A source-index upgrade does not invalidate a verified manifest from the same overview.
            bool StillCurrent() => !token.IsCancellationRequested && tab.IsSelected;
        };
        OpenToolTab(tab);
        view.SetFolder(workspacePath, whiteboardFolderIdentity);
    }

    private void RefreshWhiteboardScope()
    {
        if (ActiveWhiteboard?.SetFolder(workspacePath, whiteboardFolderIdentity) == true)
            RemoveNavigationStops(stop => stop.Tab.Content is ProjectWhiteboardView);
    }

    private void OnWorkspaceInventoryChanged(ExplorerFolder folder, WorkspaceChanges changes)
    {
        if ((changes & WorkspaceChanges.Extensions) != 0) QueueWorkspaceExtensionRefresh(folder);
        if (folder != workspaceFolder) return;
        if ((changes & WorkspaceChanges.Whiteboard) != 0) ActiveWhiteboard?.RefreshFromDisk();
        if ((changes & WorkspaceChanges.CSharpProject) != 0) QueueCSharpProjectRefresh();
    }
}
