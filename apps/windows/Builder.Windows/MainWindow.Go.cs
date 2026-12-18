using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Builder.Core;
using Builder.Windows.Extensions;

namespace Builder.Windows;

public partial class MainWindow
{
    private readonly Dictionary<string, GoLanguageServer> goServers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GoSnapshot> goSnapshots = new(StringComparer.Ordinal);
    private string goDisabledFile = "";
    private string goExecutableFile = "";
    private string? configuredGoExecutable;
    private bool goEnabled;
    private int goVersion;
    private sealed record GoSnapshot(GoLanguageServer Server, TextDocument Document, int Version);

    private static bool IsGo(string path) => Path.GetExtension(path).Equals(".go", StringComparison.OrdinalIgnoreCase);

    private void InitializeGo(string settingsDirectory)
    {
        goDisabledFile = Path.Combine(settingsDirectory, "go-extension.disabled");
        goExecutableFile = Path.Combine(settingsDirectory, "go-executable.txt");
        try
        {
            if (File.Exists(goExecutableFile)) configuredGoExecutable = File.ReadAllText(goExecutableFile).Trim();
        }
        catch (Exception error) when (IsFileError(error)) { }
        goEnabled = !File.Exists(goDisabledFile);
        GoExtensionEnabled.IsChecked = goEnabled;
        GoSetupButton.IsEnabled = goEnabled;
        GoExtensionEnabled.Checked += ToggleGo;
        GoExtensionEnabled.Unchecked += ToggleGo;
    }

    private void ToggleGo(object sender, RoutedEventArgs e)
    {
        var enabled = GoExtensionEnabled.IsChecked == true;
        if (enabled == goEnabled) return;
        try { StoreExtensionSetting(goDisabledFile, enabled); }
        catch (Exception error) when (IsFileError(error))
        {
            GoExtensionEnabled.IsChecked = goEnabled;
            ExtensionSettingsError.Text = "Couldn’t save the Go extension setting.";
            return;
        }
        goEnabled = enabled;
        GoSetupButton.IsEnabled = enabled;
        ExtensionSettingsError.Text = "";
        if (!enabled) StopGo();
        RefreshGoDocuments();
    }

    private void RefreshGoDocuments(string? scope = null)
    {
        foreach (var (path, tab) in fileTabs.ToArray())
        {
            if (!IsGo(path) || tab.Content is not FileDocumentView view) continue;
            if (scope is not null && !scope.Equals(GoWorkspaceFor(path), StringComparison.Ordinal)) continue;
            CancelAnalysis(tab);
            view.Viewport.SetHoverProvider(null);
            view.ShowSyntax(null);
            view.SetGoSetup(null);
            if (goEnabled) AnalyzeGo(path, tab, view);
        }
    }

    private static string GoWorkspaceFor(string path)
    {
        var containing = Path.GetDirectoryName(path)!;
        string? module = null;
        for (var dir = new DirectoryInfo(containing); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "go.work"))) return dir.FullName;
            if (File.Exists(Path.Combine(dir.FullName, "go.mod"))) module ??= dir.FullName;
        }
        return module ?? containing;
    }

    private void ShowGoSetup(object sender, RoutedEventArgs e)
    {
        if (!goEnabled) return;
        var origin = lastFileTab is { Tag: string path } && IsGo(path) ? lastFileTab : null;
        var setup = new GoSetupDialog(configuredGoExecutable) { Owner = this };
        if (setup.ShowDialog() != true || setup.Tools is not { } tools) return;
        if (setup.ConfiguredGo != configuredGoExecutable)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(goExecutableFile)!);
                File.WriteAllText(goExecutableFile, setup.ConfiguredGo ?? "");
                configuredGoExecutable = setup.ConfiguredGo;
                StopGo();
                RefreshGoDocuments();
            }
            catch (Exception error) when (IsFileError(error))
            {
                GoToolsStatus.Text = "Couldn’t save the Go executable location.";
                return;
            }
        }
        GoToolsStatus.Text = "Go SDK and gopls detected";
        if (origin?.Tag is not string file) return;
        var workspace = GoWorkspaceFor(file);
        if (!goServers.ContainsKey(workspace))
        {
            if (MessageBox.Show(this, $"Enable Go language features for this trusted workspace?\n\n{workspace}\n\ngopls reads the workspace and invokes your Go toolchain. Builder does not request dependency downloads. Continue only if you trust the workspace.",
                "Go workspace", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            try { StartGoWorkspace(workspace, tools.Go, tools.Gopls); }
            catch (Exception error) when (GoError(error))
            {
                GoToolsStatus.Text = "Couldn’t start gopls. Check your Go tools and try again.";
                return;
            }
        }
        ActivateTab(origin);
    }

    internal void StartGoWorkspace(string workspace, string go, string gopls)
    {
        var server = new GoLanguageServer(go, gopls, workspace);
        server.Diagnostics += (path, version, issues) => _ = Dispatcher.InvokeAsync(() =>
        {
            if (goSnapshots.TryGetValue(path, out var snapshot) && snapshot.Server == server && snapshot.Version == version &&
                fileTabs.TryGetValue(path, out var tab) && string.Equals(tab.Tag as string, path, StringComparison.Ordinal) &&
                tab.Content is FileDocumentView view && view.Document == snapshot.Document)
                view.Viewport.ShowWarnings(issues);
        });
        goServers.Add(workspace, server);
        RefreshGoDocuments(workspace);
    }

    private async void AnalyzeGo(string path, TabItem tab, FileDocumentView view)
    {
        if (!IsGo(path) || !goEnabled || view.Document is not { } document || pendingAnalysis.ContainsKey(tab)) return;
        var oversized = document.Text.Length > TreeSitterSyntax.MaxSourceLength;
        if (oversized) CloseGoFile(path);
        if (!goServers.TryGetValue(GoWorkspaceFor(path), out var server))
        {
            view.SetGoSetup("Go · Set up…");
            return;
        }
        if (oversized)
        {
            view.Viewport.SetHoverProvider(null);
            view.ShowSyntax(null, "This file exceeds the Go analysis limit.");
            return;
        }
        view.SetGoSetup(null);
        var snapshot = new GoSnapshot(server, document, ++goVersion);
        goSnapshots[path] = snapshot;
        using var request = new CancellationTokenSource();
        pendingAnalysis.Add(tab, request);
        var token = request.Token;
        try
        {
            var highlights = await server.AnalyzeAsync(path, document.Text, snapshot.Version, token);
            if (token.IsCancellationRequested || view.Document != document) return;
            view.Viewport.ShowHighlights(highlights);
            view.Viewport.SetHoverProvider(async (offset, cancel) =>
            {
                if (view.Document != document || !goSnapshots.TryGetValue(path, out var current) || current != snapshot) return null;
                try
                {
                    var result = await server.HoverAsync(path, document.Text, offset, cancel);
                    return view.Document == document && goSnapshots.TryGetValue(path, out current) && current == snapshot ? result : null;
                }
                catch (Exception error) when (GoError(error)) { return null; }
            });
        }
        catch (Exception error) when (GoError(error))
        {
            if (!token.IsCancellationRequested && view.Document == document)
            {
                if (goServers.FirstOrDefault(pair => pair.Value == server).Key is { } workspace)
                {
                    goServers.Remove(workspace);
                    server.Dispose();
                    RefreshGoDocuments(workspace);
                }
                view.SetGoSetup("Go · Retry setup…");
            }
        }
        finally
        {
            if (pendingAnalysis.TryGetValue(tab, out var pending) && pending == request) pendingAnalysis.Remove(tab);
        }
    }

    private async void CloseGoFile(string path)
    {
        if (!goSnapshots.Remove(path, out var snapshot)) return;
        try { await snapshot.Server.CloseAsync(path); }
        catch (Exception error) when (GoError(error)) { }
    }

    private void StopGo()
    {
        goSnapshots.Clear();
        foreach (var server in goServers.Values) server.Dispose();
        goServers.Clear();
    }

    internal static bool GoError(Exception error) => error is IOException or UnauthorizedAccessException or Win32Exception or
        JsonException or InvalidDataException or InvalidOperationException or ArgumentException or HttpRequestException or
        OperationCanceledException or TimeoutException;
}
