using Builder.Windows.Extensions;
using Velopack;
using Velopack.Locators;

namespace Builder.Windows;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args is [JsonLanguageServer.Argument])
            return JsonLanguageServer.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput()).GetAwaiter().GetResult();
        if (args is [PowerShellWorker.Argument])
            return PowerShellWorker.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput()).GetAwaiter().GetResult();
        if (args is [WebScriptWorker.Argument])
            return WebScriptWorker.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput()).GetAwaiter().GetResult();
        if (args is [GoWorker.Argument])
            return GoWorker.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput()).GetAwaiter().GetResult();

        // Run installer hooks before creating WPF UI. No update feed is configured yet.
        var locator = new WindowsVelopackLocator(null, null);
        var velopack = VelopackApp.Build().SetLocator(locator).SetAutoApplyOnStartup(false);
        // Installed builds already get the ID on the installer shortcut from Velopack.
        if (locator.AppUserModelId is null)
            velopack.SetAppUserModelId("EveryoneSoftware.Builder.Portable");
        velopack.Run();
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}