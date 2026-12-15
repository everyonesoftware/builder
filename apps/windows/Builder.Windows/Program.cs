using Builder.Windows.Extensions;
using Velopack;

namespace Builder.Windows;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args is [JsonLanguageServer.Argument])
            return JsonLanguageServer.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput()).GetAwaiter().GetResult();

        // Run installer hooks before creating WPF UI. No update feed is configured yet.
        VelopackApp.Build().SetAutoApplyOnStartup(false).Run();
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}