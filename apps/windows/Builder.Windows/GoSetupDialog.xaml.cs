using System.ComponentModel;
using System.IO;
using System.Windows;
using Builder.Windows.Extensions;
using Microsoft.Win32;

namespace Builder.Windows;

public partial class GoSetupDialog : Window
{
    private (string? Go, string? Gopls) detected;
    private bool busy;
    private string? configuredGo;
    private readonly Action<string?, string, string> toolsReady;
    private readonly Func<string?, (string? Go, string? Gopls)> discoverTools;

    internal GoSetupDialog(string? configuredGo, Action<string?, string, string> toolsReady,
        Func<string?, (string? Go, string? Gopls)> discoverTools)
    {
        this.configuredGo = configuredGo;
        this.toolsReady = toolsReady;
        this.discoverTools = discoverTools;
        InitializeComponent();
        RefreshTools();
    }

    private void RefreshTools()
    {
        detected = discoverTools(configuredGo);
        SdkState.Text = detected.Go ?? "Not found";
        SdkState.ToolTip = detected.Go;
        ServerState.Text = detected.Gopls ?? "Not installed";
        ServerState.ToolTip = detected.Gopls;
        (Summary.Text, Next.Content) = detected switch
        {
            (null, _) => ("Install the Go SDK and gopls to enable Go features. You can keep editing without them.", "Install Go SDK…"),
            (_, null) => ("The Go SDK is available. Install gopls to enable language features.", "Install gopls"),
            _ => ("The Go SDK and gopls are available. Go analysis follows your extension mode and standalone file approvals.", ""),
        };
        Next.Visibility = detected is (not null, not null) ? Visibility.Collapsed : Visibility.Visible;
        if (detected is ({ } go, { } gopls)) toolsReady(configuredGo, go, gopls);
    }

    private void BrowseClick(object sender, RoutedEventArgs e) => ChooseExistingGo();

    internal void ChooseExistingGo()
    {
        var picker = new OpenFileDialog { Title = "Select go.exe", Filter = "Go SDK (go.exe)|go.exe", CheckFileExists = true };
        if (picker.ShowDialog(this) != true) return;
        if (!Path.GetFileName(picker.FileName).Equals("go.exe", StringComparison.OrdinalIgnoreCase))
        {
            ShowFailure("Choose the Go SDK’s go.exe executable.");
            return;
        }
        configuredGo = picker.FileName;
        Failure.Visibility = Visibility.Collapsed;
        RefreshTools();
    }

    private async void NextClick(object sender, RoutedEventArgs e)
    {
        if (busy || detected is (not null, not null)) return;
        var go = detected.Go;
        if (go is null)
        {
            if (MessageBox.Show(this,
                "Download the official Windows Go SDK installer from go.dev, verify its checksum, and open it? Windows will ask you to approve installation.",
                "Install Go SDK", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        }
        else if (MessageBox.Show(this,
            $"Run this Go executable to download and build gopls?\n\n{go}\n\nContinue only if you trust this Go SDK.",
            "Install gopls", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;

        SetBusy(true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(20));
        try
        {
            if (go is null)
            {
                Summary.Text = "Downloading and verifying the Go SDK installer…";
                var installer = await GoToolchain.DownloadSdkAsync(timeout.Token);
                Summary.Text = "Waiting for the Windows installer to finish…";
                await GoToolchain.InstallSdkAsync(installer, timeout.Token);
                RefreshTools();
                if (detected.Go is null) ShowFailure("Go was not detected. Choose Use existing Go… to locate go.exe.");
            }
            else
            {
                Summary.Text = "Downloading and building gopls with the Go SDK…";
                await GoToolchain.InstallGoplsAsync(go, timeout.Token);
                RefreshTools();
                if (detected.Gopls is null) ShowFailure("gopls was not detected after installation.");
            }
        }
        catch (Exception error) when (MainWindow.GoError(error))
        {
            RefreshTools();
            ShowFailure(go is null ? "Go SDK setup didn’t finish. Try again or choose an existing Go SDK." :
                "Couldn’t install gopls. Check that your Go SDK is current and that the Go module service is reachable, then retry.");
        }
        finally { SetBusy(false); }
    }

    private void SetBusy(bool value)
    {
        busy = value;
        Next.IsEnabled = Browse.IsEnabled = CloseSetup.IsEnabled = !value;
        Progress.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        if (value) Failure.Visibility = Visibility.Collapsed;
    }

    private void ShowFailure(string message)
    {
        Failure.Text = message;
        Failure.Visibility = Visibility.Visible;
    }

    private void CloseClick(object sender, RoutedEventArgs e) => Close();
    protected override void OnClosing(CancelEventArgs e)
    {
        if (busy) e.Cancel = true;
        base.OnClosing(e);
    }
}
