using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Builder.Extensions.Lsp;
using Builder.Extensions.PowerShell;

namespace Builder.Windows.Extensions;

internal sealed class PowerShellWorker(ProcessStartInfo start, IDisposable rootPins, IDisposable sessionPins,
    IDisposable payload, string scratch) : IPowerShellLaunch
{
    internal static PowerShellLanguageServer Create(PowerShellTools tools, string settings, string root,
        MsBuildLocalFile.Identity identity, bool workspace, object launchLock, Func<IDisposable> lockPolicy, Func<bool> authorized) =>
        new(root, workspace, token => Prepare(tools, settings, root, identity, workspace, token), launchLock, lockPolicy, authorized);

    private static PowerShellWorker Prepare(PowerShellTools tools, string settings, string root,
        MsBuildLocalFile.Identity identity, bool workspace, CancellationToken token)
    {
        var sessionRoot = Path.Combine(settings, "powershell-sessions");
        Directory.CreateDirectory(sessionRoot);
        if (MsBuildLocalFile.DirectoryIdentity(sessionRoot) is not { } sessionIdentity)
            throw new IOException("The PowerShell session location is redirected.");
        var scratch = Path.Combine(sessionRoot, Guid.NewGuid().ToString("N"));
        var rootPins = MsBuildLocalFile.PinDirectoryPath(root, identity);
        IDisposable? sessionPins = null;
        PowerShellToolchain.VerifiedPayload? payload = null;
        try
        {
            // Hash outside the policy lock, and retain the verified handles until the child exits.
            payload = PowerShellToolchain.VerifyInstalled(settings, token);
            if (payload?.Tools != tools) throw new IOException("The installed PowerShell payload could not be verified.");
            sessionPins = MsBuildLocalFile.PinDirectoryPath(sessionRoot, sessionIdentity);
            Directory.CreateDirectory(scratch);
            var start = new ProcessStartInfo(tools.Runtime)
            {
                WorkingDirectory = workspace ? root : scratch, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-File", tools.Bootstrap,
                "-HostName", "Builder", "-HostProfileId", "Builder", "-HostVersion", "1.0.0", "-BundledModulesPath", tools.BundledModules,
                "-LogLevel", "None", "-SessionDetailsPath", Path.Combine(scratch, "session.json"), "-LanguageServiceOnly", "-Stdio" })
                start.ArgumentList.Add(argument);
            start.Environment["PSModulePath"] = Path.Combine(Path.GetDirectoryName(tools.Runtime)!, "Modules");
            start.Environment["POWERSHELL_TELEMETRY_OPTOUT"] = "1";
            start.Environment["POWERSHELL_UPDATECHECK"] = "Off";
            return new(start, rootPins, sessionPins, payload, scratch);
        }
        catch
        {
            rootPins.Dispose();
            sessionPins?.Dispose();
            payload?.Dispose();
            DeleteScratch(scratch);
            throw;
        }
    }

    public ILspClientTransport Start(Action<string, JsonElement> notification,
        Func<string, JsonElement, (bool Supported, object? Result)> clientRequest) => new WindowsLspTransport(start, notification, clientRequest);

    public void Dispose()
    {
        rootPins.Dispose();
        sessionPins.Dispose();
        payload.Dispose();
        DeleteScratch(scratch);
    }

    private static void DeleteScratch(string path)
    {
        try { Directory.Delete(path, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
