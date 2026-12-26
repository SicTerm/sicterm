using System.Globalization;
using Sic.Core.Agents;
using Sic.Core.Teams;

namespace Sic.Core.Bridges;

/// <summary>A process as <c>/proc/&lt;pid&gt;/stat</c> has it. A pid is used again; with <paramref name="Started"/>, its start in clock ticks since boot, it is one process.</summary>
public readonly record struct UnixProcess(int Pid, int Parent, int Group, int Session, char State, ulong Started)
{
    /// <summary>Ended, and waiting for its parent to ask how.</summary>
    public bool IsZombie => State is 'Z' or 'X' or 'x';

    /// <summary>Reads one stat line. The program's name stands in parentheses and may hold spaces and parentheses of its own, so the rest follows the last.</summary>
    public static bool TryParse(string? stat, out UnixProcess process)
    {
        process = default;
        var (open, close) = (stat?.IndexOf('(') ?? -1, stat?.LastIndexOf(')') ?? -1);
        if (open < 1 || close < open || !int.TryParse(stat.AsSpan(0, open).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) return false;
        var fields = stat![(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // After the name: state, parent, group, session, and the start 19 further on (proc_pid_stat(5), fields 3 to 6 and 22).
        if (fields.Length < 20 || fields[0].Length != 1) return false;
        if (!Number(fields[1], out var parent) || !Number(fields[2], out var group) || !Number(fields[3], out var session)
            || !ulong.TryParse(fields[19], NumberStyles.None, CultureInfo.InvariantCulture, out var started)) return false;
        process = new(pid, parent, group, session, fields[0][0], started);
        return true;

        static bool Number(string text, out int value) => int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>Every process that descends from <paramref name="root"/>, itself left out. Under a subreaper that is all it ever started, a daemon that forked twice too.</summary>
    public static IReadOnlyList<UnixProcess> Descendants(IReadOnlyCollection<UnixProcess> processes, int root)
    {
        var children = processes.ToLookup(process => process.Parent);
        var (found, seen, next) = (new List<UnixProcess>(), new HashSet<int> { root }, new Queue<int>([root]));
        while (next.TryDequeue(out var parent))
            foreach (var child in children[parent])
                if (seen.Add(child.Pid)) { found.Add(child); next.Enqueue(child.Pid); }
        return found;
    }
}

public enum UnixSignal { Hangup = 1, Kill = 9, Terminate = 15, Continue = 18 }

/// <summary>What one look for an ended child found: one, with its wait status; none yet, though there are children; or no child at all.</summary>
public readonly record struct UnixReap(UnixReapKind Kind, int Pid = 0, int Status = 0);

public enum UnixReapKind { Ended, Running, NoChildren }

/// <summary>What a supervisor asks of its system; <see cref="LinuxSystem"/> is the real one.</summary>
public interface ISupervisorSystem
{
    /// <summary>The supervisor's own process.</summary>
    int Self { get; }

    IReadOnlyCollection<UnixProcess> Processes();

    /// <summary>
    /// Signals the process <paramref name="pid"/> names, once <paramref name="still"/> has said that the one it names now is the one
    /// meant; the look and the signal are of the same process even if the pid is used again between them, or there is no signal
    /// (<see cref="SafeSignal"/>).
    /// </summary>
    bool Signal(int pid, Func<UnixProcess, bool> still, UnixSignal signal);

    /// <summary>Takes one ended child, whichever it is, without waiting.</summary>
    UnixReap Reap();

    /// <summary>Kills everything in the launch's control group at once, where it has one.</summary>
    void KillGroup();

    /// <summary>Whether that group has nothing left in it; true without one.</summary>
    bool GroupIsEmpty { get; }

    /// <summary>A clock that only goes forward.</summary>
    TimeSpan Now { get; }

    /// <summary>Waits until <paramref name="time"/> has passed, or a child has ended.</summary>
    Task WaitAsync(TimeSpan time);
}

/// <summary>The calls <see cref="SafeSignal"/> makes.</summary>
internal interface IProcessCalls
{
    /// <summary>A descriptor of the process (pidfd_open); negative where there is none to be had.</summary>
    int Open(int pid);
    void Close(int descriptor);
    UnixProcess? Look(int pid);
    bool SendTo(int descriptor, UnixSignal signal);
    bool Send(int pid, UnixSignal signal);
}

/// <summary>
/// Signals one process and never another that was given its number. A descriptor of the process, taken before the look, is what makes the
/// two one (Linux 5.3 and later, every WSL 2 kernel among them). Without one a number is good for the supervisor's own children alone: the
/// kernel gives a child's number to nobody until its parent has taken its end, which only <see cref="SupervisorShutdown"/> does, and never
/// while it signals. Any other process is left alone then, not signalled on a guess; it becomes a child of the supervisor as those between
/// them end, and its turn comes in the next round.
/// </summary>
internal static class SafeSignal
{
    public static bool Send(IProcessCalls calls, int self, int pid, Func<UnixProcess, bool> still, UnixSignal signal)
    {
        if (pid <= 1 || pid == self) return false;
        var descriptor = calls.Open(pid);
        try
        {
            if (calls.Look(pid) is not { } now || !still(now)) return false;
            return descriptor >= 0 ? calls.SendTo(descriptor, signal) : now.Parent == self && calls.Send(pid, signal);
        }
        finally { if (descriptor >= 0) calls.Close(descriptor); }
    }
}

/// <summary>
/// Ends everything a pane's shell started. The supervisor is a subreaper, so a job that left the terminal, its session or its parent still
/// comes to it as a child: first all are told the terminal is gone (SIGHUP, and SIGCONT so that a stopped one hears it) and have two
/// seconds; then SIGTERM and one more; then SIGKILL, again for each one found since, until there is no child left to wait for. Only
/// processes that descend from the supervisor are signalled, each checked to be the one that was found.
/// </summary>
public sealed class SupervisorShutdown(ISupervisorSystem system, int shell)
{
    public static readonly TimeSpan HangupGrace = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan TerminateGrace = TimeSpan.FromSeconds(1);
    /// <summary>What SicTerm waits for a pane's end; past it the end is said to be unclean, and goes on.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(8);
    /// <summary>When a process that cannot be ended (another user's, or one stuck in the kernel) is left.</summary>
    public static readonly TimeSpan GiveUp = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Look = TimeSpan.FromMilliseconds(25);

    private volatile bool _now;
    private int? _status;

    /// <summary>The shell's wait status, once it has ended and been taken.</summary>
    public int? Status => _status;

    /// <summary>The shell's end as an exit code: its own, or 128 and the signal that ended it. One that never ended counts as killed.</summary>
    public int ExitCode => _status is { } status ? CodeOf(status) : 128 + (int)UnixSignal.Kill;

    public static int CodeOf(int status) => (status & 0x7F) == 0 ? status >> 8 & 0xFF : 128 + (status & 0x7F);

    /// <summary>Takes every child that has ended, the shell among them; false when there is no child left at all.</summary>
    public bool Reap()
    {
        while (true)
        {
            var reaped = system.Reap();
            if (reaped.Kind != UnixReapKind.Ended) return reaped.Kind == UnixReapKind.Running;
            if (reaped.Pid == shell) _status = reaped.Status;
        }
    }

    /// <summary>Goes to SIGKILL at once, now or as soon as <see cref="RunAsync"/> runs.</summary>
    public void Hurry() => _now = true;

    /// <summary>Ends what there is. True when nothing is left; <paramref name="late"/> is called once if that takes past <see cref="Budget"/>.</summary>
    public async Task<bool> RunAsync(Action? late = null)
    {
        var began = system.Now;
        if (await StepAsync(HangupGrace, UnixSignal.Hangup, UnixSignal.Continue).ConfigureAwait(false)) return true;
        if (await StepAsync(TerminateGrace, UnixSignal.Terminate, UnixSignal.Continue).ConfigureAwait(false)) return true;
        while (true)
        {
            // Again each time round: a process killed leaves its children to the supervisor, and one may have started another since.
            system.KillGroup();
            Send(UnixSignal.Kill);
            if (Done()) return true;
            var taken = system.Now - began;
            if (taken >= Budget) { late?.Invoke(); late = null; }
            if (taken >= GiveUp) return false;
            await system.WaitAsync(Look).ConfigureAwait(false);
        }
    }

    private async Task<bool> StepAsync(TimeSpan grace, params UnixSignal[] signals)
    {
        if (Done()) return true;
        if (_now) return false;
        Send(signals);
        for (var until = system.Now + grace; !_now && system.Now < until;)
        {
            await system.WaitAsync(Look).ConfigureAwait(false);
            if (Done()) return true;
        }
        return false;
    }

    private bool Done() => !Reap() && system.GroupIsEmpty;

    private void Send(params UnixSignal[] signals)
    {
        foreach (var process in UnixProcess.Descendants(system.Processes(), system.Self))
        {
            if (process.IsZombie) continue;
            foreach (var signal in signals)
                system.Signal(process.Pid, now => now.Started == process.Started && (now.Parent == process.Parent || now.Parent == system.Self), signal);
        }
    }
}

/// <summary>A process's environment as the kernel keeps it, bytes that need not be UTF-8, changed by name and otherwise passed on as it is.</summary>
public static class UnixEnvironment
{
    /// <summary>
    /// <paramref name="block"/> (<c>/proc/self/environ</c>) without the variables named in <paramref name="without"/>, with those in
    /// <paramref name="set"/> in place of any of the same name, and with <paramref name="path"/>'s folders first on PATH.
    /// </summary>
    public static IReadOnlyList<byte[]> Compose(ReadOnlySpan<byte> block, IEnumerable<string> without, IReadOnlyDictionary<string, string>? set = null, IReadOnlyList<string>? path = null)
    {
        var utf8 = System.Text.Encoding.UTF8;
        foreach (var (name, value) in set ?? new Dictionary<string, string>())
            if (!IsName(name) || value.Contains('\0')) throw new ArgumentException("Not a variable: " + name + ".", nameof(set));
        var gone = new HashSet<string>(without.Concat(set?.Keys ?? []), StringComparer.Ordinal);
        var result = new List<byte[]>();
        var pathSet = path is not { Count: > 0 };
        while (!block.IsEmpty)
        {
            var end = block.IndexOf((byte)0);
            var entry = end < 0 ? block : block[..end];
            block = end < 0 ? [] : block[(end + 1)..];
            var equals = entry.IndexOf((byte)'=');
            if (equals <= 0) continue;
            var name = utf8.GetString(entry[..equals]);
            if (gone.Contains(name)) continue;
            if (name == "PATH" && !pathSet)
            {
                result.Add([.. utf8.GetBytes("PATH=" + string.Join(':', path!)), .. entry.Length > equals + 1 ? ":"u8 : default, .. entry[(equals + 1)..]]);
                pathSet = true;
            }
            else result.Add(entry.ToArray());
        }
        foreach (var (name, value) in set ?? new Dictionary<string, string>())
            if (name != "PATH" || pathSet) result.Add(utf8.GetBytes(name + "=" + value));
            else { result.Add(utf8.GetBytes("PATH=" + string.Join(':', path!) + (value.Length > 0 ? ":" + value : ""))); pathSet = true; }
        if (!pathSet) result.Add(utf8.GetBytes("PATH=" + string.Join(':', path!)));
        return result;
    }

    /// <summary>
    /// .NET's switch for its debugger and diagnostics, which each keep files in /tmp that it removes as it exits. A process that becomes the
    /// shell never exits, and would leave its own there for every pane.
    /// </summary>
    private const string Diagnostics = "DOTNET_EnableDiagnostics";

    /// <summary>
    /// The pane's environment as the process at the gate is given it, with .NET's diagnostics off, and in <paramref name="kept"/> what the
    /// pane's own switch was, if it had one: <see cref="FromGate"/> gives the shell that back.
    /// </summary>
    public static IReadOnlyList<byte[]> ForGate(IReadOnlyList<byte[]> pane, out string? kept)
    {
        var name = System.Text.Encoding.UTF8.GetBytes(Diagnostics + "=");
        kept = pane.FirstOrDefault(entry => entry.AsSpan().StartsWith(name)) is { } own ? System.Text.Encoding.UTF8.GetString(own.AsSpan(name.Length)) : null;
        return [.. pane.Where(entry => !entry.AsSpan().StartsWith(name)), [.. name, (byte)'0']];
    }

    /// <summary>The shell's environment, from the block of the process at the gate: the pane's, with nothing of the start's left in it.</summary>
    public static IReadOnlyList<byte[]> FromGate(ReadOnlySpan<byte> block, string? kept) =>
        Compose(block, [LaunchVariables.ExtractFolder, Diagnostics], kept is null ? null : new Dictionary<string, string> { [Diagnostics] = kept });

    /// <summary>Whether the block has the variable, with anything in it.</summary>
    private static bool Holds(ReadOnlySpan<byte> block, string name)
    {
        var start = System.Text.Encoding.UTF8.GetBytes(name + "=");
        foreach (var entry in block.Split((byte)0))
            if (block[entry].StartsWith(start) && block[entry].Length > start.Length) return true;
        return false;
    }

    private static bool IsName(string name) => name.Length > 0 && !name.Contains('=') && !name.Contains('\0');

    /// <summary>
    /// What a pane's shell starts with beyond the user's own (<see cref="LaunchDescriptor"/>), the socket being the one <c>sic run</c> itself came in by.
    /// OpenCode's settings are left out where <paramref name="own"/>, the environment the launch really has, holds some: whatever was known of it
    /// before, SicTerm's would take the place of all the user keeps there.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ForPane(LaunchDescriptor launch, string socket, ReadOnlySpan<byte> own = default)
    {
        var set = new Dictionary<string, string>(launch.Environment ?? new Dictionary<string, string>(), StringComparer.Ordinal);
        if (Holds(own, LightLaunch.OpenCodeVariable)) set.Remove(LightLaunch.OpenCodeVariable);
        foreach (var name in LaunchVariables.Bootstrap) set.Remove(name);
        (set["TERM"], set["COLORTERM"], set["TERM_PROGRAM"], set["TERMINAL_CWD"], set["PWD"]) = ("xterm-256color", "truecolor", "SIC", launch.Folder, launch.Folder);
        set[LaunchVariables.Bridge] = socket;
        if (launch.Agent?.StatusLinePane is { } pane) set[TeamVariables.Pane] = pane;
        if (launch.Team is { } team) (set[TeamVariables.Pane], set[TeamVariables.Pipe], set[TeamVariables.Token]) = (team.Pane, socket, team.Token);
        return set;
    }
}
