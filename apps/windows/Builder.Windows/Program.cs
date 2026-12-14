using Velopack;

namespace Builder.Windows;

internal static class Program
{
    [STAThread]
    public static void Main()
    {
        // Run installer hooks before creating WPF UI. No update feed is configured yet.
        VelopackApp.Build().SetAutoApplyOnStartup(false).Run();
        var app = new App();
        app.InitializeComponent();
        app.Run();
    }
}