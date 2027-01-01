using System.IO;
using System.Windows;
using System.Windows.Controls;
using Builder.Extensions.Lsp;
using Builder.Windows.Extensions;
using Builder.Extensions.Api;

namespace Builder.Windows;

public partial class MainWindow
{
    private static ILanguageServerExtension projectExtension => BuiltInExtensions.ProjectServer;
    private bool projectServerEnabled => ExtensionEnabled(projectLanguage);
    private string projectServerSettings = "";
    private string? projectServerExecutable;
    private int projectServerVersion;

    private void InitializeProjectSetup(string settingsDirectory)
    {
        projectServerSettings = settingsDirectory;
        try
        {
            var path = Path.Combine(settingsDirectory, projectExtension.Tool.PathFileName);
            if (File.Exists(path))
            {
                var installed = projectExtension.Tool.Discover(settingsDirectory);
                if (string.Equals(File.ReadAllText(path).Trim(), installed, StringComparison.OrdinalIgnoreCase)) projectServerExecutable = installed;
            }
        }
        catch (Exception error) when (IsFileError(error)) { }
        projectFolderMonitor.Tick += (_, _) => ReconcileProjectFolder();
    }


    private void ShowProjectServerSetup(object sender, RoutedEventArgs e)
    {
        var wasUnloaded = projectManuallyUnloaded;
        var repairing = false;
        var tool = projectExtension.Tool;
        var settings = projectServerSettings;
        Task<string> Install(bool again, CancellationToken token) =>
            Task.Run(() => tool.InstallAsync(settings, again, token), token);
        var setup = new ToolSetupDialog(
            ToolSetup.For(tool, projectExtension.LanguageName, settings), executable =>
        {
            if (repairing) projectManuallyUnloaded = wasUnloaded;
            ConfigureProjectServer(executable);
        }, token => Install(false, token), token => Install(true, token), () =>
        {
            repairing = true;
            projectManuallyUnloaded = true;
            ReleaseProject();
            RefreshProjectServerDocuments();
        }) { Owner = this };
        try { setup.ShowDialog(); }
        finally
        {
            if (repairing)
            {
                projectManuallyUnloaded = wasUnloaded;
                RestoreProjectFolder(useInventory: true, retry: true);
                RefreshProjectServerDocuments();
                RenderWorkspaceExtensions();
            }
            ((Button)FindName(projectExtension.Id + "ExtensionActions")).Focus();
        }
    }

    internal void ConfigureProjectServer(string executable)
    {
        if (!string.Equals(executable, projectExtension.Tool.Discover(projectServerSettings),
                StringComparison.OrdinalIgnoreCase))
            throw new IOException($"{projectExtension.Tool.Name} is not installed in Builder’s tools folder.");
        var path = Path.Combine(projectServerSettings, projectExtension.Tool.PathFileName);
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(projectServerSettings);
            File.WriteAllText(temporary, executable);
            File.Move(temporary, path, overwrite: true);
            projectServerExecutable = executable;
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (IsFileError(error)) { }
        }
        RestoreProjectFolder(useInventory: true, retry: true);
        RefreshProjectServerDocuments();
        RefreshProjectCommands();
        RenderWorkspaceExtensions();
    }

    private ILanguageServer? ProjectServerFor(string path) => projectServerEnabled && projectServer is { } server &&
        ProjectServerFolderFor(path) is { } root && ProjectAllowed(root) ? server : null;

    private async void AnalyzeProjectSource(string path, TabItem tab, FileDocumentView view)
    {
        if (projectExtension.Supports(path) && view.AnalysisDocument is { } buffer)
            codeStructure?.DocumentChanged(path, view.IsDirty ? buffer.Text : null);
        if (!projectServerEnabled || !projectExtension.Supports(path) || view.AnalysisDocument is not { } document || pendingAnalysis.ContainsKey(tab) ||
            ProjectServerFolderFor(path) is not { } root || !ProjectAllowed(root)) return;
        if (projectServer is null) RestoreProjectFolder(documentDemand: true);
        if (projectServer is not { } server) return;
        if (document.Text.Length > projectExtension.MaxSourceLength)
        {
            CloseProjectSource(path);
            ClearProjectSource(view);
            view.ShowServerAnalysis([], [], 
                $"This file exceeds the {projectExtension.LanguageName} language server’s analysis limit.");
            return;
        }

        var request = new CancellationTokenSource();
        pendingAnalysis.Add(tab, request);
        var cancellation = request.Token;
        var version = ++projectServerVersion;
        TryLoadDefaultProject(server);
        try
        {
            var tokens = (await server.AnalyzeAsync(path, document.Text, version, cancellation)).ToViewport();
            if (!IsCurrent()) return;
            var diagnostics = (await server.DiagnosticsAsync(path, document.Text, version, cancellation)).ToViewport();
            if (!IsCurrent()) return;
            // Publish one set of annotations for the current buffer, not a tokens-only frame.
            view.ShowServerAnalysis(tokens, diagnostics);
            view.Viewport.SetHoverProvider(async (offset, token) =>
            {
                if (!IsCurrent()) return null;
                try
                {
                    var hover = (await server.HoverAsync(path, document.Text, offset, token)).ToViewport();
                    return IsCurrent() ? hover : null;
                }
                catch (Exception error) when (ServerError(error)) { return null; }
            });
        }
        catch (Exception error) when (ServerError(error))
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

        bool IsCurrent() => !cancellation.IsCancellationRequested && server == projectServer && view.Document == document;
    }

    private static void ClearProjectSource(FileDocumentView view)
    {
        view.Viewport.SetHoverProvider(null);
        view.SetProjectStatus(null);
        view.ShowServerAnalysis([], []);
    }
}
