using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Builder.Extensions.Api;
using Builder.Extensions.Files;
using Builder.Extensions.Lsp;
using Builder.Extensions.PowerShell;
using Builder.Windows;
using Builder.Windows.Extensions;

internal static class PowerShellLspChecks
{
    internal const string Source = "function Get-Trail { param($Name); $Name }\r\nGet-Trail -Name '🏔'\r$unused = 1\n";
    internal const string RuleText = "assigned but never used";

    internal static async Task VerifyRejectedDownloadsAsync(string root)
    {
        var adapter = typeof(PowerShellLanguageServer).Assembly;
        if (adapter.GetName().Name != "Builder.Extensions.PowerShell" ||
            adapter.GetCustomAttributes(typeof(TargetFrameworkAttribute), false).SingleOrDefault() is not
                TargetFrameworkAttribute { FrameworkName: ".NETCoreApp,Version=v10.0" } ||
            adapter.GetReferencedAssemblies().Any(reference => reference.Name is
                "Builder" or "Builder.Core" or "PresentationCore" or "PresentationFramework" or "WindowsBase" ||
                (reference.Name?.StartsWith("Builder.Extensions.", StringComparison.Ordinal) == true &&
                    reference.Name is not ("Builder.Extensions.Api" or "Builder.Extensions.Files" or
                        "Builder.Extensions.Lsp"))))
            throw new InvalidOperationException("The PowerShell adapter must live in a portable extension assembly without editor or sibling extension dependencies.");
        if (!PowerShellToolchain.IsSupported) return;
        VerifySetupNormalizesPayloadOwner();
        var corrupt = Path.Combine(root, "pses-corrupt");
        using (var client = new HttpClient(new Download(new ByteArrayContent(new byte[20_484_361]))))
        {
            try
            {
                await PowerShellToolchain.InstallAsync(corrupt, client, CancellationToken.None);
                throw new InvalidOperationException("A same-length damaged PSES download was installed.");
            }
            catch (InvalidDataException error) when (error.Message.Contains("pinned checksum", StringComparison.Ordinal)) { }
        }
        RequireEmpty(corrupt);

        var canceled = Path.Combine(root, "pses-canceled");
        using var cancellation = new CancellationTokenSource();
        var stream = new PendingDownload();
        using var cancelClient = new HttpClient(new Download(new StreamContent(stream)));
        var installation = PowerShellToolchain.InstallAsync(canceled, cancelClient, cancellation.Token);
        await stream.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();
        try
        {
            await installation;
            throw new InvalidOperationException("A canceled PSES download reported success.");
        }
        catch (OperationCanceledException) { }
        RequireEmpty(canceled);
        VerifyRejectsFabricatedInstall(root);

        Console.WriteLine("PASS PowerShell setup rejects same-size unverified bytes and cleans up a canceled partial download");
    }

    private static void VerifySetupNormalizesPayloadOwner()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User!;
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        // Exercise the alternate Windows default owner without requiring an elevated token.
        foreach (FileSystemSecurity security in new FileSystemSecurity[] { new DirectorySecurity(), new FileSecurity() })
        {
            security.SetOwner(administrators);
            security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
            var access = security.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
            Require(LocalInstall.NormalizeOwner(security, user) &&
                user.Equals(security.GetOwner(typeof(SecurityIdentifier))),
                $"PowerShell setup did not replace the Administrators owner on the {security.GetType().Name} descriptor.");
            Require(security.GetSecurityDescriptorSddlForm(AccessControlSections.Access) == access,
                "Normalizing the PowerShell payload owner must leave the DACL unchanged.");
            Require(!LocalInstall.NormalizeOwner(security, user), "The corrected owner should not require another write.");
        }
        Console.WriteLine("PASS PowerShell setup normalizes Administrators-owned file and directory descriptors without changing their DACLs");
    }

    private static void VerifyRejectsFabricatedInstall(string root)
    {
        var settings = Path.Combine(root, "pses-fabricated");
        var payload = Directory.CreateDirectory(Path.Combine(settings, "tools", "powershell", "pses-4.7.0-pwsh-7.7.1-win-x64")).FullName;
        string[] files = ["runtime/pwsh.exe", "runtime/pwsh.dll", "runtime/pwsh.runtimeconfig.json", "runtime/LICENSE.txt",
            "services/PowerShellEditorServices/Start-EditorServices.ps1", "services/PowerShellEditorServices/PowerShellEditorServices.psd1",
            "services/PowerShellEditorServices/bin/Common/Microsoft.PowerShell.EditorServices.dll",
            "services/PSScriptAnalyzer/1.25.0/PSScriptAnalyzer.psd1", "services/LICENSE"];
        using (var marker = new BinaryWriter(File.Create(Path.Combine(payload, ".payload-lengths"))))
            foreach (var relative in files)
            {
                var file = Path.Combine(payload, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllBytes(file, [0]);
                marker.Write(1L);
            }
        Require(PowerShellToolchain.Discover(settings) is null, "A writable length marker must not authenticate a fabricated installation.");
    }

    internal static async Task InstallAndVerifyAsync(string settings, string root)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        Require(PowerShellToolchain.Discover(settings) is null, "Fresh settings must not discover PowerShell language tools.");
        var installed = await PowerShellToolchain.InstallAsync(settings, timeout.Token);
        Require(PowerShellToolchain.Discover(settings) == installed, "Both installed archives must be discoverable after publication.");
        var probe = Path.Combine(Path.GetDirectoryName(installed.Runtime)!, "Modules", "Microsoft.PowerShell.Management", "Microsoft.PowerShell.Management.psd1");
        var bytes = File.ReadAllBytes(probe);
        var file = new FileInfo(probe);
        var originalFileAcl = file.GetAccessControl(AccessControlSections.Access);
        var writableFileAcl = file.GetAccessControl(AccessControlSections.Access);
        using var user = WindowsIdentity.GetCurrent();
        writableFileAcl.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.Write, AccessControlType.Allow));
        try
        {
            ApplyFileAcl(writableFileAcl);
            Require(PowerShellToolchain.Discover(settings) is null, "Discovery accepted a write-enabled file with authentic bytes.");
            File.WriteAllBytes(probe, new byte[bytes.Length]);
            ApplyFileAcl(originalFileAcl);
            Require(PowerShellToolchain.Discover(settings) is null, "Discovery accepted a same-length change outside the old required file list.");
        }
        finally
        {
            ApplyFileAcl(writableFileAcl);
            File.WriteAllBytes(probe, bytes);
            ApplyFileAcl(originalFileAcl);
        }
        void ApplyFileAcl(FileSecurity descriptor)
        {
            var acl = new FileSecurity();
            acl.SetSecurityDescriptorBinaryForm(descriptor.GetSecurityDescriptorBinaryForm(), AccessControlSections.Access);
            file.SetAccessControl(acl);
        }
        var extra = Path.Combine(installed.BundledModules, "unexpected.txt");
        var modules = new DirectoryInfo(installed.BundledModules);
        var originalDirectoryAcl = modules.GetAccessControl(AccessControlSections.Access);
        var writableDirectoryAcl = modules.GetAccessControl(AccessControlSections.Access);
        writableDirectoryAcl.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.CreateFiles, AccessControlType.Allow));
        try
        {
            modules.SetAccessControl(writableDirectoryAcl);
            Require(PowerShellToolchain.Discover(settings) is null, "Discovery accepted a write-enabled directory with authentic entries.");
            File.WriteAllText(extra, "unlisted inert file");
            var restored = new DirectorySecurity();
            restored.SetSecurityDescriptorBinaryForm(originalDirectoryAcl.GetSecurityDescriptorBinaryForm(), AccessControlSections.Access);
            modules.SetAccessControl(restored);
            Require(PowerShellToolchain.Discover(settings) is null, "Discovery accepted an unlisted payload file.");
        }
        finally { File.Delete(extra); }
        using var noDownload = new HttpClient(new NoDownload());
        Require(await PowerShellToolchain.InstallAsync(settings, noDownload, timeout.Token) == installed,
            "A verified installation should be reused without any download.");
        using (var failedRepair = new HttpClient(new Download(new ByteArrayContent(new byte[20_484_361]))))
        {
            try
            {
                await PowerShellToolchain.InstallAsync(settings, failedRepair, timeout.Token, reinstall: true);
                throw new InvalidOperationException("An invalid reinstall was published.");
            }
            catch (InvalidDataException error) when (error.Message.Contains("pinned checksum", StringComparison.Ordinal)) { }
        }
        Require(PowerShellToolchain.Discover(settings) == installed, "A failed reinstall must preserve the existing tools.");
        using (var runtime = Process.Start(new ProcessStartInfo(installed.Runtime, "-NoProfile -NonInteractive -Version")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true }))
        {
            Require(runtime is not null, "The app-local runtime did not start.");
            var version = await runtime!.StandardOutput.ReadToEndAsync(timeout.Token);
            await runtime.WaitForExitAsync(timeout.Token);
            Require(runtime.ExitCode == 0 && version.Trim() == $"PowerShell {PowerShellToolchain.RuntimeVersion}", "Unexpected app-local runtime version.");
        }
        Console.WriteLine("PASS official PowerShell Editor Services 4.7.0 and PowerShell 7.7.1 install, rediscovery, offline reuse and failed reinstall");

        var workspace = Directory.CreateDirectory(Path.Combine(root, "PowerShell worker fixture")).FullName;
        EnableCaseSensitivity(workspace);
        var path = Path.Combine(workspace, "Sample.ps1");
        File.WriteAllText(path, "Write-Output disk\n");
        await VerifyLiveAnalysisAsync(settings, path);
        Console.WriteLine("PASS real PSES stdio, payload write denial at launch and while running, oversized-definition gate, case-distinct overlays and process retirement");
    }

    private static async Task VerifyLiveAnalysisAsync(string settings, string path)
    {
        var tools = PowerShellToolchain.Discover(settings)!;
        var root = Path.GetDirectoryName(path)!;
        var scratch = Directory.CreateDirectory(Path.Combine(settings, "worker-check")).FullName;
        using var payload = PowerShellToolchain.VerifyInstalled(settings, CancellationToken.None)!;
        var start = payload.CreateStartInfo(scratch);
        start.WorkingDirectory = root;
        var beforeLaunch = false;
        var server = new PowerShellLanguageServer(root, workspace: true, (notification, request) =>
        {
            // This runs after the production verifier and before creating the real process.
            RequirePayloadWriteDenied(tools, "between verification and launch");
            beforeLaunch = true;
            return new WindowsLspTransport(start, notification, request);
        });
        IAsyncSourceAnalysisExtension extension = server;
        var document = new ExtensionDocumentSnapshot(path, Source);
        var declaration = new SourceLocation(path, 0, Source.IndexOf("Get-Trail", StringComparison.Ordinal));
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var oversized = new ExtensionDocumentSnapshot(path, Source + new string(' ', 512 * 1024));
            Require(await server.DefinitionAsync(oversized, 0, deadline.Token) is null && server.ProcessId is null,
                "An oversized F12 request must never start a server or synchronize the buffer.");
            var analysis = await extension.AnalyzeAsync(document, CancellationToken.None);
            Require(beforeLaunch, "The verification-to-launch check did not run.");
            RequirePayloadWriteDenied(tools, "while the real PSES process was running");
            Require(analysis is not null && analysis.Highlights.Count > 0 &&
                analysis.Diagnostics.Any(item => item.Start == Source.IndexOf("$unused", StringComparison.Ordinal) && item.Message.Contains(RuleText)),
                "PSES returned no semantic tokens or live PSScriptAnalyzer diagnostic at the source's exact UTF-16 offset.");
            Require(await server.DefinitionAsync(document, Source.IndexOf("Get-Trail -Name", StringComparison.Ordinal), CancellationToken.None) ==
                declaration, "PSES did not resolve the definition in the live buffer.");
            var alias = Path.Combine(root, Path.GetFileName(path).ToUpperInvariant());
            File.WriteAllText(alias, "Write-Output second\n");
            Require(File.ReadAllText(path) != File.ReadAllText(alias), "Case-sensitive fixture did not create distinct files.");
            var other = new ExtensionDocumentSnapshot(alias, "Write-Output second\n");
            Require(await extension.AnalyzeAsync(other, deadline.Token) is null,
                "Documents whose URIs PSES folds must not share an overlay.");
            await server.CloseDocumentAsync(alias);
            Require(await server.DefinitionAsync(document, Source.IndexOf("Get-Trail -Name", StringComparison.Ordinal), deadline.Token) ==
                declaration, "Closing a colliding document must not close the owner's overlay.");
            await server.CloseDocumentAsync(path);
            Require(await extension.AnalyzeAsync(other, deadline.Token) is not null, "The alternate document can claim the overlay after its owner closes.");
            Require(File.ReadAllText(path) == "Write-Output disk\n", "The live-snapshot API changed the file on disk.");
            using var worker = Process.GetProcessById(server.ProcessId!.Value);
            Require(!worker.HasExited, "The external server did not survive the requests.");
            server.Stop();
            await server.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            Require(worker.WaitForExit(5000), "PSES was still alive after Builder closed its job.");
        }
        finally { server.Stop(); await server.Completion; }
    }

    private static void RequirePayloadWriteDenied(PowerShellTools tools, string stage)
    {
        foreach (var directory in new[] { Path.GetDirectoryName(tools.BundledModules)!, tools.BundledModules, Path.GetDirectoryName(tools.Runtime)!,
            Path.Combine(tools.BundledModules, "PowerShellEditorServices", "bin", "Common") })
        {
            var sentinel = Path.Combine(directory, $"builder-sentinel-{Guid.NewGuid():N}");
            RequireDenied(() =>
            {
                using var file = new FileStream(sentinel + ".txt", FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }, () => File.Delete(sentinel + ".txt"), "file");
            RequireDenied(() => Directory.CreateDirectory(sentinel), () => Directory.Delete(sentinel), "directory");

            void RequireDenied(Action create, Action cleanup, string kind)
            {
                try { create(); }
                catch (UnauthorizedAccessException) { return; }
                cleanup();
                throw new InvalidOperationException($"Creating an inert payload {kind} succeeded {stage}: {directory}");
            }
        }
    }

    internal static void EnableCaseSensitivity(string folder)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "fsutil.exe"))
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "file", "SetCaseSensitiveInfo", folder, "enable" }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot prepare the case-sensitive PowerShell fixture.");
        if (!process.WaitForExit(5000) || process.ExitCode != 0)
            throw new InvalidOperationException("The live PowerShell fixture requires a scratch volume that supports case-sensitive directories.");
    }

    private static void RequireEmpty(string settings)
    {
        Require(PowerShellToolchain.Discover(settings) is null, "A failed PowerShell install must not be discoverable.");
        Require(!Directory.EnumerateFileSystemEntries(Path.Combine(settings, "tools", "powershell")).Any(), "Canceled or corrupt install left staging files.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Download(HttpContent content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Require(request.RequestUri?.AbsoluteUri == "https://github.com/PowerShell/PowerShellEditorServices/releases/download/v4.7.0/PowerShellEditorServices.zip", "Unexpected PowerShell asset URL.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class NoDownload : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Discovery called the download service.");
    }

    private sealed class PendingDownload : MemoryStream
    {
        internal PendingDownload() : base(new byte[20_484_361]) { }
        internal TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position++ == 0) { buffer.Span[0] = 0; return 1; }
            Waiting.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }
}