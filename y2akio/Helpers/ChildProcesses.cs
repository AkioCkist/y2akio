using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace y2akio.Helpers;

/// <summary>
/// Ties yt-dlp / ffmpeg to the app's lifetime with a Windows job object: when the app ends for any reason,
/// crash included, Windows ends them (and their own children) too. An orphan would keep downloading, and
/// hold the partial files the next start wants to resume.
/// </summary>
internal static class ChildProcesses
{
    private static readonly IntPtr Job = CreateKillOnCloseJob();

    /// <summary>Best effort: without the job object the process simply is not tied to the app.</summary>
    public static void Track(Process process)
    {
        if (Job == IntPtr.Zero) return;
        try { AssignProcessToJobObject(Job, process.Handle); }
        catch (InvalidOperationException) { /* already exited */ }
    }

    private static IntPtr CreateKillOnCloseJob()
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return IntPtr.Zero;

        var info = new ExtendedLimitInformation { Basic = { LimitFlags = KillOnJobClose } };
        return SetInformationJobObject(job, ExtendedLimitInformationClass, ref info, Marshal.SizeOf<ExtendedLimitInformation>()) ? job : IntPtr.Zero;
        // The handle is never closed: Windows does that when the app's process ends, which triggers the kill.
    }

    private const uint KillOnJobClose = 0x2000;
    private const int ExtendedLimitInformationClass = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation Basic;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref ExtendedLimitInformation info, int length);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
}
