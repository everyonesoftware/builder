using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Builder.Extensions.Api;
using Microsoft.Win32.SafeHandles;

namespace Builder.Windows.Extensions;

// Built-ins launch the packaged executable in a headless mode; trusted external
// language servers also use this stdio transport. The job handle is
// private to Builder; the OS closes it even when Builder is terminated without cleanup.
internal sealed class ExtensionProcess : IExtensionWorker
{
    private const uint KillOnJobClose = 0x2000;
    private const uint LimitActiveProcesses = 0x0008;
    private const int ExtendedLimitInformation = 9;
    private readonly SafeFileHandle job;
    private readonly SafeProcessHandle worker;
    private readonly PipeStream stdin;
    private readonly AnonymousPipeServerStream stdout;
    private readonly AnonymousPipeServerStream? stderr;

    internal ExtensionProcess(string argument) : this(BuiltInStart(argument)) { }

    private static ProcessStartInfo BuiltInStart(string argument)
    {
        var executable = Path.ChangeExtension(typeof(ExtensionProcess).Assembly.Location, ".exe");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
        };
        start.ArgumentList.Add(argument);
        return start;
    }

    internal ExtensionProcess(ProcessStartInfo start, bool overlappedInput = false, bool singleProcess = false)
    {
        if (start.UseShellExecute || !start.RedirectStandardInput || !start.RedirectStandardOutput ||
            !Path.IsPathFullyQualified(start.FileName))
            throw new ArgumentException("Extensions require a full executable path and redirected stdin and stdout.", nameof(start));

        job = CreateJobObject(0, null);
        try
        {
            if (job.IsInvalid) throw new Win32Exception();
            var limits = new ExtendedLimits { Basic = new()
            {
                LimitFlags = KillOnJobClose | (singleProcess ? LimitActiveProcesses : 0),
                ActiveProcessLimit = singleProcess ? 1u : 0,
            } };
            if (!SetInformationJobObject(job, ExtendedLimitInformation, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>()))
                throw new Win32Exception();
            NamedPipeClientStream? connectedInput = null;
            AnonymousPipeServerStream? anonymousInput = null;
            stdin = overlappedInput ? OpenOverlappedInput(out connectedInput) :
                anonymousInput = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
            using var childInput = connectedInput;
            stdout = new(PipeDirection.In, HandleInheritability.Inheritable);
            if (start.RedirectStandardError) stderr = new(PipeDirection.In, HandleInheritability.Inheritable);

            using var inheritedError = stderr is null ? DuplicateStandardError() : null;
            SafeHandle childError = inheritedError is not null ? inheritedError : stderr!.ClientSafePipeHandle;
            worker = StartWorker(start, job, childInput?.SafePipeHandle ?? anonymousInput!.ClientSafePipeHandle, stdout.ClientSafePipeHandle,
                childError, out var id);
            ProcessId = id;
            anonymousInput?.DisposeLocalCopyOfClientHandle();
            stdout.DisposeLocalCopyOfClientHandle();
            stderr?.DisposeLocalCopyOfClientHandle();
        }
        catch
        {
            job.Dispose();
            stdin?.Dispose();
            stdout?.Dispose();
            stderr?.Dispose();
            worker?.Dispose();
            throw;
        }
    }

    // An overlapped server end submits WriteFile before WriteAsync returns. An anonymous
    // pipe instead defers the blocking write, which cannot be used for policy-atomic dispatch.
    private static NamedPipeServerStream OpenOverlappedInput(out NamedPipeClientStream childInput)
    {
        var name = $"Builder.Lsp.{Guid.NewGuid():N}";
        var server = new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        NamedPipeClientStream? client = null;
        try
        {
            client = new NamedPipeClientStream(".", name, PipeDirection.In, PipeOptions.CurrentUserOnly,
                System.Security.Principal.TokenImpersonationLevel.Anonymous, HandleInheritability.Inheritable);
            client.Connect(1000);
            server.WaitForConnection();
            childInput = client;
            return server;
        }
        catch { client?.Dispose(); server.Dispose(); throw; }
    }

    public Stream Input => stdout;
    public Stream Output => stdin;
    internal Stream? Error => stderr;
    public int ProcessId { get; }
    public void Stop() => job.Dispose();
    internal void WaitForExitAfterStop() => _ = WaitForSingleObject(worker, 5000);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

    public void Dispose()
    {
        Stop();
        Input.Dispose();
        Output.Dispose();
        Error?.Dispose();
        worker.Dispose();
    }

    private static SafeProcessHandle StartWorker(ProcessStartInfo start, SafeFileHandle job,
        SafePipeHandle stdin, SafePipeHandle stdout, SafeHandle stderr, out int id)
    {
        const uint UseStandardHandles = 0x00000100;
        const uint ExtendedStartupInfoPresent = 0x00080000;
        const uint UnicodeEnvironment = 0x00000400;
        const uint NoWindow = 0x08000000;
        const int JobListAttribute = 0x0002000D;
        const int HandleListAttribute = 0x00020002;

        var command = new StringBuilder().Append('"').Append(start.FileName).Append('"');
        if (start.ArgumentList.Count > 0 && start.Arguments.Length > 0)
            throw new ArgumentException("Use either Arguments or ArgumentList, not both.", nameof(start));
        if (start.Arguments.Length > 0) command.Append(' ').Append(start.Arguments);
        foreach (var argument in start.ArgumentList) AppendArgument(command, argument);

        // Preserve the caller's environment (notably gopls's explicit allowlist).
        var environment = string.Concat(start.Environment.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Where(pair => pair.Value is not null).Select(pair => $"{pair.Key}={pair.Value}\0")) + '\0';
        nuint size = 0;
        _ = InitializeProcThreadAttributeList(0, 2, 0, ref size);
        var attributes = Marshal.AllocHGlobal(checked((nint)size));
        nint values = 0, environmentBlock = 0;
        bool initialized = false;
        try
        {
            if (!InitializeProcThreadAttributeList(attributes, 2, 0, ref size)) throw new Win32Exception();
            initialized = true;
            values = Marshal.AllocHGlobal(4 * IntPtr.Size);
            environmentBlock = Marshal.StringToHGlobalUni(environment);
            var startup = new StartupInfoEx
            {
                Startup = new StartupInfo
                {
                    Size = Marshal.SizeOf<StartupInfoEx>(), Flags = UseStandardHandles,
                    StdInput = stdin.DangerousGetHandle(), StdOutput = stdout.DangerousGetHandle(), StdError = stderr.DangerousGetHandle()
                },
                Attributes = attributes
            };
            Marshal.WriteIntPtr(values, job.DangerousGetHandle());
            Marshal.WriteIntPtr(values, IntPtr.Size, startup.Startup.StdInput);
            Marshal.WriteIntPtr(values, 2 * IntPtr.Size, startup.Startup.StdOutput);
            Marshal.WriteIntPtr(values, 3 * IntPtr.Size, startup.Startup.StdError);
            // Windows assigns the private job at creation, before any worker code can run.
            // The inheritance allowlist keeps the job and the parent pipe ends out of the child.
            if (!UpdateProcThreadAttribute(attributes, 0, JobListAttribute, values, (nuint)IntPtr.Size, 0, 0) ||
                !UpdateProcThreadAttribute(attributes, 0, HandleListAttribute, values + IntPtr.Size, (nuint)(3 * IntPtr.Size), 0, 0))
                throw new Win32Exception();
            var flags = ExtendedStartupInfoPresent | UnicodeEnvironment | (start.CreateNoWindow ? NoWindow : 0);
            if (!CreateProcess(start.FileName, command, 0, 0, true, flags, environmentBlock,
                start.WorkingDirectory.Length == 0 ? null : start.WorkingDirectory, ref startup, out var child))
                throw new Win32Exception();
            using var thread = new SafeFileHandle(child.Thread, ownsHandle: true);
            id = child.ProcessId;
            return new SafeProcessHandle(child.Process, ownsHandle: true);
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(attributes);
            Marshal.FreeHGlobal(environmentBlock);
            Marshal.FreeHGlobal(values);
            Marshal.FreeHGlobal(attributes);
            GC.KeepAlive(job);
            GC.KeepAlive(stdin);
            GC.KeepAlive(stdout);
            GC.KeepAlive(stderr);
        }
    }

    private static void AppendArgument(StringBuilder command, string argument)
    {
        // Windows argv quoting: double backslashes only before a quote or the closing delimiter.
        command.Append(" \"");
        int slashes = 0;
        foreach (var character in argument)
        {
            if (character == '\\') { slashes++; continue; }
            command.Append('\\', character == '"' ? (2 * slashes) + 1 : slashes).Append(character);
            slashes = 0;
        }
        command.Append('\\', 2 * slashes).Append('"');
    }

    private static SafeFileHandle DuplicateStandardError()
    {
        const int StandardErrorHandle = -12;
        const uint SameAccess = 2;
        var stderr = GetStdHandle(StandardErrorHandle);
        // A GUI host need not have a stderr handle. Give the worker a valid sink in that case.
        using var sink = stderr is 0 or -1 ? File.OpenHandle(@"\\.\NUL", FileMode.Open, FileAccess.Write, FileShare.ReadWrite) : null;
        var current = GetCurrentProcess();
        if (!DuplicateHandle(current, sink?.DangerousGetHandle() ?? stderr, current, out var duplicate, 0, true, SameAccess))
            throw new Win32Exception();
        return duplicate;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public ushort ShowWindow, Reserved2Size;
        public nint Reserved2, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx { public StartupInfo Startup; public nint Attributes; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation { public nint Process, Thread; public int ProcessId, ThreadId; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(nint attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass, ref ExtendedLimits info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(nint attributes, int count, uint flags, ref nuint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(nint attributes, uint flags, nint attribute, nint value, nuint size, nint previous, nint returned);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(nint attributes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(string application, StringBuilder commandLine, nint processAttributes, nint threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, nint environment, string? directory, ref StartupInfoEx startup,
        out ProcessInformation process);

    [DllImport("kernel32.dll")]
    private static extern nint GetStdHandle(int handle);

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(nint sourceProcess, nint sourceHandle, nint targetProcess, out SafeFileHandle targetHandle,
        uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);
}
