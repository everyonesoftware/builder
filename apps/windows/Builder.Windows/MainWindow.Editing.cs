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

namespace Builder.Windows;

public partial class MainWindow
{
    private readonly Dictionary<TabItem, CancellationTokenSource> pendingEditAnalysis = [];
    private readonly HashSet<TabItem> closingDocumentTabs = [];
    internal Func<string, MessageBoxResult>? ConfirmUnsavedForTests { get; set; }
    private bool resolvingWindowClose;
    private bool confirmedWindowClose;

    private void InitializeEditing()
    {
        SaveFileItem.CommandTarget = this;
        CommandBindings.Add(new(ApplicationCommands.Save, async (_, _) =>
        {
            if (DocumentTabs.SelectedItem is TabItem tab) await SaveDocumentAsync(tab);
        }, (_, e) =>
        {
            e.CanExecute = DocumentTabs.SelectedContent is FileDocumentView { IsDirty: true, PendingSave: null };
            e.Handled = true;
        }));
    }

    private void EnableDocumentEditing(string path, TabItem tab, FileDocumentView view)
    {
        view.Viewport.ReplaceText = (start, length, text) => ApplyEdit(path, tab, view, start, length, text);
        view.Viewport.SuggestIndentation = IsJson(path) ? context => jsonEnabled && WorkspaceAllows(WorkspaceLanguage.Json, path) ? SmartIndentation.Json(context) : null
            : MsBuildAnalysis.Supports(path) ? context => msBuildEnabled && WorkspaceAllows(WorkspaceLanguage.MsBuild, path) ? SmartIndentation.MsBuild(context) : null
            : IsCSharp(path) ? context => CSharpServerFor(path) is not null ? SmartIndentation.CSharp(context) : null
            : null;
        if (PowerShellLanguageServer.Supports(path)) view.PowerShellActionRequested += () => ActivatePowerShellForFile(tab);
        view.RefreshFileStatus();
    }

    private bool ApplyEdit(string path, TabItem tab, FileDocumentView view, int start, int length, string text)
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
        if (PowerShellLanguageServer.Supports(path) && updated.Text.Length > PowerShellLanguageServer.MaxSourceLength) ClosePowerShellFile(path);
        if (PowerShellLanguageServer.Supports(path)) RefreshPowerShellCommands();
        RefreshDirtyState(tab, view);
        _ = ReanalyzeAfterEditAsync(path, tab, view);
        return true;
    }

    private async Task ReanalyzeAfterEditAsync(string path, TabItem tab, FileDocumentView view)
    {
        if (!IsJson(path) && !IsMarkdown(path) && !IsCSharp(path) && !MsBuildAnalysis.Supports(path) &&
            !PowerShellLanguageServer.Supports(path) && !composeExtension.Supports(path) && !IsGo(path) && WebScriptAnalysis.GrammarFor(path) is null) return;
        CancelEditAnalysis(tab);
        var request = new CancellationTokenSource();
        pendingEditAnalysis.Add(tab, request);
        var cancellation = request.Token;
        try
        {
            await Task.Delay(180, cancellation);
            cancellation.ThrowIfCancellationRequested();
            AnalyzeJson(path, tab, view);
            AnalyzeMarkdown(path, tab, view);
            AnalyzeMsBuild(path, tab, view);
            AnalyzeCSharp(path, tab, view);
            AnalyzePowerShell(path, tab, view);
            AnalyzeStandaloneSyntax(path, tab, view);
            AnalyzeGo(path, tab, view);
            AnalyzeCompose(path, tab, view);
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
        if (tab.Tag is not string path || tab.Content is not FileDocumentView view) return Task.FromResult(false);
        if (view.PendingSave is { } pending) return pending;
        if (view.Document is not { } snapshot || view.SavedDocument is not { } original)
            return Task.FromResult(false);
        if (!view.IsDirty) return Task.FromResult(true);
        view.PendingSave = SaveAsync();
        RefreshDirtyState(tab, view);
        return view.PendingSave;

        async Task<bool> SaveAsync()
        {
            // Publish PendingSave before any completion can release the tab or clear the marker.
            await Task.Yield();
            try
            {
                await Task.Run(() => snapshot.SaveReplacing(path, original));
                view.SavedDocument = snapshot;
                view.ShowEditError(null);
                return !view.IsDirty;
            }
            catch (Exception error) when (IsFileError(error))
            {
                view.ShowEditError($"Couldn’t save {Path.GetFileName(path)}. {error.Message}");
                return false;
            }
            finally
            {
                view.PendingSave = null;
                RefreshDirtyState(tab, view);
            }
        }
    }

    private async Task<bool> ConfirmCloseDocumentAsync(TabItem tab)
    {
        if (tab.Content is not FileDocumentView view) return true;
        if (view.PendingSave is { } pending) await pending;
        if (!view.IsDirty) return true;
        var name = Path.GetFileName(tab.Tag as string);
        var answer = ConfirmUnsavedForTests?.Invoke(name!) ?? MessageBox.Show(this, $"Save changes to {name}?\n\nChoose No to discard these edits.",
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