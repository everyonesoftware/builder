using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Builder.Windows.Extensions;

// All built-ins launch the packaged executable in a headless mode. The job handle is
// private to Builder; the OS closes it even when Builder is terminated without cleanup.
internal sealed class ExtensionProcess : IDisposable
{
    private const uint KillOnJobClose = 0x2000;
    private const int ExtendedLimitInformation = 9;
    private readonly SafeFileHandle job;
    private readonly Process worker;

    internal ExtensionProcess(string argument)
    {
        var executable = Path.ChangeExtension(typeof(ExtensionProcess).Assembly.Location, ".exe");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
        };
        start.ArgumentList.Add(argument);
        job = CreateJobObject(0, null);
        try
        {
            if (job.IsInvalid) throw new Win32Exception();
            var limits = new ExtendedLimits { Basic = new() { LimitFlags = KillOnJobClose } };
            if (!SetInformationJobObject(job, ExtendedLimitInformation, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>()))
                throw new Win32Exception();
            worker = Process.Start(start) ?? throw new IOException("The extension did not start.");
            try
            {
                // The worker waits for input (and exits on EOF) before receiving any work.
                if (!AssignProcessToJobObject(job, worker.SafeHandle)) throw new Win32Exception();
            }
            catch
            {
                Output.Dispose();
                Input.Dispose();
                worker.Dispose();
                throw;
            }
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    internal Stream Input => worker.StandardOutput.BaseStream;
    internal Stream Output => worker.StandardInput.BaseStream;
    internal int Id => worker.Id;
    internal void Stop() => job.Dispose();

    public void Dispose()
    {
        Stop();
        Input.Dispose();
        Output.Dispose();
        worker.Dispose();
    }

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
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
}
