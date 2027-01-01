using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using Builder.Extensions.Lsp;
using Builder.Windows.Extensions;

namespace Builder.Windows;

// What the setup dialog says about one tool, and how it finds an installation already there.
internal sealed record ToolSetup(string Language, string Tool, string Source, string Package,
    string Requirements, string InstallTerms, bool Supported)
{
    internal string? Installed { get; init; }

    // For a tool that takes a while to verify.
    internal Func<CancellationToken, Task<string?>>? Verify { get; init; }

    internal static ToolSetup For(ILanguageServerTool tool, string language,
        string settingsDirectory) =>
        new(language, tool.Name, tool.Source, tool.PackageDescription, tool.Requirements,
            tool.InstallTerms, tool.IsSupported)
        { Installed = tool.Discover(settingsDirectory) };

    internal static ToolSetup PowerShell(string settingsDirectory) =>
        new("PowerShell", "PowerShell Editor Services", "GitHub",
            $"PowerShell Editor Services {PowerShellToolchain.ServerVersion} and " +
                $"PowerShell {PowerShellToolchain.RuntimeVersion}",
            "Install downloads the official archives from GitHub (about 136 MB).", "",
            PowerShellToolchain.IsSupported)
        {
            Verify = !PowerShellToolchain.HasInstallationDirectory(settingsDirectory) ? null
                : async token => (await Task.Run(() =>
                    PowerShellToolchain.Discover(settingsDirectory, token)))?.Runtime,
        };
}

internal partial class ToolSetupDialog : Window
{
    private readonly ToolSetup tool;
    private readonly Action<string> toolsReady;
    private readonly Func<CancellationToken, Task<string>> install;
    private readonly Func<CancellationToken, Task<string>>? reinstall;
    private readonly Action? beforeReinstall;
    private CancellationTokenSource? cancellation;
    private bool closeRequested;
    private string? installed;

    internal ToolSetupDialog(ToolSetup tool, Action<string> toolsReady,
        Func<CancellationToken, Task<string>> install,
        Func<CancellationToken, Task<string>>? reinstall = null, Action? beforeReinstall = null)
    {
        this.tool = tool;
        this.toolsReady = toolsReady;
        this.install = install;
        this.reinstall = reinstall;
        this.beforeReinstall = beforeReinstall;
        InitializeComponent();
        Title = Heading.Text = $"Set Up {tool.Language}";
        System.Windows.Automation.AutomationProperties.SetName(Progress, $"Installing {tool.Tool}");
        Reinstall.Content = $"Reinstall {tool.Tool}";
        Package.Text = tool.Package;
        Description.Text = $"Builder installs {tool.Tool} just for your account, without changing " +
            $"system settings or granting folder access. {tool.Requirements}";
        if (tool.Installed is { } executable) ShowInstalled(executable);
        else if (tool.Verify is { } verify) Loaded += (_, _) => VerifyExisting(verify);
        else if (!tool.Supported)
        {
            Install.Visibility = Visibility.Collapsed;
            ShowStatus($"This {tool.Tool} package requires x64 Windows.");
        }
        else
        {
            if (tool.InstallTerms.Length > 0) Description.Text += " " + tool.InstallTerms;
            ShowStatus("Not installed");
        }
    }

    private async void VerifyExisting(Func<CancellationToken, Task<string?>> verify)
    {
        if (cancellation is not null || installed is not null) return;
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        cancellation = request;
        SetBusy(true);
        ShowStatus($"Verifying installed {tool.Tool}…");
        string? executable = null;
        try { executable = await verify(request.Token); }
        catch (OperationCanceledException) { }
        finally
        {
            cancellation = null;
            SetBusy(false);
        }
        if (closeRequested) { Close(); return; }
        if (executable is not null) ShowInstalled(executable);
        else ShowStatus(
            $"{tool.Tool} could not be verified. Select Install to download a verified copy.");
    }

    private async void InstallClick(object sender, RoutedEventArgs e)
    {
        if (cancellation is not null || !tool.Supported) return;
        var repair = ReferenceEquals(sender, Reinstall);
        if (!repair && installed is { } existing)
        {
            Configure(existing);
            return;
        }
        if (repair && reinstall is null) return;
        using var request = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(request.Token, timeout.Token);
        cancellation = request;
        SetBusy(true);
        ShowStatus($"Downloading, verifying and installing {tool.Tool}…");
        string? executable = null;
        try
        {
            if (repair) beforeReinstall?.Invoke();
            executable = await (repair ? reinstall! : install)(operation.Token);
        }
        catch (OperationCanceledException)
        {
            ShowStatus(request.IsCancellationRequested ? "Installation canceled. Try again when ready." :
                $"The download timed out. Check your connection to {tool.Source}, then try again.");
        }
        catch (InvalidDataException)
        {
            ShowStatus($"The {tool.Tool} download could not be verified. No new files were installed. Try again.");
        }
        catch (HttpRequestException)
        {
            ShowStatus($"Couldn’t download {tool.Tool}. Check your connection to {tool.Source}, then try again.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowStatus($"Couldn’t install {tool.Tool}. Close other Builder windows using it and check that Builder’s settings folder is writable and has free space.");
        }
        finally
        {
            cancellation = null;
            SetBusy(false);
        }

        if (closeRequested)
        {
            Close();
            return;
        }
        if (executable is null) return;
        ShowInstalled(executable);
        if (!request.IsCancellationRequested) Configure(executable);
    }

    private void ShowInstalled(string executable)
    {
        installed = executable;
        Install.Content = $"Use installed {tool.Tool}";
        Reinstall.Visibility = reinstall is null ? Visibility.Collapsed : Visibility.Visible;
        Description.Text = $"{tool.Tool} is installed for your account. Reinstall downloads a fresh verified copy from {tool.Source} without changing any folder approvals.";
        Location.Text = executable;
        Location.ToolTip = executable;
        Location.Visibility = Visibility.Visible;
        ShowStatus("Installed");
    }

    private void Configure(string executable)
    {
        try
        {
            toolsReady(executable);
            Install.Visibility = Visibility.Collapsed;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowStatus($"{tool.Tool} is installed, but Builder couldn’t configure it. Try again.");
        }
    }

    private void ShowStatus(string text)
    {
        Status.Text = text;
        UIElementAutomationPeer.FromElement(Status)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void SetBusy(bool busy)
    {
        Install.IsEnabled = !busy;
        Reinstall.IsEnabled = !busy;
        CloseSetup.IsEnabled = true;
        CloseSetup.Content = busy ? "Cancel" : "Close";
        Progress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CloseClick(object sender, RoutedEventArgs e) => CancelOrClose();

    private void CancelOrClose()
    {
        if (cancellation is null) Close();
        else
        {
            ShowStatus("Canceling installation…");
            CloseSetup.IsEnabled = false;
            cancellation.Cancel();
        }
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Key != Key.Escape || e.Handled) return;
        e.Handled = true;
        CancelOrClose();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || cancellation is null) return;
        e.Cancel = true;
        if (closeRequested) return;
        closeRequested = true;
        // Cancellation can resume the install handler inline. Let WPF finish closing
        // (with e.Cancel set) before that handler tries to close the dialog again.
        _ = Dispatcher.BeginInvoke(() => { if (cancellation is not null) CancelOrClose(); });
    }
}