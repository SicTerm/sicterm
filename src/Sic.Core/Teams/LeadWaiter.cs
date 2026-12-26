using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sic.Core.Limits;

namespace Sic.Core.Teams;

/// <summary>What of a Claude Code lead's conversation ran SicTerm's hook.</summary>
public enum LeadHook
{
    /// <summary>A prompt went in (UserPromptSubmit): a turn began, the one a wake starts too.</summary>
    Prompt,
    /// <summary>Claude finished a reply (Stop). The user's own Stop hooks may still have the turn go on.</summary>
    Stop,
    /// <summary>A conversation was taken up again (SessionStart, resume).</summary>
    Resume,
    /// <summary>The pane went on to another conversation (SessionStart, clear or fork).</summary>
    Moved
}

/// <summary>What one hook passes on to SicTerm. Nothing of the prompt or a reply.</summary>
/// <param name="At">When it ran, by the counter all programs of the PC share (<see cref="Stopwatch.GetTimestamp"/>), which no change of the clock moves.</param>
/// <param name="Process">The Claude Code that ran it: a copy that <c>/fork</c> put in the background has the pane's variables too, and is another process.</param>
public sealed record LeadReport(LeadHook Hook, string Session, string? Transcript, long At, int? Process)
{
    /// <summary>A hook's input as a report; null for any other input, and for a hook of a subagent inside the lead.</summary>
    public static JsonObject? Of(string input, long at, int? process)
    {
        try
        {
            if (JsonNode.Parse(input) is not JsonObject root || root["agent_id"] is not null || QuotaSignals.SessionId(Word(root, "session_id")) is not { } session
                || HookOf(Word(root, "hook_event_name"), Word(root, "source")) is not { } hook) return null;
            return new JsonObject { ["hook"] = hook.ToString(), ["session_id"] = session, ["transcript_path"] = Word(root, "transcript_path"), ["at"] = at, ["process"] = process };
        }
        catch (JsonException) { return null; }
    }

    /// <summary>A report as SicTerm reads it; null for one it does not know.</summary>
    public static LeadReport? Read(JsonObject report) =>
        Enum.TryParse<LeadHook>(Word(report, "hook"), out var hook) && Enum.IsDefined(hook) && QuotaSignals.SessionId(Word(report, "session_id")) is { } session
            && report["at"] is JsonValue time && time.TryGetValue<long>(out var at)
            ? new(hook, session, Word(report, "transcript_path"), at, report["process"] is JsonValue id && id.TryGetValue<int>(out var process) ? process : null) : null;

    private static LeadHook? HookOf(string? name, string? source) => name switch
    {
        "UserPromptSubmit" => LeadHook.Prompt,
        "Stop" => LeadHook.Stop,
        "SessionStart" => source == "resume" ? LeadHook.Resume : LeadHook.Moved,
        _ => null
    };

    private static string? Word(JsonObject node, string name) => node[name] is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
}

/// <summary>One hook of a Claude Code lead's, held by SicTerm until there is a wake for it or, with null, none will come of it.</summary>
public sealed class LeadWaiter(LeadReport report)
{
    private readonly TaskCompletionSource<WakeMessage?> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public LeadReport Report { get; } = report;
    /// <summary>A wake ends the hook with 2; null ends it with 0, unseen.</summary>
    public Task<WakeMessage?> Answer => _answer.Task;
    public bool Released => _answer.Task is { IsCompletedSuccessfully: true, Result: not null };

    internal bool Set(WakeMessage? wake) => _answer.TrySetResult(wake);

    /// <summary>
    /// The hook's connection is gone. From any thread, and at once: this and a wake compete for the one answer, so a wake is either on its way to a hook that was there, or
    /// was not sent and leaves its results and its charge free.
    /// </summary>
    public void Leave() => _answer.TrySetCanceled();
}

/// <summary>
/// A Claude Code lead's carrier: its own hooks (<see cref="TeamLaunch.ClaudeLeadSettings"/>), one of which waits beside the conversation and starts a turn as it
/// is let go. Each prompt and each reply's end starts one, and Claude Code ends none of them: only the newest of the pane's own conversation counts, and
/// SicTerm ends the one before it. Whether the turn is over is told by the transcript, read anew for each wake, and by nothing kept from before.
/// Not thread-safe: the window's thread alone uses it.
/// </summary>
/// <param name="pane">The conversation the pane was started with, if any.</param>
/// <param name="rest">Reads how the conversation of a hook stands (<see cref="TranscriptTail.ClaudeRest"/>), off the window's thread.</param>
/// <param name="user">Reads what the user last did in it (<see cref="ClaudeUserLog"/>), the same way.</param>
public sealed class LeadWaiters(string? pane, Func<LeadReport, LeadRest> rest, Func<long>? clock = null, Func<LeadReport, LeadUser>? user = null) : IWakeCarrier
{
    /// <summary>What the hook puts before a wake's message.</summary>
    public const string NoError = "Not an error: ";

    /// <summary>How long after a wake its turn must have begun. A dialog open in the lead holds it back for longer, which cannot be told from a wake lost.</summary>
    public static readonly TimeSpan TakenWithin = TimeSpan.FromSeconds(15);

    /// <summary>How long after a hook ran the transcript is taken to show it: a turn's first record, or that another Stop hook has the turn go on.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(2);

    private readonly Func<long> _clock = clock ?? Stopwatch.GetTimestamp;
    private long _newest;
    private int? _process;
    private string? _session, _pane = pane;
    private Action<WakeState>? _became;
    /// <summary>The hook whose turn was last found to be over.</summary>
    private LeadWaiter? _over;

    /// <summary>The hook that waits, or that was let go with a wake no turn has shown to be taken; null for none.</summary>
    public LeadWaiter? Current { get; private set; }

    /// <summary>The conversation of the newest hook, which its process ran: none before the first. A compaction keeps the id, and a copy in the background is another process.</summary>
    public string? Conversation => _session;

    /// <summary>When that hook ran, if it was one of a turn: a short turn may be over before its first hook reaches SicTerm.</summary>
    public DateTimeOffset? TurnToldAt { get; private set; }

    /// <summary>The first hook names it, and from then on one is named.</summary>
    public bool TellsConversation => _session is not null;

    public LeadUser User { get; private set; }

    /// <summary>
    /// A hook reached SicTerm. Nothing changes for one that is not of the pane's own conversation: of another process than the first of this launch, older
    /// than the newest or ahead of now, or a reply's end in a conversation the pane has left. Otherwise it takes the place of the one before, and a turn that
    /// begins after a wake shows that it was taken. The one that waits now, or null when this one is to end at once.
    /// </summary>
    /// <param name="waits">Whether a wake may come of it at all.</param>
    public LeadWaiter? Arrive(LeadReport report, bool waits = true)
    {
        if (report.Process is not { } process || (_process ?? process) != process || report.At <= _newest || report.At > _clock()) return null;
        var stays = Same(_session, report.Session);
        if (!stays && _session is not null && report.Hook == LeadHook.Stop) return null;
        (_newest, _process, _session) = (report.At, process, report.Session);
        TurnToldAt = report.Hook is LeadHook.Prompt or LeadHook.Stop ? DateTimeOffset.UtcNow - Stopwatch.GetElapsedTime(report.At, _clock()) : null;
        if (!stays) User = default;
        if (stays && report.Hook is LeadHook.Prompt or LeadHook.Stop && Current is { Released: true }) _became?.Invoke(WakeState.Taken);
        End();
        return Current = waits && report.Hook != LeadHook.Moved ? new(report) : null;
    }

    private static bool Same(string? one, string? other) => string.Equals(one, other, StringComparison.OrdinalIgnoreCase);

    /// <summary>The pane is known to be in <paramref name="session"/> now: a hook of the conversation it was in before is ended. A hook may have told of the change already.</summary>
    public void InSession(string? session)
    {
        var before = _pane;
        _pane = session;
        if (session is null || before is null || Same(before, session) || !Same(_session, before)) return;
        (_session, User, TurnToldAt) = (session, default, null);
        End();
    }

    /// <summary>Ends the hook that waits, unseen: the lead closes or has exited.</summary>
    public void End()
    {
        Current?.Set(null);
        Current = null;
    }

    /// <summary>The hook's connection ended: by its timeout, or its process did. True when it was the one that waited.</summary>
    public bool Gone(LeadWaiter waiter)
    {
        if (Current != waiter || waiter.Released) return false;
        Current = null;
        return true;
    }

    public async Task<WakeHold?> HoldsAsync(CancellationToken launch)
    {
        if (Current is not { Answer.IsCanceled: false } waiter) return new(WakeReason.NoHook);
        if (user is not null)
        {
            // In the turn it began too, which may ask before anything else is known of it.
            var did = await Task.Run(() => user(waiter.Report), launch);
            if (Current != waiter) return new(WakeReason.Working);
            User = did;
        }
        // Its one wake is spent. A turn brings the next hook.
        if (waiter.Released) return new(WakeReason.NotTaken);
        if (Stopwatch.GetElapsedTime(waiter.Report.At, _clock()) < Settle) return new(WakeReason.Working);
        var found = await Task.Run(() => rest(waiter.Report), launch);
        // What was read is of before the hook that came meanwhile.
        if (Current != waiter) return new(WakeReason.Working);
        _over = found is LeadRest.Ended or LeadRest.Stopped || waiter.Report.Hook == LeadHook.Resume ? waiter : null;
        return found switch
        {
            LeadRest.Ended => null,
            // Esc leaves the hook waiting, and Claude Code takes its wake.
            LeadRest.Stopped => new(WakeReason.Stopped, Caution: true),
            LeadRest.Error => new(WakeReason.LeadError),
            LeadRest.Quota => new(WakeReason.LeadQuota),
            LeadRest.Unknown => new(WakeReason.TranscriptUnknown),
            // No turn of before goes on in a conversation just taken up again.
            _ => waiter.Report.Hook == LeadHook.Resume ? new(WakeReason.Stopped, Caution: true) : new(WakeReason.Working)
        };
    }

    public Task<string?> WakeAsync(WakeMessage wake, Func<bool> still, Action<WakeState> became)
    {
        if (Current is not { Released: false } waiter || waiter != _over || !still() || !waiter.Set(wake)) return Task.FromResult<string?>(WakeReason.EvidenceChanged);
        _became = became;
        _ = Task.Delay(TakenWithin).ContinueWith(_ => became(WakeState.NotTaken), TaskScheduler.Default);
        return Task.FromResult<string?>(null);
    }
}
