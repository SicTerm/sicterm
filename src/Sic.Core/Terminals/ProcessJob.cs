using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Sic.Core.Limits;

namespace Sic.Core.Terminals;

/// <summary>
/// A program that runs and everything it starts, in a job of Windows', so that all of it can be ended and is known to have: a process whose own
/// parent is gone is found by no walk down from the program. What is left of it ends with this.
/// </summary>
internal sealed class ProcessJob : IDisposable
{
    /// <summary>How long is waited for what was ended to be gone.</summary>
    internal static readonly TimeSpan MostEnding = TimeSpan.FromSeconds(2);
    private const int BasicAccounting = 1, ExtendedLimit = 9;
    private const uint KillOnJobClose = 0x00002000;

    private readonly SafeFileHandle _job;
    /// <summary>Whether all that was found of it is in the job.</summary>
    private bool _whole = true;

    private ProcessJob(SafeFileHandle job) => _job = job;

    /// <summary>Puts a program that was just started in a job of its own; null where there are none, or when it cannot be, as for one that has ended already.</summary>
    public static ProcessJob? Of(Process process)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var job = ConPtyNative.CreateJobObjectW(IntPtr.Zero, null);
        var limits = new ConPtyNative.JobExtendedLimitInformation { BasicLimits = new ConPtyNative.JobBasicLimitInformation { LimitFlags = KillOnJobClose } };
        if (job.IsInvalid || !ConPtyNative.SetInformationJobObject(job, ExtendedLimit, ref limits, (uint)Marshal.SizeOf<ConPtyNative.JobExtendedLimitInformation>())
            || !ConPtyNative.AssignProcessToJobObject(job, process.SafeHandle))
        {
            job.Dispose();
            return null;
        }
        var made = new ProcessJob(job);
        made.AddStartedBefore(process);
        return made;
    }

    /// <summary>
    /// Adds what the program started before it was in the job itself; what one that is in it starts is in it from its beginning. Looked for until there is
    /// none, since one that is added may have started another meanwhile.
    /// </summary>
    private void AddStartedBefore(Process program)
    {
        try
        {
            var known = new HashSet<int> { program.Id };
            for (var more = true; more;)
            {
                more = false;
                foreach (var (id, (parent, _)) in PaneOrigin.Snapshot())
                    if (known.Contains(parent) && !known.Contains(id) && IsOf(id, program.StartTime, out var added)) { known.Add(id); more |= added; }
            }
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException) { _whole = false; }
    }

    /// <summary>Whether a process is of the program, and not an older one whose parent had the number that one of the program's has now; and whether it had to be added.</summary>
    private bool IsOf(int id, DateTime since, out bool added)
    {
        added = false;
        try
        {
            using var process = Process.GetProcessById(id);
            if (process.StartTime < since) return false;
            if (ConPtyNative.IsProcessInJob(process.SafeHandle, _job, out var isIn) && isIn) return true;
            added = ConPtyNative.AssignProcessToJobObject(_job, process.SafeHandle);
            if (!added && !process.HasExited) _whole = false;
            return true;
        }
        // Gone meanwhile.
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException) { return true; }
        catch (Win32Exception) { _whole = false; return true; }
    }

    /// <summary>Ends all of it and waits until it is gone; false when that is not certain.</summary>
    public bool End() => ConPtyNative.TerminateJobObject(_job, 1) && SpinWait.SpinUntil(IsEmpty, MostEnding) && _whole;

    private bool IsEmpty() => ConPtyNative.QueryInformationJobObject(_job, BasicAccounting, out var counts, (uint)Marshal.SizeOf<ConPtyNative.JobBasicAccountingInformation>(), IntPtr.Zero) && counts.ActiveProcesses == 0;

    public void Dispose() => _job.Dispose();
}
