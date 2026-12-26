using Sic.Core.State;

namespace Sic.Core.Teams;

/// <summary>What a conversation says of whose it is, for one that is about to be linked or started.</summary>
/// <param name="Read">Whether its first request could be read, or was found to be none yet.</param>
/// <param name="Marker">What that request carries, when it is a lead's (<see cref="TranscriptTail.FirstMarker"/>).</param>
/// <param name="At">When it was begun, by this PC's clock; null when that is not known.</param>
/// <param name="Folder">The folder it was begun in; null when that is not known.</param>
/// <param name="OfALead">Whether it holds the mark SicTerm gives a lead's pane, and no sub-agent's: it is the user's own.</param>
public sealed record Beginning(bool Read, string? Marker = null, DateTimeOffset? At = null, string? Folder = null, bool OfALead = false)
{
    /// <summary>Why it was not read, when that is known.</summary>
    public string? Unread { get; init; }
}

/// <summary>
/// The records of sub-agents whose panes were closed, or went on to a session of the user's own, while their leads stay open, by their conversations: one
/// that is opened again has its record, and with it the limits it was started with, so that it can be joined to its lead again (<see cref="TeamRejoin"/>).
/// They are not saved, and go with the lead's pane. Used on the window's thread.
/// </summary>
public sealed class ClosedSubAgents
{
    /// <summary>How far the times of a conversation and of a session begun again may be apart. Less than what new sessions of other panes keep from it (<see cref="Sessions.CreationClaims.Slack"/>).</summary>
    private static readonly TimeSpan Slack = TimeSpan.FromSeconds(2);

    private readonly List<SavedTeam> _records = [];
    /// <summary>The sessions that panes of records without a conversation were linked to by a guess, by the panes.</summary>
    private readonly Dictionary<string, string> _guesses = new(StringComparer.Ordinal);
    /// <summary>The user's instructions each sub-agent was last given (<see cref="RulesDelivery"/>), by the records' markers.</summary>
    private readonly Dictionary<string, SavedRules> _rules = new(StringComparer.Ordinal);

    /// <summary>
    /// <paramref name="pane"/> closes, or goes on to a session of the user's own: its sub-agent's record is kept while its lead's pane is open. So it is
    /// when another pane has the same conversation: which of the two it belongs to is told by its first request, once it is opened again.
    /// </summary>
    public void Closed(SavedPane pane, Func<string, RejoinPane?> paneOf, DateTimeOffset at)
    {
        // The lead may be closing with it, in one tab.
        if (pane.Team is { } team && paneOf(team.LeadPaneId) is not null) Keep(team.AgainUntil(at), pane.SessionId, pane.Rules);
    }

    /// <summary>
    /// A sub-agent's pane closed, whoever closed it. One whose conversation is not known yet is kept where its agent names its session itself: its first
    /// request tells it from others (<see cref="FindAsync"/>). So it does where two were linked to one conversation, whichever closed first.
    /// </summary>
    /// <param name="linked">The session its pane was linked to. Where the record names none that is a guess.</param>
    /// <param name="rules">What it was last given of the user's instructions.</param>
    public void Keep(SavedTeam record, string? linked = null, SavedRules? rules = null)
    {
        if (record.Problem is not null || record.Child.SessionId is null && !ChildLink.NamesItself(record.Child.Tool)) return;
        _records.RemoveAll(kept => kept.Nonce == record.Nonce);
        _records.Add(record.Ended());
        if (rules is not null) _rules[record.Nonce] = rules; else _rules.Remove(record.Nonce);
        if (record.Child.SessionId is null && linked is not null) _guesses[record.PaneId] = linked;
        else _guesses.Remove(record.PaneId);
    }

    /// <summary>The lead has read the reply to the request <paramref name="marker"/> after all (<see cref="SavedTeam.Read"/>): it is not told again once that sub-agent is opened again.</summary>
    public void Read(string marker)
    {
        for (var at = 0; at < _records.Count; at++) _records[at] = _records[at].Read(marker);
    }

    /// <summary>The lead's pane closed: its sub-agents' conversations are ordinary ones from here on.</summary>
    public void LeadClosed(string leadPaneId)
    {
        foreach (var record in _records.Where(record => record.LeadPaneId == leadPaneId)) _rules.Remove(record.Nonce);
        _records.RemoveAll(record => record.LeadPaneId == leadPaneId);
    }

    /// <summary>How many sub-agents' instructions are kept: only ever those of kept records.</summary>
    internal int RulesKept => _rules.Count;

    /// <summary>
    /// Why <paramref name="pane"/> is not to be linked by hand to the conversation it names here; null when it may be. Another sub-agent has that
    /// conversation, its pane open or closed, or it begins with a request to another, which may not be verified yet.
    /// </summary>
    /// <param name="open">The other open panes that have a sub-agent's record.</param>
    public string? LinkRefusal(SavedPane pane, string tool, Func<string, RejoinPane?> paneOf, Beginning begins, IEnumerable<SavedPane> open)
    {
        var its = SavedConversation.Of(pane, tool, pane.SessionId);
        var held = open.Any(other => other.Team is { Problem: null } team && team.Nonce != pane.Team?.Nonce
                && (team.Child.Is(its) || !ChildLink.IsGuess(other) && SavedConversation.Of(other, team.Child.Tool, other.SessionId).Is(its)))
            || _records.Exists(kept => kept.Child.Is(its) && kept.Nonce != pane.Team?.Nonce && MayBeLed(kept, paneOf));
        if (held || begins.Marker is { } marker && marker != pane.Team?.Nonce) return "The session was not linked: it is another sub-agent's.";
        return pane.Team is not null && !begins.Read ? "The session was not linked: " + (begins.Unread ?? "its first request could not be read, so whether it is another sub-agent's is not known") + "." : null;
    }

    /// <summary>
    /// Before a pane is started with a conversation: whether that is, or may be, a sub-agent's. Its first request tells, whatever conversation a record
    /// names, as a link by hand may have made it: the record whose marker it carries is the one <see cref="Reopened"/> gives, and no other goes with it. A session that began again has no such request: any other
    /// conversation begun in its folder while it ran may be it, whichever its pane was linked to by a guess or by hand, which nothing proves.
    /// </summary>
    /// <param name="pane">As it is to be started; with its record, for a sub-agent's.</param>
    /// <param name="begins">Reads how the conversation begins; asked only when there is a sub-agent whose it may be.</param>
    /// <param name="open">The other open panes that have a sub-agent's record.</param>
    /// <exception cref="TeamRefusal">It is another sub-agent's, or that cannot be told, so neither can its limits. Nothing may be started.</exception>
    public async Task FindAsync(SavedPane pane, string tool, Func<string, RejoinPane?> paneOf, Func<Task<Beginning>> begins, Func<IEnumerable<SavedPane>> open)
    {
        if (SavedConversation.Of(pane, tool, pane.SessionId) is not { SessionId: { } session } its) return;
        var marked = ChildLink.NamesItself(tool);
        bool MayBeIts(SavedTeam? team) => team is { Problem: null } && team.Nonce != pane.Team?.Nonce && (marked ? team.Child with { SessionId = session } : team.Child).Is(its) && MayBeLed(team, paneOf);
        List<SavedTeam> Kept() => _records.FindAll(MayBeIts);
        List<SavedPane> Live() => marked ? [.. open().Where(other => MayBeIts(other.Team))] : [];
        if (Kept().Count == 0 && Live().Count == 0 && !(marked && pane.Team is not null)) return;
        var said = marked ? await begins() : new(Read: true);
        // As things stand after that look: panes close meanwhile, a lead's among them.
        var (kept, live) = (Kept(), Live());
        // With no other sub-agent it may be, the resume itself says what is wrong with it.
        if (!said.Read) { if ((kept.FirstOrDefault() ?? live.FirstOrDefault()?.Team) is { } unsure) throw Unknown(unsure, said.Unread ?? "its agent's history could not be read"); return; }
        if (said.Marker is { } marker)
        {
            if (marker == pane.Team?.Nonce) return;
            if (pane.Team is not null || live.Exists(other => other.Team!.Nonce == marker)) throw Anothers(pane);
            if (kept.Find(record => record.Nonce == marker) is { } own)
            {
                _records.Remove(own);
                // One that was linked to it stands for its own conversation still, which is not known now.
                for (var at = 0; at < _records.Count; at++) if (_records[at].Child.Is(its)) _records[at] = _records[at] with { Child = its with { SessionId = null } };
                _records.Add(own with { Child = its });
                return;
            }
        }
        var named = kept.FindAll(record => record.Child.Is(its));
        if (named.Count > 0 && pane.Team is not null) throw Anothers(pane);
        if (named.Count > 0 && said.Marker is not null) throw Unknown(named[0], "it was linked to it, and it begins with a request to another");
        if (named.Count > 1) throw Unknown(named[0], "more than one was linked to it");
        if (said.Marker is not null) return;
        foreach (var record in kept)
        {
            if (string.Equals(_guesses.GetValueOrDefault(record.PaneId), session, StringComparison.OrdinalIgnoreCase))
                throw Unknown(record, "it does not begin with its first request, and its pane was linked to it by the folder and the time alone");
            if (!record.Child.Is(its) && Fits(record, said)) throw Unknown(record, BeganThen);
        }
        if (live.Find(other => !other.Team!.Child.Is(its) && Fits(other.Team, said)) is { Team: { } running }) throw Unknown(running, BeganThen);
    }

    private const string BeganThen = "its session began again, which conversation that is is not certain, and this one was begun in its folder meanwhile";

    /// <summary>Whether a conversation may be the one of a session that began again: in its folder, while it ran. What is not known of it may be so.</summary>
    private static bool Fits(SavedTeam record, Beginning said) => record.Again is { } again && !said.OfALead
        && (said.At is not { } at || at >= again.From - Slack && (again.Until is not { } until || at <= until + Slack))
        && (said.Folder is not { } folder || SavedTeam.SameFolder(record.Child.Host, folder, record.WorkingDirectory) || SavedTeam.SameFolder(record.Child.Host, folder, record.ResolvedDirectory));

    private static TeamRefusal Unknown(SavedTeam record, string why) => new(TeamRefusal.Unavailable,
        "This conversation may be that of a sub-agent" + (record.Role.Length > 0 ? " (" + record.Role + ")" : "") + ", which cannot be told: " + why + ". Nothing was started.");

    private static TeamRefusal Anothers(SavedPane pane) => new(TeamRefusal.Unavailable, pane.Team is null
        ? "This conversation is that of a sub-agent whose pane is open. Nothing was started." : TeamResume.NameOf(pane) + " was not resumed: its conversation is that of another sub-agent.");

    /// <summary>
    /// <paramref name="pane"/>, about to be started, as the sub-agent's whose conversation it has: with its record, which is not kept here any more, and
    /// in its folder. Null for an ordinary pane, which one is too while the lead is in another conversation than the sub-agent's record names.
    /// </summary>
    /// <param name="tool">What the pane's agent starts.</param>
    /// <param name="paneOf">An open pane by its id, as it is now; null when there is none.</param>
    public SavedPane? Reopened(SavedPane pane, string tool, Func<string, RejoinPane?> paneOf)
    {
        if (pane.Team is not null) return null;
        var its = SavedConversation.Of(pane, tool, pane.SessionId);
        if (_records.Find(kept => kept.Child.Is(its) && MayBeLed(kept, paneOf)) is not { } record) return null;
        _records.Remove(record);
        _rules.Remove(record.Nonce, out var rules);
        // Its lead's tasks go on naming the pane it had until it is joined in this one.
        var former = record.FormerPaneId ?? record.PaneId;
        return pane with { WorkingDirectory = record.WorkingDirectory, Team = record with { PaneId = pane.Id, FormerPaneId = former == pane.Id ? null : former }, Rules = rules };
    }

    /// <summary>Whether its lead is open and not known to be in another conversation. One that is not known, then or now, is not: the limits are kept, and the join says why it is none.</summary>
    private static bool MayBeLed(SavedTeam record, Func<string, RejoinPane?> paneOf) =>
        paneOf(record.LeadPaneId) is { } lead && !(record.Lead.SessionId is not null && lead.Now is { SessionId: not null } now && !now.Is(record.Lead));
}
