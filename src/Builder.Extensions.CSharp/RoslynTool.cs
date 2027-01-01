using Builder.Extensions.Lsp;

namespace Builder.Extensions.CSharp;

// The Roslyn Language Server, as the host's setup dialog sees it.
internal sealed class RoslynTool : ILanguageServerTool
{
    public string Name => "Roslyn";
    public string PackageDescription =>
        $"Microsoft Roslyn Language Server {RoslynToolchain.Version}";
    public string Source => "NuGet.org";
    public string Requirements => "Roslyn requires the x64 .NET 10 runtime or later.";
    public string InstallTerms =>
        "Selecting Install downloads the official package from NuGet.org and accepts its MIT license.";
    public string PathFileName => "roslyn-executable.txt";
    public bool IsSupported => RoslynToolchain.IsSupported;

    public string? Discover(string settingsDirectory) =>
        RoslynToolchain.Discover(settingsDirectory);

    public Task<string> InstallAsync(string settingsDirectory, bool reinstall,
        CancellationToken cancellation) =>
        RoslynToolchain.InstallAsync(settingsDirectory, cancellation, reinstall);
}
