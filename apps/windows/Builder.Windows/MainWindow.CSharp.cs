using System.IO;
using System.Windows;
using System.Windows.Controls;
using Builder.Windows.Extensions;

namespace Builder.Windows;

public partial class MainWindow
{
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
        RefreshCSharpProjectCommands();
        RenderWorkspaceExtensions();
    }

    private async void AnalyzeCSharp(string path, TabItem tab, FileDocumentView view)
    {
        if (!csharpEnabled || !CSharpAnalysis.Supports(path) || !WorkspaceAllows(WorkspaceLanguage.CSharp, path) || view.Document is not { } document || pendingAnalysis.ContainsKey(tab)) return;
        if (document.Text.Length > CSharpAnalysis.MaxSourceLength)
        {
            CloseCSharpFile(path);
            view.ShowCSharp(null, "This file exceeds the C# syntax analysis limit.");
            return;
        }

        var request = new CancellationTokenSource();
        pendingAnalysis.Add(tab, request);
        var cancellation = request.Token;
        var scoped = CSharpFolderFor(path) is not null;
        if (scoped && csharpServer is null) RestoreCSharpFolder(documentDemand: true);
        var server = scoped ? csharpServer : null;
        var version = ++csharpVersion;
        if (server is not null) TryLoadDefaultCSharpProject(server);
        try
        {
            var analysis = await Task.Run(() => CSharpAnalysis.Parse(document.Text, cancellation), cancellation);
            if (!cancellation.IsCancellationRequested) view.ShowCSharp(analysis);
            if (server is null || cancellation.IsCancellationRequested) return;
            try
            {
                var tokens = await server.AnalyzeAsync(path, document.Text, version, cancellation);
                var diagnostics = csharpProjectPath is not null
                    ? await server.DiagnosticsAsync(path, document.Text, version, cancellation) : analysis.Diagnostics;
                if (!cancellation.IsCancellationRequested && ReferenceEquals(server, csharpServer) && ReferenceEquals(view.Document, document))
                {
                    view.ShowCSharp(new CSharpAnalysis(tokens.Length == 0 ? analysis.Highlights : tokens, diagnostics));
                    view.Viewport.SetHoverProvider(async (offset, token) =>
                    {
                        if (view.Document != document || server != csharpServer) return null;
                        try
                        {
                            var hover = await server.HoverAsync(path, document.Text, offset, token);
                            return view.Document == document && server == csharpServer ? hover : null;
                        }
                        catch (Exception error) when (GoError(error)) { return null; }
                    });
                }
            }
            catch (Exception error) when (GoError(error) && !cancellation.IsCancellationRequested)
            {
                // Keep syntax analysis available when Roslyn cannot analyze the document.
                System.Diagnostics.Debug.WriteLine(error);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (cancellation.IsCancellationRequested && GoError(error)) { }
        finally
        {
            if (pendingAnalysis.TryGetValue(tab, out var current) && ReferenceEquals(current, request))
            {
                pendingAnalysis.Remove(tab);
                request.Dispose();
            }
        }
    }

    private static void ClearCSharp(FileDocumentView view)
    {
        view.Viewport.SetHoverProvider(null);
        view.SetCSharpProjectStatus(null);
        view.ShowCSharp(null);
    }
}
