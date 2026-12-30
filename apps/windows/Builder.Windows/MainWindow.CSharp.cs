using System.IO;
using System.Windows;
using System.Windows.Controls;
using Builder.Extensions.Lsp;
using Builder.Windows.Extensions;
using Builder.Extensions.Api;

namespace Builder.Windows;

public partial class MainWindow
{
    private static ILanguageServerExtension csharp => BuiltInExtensions.CSharp;
    private bool csharpEnabled => ExtensionEnabled(WorkspaceLanguage.CSharp);
    private string csharpSettingsDirectory = "";
    private string? roslynExecutable;
    private int csharpVersion;

    private void InitializeCSharpSetup(string settingsDirectory)
    {
        csharpSettingsDirectory = settingsDirectory;
        try
        {
            var path = Path.Combine(settingsDirectory, "roslyn-executable.txt");
            if (File.Exists(path))
            {
                var installed = RoslynToolchain.Discover(settingsDirectory);
                if (string.Equals(File.ReadAllText(path).Trim(), installed, StringComparison.OrdinalIgnoreCase)) roslynExecutable = installed;
            }
        }
        catch (Exception error) when (IsFileError(error)) { }
        workspaceGoApprovalMonitor.Tick += (_, _) => ReconcileCSharpFolder();
    }

    private void OpenCSharpExtensionActions(object sender, RoutedEventArgs e)
    {
        var menu = CSharpExtensionActions.ContextMenu;
        menu.PlacementTarget = CSharpExtensionActions;
        menu.IsOpen = true;
    }

    private void ShowCSharpSetup(object sender, RoutedEventArgs e)
    {
        var wasUnloaded = csharpManuallyUnloaded;
        var repairing = false;
        var setup = new CSharpSetupDialog(csharpSettingsDirectory, executable =>
        {
            if (repairing) csharpManuallyUnloaded = wasUnloaded;
            ConfigureRoslynExecutable(executable);
        }, () =>
        {
            repairing = true;
            csharpManuallyUnloaded = true;
            ReleaseCSharpProject();
            RefreshCSharpServerDocuments();
        }) { Owner = this };
        try { setup.ShowDialog(); }
        finally
        {
            if (repairing)
            {
                csharpManuallyUnloaded = wasUnloaded;
                RestoreCSharpFolder(useInventory: true, retry: true);
                RefreshCSharpServerDocuments();
                RenderWorkspaceExtensions();
            }
            CSharpExtensionActions.Focus();
        }
    }

    internal void ConfigureRoslynExecutable(string executable)
    {
        if (!string.Equals(executable, RoslynToolchain.Discover(csharpSettingsDirectory), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Roslyn is not installed in Builder’s tools folder.");
        var path = Path.Combine(csharpSettingsDirectory, "roslyn-executable.txt");
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(csharpSettingsDirectory);
            File.WriteAllText(temporary, executable);
            File.Move(temporary, path, overwrite: true);
            roslynExecutable = executable;
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (IsFileError(error)) { }
        }
        RestoreCSharpFolder(useInventory: true, retry: true);
        RefreshCSharpServerDocuments();
        RefreshCSharpProjectCommands();
        RenderWorkspaceExtensions();
    }

    private ILanguageServer? CSharpServerFor(string path) => csharpEnabled && csharpServer is { } server &&
        CSharpFolderFor(path) is { } root && CSharpProjectAllowed(root) ? server : null;

    private async void AnalyzeCSharp(string path, TabItem tab, FileDocumentView view)
    {
        if (csharp.Supports(path) && view.AnalysisDocument is { } buffer)
            codeStructure?.DocumentChanged(path, view.IsDirty ? buffer.Text : null);
        if (!csharpEnabled || !csharp.Supports(path) || view.AnalysisDocument is not { } document || pendingAnalysis.ContainsKey(tab) ||
            CSharpFolderFor(path) is not { } root || !CSharpProjectAllowed(root)) return;
        if (csharpServer is null) RestoreCSharpFolder(documentDemand: true);
        if (csharpServer is not { } server) return;
        if (document.Text.Length > csharp.MaxSourceLength)
        {
            CloseCSharpFile(path);
            ClearCSharp(view);
            view.ShowCSharp([], [], "This file exceeds the C# language server’s analysis limit.");
            return;
        }

        var request = new CancellationTokenSource();
        pendingAnalysis.Add(tab, request);
        var cancellation = request.Token;
        var version = ++csharpVersion;
        TryLoadDefaultCSharpProject(server);
        try
        {
            var tokens = (await server.AnalyzeAsync(path, document.Text, version, cancellation)).ToViewport();
            if (!IsCurrent()) return;
            var diagnostics = (await server.DiagnosticsAsync(path, document.Text, version, cancellation)).ToViewport();
            if (!IsCurrent()) return;
            // Publish one set of annotations for the current buffer, not a tokens-only frame.
            view.ShowCSharp(tokens, diagnostics);
            view.Viewport.SetHoverProvider(async (offset, token) =>
            {
                if (!IsCurrent()) return null;
                try
                {
                    var hover = (await server.HoverAsync(path, document.Text, offset, token)).ToViewport();
                    return IsCurrent() ? hover : null;
                }
                catch (Exception error) when (GoError(error)) { return null; }
            });
        }
        catch (Exception error) when (GoError(error))
        {
            if (!cancellation.IsCancellationRequested) System.Diagnostics.Debug.WriteLine(error);
        }
        finally
        {
            if (pendingAnalysis.TryGetValue(tab, out var current) && ReferenceEquals(current, request))
            {
                pendingAnalysis.Remove(tab);
                request.Dispose();
            }
        }

        bool IsCurrent() => !cancellation.IsCancellationRequested && server == csharpServer && view.Document == document;
    }

    private static void ClearCSharp(FileDocumentView view)
    {
        view.Viewport.SetHoverProvider(null);
        view.SetCSharpProjectStatus(null);
        view.ShowCSharp([], []);
    }
}
