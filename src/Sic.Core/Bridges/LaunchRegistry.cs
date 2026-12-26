using System.Security.Cryptography;
using System.Text;
using Sic.Core.Agents;
using Sic.Core.Hosts;
using Sic.Core.Teams;

namespace Sic.Core.Bridges;

/// <summary>What one start of a pane is tied to: nothing of it can be redeemed from another host, by another SicTerm, or over another connection.</summary>
public sealed record LaunchBinding(HostTarget Host, string Instance, string Pane, string Generation, int Attempt);

/// <summary>A pane's right to SicTerm's tools, for a pane that has one.</summary>
public sealed record LaunchTeam(string Pane, string Token)
{
    public override string ToString() => nameof(LaunchTeam) + " { " + Pane + " }";
}

/// <summary>What <c>sic run</c> starts, told only to the one that redeems the launch.</summary>
/// <param name="Folder">The working directory, as the host writes it.</param>
/// <param name="Shell">The shell; the user's login shell when null.</param>
/// <param name="Environment">Variables set beside the terminal's own.</param>
/// <param name="PathPrepend">Folders put first on PATH; the helper's own when null.</param>
/// <param name="NoCgroup">Leaves descendants to the process tree alone, for a test of that.</param>
/// <param name="Agent">The agent the pane is of, started through the login shell and in its place; a shell's pane when null.</param>
/// <param name="RealFolder">Where the folder led, every link followed, when the start was allowed: nothing starts once it leads elsewhere. Not checked when null.</param>
public sealed record LaunchDescriptor(string Folder, string? Shell = null, IReadOnlyDictionary<string, string>? Environment = null,
    IReadOnlyList<string>? PathPrepend = null, LaunchTeam? Team = null, bool? NoCgroup = null, LinuxLaunchPlan? Agent = null, string? RealFolder = null)
{
    public override string ToString() => nameof(LaunchDescriptor) + " { " + Folder + " }";
}

/// <summary>The first line of a <see cref="BridgeKind.Redeem"/> stream, from <c>sic run</c>.</summary>
public sealed record LaunchRequest(string Launch, string Instance, string Proof)
{
    public override string ToString() => nameof(LaunchRequest) + " { " + Launch + " }";
}

/// <summary>SicTerm's answer to it: the launch, or why not.</summary>
public sealed record LaunchAnswer(LaunchDescriptor? Launch = null, string? SupervisorKey = null, string? Refused = null)
{
    public override string ToString() => nameof(LaunchAnswer) + " { " + (Refused ?? Launch?.ToString()) + " }";
}

/// <summary>The last line, from <c>sic run</c>: the shell runs as <paramref name="Shell"/>, or did not start, with the code it exits with.</summary>
public sealed record LaunchResult(int? Shell = null, int? Exit = null, string? Message = null);

/// <summary>What became of a launch.</summary>
public enum LaunchState { Started, Failed, Expired, Cancelled, Lost }

public sealed record LaunchOutcome(LaunchState State, int? Shell = null, int? Exit = null, string? Message = null);

/// <summary>Why a redemption was refused, for SicTerm's log; the far end is told only that it was.</summary>
public enum LaunchRefusal { None, Unsendable, Unknown, Used, Expired, WrongHost, WrongInstance, WrongGeneration, WrongUser, WrongProof }

/// <summary>
/// The names and arguments of a launch's start. The launch's id is public and stands in the command line; the proof, which alone redeems
/// it, goes in one environment variable of the one process, which takes it out before it starts anything.
/// </summary>
public static class LaunchVariables
{
    public const string Proof = "SICTERM_LAUNCH_PROOF";
    /// <summary>Where a single-file helper unpacks its native libraries; the launcher's to set, and no pane's to inherit.</summary>
    public const string ExtractFolder = "DOTNET_BUNDLE_EXTRACT_BASE_DIR";
    /// <summary>
    /// The bridge's socket, in every pane on a Linux host: how the pane's <c>sic</c> reaches SicTerm. It gives no right of its own, since only
    /// the socket's user can open it.
    /// </summary>
    public const string Bridge = "SICTERM_BRIDGE";

    /// <summary>What an agent's login shell starts it with (<see cref="LinuxShell.StartScript"/>), which takes it away before it does.</summary>
    public const string Start = "SICTERM_AGENT_START";

    /// <summary>What a pane never inherits from the process that starts it.</summary>
    public static readonly IReadOnlyList<string> Bootstrap = [Proof, ExtractFolder, Bridge, Start, .. TeamVariables.Inherited];

    /// <summary><c>run --instance … --launch …</c>, after the helper's path.</summary>
    public static IReadOnlyList<string> Arguments(string instance, string launch) => ["run", "--instance", instance, "--launch", launch];

    /// <summary>The two ids of <see cref="Arguments"/>, from what follows <c>run</c>.</summary>
    public static bool TryParse(IReadOnlyList<string> arguments, out string instance, out string launch)
    {
        (instance, launch) = ("", "");
        for (var i = 0; i + 1 < arguments.Count; i += 2)
        {
            if (arguments[i] == "--instance" && instance.Length == 0) instance = arguments[i + 1];
            else if (arguments[i] == "--launch" && launch.Length == 0) launch = arguments[i + 1];
            else return false;
        }
        return arguments.Count == 4 && UnixSocketPaths.IsInstance(instance) && BridgeProtocol.IsHex(launch, 32);
    }
}

/// <summary>One start registered with <see cref="LaunchRegistry"/>, as the one that starts the process needs it.</summary>
public sealed class LaunchTicket
{
    internal LaunchTicket(string id, string proof, LaunchBinding binding, Task<LaunchOutcome> outcome) => (Id, Proof, Binding, Outcome) = (id, proof, binding, outcome);

    public string Id { get; }

    /// <summary>For <see cref="LaunchVariables.Proof"/> in the child's own environment, and nowhere else.</summary>
    public string Proof { get; }

    public LaunchBinding Binding { get; }

    /// <summary>Done when the shell runs, or will not.</summary>
    public Task<LaunchOutcome> Outcome { get; }

    public IReadOnlyList<string> Arguments => LaunchVariables.Arguments(Binding.Instance, Id);

    public override string ToString() => nameof(LaunchTicket) + " { " + Id + " }";
}

/// <summary>
/// The starts SicTerm is waiting for. Each is good once, for thirty seconds by the monotonic clock, over the connection it was registered
/// for, from the user the bridge runs as. It is used up before what it holds is given out, so of two that redeem it at the same moment one
/// is refused; and a wrong proof does not use it up, since the id alone, which anyone can read, would then stop a start.
/// </summary>
public sealed class LaunchRegistry(TimeProvider? time = null, SupervisorDesk? supervisors = null)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);

    /// <summary>How long <c>sic run</c> has, once it has its launch, to say whether the shell runs.</summary>
    public static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(30);

    /// <summary>All the far end hears of a refusal: which part was wrong is for SicTerm's log.</summary>
    public const string RefusedText = "SicTerm is not waiting for this launch.";

    private sealed class Entry(LaunchBinding binding, uint uid, LaunchDescriptor descriptor, byte[] proof, long registered)
    {
        public readonly LaunchBinding Binding = binding;
        public readonly uint Uid = uid;
        public readonly LaunchDescriptor Descriptor = descriptor;
        /// <summary>The proof's SHA-256: the proof itself is not kept.</summary>
        public readonly byte[] Proof = proof;
        public readonly long Registered = registered;
        public readonly TaskCompletionSource<LaunchOutcome> Outcome = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ITimer? Timer;
        public bool Used;
    }

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>The launches not yet started, failed or given up.</summary>
    public int Count { get { lock (_lock) return _entries.Count; } }

    /// <summary>Registers a start, right before its process is made.</summary>
    /// <param name="uid">The user the bridge of the binding's generation runs as.</param>
    /// <exception cref="ArgumentException">The descriptor is not one to start the pane by, or is longer than a line may be: nothing is registered.</exception>
    public LaunchTicket Register(LaunchBinding binding, uint uid, LaunchDescriptor descriptor)
    {
        if (binding.Host.IsLocal) throw new ArgumentException("A launch is redeemed over a bridge, which this PC has none to.", nameof(binding));
        if (HostPath.NormalizePosix(descriptor.Folder) is null) throw new ArgumentException("Not a full path.", nameof(descriptor));
        // A pane is given its own rights alone: another's, or another host's, would let one pane speak as the other.
        if (descriptor.Team is { } team && !(TeamIds.TryParsePane(team.Pane, binding.Host, out var host, out var pane) && host == binding.Host && pane == binding.Pane))
            throw new ArgumentException("The pane's rights are not of the pane being started.", nameof(descriptor));
        if (descriptor.Environment?.Keys.FirstOrDefault(LaunchVariables.Bootstrap.Contains) is { } reserved) throw new ArgumentException(reserved + " is not for a descriptor to set.", nameof(descriptor));
        if (descriptor.Agent is { } agent)
        {
            if (agent.Problem() is { } problem) throw new ArgumentException(problem, nameof(descriptor));
            if (agent.WorkingDirectory != descriptor.Folder || descriptor.Shell is not null) throw new ArgumentException("The agent's start is not the pane's.", nameof(descriptor));
            if (agent.StatusLinePane is { } reporting && reporting != binding.Pane) throw new ArgumentException("The agent's readings are not for the pane being started.", nameof(descriptor));
        }
        // As it will be sent, with a key like the one it will have: found too long only then, it would have used its launch up.
        if (LineOf(new(descriptor, SupervisorDesk.NewKey())) is null) throw new ArgumentException(TooLongText, nameof(descriptor));
        var (id, proof) = (Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)), Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)));
        var entry = new Entry(binding, uid, descriptor, Hash(proof), _time.GetTimestamp());
        lock (_lock) _entries.Add(id, entry);
        entry.Timer = _time.CreateTimer(_ => Expire(id), null, Lifetime, Timeout.InfiniteTimeSpan);
        return new(id, proof, binding, entry.Outcome.Task);
    }

    /// <summary>
    /// Uses a launch up and gives what it holds. The host, the generation and the user are what the connection is known to be, never what
    /// came over it.
    /// </summary>
    public LaunchRefusal Redeem(HostTarget host, string generation, uint uid, LaunchRequest request, out LaunchDescriptor? descriptor)
    {
        descriptor = null;
        // Before the lock, and always, so that the time a refusal takes says nothing.
        var proof = Hash(request.Proof);
        lock (_lock)
        {
            if (!_entries.TryGetValue(request.Launch, out var entry)) return LaunchRefusal.Unknown;
            var proven = CryptographicOperations.FixedTimeEquals(proof, entry.Proof);
            if (entry.Used) return LaunchRefusal.Used;
            if (_time.GetElapsedTime(entry.Registered) >= Lifetime) return LaunchRefusal.Expired;
            if (entry.Binding.Host != host) return LaunchRefusal.WrongHost;
            if (entry.Binding.Generation != generation) return LaunchRefusal.WrongGeneration;
            if (entry.Binding.Instance != request.Instance) return LaunchRefusal.WrongInstance;
            if (entry.Uid != uid) return LaunchRefusal.WrongUser;
            if (!proven) return LaunchRefusal.WrongProof;
            entry.Used = true;
            descriptor = entry.Descriptor;
            return LaunchRefusal.None;
        }
    }

    /// <summary>The pane was closed, or its process did not start: whatever still comes for the launch is refused.</summary>
    public void Cancel(string launch) { if (Finish(launch, new(LaunchState.Cancelled))) supervisors?.Forget(launch); }

    /// <summary>A connection ended: no launch registered for it can be redeemed over another.</summary>
    public void EndGeneration(string generation)
    {
        string[] launches;
        lock (_lock) launches = [.. _entries.Where(entry => entry.Value.Binding.Generation == generation && !entry.Value.Used).Select(entry => entry.Key)];
        foreach (var launch in launches) Finish(launch, new(LaunchState.Lost));
    }

    /// <summary>The time is up for a launch nobody has redeemed; one that was has its own limit (<see cref="StartLimit"/>).</summary>
    private void Expire(string launch)
    {
        lock (_lock) if (!_entries.TryGetValue(launch, out var entry) || entry.Used) return;
        Finish(launch, new(LaunchState.Expired));
    }

    private bool Finish(string launch, LaunchOutcome outcome)
    {
        Entry? entry;
        lock (_lock) if (!_entries.Remove(launch, out entry)) return false;
        entry.Timer?.Dispose();
        entry.Outcome.TrySetResult(outcome);
        return true;
    }

    /// <summary>
    /// Serves one <see cref="BridgeKind.Redeem"/> stream to its end: reads the request, gives the launch, and hears whether the shell runs.
    /// A connection lost in between leaves the launch <see cref="LaunchState.Lost"/>, never started again by itself.
    /// </summary>
    public async Task<LaunchRefusal> ServeAsync(Stream stream, HostTarget host, string generation, uint uid, CancellationToken cancellationToken = default)
    {
        using var reader = new TeamLineReader(stream);
        using var late = new CancellationTokenSource(StartLimit, _time);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(late.Token, cancellationToken);
        LaunchRequest request;
        try
        {
            if (await BridgeLines.ReadAsync<LaunchRequest>(reader, limit.Token).ConfigureAwait(false) is not { } asked) return LaunchRefusal.Unknown;
            request = asked;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or OperationCanceledException) { return LaunchRefusal.Unknown; }
        var refusal = Redeem(host, generation, uid, request, out var descriptor);
        string? key = null;
        if (refusal == LaunchRefusal.None)
            lock (_lock)
            {
                // The pane can have been closed since: its shell is not started then.
                if (_entries.TryGetValue(request.Launch, out var entry)) key = supervisors is null ? SupervisorDesk.NewKey() : supervisors.Expect(request.Launch, entry.Binding, uid);
                else refusal = LaunchRefusal.Unknown;
            }
        try
        {
            if (refusal != LaunchRefusal.None)
            {
                await BridgeLines.WriteAsync(stream, new LaunchAnswer(Refused: RefusedText), limit.Token).ConfigureAwait(false);
                return refusal;
            }
            if (LineOf(new(descriptor, key)) is not { } line)
            {
                // Nothing of it was sent, so nothing was started: it is over, and no supervisor will come.
                Finish(request.Launch, new(LaunchState.Failed, Message: TooLongText));
                supervisors?.Forget(request.Launch);
                await BridgeLines.WriteAsync(stream, new LaunchAnswer(Refused: RefusedText), limit.Token).ConfigureAwait(false);
                return LaunchRefusal.Unsendable;
            }
            await TeamProtocol.WriteLineAsync(stream, line, limit.Token).ConfigureAwait(false);
            var result = await BridgeLines.ReadAsync<LaunchResult>(reader, limit.Token).ConfigureAwait(false);
            Finish(request.Launch, result switch
            {
                { Shell: { } shell } => new(LaunchState.Started, shell),
                { Exit: { } exit } => new(LaunchState.Failed, Exit: exit, Message: HostText.Line(result.Message)),
                _ => new(LaunchState.Lost)
            });
            // Only a start known to have failed has no supervisor. After one that was lost the shell may be running, and its supervisor
            // comes back with the key it was given: that is kept until the pane is closed (SupervisorDesk.Forget).
            if (result is { Shell: null, Exit: not null }) supervisors?.Forget(request.Launch);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ObjectDisposedException or OperationCanceledException)
        {
            // The shell may run all the same: its supervisor, if it does, attaches over the next connection. A launch this stream was refused is
            // another's still, or nobody's yet.
            if (refusal == LaunchRefusal.None) Finish(request.Launch, new(LaunchState.Lost));
        }
        return refusal;
    }

    private const string TooLongText = "The launch is too long to be sent to its host.";

    /// <summary>The line an answer is sent as; null when it cannot be one.</summary>
    private static string? LineOf(LaunchAnswer answer)
    {
        try { return BridgeLines.LineOf(answer); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or InvalidOperationException or System.Text.Json.JsonException) { return null; }
    }

    private static byte[] Hash(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text));
}

/// <summary>One JSON message a line, for the short exchanges of a launch and its supervisor.</summary>
internal static class BridgeLines
{
    public static Task WriteAsync<T>(Stream stream, T message, CancellationToken cancellationToken) =>
        TeamProtocol.WriteLineAsync(stream, LineOf(message), cancellationToken);

    /// <summary>A message as its line, without the end.</summary>
    /// <exception cref="ArgumentException">It is longer than a line may be.</exception>
    public static string LineOf<T>(T message) => Encoding.UTF8.GetString(BridgeProtocol.Serialize(message, TeamProtocol.MaxLine - 1));

    /// <summary>The next message; null at the end.</summary>
    /// <exception cref="BridgeProtocolException">Not the message's shape.</exception>
    public static async Task<T?> ReadAsync<T>(TeamLineReader reader, CancellationToken cancellationToken) where T : class =>
        await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line ? BridgeProtocol.Deserialize<T>(Encoding.UTF8.GetBytes(line)) : null;
}
