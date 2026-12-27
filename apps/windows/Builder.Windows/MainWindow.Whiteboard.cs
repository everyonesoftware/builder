using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Builder.Extensions.Lsp;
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
            ((ProjectWhiteboardView)existing.Content).RefreshFileSymbols();
            return;
        }

        var view = new ProjectWhiteboardView { DocumentSymbols = QueryWhiteboardSymbolsAsync };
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
                var buffer = fileTabs.TryGetValue(destination, out var existing) &&
                    existing.Content is FileDocumentView { Document: { } loaded } ? loaded : null;
                if (source.LiveText is { } mapped && mapped != (buffer?.Text ?? snapshot.Text))
                {
                    view.ShowSourceError();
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
        RefreshWhiteboardScope();
    }

    private void RefreshWhiteboardScope(bool resumeReload = false)
    {
        if (ActiveWhiteboard is not { } board) return;
        var block = WhiteboardLanguageServerBlock(out var pendingReload);
        if (board.SetFolder(workspacePath, whiteboardFolderIdentity, block, pendingReload || (resumeReload && block is null)))
            RemoveNavigationStops(stop => stop.Tab.Content is ProjectWhiteboardView);
    }

    private string? WhiteboardLanguageServerBlock(out bool pendingReload)
    {
        pendingReload = false;
        if (workspacePath is not { } root) return null;
        if (!csharpEnabled) return "Enable C#/.NET in View → Extensions to use Project Whiteboard.";
        if (appliedWorkspaceExtensionRoot != root || appliedWorkspaceExtensionIdentity != whiteboardFolderIdentity)
            return "Waiting for the folder’s language server…";
        if (!CSharpProjectAllowed(root)) return "Open the folder’s Extensions menu and approve C#/.NET to use Project Whiteboard.";
        if (roslynExecutable is null) return "Open View → Extensions → Set up C#/.NET to install the language server.";
        if (csharpServerProblem is { } problem) return problem;
        pendingReload = csharpProjectReloading;
        if (csharpProjectLoad is not null || pendingReload) return "Waiting for the C# language server to load the project…";
        if (csharpProjectPath is not null && csharpServer is { } server)
            return server.SupportsDocumentSymbols switch
            {
                true => null,
                false => "The C# language server does not support document symbols.",
                _ => "Waiting for the C# language server to initialize…",
            };
        return "Choose View → Load C# Project or Solution to use Project Whiteboard.";
    }

    private async Task<(LspDocumentSymbol[] Symbols, string? LiveText)?> QueryWhiteboardSymbolsAsync(string path, CancellationToken token)
    {
        if (WhiteboardLanguageServerBlock(out _) is not null || CSharpServerFor(path) is not { SupportsDocumentSymbols: true } server) return null;
        string? CurrentText() => fileTabs.TryGetValue(path, out var tab) && tab.Content is FileDocumentView { AnalysisDocument: { } source }
            ? source.Text : null;
        var liveText = CurrentText();
        var (response, analyzedText) = await server.WhiteboardDocumentSnapshotAsync(path, liveText, null, token);
        token.ThrowIfCancellationRequested();
        if (server != CSharpServerFor(path) || WhiteboardLanguageServerBlock(out _) is not null || liveText != CurrentText() ||
            response.ValueKind != JsonValueKind.Array || analyzedText is null) return null;
        return (LspDocumentSymbols.Decode(response, new Uri(path).AbsoluteUri, token), analyzedText);
    }

    private void OnWorkspaceInventoryChanged(ExplorerFolder folder, WorkspaceChanges changes)
    {
        if ((changes & WorkspaceChanges.Extensions) != 0) QueueWorkspaceExtensionRefresh(folder);
        if (folder != workspaceFolder) return;
        if ((changes & WorkspaceChanges.Whiteboard) != 0) ActiveWhiteboard?.RefreshFromDisk();
        if ((changes & WorkspaceChanges.CSharpProject) != 0) QueueCSharpProjectRefresh();
    }
}
