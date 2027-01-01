using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Builder.Core;
using Builder.Extensions.PowerShell;
using Builder.Windows.Extensions;
using Microsoft.Win32;

namespace Builder.Windows;

public partial class MainWindow
{
    public static RoutedCommand NewFileCommand { get; } = new();

    private int untitledDocumentNumber;
    private readonly Dictionary<TabItem, CancellationTokenSource> pendingEditAnalysis = [];
    private readonly HashSet<TabItem> closingDocumentTabs = [];
    private readonly Dictionary<string, TabItem> pendingNewFiles = new(StringComparer.Ordinal);
    internal Func<string, MessageBoxResult>? ConfirmUnsavedForTests { get; set; }
    internal Func<string, string?>? PickNewFilePathForTests { get; set; }
    private bool resolvingWindowClose;
    private bool confirmedWindowClose;

    private void InitializeEditing()
    {
        NewFileItem.CommandTarget = this;
        CommandBindings.Add(new(NewFileCommand, (_, _) => OpenUntitledDocument(), (_, e) =>
        {
            e.CanExecute = !resolvingWindowClose && closingDocumentTabs.Count == 0;
            e.Handled = true;
        }));
        SaveFileItem.CommandTarget = this;
        CommandBindings.Add(new(ApplicationCommands.Save, async (_, _) =>
        {
            if (DocumentTabs.SelectedItem is TabItem tab) await SaveDocumentAsync(tab);
        }, (_, e) =>
        {
            e.CanExecute = DocumentTabs.SelectedItem is TabItem tab &&
                tab.Content is FileDocumentView { Document: not null, PendingSave: null } view &&
                (view.IsDirty || tab.Tag is null) && !resolvingWindowClose && !closingDocumentTabs.Contains(tab);
            e.Handled = true;
        }));
    }

    private void OpenUntitledDocument()
    {
        var name = $"Untitled-{++untitledDocumentNumber}";
        var view = new FileDocumentView();
        view.SetBreadcrumb(name, null);
        view.ShowResult(TextDocument.CreateEmpty(), null);
        var tab = new TabItem { Header = name, HeaderTemplate = (DataTemplate)FindResource("DocumentTabHeader"), Content = view };
        AutomationProperties.SetName(tab, name);
        view.Viewport.ReplaceText = (start, length, text) => ApplyEdit(tab, view, start, length, text);
        view.RefreshFileStatus();
        RefreshLanguageButton(tab, view);
        ActivateTab(tab);
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (tab.IsSelected) view.Viewport.Focus();
        }, DispatcherPriority.Input);
    }

    private void EnableDocumentEditing(string path, TabItem tab, FileDocumentView view)
    {
        view.Viewport.ReplaceText = (start, length, text) => ApplyEdit(tab, view, start, length, text);
        view.Viewport.SuggestIndentation = IsJson(path) ? context => jsonEnabled && WorkspaceAllows(WorkspaceLanguage.Json, path) ? SmartIndentation.Json(context) : null
            : MsBuildAnalysis.Supports(path) ? context => msBuildEnabled && WorkspaceAllows(WorkspaceLanguage.MsBuild, path) ? SmartIndentation.MsBuild(context) : null
            : projectExtension.Supports(path) ? context => ProjectServerFor(path) is not null ? SmartIndentation.Block(context,
                projectExtension.OpensIndentedBlock, projectExtension.DefaultIndentWidth) : null
            : null;
        if (PowerShellLanguageServer.Supports(path)) view.PowerShellActionRequested += () => ActivatePowerShellForFile(tab);
        if (SnapshotLanguageFor(path) is { } snapshot)
            view.BindExtensionAction(snapshot.Id, () => ActivateSnapshotForFile(tab));
        view.RefreshFileStatus();
    }

    private bool ApplyEdit(TabItem tab, FileDocumentView view, int start, int length, string text)
    {
        if (closingDocumentTabs.Contains(tab) || view.Document is not { } document || start < 0 || length < 0 || start > document.Text.Length - length)
            return false;
        if (document.Text.AsSpan(start, length).SequenceEqual(text)) return true;
        TextDocument updated;
        try { updated = document.WithText(string.Concat(document.Text.AsSpan(0, start), text, document.Text.AsSpan(start + length))); }
        catch (InvalidDataException error)
        {
            view.ShowEditError(error.Message);
            return false;
        }
        CancelAnalysis(tab);
        view.ShowEditedDocument(updated, start, length, text.Length);
        if (tab.Tag is string path)
        {
            if (PowerShellLanguageServer.Supports(path))
            {
                if (updated.Text.Length > PowerShellLanguageServer.MaxSourceLength) ClosePowerShellFile(path);
                RefreshPowerShellCommands();
            }
            if (SnapshotLanguageFor(path) is { } snapshot)
            {
                if (tab.IsSelected) StopRequest(ref snapshotDefinition);
                if (updated.Text.Length > snapshot.Extension.MaxSourceLength)
                    CloseSnapshotFile(path, closing: false);
                RefreshSnapshotCommands();
            }
            _ = ReanalyzeAfterEditAsync(path, tab, view);
        }
        RefreshDirtyState(tab, view);
        return true;
    }

    private async Task ReanalyzeAfterEditAsync(string path, TabItem tab, FileDocumentView view)
    {
        if (DocumentExtensionFor(path) is null && !projectExtension.Supports(path) && !MsBuildAnalysis.Supports(path) &&
            !PowerShellLanguageServer.Supports(path) && !IsGo(path) && SnapshotLanguageFor(path) is null &&
            WebScriptAnalysis.GrammarFor(path) is null) return;
        CancelEditAnalysis(tab);
        var request = new CancellationTokenSource();
        pendingEditAnalysis.Add(tab, request);
        var cancellation = request.Token;
        try
        {
            await Task.Delay(180, cancellation);
            cancellation.ThrowIfCancellationRequested();
            AnalyzeWithDocumentExtension(path, tab, view);
            AnalyzeMsBuild(path, tab, view);
            AnalyzeProjectSource(path, tab, view);
            AnalyzePowerShell(path, tab, view);
            AnalyzeSnapshot(path, tab, view);
            AnalyzeStandaloneSyntax(path, tab, view);
            AnalyzeGo(path, tab, view);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            if (pendingEditAnalysis.TryGetValue(tab, out var current) && ReferenceEquals(current, request))
            {
                pendingEditAnalysis.Remove(tab);
                request.Dispose();
            }
        }
    }

    private void CancelEditAnalysis(TabItem tab)
    {
        if (!pendingEditAnalysis.Remove(tab, out var request)) return;
        request.Cancel();
        request.Dispose();
    }

    private static void RefreshDirtyState(TabItem tab, FileDocumentView view)
    {
        AutomationProperties.SetItemStatus(tab, view.IsDirty ? "Unsaved changes" : "");
        view.RefreshFileStatus();
        CommandManager.InvalidateRequerySuggested();
    }

    private Task<bool> SaveDocumentAsync(TabItem tab)
    {
        if (tab.Content is not FileDocumentView view) return Task.FromResult(false);
        if (view.PendingSave is { } pending) return pending;
        if (view.Document is not { } snapshot || view.SavedDocument is not { } original)
            return Task.FromResult(false);
        var path = tab.Tag as string;
        if (path is not null && !view.IsDirty) return Task.FromResult(true);
        view.PendingSave = SaveAsync();
        RefreshDirtyState(tab, view);
        return view.PendingSave;

        async Task<bool> SaveAsync()
        {
            // Publish PendingSave before any completion can release the tab or clear the marker.
            await Task.Yield();
            try
            {
                if (path is null)
                {
                    path = PickNewFilePath((string)tab.Header);
                    if (path is null) return false;
                    path = Path.GetFullPath(path);
                    if (fileTabs.ContainsKey(path) || !pendingNewFiles.TryAdd(path, tab))
                        throw new IOException("That file is already open. Choose a new file name.");
                    TextDocument saved;
                    try { saved = await Task.Run(() => snapshot.SaveNew(path)); }
                    finally { pendingNewFiles.Remove(path); }
                    view.SavedDocument = saved;
                    view.ShowEditedDocument(saved.WithText(view.Document!.Text), 0, 0, 0);
                    tab.Tag = path;
                    tab.Header = Path.GetFileName(path);
                    AutomationProperties.SetName(tab, (string)tab.Header);
                    fileTabs.Add(path, tab);
                    SetDocumentBreadcrumb(view, path);
                    ConfigureFileDocument(path, view);
                    RefreshLanguageButton(tab, view);
                    EnableDocumentEditing(path, tab, view);
                    AnalyzeLoadedDocument(path, tab, view);
                    RefreshProjectCommands();
                    RefreshPowerShellCommands();
                    RefreshSnapshotCommands();
                    RememberRecent(path, folder: false);
                }
                else
                {
                    await Task.Run(() => snapshot.SaveReplacing(path, original));
                    view.SavedDocument = snapshot;
                }
                view.ShowEditError(null);
                return !view.IsDirty;
            }
            catch (Exception error) when (IsFileError(error))
            {
                view.ShowEditError($"Couldn’t save {tab.Header}. {error.Message}");
                return false;
            }
            finally
            {
                view.PendingSave = null;
                RefreshDirtyState(tab, view);
            }
        }
    }

    private string? PickNewFilePath(string name)
    {
        if (PickNewFilePathForTests is { } pick) return pick(name);
        var picker = new SaveFileDialog
        {
            Title = "Save New File", FileName = name, InitialDirectory = workspacePath ?? "",
            Filter = "All files|*.*", AddExtension = false, OverwritePrompt = false
        };
        return picker.ShowDialog(this) == true ? picker.FileName : null;
    }

    private async Task<bool> ConfirmCloseDocumentAsync(TabItem tab)
    {
        if (tab.Content is not FileDocumentView view) return true;
        if (view.PendingSave is { } pending) await pending;
        if (!view.IsDirty) return true;
        var name = (string)tab.Header;
        var answer = ConfirmUnsavedForTests?.Invoke(name) ?? MessageBox.Show(this, $"Save changes to {name}?\n\nChoose No to discard these edits.",
            "Unsaved Changes", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
        if (answer == MessageBoxResult.No) return true;
        if (answer != MessageBoxResult.Yes) return false;
        if (await SaveDocumentAsync(tab)) return true;
        ActivateTab(tab);
        return false;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || confirmedWindowClose) return;
        if (resolvingWindowClose || closingDocumentTabs.Count != 0)
        {
            e.Cancel = true;
            return;
        }
        var unsaved = DocumentTabs.Items.OfType<TabItem>()
            .Where(t => t.Content is FileDocumentView view && (view.IsDirty || view.PendingSave is not null)).ToArray();
        if (unsaved.Length == 0) return;
        e.Cancel = true;
        resolvingWindowClose = true;
        DocumentTabs.IsEnabled = false;
        _ = FinishClosingAsync(unsaved);
    }

    private async Task FinishClosingAsync(TabItem[] tabs)
    {
        // Return from WPF's Closing event before attempting to close the window again.
        await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.Normal);
        try
        {
            foreach (var tab in tabs)
                if (!await ConfirmCloseDocumentAsync(tab)) return;
            confirmedWindowClose = true;
            Close();
        }
        finally
        {
            DocumentTabs.IsEnabled = true;
            confirmedWindowClose = resolvingWindowClose = false;
        }
    }
}