using System.IO;
using Builder.Windows.Extensions;

internal static class GoToolchainChecks
{
    internal static async Task RunAsync()
    {
        TestDiscoveryPaths();
        await RejectUnregisteredInstallerAsync();
        Console.WriteLine("PASS Go discovery and unregistered SDK installer checks");
    }

    private static void TestDiscoveryPaths()
    {
        var root = Directory.CreateTempSubdirectory("builder-go-check-");
        var oldDirectory = Environment.CurrentDirectory;
        var oldPath = Environment.GetEnvironmentVariable("PATH");
        try
        {
            var workspace = root.CreateSubdirectory("workspace");
            var shadow = workspace.CreateSubdirectory("shadow");
            var tools = root.CreateSubdirectory("path tools");
            var configured = root.CreateSubdirectory("configured tools");
            var trustedGo = Path.Combine(configured.FullName, "go.exe");
            foreach (var directory in new[] { workspace, shadow, tools, configured })
                File.WriteAllText(Path.Combine(directory.FullName, "go.exe"), "Discovery must not run this file.");
            File.WriteAllText(Path.Combine(shadow.FullName, "gopls.exe"), "Not a language server.");

            Environment.CurrentDirectory = workspace.FullName;
            Environment.SetEnvironmentVariable("PATH", $";.;shadow;{shadow.FullName};\"{tools.FullName}\"");
            if (GoToolchain.Discover(trustedGo).Go != trustedGo)
                throw new InvalidOperationException("An explicitly configured absolute Go executable must take precedence.");

            var discovered = GoToolchain.Discover("go.exe");
            if (discovered.Go is null || discovered.Go.StartsWith(workspace.FullName + "\\", StringComparison.OrdinalIgnoreCase) ||
                discovered.Gopls?.StartsWith(workspace.FullName + "\\", StringComparison.OrdinalIgnoreCase) == true)
                throw new InvalidOperationException("Discovery must ignore relative and workspace PATH entries, and accept a quoted absolute PATH entry.");
        }
        finally
        {
            Environment.CurrentDirectory = oldDirectory;
            Environment.SetEnvironmentVariable("PATH", oldPath);
            root.Delete(recursive: true);
        }
    }

    private static async Task RejectUnregisteredInstallerAsync()
    {
        try
        {
            // This file doesn't exist; even a regression that calls Windows Installer cannot install it.
            await GoToolchain.InstallSdkAsync(Path.Combine(Path.GetTempPath(), $"unverified-{Guid.NewGuid():N}.msi"), CancellationToken.None);
        }
        catch (InvalidOperationException exception) when (exception.Message == "Download and verify the Go SDK in Builder before installing it.")
        {
            return;
        }
        throw new InvalidOperationException("The installer must reject a path not issued by the current Builder session.");
    }
}
