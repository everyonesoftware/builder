using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Builder.Core;
using Builder.Extensions.Api;
using Builder.Extensions.Files;
using Builder.Windows.Extensions;

namespace Builder.Windows;

public partial class MainWindow
{
    private static readonly DependencyPropertyKey WhiteboardTabActionsPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(WhiteboardTabActions), typeof(FrameworkElement), typeof(MainWindow), new PropertyMetadata(null));
    public static readonly DependencyProperty WhiteboardTabActionsProperty = WhiteboardTabActionsPropertyKey.DependencyProperty;
    public FrameworkElement? WhiteboardTabActions => (FrameworkElement?)GetValue(WhiteboardTabActionsProperty);

    private LocalFile.Identity? whiteboardFolderIdentity;
    private ICodeStructureProvider? codeStructure;
    private IExtensionWorkspace? codeStructureFolder;
    private (string, LocalFile.Identity, ExtensionMode)? codeStructureKey;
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
        view.SourceRequested += async (source, token) =>
        {
            if (!tab.IsSelected || codeStructureFolder is not { } folder) return;
            try
            {
                var snapshot = await Task.Run(() => ReadWhiteboardSource(folder, source.Path, token), token);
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
                await OpenFileAsync(destination, sourceLine: source.Line, sourceColumn: source.Column, verifiedSearchDocument: snapshot);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (IsFileError(error))
            {
                if (StillCurrent()) view.ShowSourceError();
            }
            bool StillCurrent() => !token.IsCancellationRequested && tab.IsSelected;
        };
        OpenToolTab(tab);
        RefreshWhiteboardScope();
    }

    private static TextDocument ReadWhiteboardSource(IExtensionWorkspace folder, string path, CancellationToken token)
    {
        using var root = folder.HoldRoot();
        var parent = Path.GetDirectoryName(path)!;
        if (folder.Resolve(path) != path || LocalFile.DirectoryIdentity(parent) is not { } identity)
            throw new IOException("This file is no longer in the folder.");
        using var pin = LocalFile.PinDirectoryPath(parent, identity);
        using var stream = LocalFile.TryOpen(path, out _, ignoreCase: false);
        if (stream is null) throw new IOException("This file is no longer a regular file.");
        return TextDocument.Read(stream, token);
    }

    // The model is built as soon as the folder is approved, so it is ready before the board is opened.
    private void UpdateCodeStructure()
    {
        var wanted = workspacePath is { } root && projectServerEnabled && appliedWorkspaceExtensionRoot == root &&
            whiteboardFolderIdentity is { } identity && appliedWorkspaceExtensionIdentity == identity && ProjectAllowed(root) &&
            // "Always enabled" waits until the folder has its files in it, or the user asks to see it.
            (ModeFor(projectLanguage) != ExtensionMode.AlwaysEnabled || codeStructure is not null || ActiveWhiteboard is not null ||
                workspaceExtensionMatches.ContainsKey(projectLanguage))
            ? (root, identity, ModeFor(projectLanguage)) : ((string, LocalFile.Identity, ExtensionMode)?)null;
        if (wanted == codeStructureKey) return;
        codeStructure?.Dispose();
        codeStructure = null;
        codeStructureFolder = null;
        codeStructureKey = wanted;
        if (wanted is not var (folderRoot, folderIdentity, mode)) return;

        var approval = WorkspaceExtensionApprovalPath(folderIdentity, projectLanguage);
        bool Authorized() => DurableProjectServerMode() == mode &&
            (mode != ExtensionMode.FolderApproval || HasApprovalFile(folderRoot, approval));
        codeStructureFolder = new LocalExtensionWorkspace(folderRoot, folderIdentity);
        codeStructure = projectExtension.CreateCodeStructure();
        codeStructure.Start(codeStructureFolder,
            new ExtensionGrant(Authorized, goLaunchPolicyLock,
                lockDurablePolicy: LockExtensionModeStore),
            CodeStructureCacheFile(folderRoot));
        foreach (var (path, tab) in fileTabs)
            if (tab.Content is FileDocumentView { IsDirty: true, AnalysisDocument: { } document })
                codeStructure.DocumentChanged(path, document.Text);
    }

    // One file for each folder. The extension checks what it holds against the folder itself.
    private string CodeStructureCacheFile(string root)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root)));
        return Path.Combine(projectServerSettings, "CodeStructure", $"{projectExtension.Id}-{key}.json");
    }

    private void CloseCodeStructure()
    {
        codeStructure?.Dispose();
        codeStructure = null;
        codeStructureFolder = null;
        codeStructureKey = null;
    }

    private void RefreshWhiteboardScope()
    {
        UpdateCodeStructure();
        if (ActiveWhiteboard is not { } board) return;
        var name = workspacePath is { } root ? Path.GetFileName(root) is { Length: > 0 } leaf ? leaf : root : "";
        if (board.SetSource(codeStructure, name, WhiteboardBlock()))
            RemoveNavigationStops(stop => stop.Tab.Content is ProjectWhiteboardView);
    }

    private string? WhiteboardBlock()
    {
        if (workspacePath is not { } root) return "Open a folder to map its code.";
        if (!projectServerEnabled) return $"Enable {projectExtension.Name} in View → Extensions to use Project Whiteboard.";
        if (appliedWorkspaceExtensionRoot != root || appliedWorkspaceExtensionIdentity != whiteboardFolderIdentity)
            return "Waiting for the folder’s extensions…";
        return codeStructure is null ? $"Open the folder’s Extensions menu and approve {projectExtension.Name} " +
            "to use Project Whiteboard." : null;
    }

    private void OnWorkspaceInventoryChanged(ExplorerFolder folder, WorkspaceChanges changes,
        IReadOnlyList<string> structurePaths)
    {
        if ((changes & WorkspaceChanges.Extensions) != 0) QueueWorkspaceExtensionRefresh(folder);
        if (folder != workspaceFolder) return;
        if ((changes & WorkspaceChanges.Whiteboard) != 0)
            codeStructure?.FilesChanged(structurePaths);
        if ((changes & WorkspaceChanges.Project) != 0) QueueProjectRefresh();
    }
}
