using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Sic.RigDriver;

/// <summary>
/// The rig build of SicTerm, started by hand with CreateProcess rather than <see cref="System.Diagnostics.Process"/>: with
/// <c>bInheritHandles</c> false, so it inherits no handle of the driver's (not even a redirected stdout a caller is reading), with
/// the scrubbed environment given as a block of its own, and suspended until it is in a job object that kills every process left
/// in it when the driver closes the job, so the whole tree goes in <c>finally</c>, or when the driver itself dies.
/// </summary>
internal sealed class RigProcess : IDisposable
{
    private IntPtr _process, _job;

    public int Id { get; }

    private RigProcess(IntPtr process, IntPtr job, int id) { _process = process; _job = job; Id = id; }

    public static RigProcess Start(string exe, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment, string workingDirectory)
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero) throw new Win32Exception();
        var limits = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION { BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION { LimitFlags = JobObjectLimitKillOnJobClose } };
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref limits, (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
        {
            var error = new Win32Exception();
            CloseHandle(job);
            throw error;
        }
        var commandLine = new StringBuilder(Quote(exe));
        foreach (var argument in arguments) commandLine.Append(' ').Append(Quote(argument));
        var block = new StringBuilder();
        foreach (var (name, value) in environment.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)) block.Append(name).Append('=').Append(value).Append('\0');
        block.Append('\0');
        var environmentBlock = Marshal.StringToHGlobalUni(block.ToString());
        try
        {
            var startup = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>() };
            if (!CreateProcessW(exe, commandLine, IntPtr.Zero, IntPtr.Zero, bInheritHandles: false, CreateSuspended | CreateUnicodeEnvironment,
                    environmentBlock, workingDirectory, ref startup, out var info))
            {
                var error = new Win32Exception();
                CloseHandle(job);
                throw error;
            }
            if (!AssignProcessToJobObject(job, info.hProcess))
            {
                var error = new Win32Exception();
                TerminateProcess(info.hProcess, 1);
                CloseHandle(info.hThread); CloseHandle(info.hProcess); CloseHandle(job);
                throw error;
            }
            ResumeThread(info.hThread);
            CloseHandle(info.hThread);
            return new RigProcess(info.hProcess, job, info.dwProcessId);
        }
        finally { Marshal.FreeHGlobal(environmentBlock); }
    }

    /// <summary>Whether SicTerm itself is still running.</summary>
    public bool Running => _process != IntPtr.Zero && WaitForSingleObject(_process, 0) == WaitTimeout;

    /// <summary>SicTerm's exit code once it has ended, read whenever asked after that; null while it runs or when it cannot be read.</summary>
    public int? ExitCode => _process != IntPtr.Zero && !Running && GetExitCodeProcess(_process, out var code) ? unchecked((int)code) : null;

    /// <summary>
    /// SicTerm's exit code once it has ended within <paramref name="budget"/>; null when it is still running then. A cancelled
    /// <paramref name="cancellationToken"/> (the run's wall clock) ends the wait at once.
    /// </summary>
    public async Task<int?> WaitForExitAsync(TimeSpan budget, CancellationToken cancellationToken = default)
    {
        var deadline = DateTime.UtcNow + budget;
        while (Running)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (DateTime.UtcNow >= deadline) return null;
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
        return ExitCode;
    }

    /// <summary>
    /// How many processes of SicTerm's tree are still alive (SicTerm, its browser processes, the panes' consoles and agents); null
    /// when the job cannot be asked, which is never reported as none.
    /// </summary>
    public int? ActiveProcesses =>
        _job != IntPtr.Zero && QueryInformationJobObject(_job, JobObjectBasicAccountingInformation, out var accounting, (uint)Marshal.SizeOf<JOBOBJECT_BASIC_ACCOUNTING_INFORMATION>(), IntPtr.Zero)
            ? (int)accounting.ActiveProcesses : null;

    /// <summary>The names of the tree's processes that are still alive, as far as they can be read; none when the job cannot be asked.</summary>
    public IReadOnlyList<string> LeftNames()
    {
        var names = new List<string>();
        foreach (var id in Ids())
        {
            try
            {
                using var one = System.Diagnostics.Process.GetProcessById(id);
                names.Add(one.ProcessName);
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException) { }
        }
        return names;
    }

    /// <summary>The ids of the tree's processes that are still alive; none when the job cannot be asked.</summary>
    public IReadOnlyList<int> Ids()
    {
        const int most = 256;
        var ids = Marshal.AllocHGlobal(8 + most * IntPtr.Size);
        try
        {
            if (_job == IntPtr.Zero || !QueryInformationJobObject(_job, JobObjectBasicProcessIdList, ids, (uint)(8 + most * IntPtr.Size), IntPtr.Zero)) return [];
            return [.. Enumerable.Range(0, Math.Min(most, Marshal.ReadInt32(ids, 4))).Select(i => (int)Marshal.ReadIntPtr(ids, 8 + i * IntPtr.Size))];
        }
        finally { Marshal.FreeHGlobal(ids); }
    }

    /// <summary>
    /// Waits up to <paramref name="budget"/>, and no longer than <paramref name="stop"/> allows, for the whole tree to end on its own;
    /// how many processes were still alive then, null when unknown. Never throws on <paramref name="stop"/>: it only ends the wait.
    /// </summary>
    public async Task<int?> WaitForTreeAsync(TimeSpan budget, CancellationToken stop)
    {
        var deadline = DateTime.UtcNow + budget;
        while (ActiveProcesses is not 0 && DateTime.UtcNow < deadline && !stop.IsCancellationRequested)
            await Task.WhenAny(Task.Delay(200, stop)).ConfigureAwait(false);
        return ActiveProcesses;
    }

    /// <summary>Ends SicTerm's own process alone and at once, as Task Manager does: what it had started is left as that leaves it.</summary>
    public void Kill()
    {
        if (_process != IntPtr.Zero && !TerminateProcess(_process, 1)) throw new Win32Exception();
    }

    /// <summary>Ends every process still in the tree at once.</summary>
    public void KillTree()
    {
        if (_job != IntPtr.Zero) TerminateJobObject(_job, 1);
    }

    public void Dispose()
    {
        // Closing the job kills whatever is left in it (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE).
        if (_job != IntPtr.Zero) { CloseHandle(_job); _job = IntPtr.Zero; }
        if (_process != IntPtr.Zero) { CloseHandle(_process); _process = IntPtr.Zero; }
    }

    /// <summary>One argument quoted as CommandLineToArgvW and the C runtime read it back.</summary>
    internal static string Quote(string argument)
    {
        if (argument.Length > 0 && argument.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0) return argument;
        var quoted = new StringBuilder("\"");
        for (var i = 0; i < argument.Length; i++)
        {
            var slashes = 0;
            while (i < argument.Length && argument[i] == '\\') { slashes++; i++; }
            if (i == argument.Length) { quoted.Append('\\', slashes * 2); break; }
            if (argument[i] == '"') quoted.Append('\\', slashes * 2 + 1).Append('"');
            else quoted.Append('\\', slashes).Append(argument[i]);
        }
        return quoted.Append('"').ToString();
    }

    private const uint CreateSuspended = 0x00000004, CreateUnicodeEnvironment = 0x00000400, WaitTimeout = 0x00000102;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private const int JobObjectBasicAccountingInformation = 1, JobObjectBasicProcessIdList = 3, JobObjectExtendedLimitInformation = 9;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS { public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount; }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_ACCOUNTING_INFORMATION
    {
        public long TotalUserTime, TotalKernelTime, ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string? lpApplicationName, StringBuilder lpCommandLine, IntPtr lpProcessAttributes, IntPtr lpThreadAttributes,
        bool bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment, string? lpCurrentDirectory, ref STARTUPINFO lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(IntPtr hJob, int infoClass, out JOBOBJECT_BASIC_ACCOUNTING_INFORMATION info, uint length, IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(IntPtr hJob, int infoClass, IntPtr info, uint length, IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateJobObject(IntPtr hJob, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr hProcess, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr hThread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
