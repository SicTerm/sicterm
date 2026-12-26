namespace Sic.Core.Teams;

/// <summary>
/// One call of a lead's tools, and the one answer to whose call it is (<see cref="Caller"/>) and whose the sub-agent it is on (<see cref="IsElsewhere"/>), for every tool. A pane goes
/// from one conversation to another, and may do so while a call is under way, or while one of the conversation before still runs in it. Made as the call arrives, before anything is
/// awaited. With either side not known nothing is refused: no lead is kept from its own sub-agents for want of knowledge.
/// </summary>
/// <param name="known">The conversation the pane was in by what was known as the call arrived. For an agent whose records are only looked at now and then, that may be the one before.</param>
/// <param name="named">The one the agent itself says the call is of, where it does (<see cref="CodexCall"/>).</param>
public sealed class LeadCall(string lead, string? known, string? named = null)
{
    private readonly CancellationTokenSource _left = new();
    private string? _settled;

    public string Lead { get; } = lead;
    public string? Named { get; } = named;

    /// <summary>Of a named call: it is of the newest turn the user began, and the pane left no conversation since, so it was in that one as the call arrived (<see cref="CodexCall.IsWherePaneIs"/>).</summary>
    public bool ByUser { get; init; }

    /// <summary>The pane's input count as the call arrived.</summary>
    public long Input { get; init; }

    /// <summary>The end of a wait whose lead went on.</summary>
    public static TeamRefusal Refusal => new(TeamRefusal.OtherConversation, "This pane went on to another conversation during the wait, which ended with that. Results stay with the conversation that started the sub-agent.");

    /// <summary>
    /// The looks at the lead are over, and nothing was chosen yet: settles which conversation called, where the agent did not name it. A pane that cannot have moved since the call
    /// arrived is where it was then, so what they found is where the call came from, and what was known before was only old. In one that may have moved, what was known holds, and only
    /// where nothing was is what they found taken.
    /// </summary>
    /// <param name="now">Where they found the pane; null when that is not known.</param>
    /// <param name="mayHaveMoved">Whether the pane may have gone on to another conversation since the call arrived.</param>
    public void Settle(string? now, bool mayHaveMoved)
    {
        _settled = (mayHaveMoved ? known : null) ?? now;
        See(now);
    }

    /// <summary>Whose call this is, with the pane in <paramref name="now"/>: the conversation its agent named, else the one settled, else that of the pane; null when none is known.</summary>
    public string? Caller(string? now) => Named ?? _settled ?? now;

    /// <summary>
    /// Whether a sub-agent started in <paramref name="startedIn"/> is known to be of another conversation than the caller's, with the pane in <paramref name="now"/>. A call without a
    /// name is over once the pane has gone on, so what it is on must be of the pane's conversation too; one that is named runs on in its own, out of view.
    /// </summary>
    public bool IsElsewhere(string? startedIn, string? now) => TeamWake.IsElsewhere(startedIn, Caller(now)) || Named is null && TeamWake.IsElsewhere(startedIn, now);

    /// <summary>Whether the pane is known to be in another conversation than the caller's: what SicTerm has of the pane's own, its tasks and its approvals, is not the caller's.</summary>
    public bool LeftBehind(string? now) => TeamWake.IsElsewhere(Caller(now), now);

    /// <summary>
    /// What an approval may rest on: <paramref name="confirmed"/>, the conversation the pane was confirmed in, as long as it is not known to be another than the caller's; null otherwise, as
    /// for one that was not confirmed. The two are found in different ways: Codex's newest session in the folder is not the pane's any more once an older one was picked up again.
    /// </summary>
    public string? Confirmed(string? confirmed, string? now) => TeamWake.IsElsewhere(confirmed, Caller(now)) ? null : confirmed;

    /// <summary>Cancelled once the pane was seen to have left the conversation of a call without a name. It stays so: whoever called is not there any more.</summary>
    public CancellationToken Left => _left.Token;

    /// <summary>The pane is in <paramref name="now"/>; null while that is not known.</summary>
    public void See(string? now) { if (Named is null && LeftBehind(now)) _left.Cancel(); }

    /// <exception cref="TeamRefusal">The pane went on to another conversation.</exception>
    public void ThrowIfLeft() { if (_left.IsCancellationRequested) throw Refusal; }
}
