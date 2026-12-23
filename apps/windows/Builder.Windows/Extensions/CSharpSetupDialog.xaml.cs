using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using Builder.Windows.Extensions;

namespace Builder.Windows;

internal partial class CSharpSetupDialog : Window
{
    private readonly Action<string> toolsReady;
    private readonly Func<CancellationToken, Task<string>> install;
    private readonly Func<CancellationToken, Task<string>>? reinstall;
    private readonly Action? beforeReinstall;
    private CancellationTokenSource? cancellation;
    private bool closeRequested;
    private readonly bool powershell;
    private string Tool => powershell ? "PowerShell Editor Services" : "Roslyn";
    private string Source => powershell ? "GitHub" : "NuGet.org";
    private bool Supported => powershell ? PowerShellToolchain.IsSupported : RoslynToolchain.IsSupported;
    private string? installed;

    internal CSharpSetupDialog(string settingsDirectory, Action<string> toolsReady, Action beforeReinstall)
        : this(settingsDirectory, toolsReady, token => Task.Run(() => RoslynToolchain.InstallAsync(settingsDirectory, token), token),
            token => Task.Run(() => RoslynToolchain.InstallAsync(settingsDirectory, token, reinstall: true), token), beforeReinstall) { }

    internal CSharpSetupDialog(string settingsDirectory, Action<string> toolsReady, Func<CancellationToken, Task<string>> install,
        Func<CancellationToken, Task<string>>? reinstall = null, Action? beforeReinstall = null, bool powershell = false)
    {
        this.toolsReady = toolsReady;
        this.powershell = powershell;
        this.install = install;
        this.reinstall = reinstall;
        this.beforeReinstall = beforeReinstall;
        InitializeComponent();
        Title = Heading.Text = powershell ? "Set Up PowerShell" : "Set Up C#";
        System.Windows.Automation.AutomationProperties.SetName(Progress, $"Installing {Tool}");
        Reinstall.Content = $"Reinstall {Tool}";
        Package.Text = powershell
            ? $"PowerShell Editor Services {PowerShellToolchain.ServerVersion} and PowerShell {PowerShellToolchain.RuntimeVersion}"
            : $"Microsoft Roslyn Language Server {RoslynToolchain.Version}";
        Description.Text = $"Builder installs {Tool} just for your account, without changing system settings or granting folder access. " +
            (powershell ? "Install downloads the official archives from GitHub (about 136 MB)." : "Roslyn requires the x64 .NET 10 runtime or later.");
        if (!powershell && RoslynToolchain.Discover(settingsDirectory) is { } executable)
            ShowInstalled(executable);
        else if (powershell && PowerShellToolchain.HasInstallationDirectory(settingsDirectory))
            Loaded += (_, _) => VerifyExistingPowerShell(settingsDirectory);
        else if (!Supported)
        {
            Install.Visibility = Visibility.Collapsed;
            ShowStatus($"This {Tool} package requires x64 Windows.");
        }
        else
        {
            if (!powershell) Description.Text += " Selecting Install downloads the official package from NuGet.org and accepts its MIT license.";
            ShowStatus("Not installed");
        }
    }

    private async void VerifyExistingPowerShell(string settingsDirectory)
    {
        if (cancellation is not null || installed is not null) return;
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        cancellation = request;
        SetBusy(true);
        ShowStatus("Verifying installed PowerShell Editor Services…");
        string? executable = null;
        try { executable = (await Task.Run(() => PowerShellToolchain.Discover(settingsDirectory, request.Token)))?.Runtime; }
        catch (OperationCanceledException) { }
        finally
        {
            cancellation = null;
            SetBusy(false);
        }
        if (closeRequested) { Close(); return; }
        if (executable is not null) ShowInstalled(executable);
        else ShowStatus("PowerShell Editor Services could not be verified. Select Install to download a verified copy.");
    }

    private async void InstallClick(object sender, RoutedEventArgs e)
    {
        if (cancellation is not null || !Supported) return;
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
        ShowStatus($"Downloading, verifying and installing {Tool}…");
        string? executable = null;
        try
        {
            if (repair) beforeReinstall?.Invoke();
            executable = await (repair ? reinstall! : install)(operation.Token);
        }
        catch (OperationCanceledException)
        {
            ShowStatus(request.IsCancellationRequested ? "Installation canceled. Try again when ready." :
                $"The download timed out. Check your connection to {Source}, then try again.");
        }
        catch (InvalidDataException)
        {
            ShowStatus($"The {Tool} download could not be verified. No new files were installed. Try again.");
        }
        catch (HttpRequestException)
        {
            ShowStatus($"Couldn’t download {Tool}. Check your connection to {Source}, then try again.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowStatus($"Couldn’t install {Tool}. Close other Builder windows using it and check that Builder’s settings folder is writable and has free space.");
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
        Install.Content = $"Use installed {Tool}";
        Reinstall.Visibility = reinstall is null ? Visibility.Collapsed : Visibility.Visible;
        Description.Text = $"{Tool} is installed for your account. Reinstall downloads a fresh verified copy from {Source} without changing any folder approvals.";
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
            ShowStatus($"{Tool} is installed, but Builder couldn’t configure it. Try again.");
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