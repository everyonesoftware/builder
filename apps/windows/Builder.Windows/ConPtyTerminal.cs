using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace Builder.Windows;

// The pinned renderer's companion CommandLineSession does not expose the process handle or
// await its output pump before disposal. Own the native lifetime here instead.
internal sealed class ConPtyTerminal
{
    private const int MaxInputBytes = 128 * 1024;
    private readonly Channel<Request> input = Channel.CreateBounded<Request>(128);
    private readonly TaskCompletionSource<bool> stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int ending;

    private readonly record struct Request(byte[]? Bytes, Coord Size);

    internal Task<int?> Completion { get; }

    internal ConPtyTerminal(string workingDirectory, Action<byte[], int> receive) =>
        Completion = Task.Run(async () =>
        {
            try { return await RunAsync(workingDirectory, receive).ConfigureAwait(false); }
            finally
            {
                Volatile.Write(ref ending, 1);
                input.Writer.TryComplete();
                while (input.Reader.TryRead(out _)) { }
            }
        });

    internal void Stop() => stop.TrySetResult(true);

    internal void Write(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty || Volatile.Read(ref ending) != 0) return;
        // Fail closed rather than dropping bytes and allowing a truncated command to run.
        if (bytes.Length > MaxInputBytes || !input.Writer.TryWrite(new Request(bytes.ToArray(), default)))
            stop.TrySetResult(false);
    }

    internal void Resize(ushort columns, ushort rows)
    {
        if (Volatile.Read(ref ending) == 0 &&
            !input.Writer.TryWrite(new Request(null, new Coord((short)columns, (short)rows))))
            stop.TrySetResult(false);
    }

    private async Task<int?> RunAsync(string directory, Action<byte[], int> receive)
    {
        if (stop.Task.IsCompleted) return null;
        using var job = CreateJobObject(0, null);
        if (job.IsInvalid) throw new Win32Exception();
        var limits = new ExtendedLimits { Basic = new() { LimitFlags = 0x2000 } }; // KILL_ON_JOB_CLOSE
        if (!SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>()))
            throw new Win32Exception();

        if (!CreatePipe(out var consoleInput, out var inputPipe, 0, 0)) throw new Win32Exception();
        using var inputHandle = inputPipe;
        using var inputSide = consoleInput;
        if (!CreatePipe(out var outputPipe, out var consoleOutput, 0, 0)) throw new Win32Exception();
        using var outputHandle = outputPipe;
        using var outputSide = consoleOutput;
        using var writer = new FileStream(inputHandle, FileAccess.Write, 1);
        using var reader = new FileStream(outputHandle, FileAccess.Read, 1);

        Marshal.ThrowExceptionForHR(CreatePseudoConsole(new Coord(128, 20), inputSide, outputSide, 0, out var console));
        using (console)
        {
            // These are the ends ConPTY duplicates; holding them would prevent EOF on shutdown.
            inputSide.Dispose();
            outputSide.Dispose();
            SafeFileHandle process;
            try { process = StartShell(console, job, directory); }
            catch
            {
                // There is no output pump yet. Closing the read pipe lets ClosePseudoConsole finish.
                reader.Dispose();
                throw;
            }
            using (process)
            {
                var exit = Task.Factory.StartNew(() => WaitForExit(process), CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default);
                var drain = Task.Factory.StartNew(() =>
                {
                    var data = new byte[8192];
                    try
                    {
                        int count;
                        while ((count = reader.Read(data)) != 0)
                            if (!stop.Task.IsCompleted) receive(data, count);
                    }
                    finally
                    {
                        // On decode/read failure there is no longer a drain; release the pipe before ConPTY closes.
                        reader.Dispose();
                    }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                var write = Task.Run(async () =>
                {
                    await foreach (var request in input.Reader.ReadAllAsync().ConfigureAwait(false))
                    {
                        if (Volatile.Read(ref ending) != 0 || stop.Task.IsCompleted) break;
                        if (request.Bytes is { } bytes) writer.Write(bytes);
                        else Marshal.ThrowExceptionForHR(ResizePseudoConsole(console, request.Size));
                    }
                });

                var finished = await Task.WhenAny(exit, drain, write, stop.Task).ConfigureAwait(false);
                Volatile.Write(ref ending, 1);
                input.Writer.TryComplete();
                // Close only our job (including non-console descendants), then close ConPTY while
                // the reader is still draining. Earlier Windows releases can block in the close.
                var writeFailedWhileLive = finished == write && !stop.Task.IsCompleted && !exit.IsCompleted;
                job.Dispose();
                console.Dispose();
                try { await write.ConfigureAwait(false); }
                catch (Exception e) when (!writeFailedWhileLive && e is IOException or ObjectDisposedException or COMException) { }
                finally { await Task.WhenAll(exit, drain).ConfigureAwait(false); }
                if (stop.Task.IsCompleted)
                {
                    if (!await stop.Task.ConfigureAwait(false)) throw new IOException("Terminal input buffer exceeded.");
                    return null;
                }
                return await exit.ConfigureAwait(false);
            }
        }
    }

    private static SafeFileHandle StartShell(SafePseudoConsole console, SafeFileHandle job, string directory)
    {
        const uint ExtendedStartupInfoPresent = 0x00080000;
        const int PseudoConsoleAttribute = 0x00020016;
        const int JobListAttribute = 0x0002000D;
        var shell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var command = new StringBuilder($"\"{shell}\" -NoLogo -NoProfile");
        nuint size = 0;
        _ = InitializeProcThreadAttributeList(0, 2, 0, ref size);
        var attributes = Marshal.AllocHGlobal(checked((nint)size));
        nint jobList = 0;
        bool initialized = false;
        try
        {
            if (!InitializeProcThreadAttributeList(attributes, 2, 0, ref size)) throw new Win32Exception();
            initialized = true;
            jobList = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(jobList, job.DangerousGetHandle());
            // The job list is set atomically at creation. No shell code can run outside the job.
            if (!UpdateProcThreadAttribute(attributes, 0, PseudoConsoleAttribute, console.DangerousGetHandle(), (nuint)IntPtr.Size, 0, 0) ||
                !UpdateProcThreadAttribute(attributes, 0, JobListAttribute, jobList, (nuint)IntPtr.Size, 0, 0))
                throw new Win32Exception();
            // Explicit null standard handles let ConPTY attach its own, even when Builder was launched with redirected I/O.
            const uint UseStandardHandles = 0x00000100;
            var startup = new StartupInfoEx
            {
                Startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfoEx>(), Flags = UseStandardHandles },
                Attributes = attributes
            };
            if (!CreateProcess(shell, command, 0, 0, false, ExtendedStartupInfoPresent, 0, directory, ref startup, out var child))
                throw new Win32Exception();
            using var thread = new SafeFileHandle(child.Thread, ownsHandle: true);
            return new SafeFileHandle(child.Process, ownsHandle: true);
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(attributes);
            Marshal.FreeHGlobal(jobList);
            Marshal.FreeHGlobal(attributes);
        }
    }

    private static int WaitForExit(SafeFileHandle process)
    {
        if (WaitForSingleObject(process, uint.MaxValue) != 0 || !GetExitCodeProcess(process, out var code))
            throw new Win32Exception();
        return unchecked((int)code);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Coord(short columns, short rows)
    {
        private readonly short x = columns, y = rows;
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
    private struct ProcessInformation { public nint Process, Thread; public uint ProcessId, ThreadId; }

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

    private sealed class SafePseudoConsole : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafePseudoConsole() : base(ownsHandle: true) { }
        protected override bool ReleaseHandle() { ClosePseudoConsole(handle); return true; }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, nint security, uint size);

    [DllImport("kernel32.dll")]
    private static extern int CreatePseudoConsole(Coord size, SafeFileHandle input, SafeFileHandle output, uint flags, out SafePseudoConsole console);

    [DllImport("kernel32.dll")]
    private static extern int ResizePseudoConsole(SafePseudoConsole console, Coord size);

    [DllImport("kernel32.dll")]
    private static extern void ClosePseudoConsole(nint console);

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
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, nint environment, string directory, ref StartupInfoEx startup,
        out ProcessInformation process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeFileHandle handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeFileHandle process, out uint code);
}
