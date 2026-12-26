using System.Security.Cryptography;
using System.Text;
using Sic.Core.Hosts;
using Sic.Core.Teams;

namespace Sic.Core.Bridges;

/// <summary>A line between SicTerm and a pane's supervisor. <paramref name="Type"/> is one of the constants; each uses the fields it needs.</summary>
public sealed record SupervisorMessage(string Type, string? Launch = null, string? Nonce = null, string? Mac = null, int? Shell = null, int? Code = null, bool? Clean = null)
{
    /// <summary>The supervisor's first line: its launch and a nonce.</summary>
    public const string Attach = "attach";
    /// <summary>SicTerm's answer: a nonce of its own, and proof that it has the key.</summary>
    public const string Challenge = "challenge";
    /// <summary>The supervisor's proof; the two are attached.</summary>
    public const string Attached = "attached";
    /// <summary>SicTerm asks for an orderly end: a hangup first, as a closed terminal gives.</summary>
    public const string Close = "close";
    /// <summary>SicTerm asks for the end now.</summary>
    public const string Kill = "kill";
    /// <summary>The supervisor's last line: the shell's exit code, and whether everything it started is gone.</summary>
    public const string Exited = "exited";

    public override string ToString() => nameof(SupervisorMessage) + " { " + Type + " }";
}

/// <summary>How a pane's shell ended. Not <paramref name="Clean"/>: something it started could not be ended.</summary>
public sealed record SupervisorExit(int Code, bool Clean);

/// <summary>
/// The proof both ends of a supervisor's connection give that they hold its key, which was handed over once, with the launch, and never
/// crosses again: each an HMAC over both nonces, so neither one can be used a second time, on another launch or for the other end. A
/// supervisor outlives the bridge it was started over, and this is how the next one's SicTerm is known to be the one that started it.
/// </summary>
public static class SupervisorChannel
{
    public static readonly TimeSpan AttachLimit = TimeSpan.FromSeconds(10);

    private static string Mac(string key, string end, string launch, string supervisor, string sicTerm) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Convert.FromHexString(key), Encoding.UTF8.GetBytes(string.Join('|', "sicterm-supervisor-1", end, launch, supervisor, sicTerm))));

    private static bool Same(string? given, string expected) => given is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(expected));

    private static string NewNonce() => TeamIds.NewToken();

    /// <summary>The supervisor's half. False when what answered does not hold the key; nothing it says is acted on then.</summary>
    public static async Task<bool> AttachAsync(Stream stream, TeamLineReader reader, string launch, string key, int shell, CancellationToken cancellationToken)
    {
        var nonce = NewNonce();
        await BridgeLines.WriteAsync(stream, new SupervisorMessage(SupervisorMessage.Attach, launch, nonce), cancellationToken).ConfigureAwait(false);
        if (await BridgeLines.ReadAsync<SupervisorMessage>(reader, cancellationToken).ConfigureAwait(false) is not { Type: SupervisorMessage.Challenge, Nonce: { } theirs } answer
            || !BridgeProtocol.IsHex(theirs, 32) || !Same(answer.Mac, Mac(key, "sicterm", launch, nonce, theirs))) return false;
        await BridgeLines.WriteAsync(stream, new SupervisorMessage(SupervisorMessage.Attached, launch, Mac: Mac(key, "supervisor", launch, nonce, theirs), Shell: shell), cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>SicTerm's half: the launch whose supervisor proved itself, and its shell; null when none did.</summary>
    internal static async Task<(string Launch, int? Shell)?> WelcomeAsync(Stream stream, TeamLineReader reader, Func<string, string?> keyOf, CancellationToken cancellationToken)
    {
        if (await BridgeLines.ReadAsync<SupervisorMessage>(reader, cancellationToken).ConfigureAwait(false) is not { Type: SupervisorMessage.Attach, Launch: { } launch, Nonce: { } theirs }
            || !BridgeProtocol.IsHex(launch, 32) || !BridgeProtocol.IsHex(theirs, 32) || keyOf(launch) is not { } key) return null;
        var nonce = NewNonce();
        await BridgeLines.WriteAsync(stream, new SupervisorMessage(SupervisorMessage.Challenge, launch, nonce, Mac(key, "sicterm", launch, theirs, nonce)), cancellationToken).ConfigureAwait(false);
        return await BridgeLines.ReadAsync<SupervisorMessage>(reader, cancellationToken).ConfigureAwait(false) is { Type: SupervisorMessage.Attached } proof
            && proof.Launch == launch && Same(proof.Mac, Mac(key, "supervisor", launch, theirs, nonce)) ? (launch, proof.Shell) : null;
    }
}

/// <summary>A pane's supervisor, as SicTerm sees it: attached over the bridge there is now, or out of reach with its shell still running.</summary>
public sealed class Supervisor
{
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly TaskCompletionSource<SupervisorExit> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Stream? _stream;

    internal Supervisor(string launch, LaunchBinding binding, uint uid, string key) => (Launch, Binding, Uid, Key) = (launch, binding, uid, key);

    public string Launch { get; }
    public LaunchBinding Binding { get; }
    internal uint Uid { get; }
    internal string Key { get; }

    /// <summary>The shell's process there, once a supervisor has attached.</summary>
    public int? Shell { get; private set; }

    public bool IsAttached { get { lock (_lock) return _stream is not null; } }

    /// <summary>Done when the supervisor has said how the shell ended.</summary>
    public Task<SupervisorExit> Exited => _exited.Task;

    /// <summary>
    /// Asks for the shell's end, orderly or at once; asking again, or for both, does no more than one asking would. False when no
    /// supervisor is attached to ask, where the end of the pane's terminal asks for the same.
    /// </summary>
    public async Task<bool> EndAsync(bool now, CancellationToken cancellationToken = default)
    {
        Stream? stream;
        lock (_lock) stream = _stream;
        if (stream is null) return _exited.Task.IsCompleted;
        await _writing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await BridgeLines.WriteAsync(stream, new SupervisorMessage(now ? SupervisorMessage.Kill : SupervisorMessage.Close), cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException) { return _exited.Task.IsCompleted; }
        finally { _writing.Release(); }
    }

    internal async Task ServeAsync(Stream stream, TeamLineReader reader, int? shell, CancellationToken cancellationToken)
    {
        Stream? before;
        lock (_lock) { (before, _stream) = (_stream, stream); Shell = shell ?? Shell; }
        // One at a time: the newest is the one over the connection there is now.
        if (before is not null) await before.DisposeAsync().ConfigureAwait(false);
        try
        {
            while (await BridgeLines.ReadAsync<SupervisorMessage>(reader, cancellationToken).ConfigureAwait(false) is { } message)
            {
                if (message is not { Type: SupervisorMessage.Exited, Code: { } code }) continue;
                _exited.TrySetResult(new(code, message.Clean ?? false));
                return;
            }
        }
        finally { lock (_lock) if (_stream == stream) _stream = null; }
    }
}

/// <summary>The supervisors SicTerm started and has not seen the end of, each by its launch, whatever bridge they are reached over.</summary>
public sealed class SupervisorDesk(TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Supervisor> _supervisors = new(StringComparer.Ordinal);

    public static string NewKey() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    /// <summary>The supervisor of <paramref name="launch"/>; null for one never redeemed, or forgotten.</summary>
    public Supervisor? Find(string launch) { lock (_lock) return _supervisors.GetValueOrDefault(launch); }

    /// <summary>The supervisor of what runs in <paramref name="pane"/> now: of the last start of it, when there have been several; null when none is known.</summary>
    public Supervisor? FindPane(HostTarget host, string instance, string pane)
    {
        lock (_lock) return _supervisors.Values.Where(supervisor => supervisor.Binding.Host == host && supervisor.Binding.Instance == instance && supervisor.Binding.Pane == pane).MaxBy(supervisor => supervisor.Binding.Attempt);
    }

    /// <summary>Makes the key of a launch being redeemed; only that launch's supervisor, over a bridge of the same host and user, can attach with it.</summary>
    internal string Expect(string launch, LaunchBinding binding, uint uid)
    {
        var supervisor = new Supervisor(launch, binding, uid, NewKey());
        lock (_lock) _supervisors[launch] = supervisor;
        return supervisor.Key;
    }

    /// <summary>The pane is gone: a supervisor of the launch that attaches after this is not known.</summary>
    public void Forget(string launch) { lock (_lock) _supervisors.Remove(launch); }

    /// <summary>
    /// Serves one <see cref="BridgeKind.Supervisor"/> stream until the shell has ended or the connection has. False when what opened it
    /// could not prove it is a supervisor of this SicTerm's on <paramref name="host"/>.
    /// </summary>
    public async Task<bool> ServeAsync(Stream stream, HostTarget host, string instance, uint uid, CancellationToken cancellationToken = default)
    {
        using var reader = new TeamLineReader(stream);
        try
        {
            Supervisor? supervisor = null;
            (string Launch, int? Shell)? attached;
            using (var late = new CancellationTokenSource(SupervisorChannel.AttachLimit, _time))
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(late.Token, cancellationToken))
            {
                attached = await SupervisorChannel.WelcomeAsync(stream, reader, launch =>
                {
                    supervisor = Find(launch);
                    return supervisor is not null && supervisor.Binding.Host == host && supervisor.Binding.Instance == instance && supervisor.Uid == uid ? supervisor.Key : null;
                }, limit.Token).ConfigureAwait(false);
            }
            if (attached is null || supervisor is null) return false;
            await supervisor.ServeAsync(stream, reader, attached.Value.Shell, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ObjectDisposedException or OperationCanceledException) { return false; }
    }
}
