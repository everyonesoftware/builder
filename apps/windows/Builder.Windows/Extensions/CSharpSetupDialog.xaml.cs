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
    private string? installed;

    internal CSharpSetupDialog(string settingsDirectory, Action<string> toolsReady, Action beforeReinstall)
        : this(settingsDirectory, toolsReady, token => Task.Run(() => RoslynToolchain.InstallAsync(settingsDirectory, token), token),
            token => Task.Run(() => RoslynToolchain.InstallAsync(settingsDirectory, token, reinstall: true), token), beforeReinstall) { }

    internal CSharpSetupDialog(string settingsDirectory, Action<string> toolsReady, Func<CancellationToken, Task<string>> install,
        Func<CancellationToken, Task<string>>? reinstall = null, Action? beforeReinstall = null)
    {
        this.toolsReady = toolsReady;
        this.install = install;
        this.reinstall = reinstall;
        this.beforeReinstall = beforeReinstall;
        InitializeComponent();
        Package.Text = $"Microsoft Roslyn Language Server {RoslynToolchain.Version}";
        Description.Text = "Builder installs Roslyn just for your account, without changing system settings or granting folder access. " +
            "Roslyn requires the x64 .NET 10 runtime or later.";
        if (RoslynToolchain.Discover(settingsDirectory) is { } executable)
            ShowInstalled(executable);
        else if (!RoslynToolchain.IsSupported)
        {
            Install.Visibility = Visibility.Collapsed;
            ShowStatus("This Roslyn package requires x64 Windows.");
        }
        else
        {
            Description.Text += " Selecting Install downloads the official package from NuGet.org and accepts its MIT license.";
            ShowStatus("Not installed");
        }
    }

    private async void InstallClick(object sender, RoutedEventArgs e)
    {
        if (cancellation is not null || !RoslynToolchain.IsSupported) return;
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
        ShowStatus("Downloading, verifying and installing Roslyn…");
        string? executable = null;
        try
        {
            if (repair) beforeReinstall?.Invoke();
            executable = await (repair ? reinstall! : install)(operation.Token);
        }
        catch (OperationCanceledException)
        {
            ShowStatus(request.IsCancellationRequested ? "Installation canceled. Try again when ready." :
                "The download timed out. Check your connection to NuGet.org, then try again.");
        }
        catch (InvalidDataException)
        {
            ShowStatus("The Roslyn package could not be verified. Nothing was installed. Try again.");
        }
        catch (HttpRequestException)
        {
            ShowStatus("Couldn’t download Roslyn. Check your connection to NuGet.org, then try again.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowStatus("Couldn’t install Roslyn. Close other Builder windows using Roslyn and check that Builder’s settings folder is writable and has free space.");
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
        Install.Content = "Use installed Roslyn";
        Reinstall.Visibility = reinstall is null ? Visibility.Collapsed : Visibility.Visible;
        Description.Text = "Roslyn is installed for your account. Reinstall Roslyn downloads a fresh verified copy from NuGet.org without changing any folder approvals.";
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
            ShowStatus("Roslyn is installed, but Builder couldn’t save the configuration. Try again.");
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
