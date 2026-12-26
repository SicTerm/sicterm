using System.ComponentModel;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Sic.Core.Agents;
using Sic.Core.Limits;
using Sic.Core.Teams;

namespace Sic.Core.Bridges;

/// <summary>
/// <c>sic run</c>: starts a pane's shell on a Linux host and stays as its supervisor. It redeems its launch over the bridge's socket, starts
/// the shell on the terminal it was given, and never touches what goes through that terminal. It ends everything the shell started when the
/// shell ends, when SicTerm asks, or when the terminal hangs up (<see cref="SupervisorShutdown"/>), and exits with the shell's code. The
/// bridge may come and go meanwhile.
/// </summary>
public static class LinuxRun
{
    /// <summary>It could not start the shell for a reason of its own: no launch, no terminal, no folder.</summary>
    public const int BootstrapFailed = 125;
    /// <summary>The shell is there and cannot be run.</summary>
    public const int CannotRun = 126;
    /// <summary>The shell is not there.</summary>
    public const int NotFound = 127;

    /// <summary>The first argument of the internal mode that waits, as the shell's own process, until the supervisor has it in place.</summary>
    internal const string GateMode = "--gate";
    // High, so that they are no descriptor either process has for itself.
    private const int GateDescriptor = 198, StatusDescriptor = 199;

    private static readonly TimeSpan RedeemLimit = TimeSpan.FromSeconds(30);

    public static async Task<int> RunAsync(string[] arguments)
    {
        if (!OperatingSystem.IsLinux())
        {
            await Console.Error.WriteLineAsync("sic: run starts a pane's shell on a Linux host, and is SicTerm's own to call.").ConfigureAwait(false);
            return 2;
        }
        // Before anything else, and whatever comes of the rest: nothing started from here has it.
        var proof = LinuxNative.TakeVariable(LaunchVariables.Proof);
        try
        {
            if (arguments is [GateMode, var shell, var kept, .. var words]) return Gate(shell, kept.Length > 0 ? kept[1..] : null, words);
            return await SuperviseAsync(arguments, proof).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or SocketException or Win32Exception or OperationCanceledException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
        {
            LinuxNative.Say("sic run: " + (exception is OperationCanceledException ? "SicTerm did not answer in time." : exception.Message));
            return BootstrapFailed;
        }
    }

    /// <summary>
    /// The shell's process before it is the shell. It waits for one byte, by which time it is in its control group and has the terminal, and
    /// then becomes the shell, saying each step first (<see cref="GateFrame"/>). When the supervisor goes first, the pipe ends and so does
    /// this. The status pipe's closing is how the supervisor knows the shell runs, so a process that cannot keep the shell from having it
    /// says so and stops.
    /// </summary>
    /// <param name="kept">What <see cref="UnixEnvironment.ForGate"/> kept of the pane's environment.</param>
    /// <param name="words">The shell's own arguments, its name first; none for the user's login shell as they have it.</param>
    [SupportedOSPlatform("linux")]
    private static int Gate(string shell, string? kept, IReadOnlyList<string> words)
    {
        if (LinuxNative.ProtectDescriptors(StatusDescriptor) is not 0 and var unprotected)
        {
            LinuxNative.Write(StatusDescriptor, LaunchGate.Encode(GateFrame.Unprotected, unprotected));
            return BootstrapFailed;
        }
        if (!LinuxNative.Write(StatusDescriptor, LaunchGate.Encode(GateFrame.Waiting))) return BootstrapFailed;
        Span<byte> one = stackalloc byte[1];
        if (LinuxNative.Read(GateDescriptor, one) != 1) return BootstrapFailed;
        var environment = UnixEnvironment.FromGate(File.ReadAllBytes("/proc/self/environ"), kept);
        // The dash before its name is how a shell is told it is the login one.
        byte[][] arguments = words.Count > 0 ? [.. words.Select(Encoding.UTF8.GetBytes)] : [Encoding.UTF8.GetBytes("-" + shell[(shell.LastIndexOf('/') + 1)..]), "-i"u8.ToArray()];
        if (!LinuxNative.Write(StatusDescriptor, LaunchGate.Encode(GateFrame.Starting))) return BootstrapFailed;
        var error = LinuxNative.Become(shell, arguments, environment);
        LinuxNative.Write(StatusDescriptor, LaunchGate.Encode(GateFrame.Failed, error));
        return new GateResult(GateState.NotRun, error).ExitCode;
    }

    [SupportedOSPlatform("linux")]
    private static async Task<int> SuperviseAsync(string[] arguments, string? proof)
    {
        if (!LaunchVariables.TryParse(arguments, out var instance, out var launch) || !BridgeProtocol.IsHex(proof, 64)) return Refuse("This is SicTerm's own to call.");
        if (!LinuxNative.HasTerminal) return Refuse("There is no terminal.");
        using var version = LinuxNative.HoldVersion();
        // Before anything of the launch is used up: its files are being replaced or taken out.
        if (version.IsRefused) return Refuse(VersionHold.Refusal);
        var place = Find(instance);
        if (place is null) return Refuse("SicTerm's bridge is not running here.");
        using var folder = LinuxNative.OpenFolder(place, create: false);
        using var limit = new CancellationTokenSource(RedeemLimit);

        await using var bridge = await LinuxNative.ConnectAsync(folder, UnixSocketPaths.SocketName, limit.Token).ConfigureAwait(false);
        using var reader = new TeamLineReader(bridge);
        await BridgeRelay.WriteKindAsync(bridge, BridgeKind.Redeem, limit.Token).ConfigureAwait(false);
        await BridgeLines.WriteAsync(bridge, new LaunchRequest(launch, instance, proof!), limit.Token).ConfigureAwait(false);
        var answer = await BridgeLines.ReadAsync<LaunchAnswer>(reader, limit.Token).ConfigureAwait(false);
        if (answer is not { Launch: { } descriptor, SupervisorKey: { } key } || !BridgeProtocol.IsHex(key, 64)) return Refuse(answer?.Refused ?? "SicTerm closed the connection.");

        async Task<int> FailAsync(int code, string message)
        {
            try { await BridgeLines.WriteAsync(bridge, new LaunchResult(Exit: code, Message: message), limit.Token).ConfigureAwait(false); }
            catch (Exception exception) when (exception is IOException or OperationCanceledException) { }
            LinuxNative.Say("sic run: " + message);
            return code;
        }

        if (!LinuxNative.ChangeFolder(descriptor.Folder)) return await FailAsync(BootstrapFailed, descriptor.Folder + " cannot be opened.").ConfigureAwait(false);
        // Looked at from inside: what a link on the way is changed to from now on is no matter.
        if (descriptor.RealFolder is { } real && LinuxNative.StatPath(".").Resolved != real) return await FailAsync(BootstrapFailed, descriptor.Folder + " no longer leads where it did when the start was allowed.").ConfigureAwait(false);
        var shell = descriptor.Shell ?? new[] { LinuxNative.LoginShell(), "/bin/bash", "/bin/sh" }.FirstOrDefault(path => path is not null && path.StartsWith('/') && LinuxNative.CanRun(path));
        if (shell is null || !shell.StartsWith('/')) return await FailAsync(NotFound, "There is no shell to run.").ConfigureAwait(false);
        IReadOnlyList<string> words = [];
        var inherited = await File.ReadAllBytesAsync("/proc/self/environ").ConfigureAwait(false);
        var given = new Dictionary<string, string>(UnixEnvironment.ForPane(descriptor, place.Socket, inherited), StringComparer.Ordinal);
        if (descriptor.Agent is { } agent)
        {
            var start = await AgentAsync(agent, descriptor).ConfigureAwait(false);
            if (start.Problem is not null) return await FailAsync(start.Code, start.Problem).ConfigureAwait(false);
            (shell, words, given[LaunchVariables.Start]) = (start.Shell!, start.Start!.Words, start.Start.Given);
        }
        if (!LinuxNative.BecomeSubreaper()) return await FailAsync(BootstrapFailed, "The shell could not be supervised.").ConfigureAwait(false);

        var name = LinuxBridge.SupervisorSocket(launch);
        using var control = await LinuxNative.ListenAsync(folder, name, limit.Token).ConfigureAwait(false);
        var group = descriptor.NoCgroup == true ? null : LinuxNative.CreateGroup(launch);
        try
        {
            var environment = UnixEnvironment.Compose(inherited,
                LaunchVariables.Bootstrap.Where(variable => variable != LaunchVariables.ExtractFolder), given,
                descriptor.PathPrepend ?? [Path.GetDirectoryName(Environment.ProcessPath)!]);
            using var session = new Session(launch, key, folder, control);
            session.WatchSignals();
            var foreground = LinuxNative.OwnGroup;
            Child child;
            try { child = Child.Start(shell, words, environment); }
            catch (Win32Exception exception) { return await FailAsync(BootstrapFailed, "The shell could not be started: " + exception.Message).ConfigureAwait(false); }
            using (child)
            {
                if (group is not null && !group.TryAdd(child.Pid)) { group.Remove(); group.Dispose(); group = null; }
                using var system = new LinuxSystem(group);
                system.Watch();
                var ending = new SupervisorShutdown(system, child.Pid);
                session.Begin(system, ending);
                var gate = new LaunchGate(child);
                var result = await Task.Run(gate.WaitReady).ConfigureAwait(false) ?? (LinuxNative.SetForeground(child.Pid) ? await Task.Run(gate.Release).ConfigureAwait(false) : new(GateState.NoTerminal));
                if (result.State != GateState.Started)
                {
                    ending.Hurry();
                    child.Abandon();
                    await ending.RunAsync().ConfigureAwait(false);
                    LinuxNative.SetForeground(foreground);
                    return await FailAsync(result.ExitCode, result.Describe(shell, Marshal.GetPInvokeErrorMessage(result.Error))).ConfigureAwait(false);
                }
                // The shell has its folder; the supervisor need not keep it from being unmounted.
                LinuxNative.ChangeFolder("/");
                try
                {
                    await BridgeLines.WriteAsync(bridge, new LaunchResult(child.Pid), limit.Token).ConfigureAwait(false);
                    bridge.Socket.Shutdown(SocketShutdown.Send);
                }
                // The shell runs, whatever became of the bridge since.
                catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException) { }
                return await session.RunAsync(child.Pid, foreground).ConfigureAwait(false);
            }
        }
        finally
        {
            LinuxNative.Remove(folder, name);
            group?.Remove();
            group?.Dispose();
        }

        static int Refuse(string message)
        {
            LinuxNative.Say("sic run: " + message);
            return BootstrapFailed;
        }
    }

    /// <summary>
    /// How an agent is started: the user's login shell, which becomes the agent once the user's profile has run (<see cref="LinuxShell.StartScript"/>).
    /// The program is looked at again first, whatever the settings say of it, and OpenCode is asked its version.
    /// </summary>
    [SupportedOSPlatform("linux")]
    private static async Task<(string? Shell, LinuxShell.AgentStart? Start, int Code, string? Problem)> AgentAsync(LinuxLaunchPlan plan, LaunchDescriptor descriptor)
    {
        if (plan.Problem() is { } wrong) return (null, null, BootstrapFailed, wrong);
        var machine = new LinuxMachine();
        if (LinuxAgentProbe.Problem(machine, plan.Executable, plan.Drives) is { } unusable) return (null, null, machine.Look(plan.Executable) is null ? NotFound : CannotRun, unusable);
        if (LinuxShell.Choose(LinuxNative.LoginShell(), LinuxNative.CanRun) is not { } shell) return (null, null, NotFound, "There is no shell to run.");
        if (plan.ToolId == "opencode" && await OpenCodeProblemAsync(shell, plan.Executable).ConfigureAwait(false) is { } old) return (null, null, CannotRun, old);
        var helper = Environment.ProcessPath!;
        var (arguments, unwritten) = Arguments(plan, new LinuxSide(machine), helper);
        if (arguments is null) return (null, null, BootstrapFailed, unwritten);
        return (shell.Path, LinuxShell.Start(shell, descriptor.RealFolder ?? plan.WorkingDirectory, descriptor.PathPrepend ?? [Path.GetDirectoryName(helper)!], plan.Environment, plan.Executable, arguments, descriptor.RealFolder), 0, null);
    }

    /// <summary>
    /// The arguments the agent is started with: the plan's, after the one settings document SicTerm makes for it, where it makes any. Null, with why,
    /// for a sub-agent without that document.
    /// </summary>
    internal static (IReadOnlyList<string>? Arguments, string? Problem) Arguments(LinuxLaunchPlan plan, IHostSide side, string helper)
    {
        if (plan.StatusLinePane is null && plan.Briefs is null && plan.Light != true) return (plan.Arguments, null);
        if (LinuxStatusLine.WriteSettings(plan, side, helper, out var unwritten) is { } settings)
            // The rules before the settings: each takes every word up to the next option, and a first message may come right after the rest.
            return ([.. plan.Briefs is { } briefs ? TaskFiles.ClaudeBriefOptionsAt(briefs) : [], "--settings", settings, .. plan.Arguments], null);
        // Without a file for it, the agent starts all the same: only its readings are missed, and its light theme where the file could be written a moment
        // before (UsageRequests). A sub-agent does not, whose turns would never be known to end.
        return plan.Briefs is null ? (plan.Arguments, null) : (null, "The settings that report the end of the sub-agent's turns could not be written." + (unwritten is null ? "" : " " + unwritten));
    }

    /// <summary>Why an OpenCode cannot be started: a version before 2.0 has no <c>--standalone</c> (<see cref="AgentLaunchBuilder.OpenCodeVersionCheck"/>).</summary>
    [SupportedOSPlatform("linux")]
    private static async Task<string?> OpenCodeProblemAsync(LinuxShell.Choice shell, string executable)
    {
        var (output, problem) = await LinuxShell.RunAsync(shell.Arguments(LinuxShell.RunScript, executable, "--version"), LinuxShell.Limit, CancellationToken.None).ConfigureAwait(false);
        return output is null ? "OpenCode's version could not be read: it " + problem : LinuxLaunchPlan.OpenCodeProblem(executable, Encoding.UTF8.GetString(output));
    }

    /// <summary>The instance's folder with a bridge's socket in it: the place the bridge itself would choose, or the other when it chose under another environment.</summary>
    [SupportedOSPlatform("linux")]
    private static UnixSocketFolder? Find(string instance)
    {
        var group = LinuxNative.PrivateGroup();
        return UnixSocketPaths.Candidates(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"), Environment.GetEnvironmentVariable("HOME"), instance)
            .FirstOrDefault(place => UnixSocketPaths.Problem(place, LinuxNative.UserId, LinuxNative.Look, group) is null && LinuxNative.Look(place.Socket).Kind == UnixEntryKind.Socket);
    }

    /// <summary>The shell's process, held at the gate until it is released.</summary>
    [SupportedOSPlatform("linux")]
    private sealed class Child(int pid, SafeFileHandle gate, SafeFileHandle status) : IGatePipes, IDisposable
    {
        public int Pid => pid;

        public static Child Start(string shell, IReadOnlyList<string> words, IReadOnlyList<byte[]> environment)
        {
            var (gateRead, gateWrite) = LinuxNative.Pipe();
            var (statusRead, statusWrite) = LinuxNative.Pipe();
            try
            {
                var self = Environment.ProcessPath ?? "/proc/self/exe";
                var given = UnixEnvironment.ForGate(environment, out var kept);
                string[] command = [self, "run", GateMode, shell, kept is null ? "" : "=" + kept, .. words];
                var pid = LinuxNative.Spawn(self, [.. command.Select(Encoding.UTF8.GetBytes)], given, (gateRead, GateDescriptor), (statusWrite, StatusDescriptor));
                return new(pid, gateWrite, statusRead);
            }
            catch { gateWrite.Dispose(); statusRead.Dispose(); throw; }
            finally { gateRead.Dispose(); statusWrite.Dispose(); }
        }

        public int Read(Span<byte> buffer, TimeSpan wait, out int error) => LinuxNative.Read((int)status.DangerousGetHandle(), buffer, wait, out error);

        public bool Release() => LinuxNative.Write((int)gate.DangerousGetHandle(), [1]);

        /// <summary>Ends the wait at the gate with nothing to become.</summary>
        public void Abandon() => gate.Dispose();

        public void Dispose() { gate.Dispose(); status.Dispose(); }
    }

    /// <summary>The supervisor's life with a running shell: what can end it, and the connection SicTerm asks over.</summary>
    [SupportedOSPlatform("linux")]
    private sealed class Session(string launch, string key, SafeFileHandle folder, Socket control) : IDisposable
    {
        private readonly CancellationTokenSource _done = new();
        private readonly List<PosixSignalRegistration> _signals = [];
        private readonly Lock _lock = new();
        private LinuxSystem? _system;
        private SupervisorShutdown? _ending;
        private NetworkStream? _attached;
        private int _shell;
        private volatile bool _end;

        /// <summary>
        /// Takes the signals that ask this process to end. Ctrl+C and Ctrl+Z are the foreground job's and never come here once the shell has
        /// the terminal, so none is passed on.
        /// </summary>
        public void WatchSignals()
        {
            foreach (var signal in new[] { PosixSignal.SIGHUP, PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGQUIT })
                _signals.Add(PosixSignalRegistration.Create(signal, context => { context.Cancel = true; End(now: false); }));
        }

        public void Begin(LinuxSystem system, SupervisorShutdown ending) => (_system, _ending) = (system, ending);

        private void End(bool now)
        {
            _end = true;
            if (now) _ending?.Hurry();
            _system?.Wake();
        }

        public async Task<int> RunAsync(int shell, int foreground)
        {
            _shell = shell;
            var hangup = new Thread(() =>
            {
                while (!_done.IsCancellationRequested)
                    if (LinuxNative.TerminalHungUp(1000)) { End(now: false); return; }
            }) { IsBackground = true, Name = "Terminal" };
            hangup.Start();
            _ = AttachAsync();
            _ = ListenAsync();
            var (system, ending) = (_system!, _ending!);
            // The second is for a signal that was missed: SIGCHLD does not count how many ended.
            while (ending.Reap() && ending.Status is null && !_end) await system.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            var said = false;
            // Said once: SicTerm stops waiting at the first word, which past the budget is that this was not a clean end.
            var clean = await ending.RunAsync(() => { said = true; _ = SayAsync(new(SupervisorMessage.Exited, launch, Code: ending.ExitCode, Clean: false)); }).ConfigureAwait(false);
            LinuxNative.SetForeground(foreground);
            if (!said) await SayAsync(new(SupervisorMessage.Exited, launch, Code: ending.ExitCode, Clean: clean)).ConfigureAwait(false);
            await _done.CancelAsync().ConfigureAwait(false);
            return ending.ExitCode;
        }

        /// <summary>Attaches over the bridge the launch came by; the ones after it come to <see cref="ListenAsync"/>.</summary>
        private async Task AttachAsync()
        {
            try
            {
                var stream = await LinuxNative.ConnectAsync(folder, UnixSocketPaths.SocketName, _done.Token).ConfigureAwait(false);
                await BridgeRelay.WriteKindAsync(stream, BridgeKind.Supervisor, _done.Token).ConfigureAwait(false);
                await ServeAsync(stream).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        }

        private async Task ListenAsync()
        {
            while (!_done.IsCancellationRequested)
            {
                try
                {
                    var socket = await control.AcceptAsync(_done.Token).ConfigureAwait(false);
                    if (LinuxNative.PeerOf(socket).Uid == LinuxNative.UserId) _ = ServeAsync(new NetworkStream(socket, ownsSocket: true));
                    else socket.Dispose();
                }
                catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException) { return; }
                catch (Exception exception) when (exception is IOException or SocketException) { await Task.Delay(100, CancellationToken.None).ConfigureAwait(false); }
            }
        }

        /// <summary>One connection: nothing it says counts before it has proved it is SicTerm's, and it then takes the place of the one before.</summary>
        private async Task ServeAsync(NetworkStream stream)
        {
            await using var closing = stream.ConfigureAwait(false);
            using var reader = new TeamLineReader(stream);
            try
            {
                using (var limit = CancellationTokenSource.CreateLinkedTokenSource(_done.Token))
                {
                    limit.CancelAfter(SupervisorChannel.AttachLimit);
                    if (!await SupervisorChannel.AttachAsync(stream, reader, launch, key, _shell, limit.Token).ConfigureAwait(false)) return;
                }
                NetworkStream? before;
                lock (_lock) (before, _attached) = (_attached, stream);
                if (before is not null) await before.DisposeAsync().ConfigureAwait(false);
                while (await BridgeLines.ReadAsync<SupervisorMessage>(reader, _done.Token).ConfigureAwait(false) is { } message)
                    if (message.Type is SupervisorMessage.Close or SupervisorMessage.Kill) End(now: message.Type == SupervisorMessage.Kill);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or SocketException or OperationCanceledException or ObjectDisposedException) { }
            finally { lock (_lock) if (_attached == stream) _attached = null; }
        }

        /// <summary>Says something to the SicTerm that is attached, if one is, and gives it a moment to be passed on.</summary>
        private async Task SayAsync(SupervisorMessage message)
        {
            NetworkStream? stream;
            lock (_lock) stream = _attached;
            if (stream is null) return;
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await BridgeLines.WriteAsync(stream, message, limit.Token).ConfigureAwait(false);
                stream.Socket.Shutdown(SocketShutdown.Send);
            }
            catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        }

        public void Dispose()
        {
            _done.Cancel();
            foreach (var signal in _signals) signal.Dispose();
        }
    }
}
