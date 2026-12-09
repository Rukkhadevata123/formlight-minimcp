using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MiniMcp.Services.Processes;

internal static partial class ProcessGroup
{
    internal static SafeFileHandle AttachWindowsJob(Process process)
    {
        var job = CreateJobObject(0, 0);
        try
        {
            if (job.IsInvalid)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            const uint killOnJobClose = 0x2000;
            const int extendedLimits = 9;
            var limits = new ExtendedLimitInformation { Basic = new() { Flags = killOnJobClose } };
            var assigned = SetInformationJobObject(job, extendedLimits, ref limits, (uint)Marshal.SizeOf<ExtendedLimitInformation>())
                && AssignProcessToJobObject(job, process.SafeHandle);
            return assigned ? job : throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    internal static void Terminate(Process process, SafeFileHandle? job)
    {
        // The group can still own background children after Bash has exited.
        job?.Dispose();
        if (OperatingSystem.IsLinux() && Kill(-process.Id, 9) != 0 && Marshal.GetLastPInvokeError() != 3) // ESRCH
            throw new Win32Exception(Marshal.GetLastPInvokeError());

        // Startup may have failed before job assignment or setsid.
        try
        {
            if (!process.HasExited)
                process.Kill();
        }
        catch (InvalidOperationException) when (process.HasExited) { }
        catch (Win32Exception) when (process.HasExited) { }
    }

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int Kill(int pid, int signal);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true)]
    private static partial SafeFileHandle CreateJobObject(nint attributes, nint name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(SafeFileHandle job, int informationClass,
        ref ExtendedLimitInformation information, uint length);

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinWorkingSet, MaxWorkingSet;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation Basic;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }
}
