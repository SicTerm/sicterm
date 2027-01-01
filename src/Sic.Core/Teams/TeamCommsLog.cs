using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Sic.Core.Teams;

/// <summary>What one line of Team Comms says happened.</summary>
public enum CommsKind
{
    /// <summary>The lead started a sub-agent on a task (lead → sub-agent).</summary>
    Task,
    /// <summary>The lead sent a sub-agent a follow-up (lead → sub-agent).</summary>
    Message,
    /// <summary>A sub-agent's turn ended with its reply (sub-agent → lead).</summary>
    Reply,
    /// <summary>A sub-agent waits on a prompt only the user answers.</summary>
    Blocked,
    /// <summary>The user took a sub-agent over.</summary>
    TakenOver,
    /// <summary>The user handed a sub-agent back to its lead.</summary>
    HandedBack,
    /// <summary>The lead closed a sub-agent.</summary>
    Closed,
    /// <summary>A sub-agent's process ended.</summary>
    Exited,
    /// <summary>A sub-agent's turn stopped at its usage limit.</summary>
    Quota,
    /// <summary>The lead requested messages while the user controlled the sub-agent.</summary>
    Read,
    /// <summary>A sub-agent's turn ended with no reply: it failed on an error, or its lead or the user ended it (<see cref="ChildTurns.End"/>).</summary>
    TurnEnded,
    /// <summary>
    /// About the lead itself (its pane is the line's <see cref="CommsEntry.ChildId"/>): its agent did not load SicTerm's tools, or
    /// loaded them after that was said (<see cref="TeamToolsCheck"/>; which one is the line's <see cref="CommsEntry.Detail"/>).
    /// </summary>
    Tools,
    /// <summary>
    /// About the lead itself: SicTerm woke it (<see cref="TeamWake"/>), it did not take the wake, or results wait that it has not
    /// collected; which one is the line's <see cref="CommsEntry.Detail"/> (<see cref="WakeDetail"/>).
    /// </summary>
    Wake,
    /// <summary>A sub-agent's worktree stays after its pane or its lead's is gone; where it is is the line's <see cref="CommsEntry.Detail"/>.</summary>
    Worktree,
    /// <summary>A sub-agent was joined to its lead again after SicTerm was closed (<see cref="TeamRejoin"/>).</summary>
    Joined,
    /// <summary>It was not joined, or is no longer.</summary>
    NotJoined
}

/// <summary>The <see cref="CommsEntry.Detail"/> of a <see cref="CommsKind.Wake"/> line.</summary>
public static class WakeDetail
{
    public const string Sent = "sent", Held = "held", NotTaken = "not_taken";
}

/// <summary>
/// One line of Team Comms. <paramref name="Via"/> says how it travelled (a task file, a typed line, a Stop hook, the transcript),
/// for the drawer's protocol details; <paramref name="Model"/> is a task's model when the lead asked for one; <paramref name="Detail"/> is a task's effort, a blocked prompt's kind, the pool a stop at the usage limit names, a kept worktree's path,
/// or whether a <see cref="CommsKind.Tools"/> line says the tools are missing or connected.
/// </summary>
public sealed record CommsEntry(long Id, DateTimeOffset At, CommsKind Kind, string ChildId, string Role, string Text,
    string? Profile = null, string? Turn = null, string? Via = null, string? Model = null, string? Detail = null)
{
    /// <summary>For a reply, what it was as it came; null when that was not noted.</summary>
    public ReplyOrigin? Origin { get; init; }

    /// <summary>For a task, the lead's short summary of it; null when none was given.</summary>
    public string? Summary { get; init; }

    /// <summary>For an upgrade prompt, which one of its turn's it is (<see cref="TurnRecord.Upgrade"/>): a line of the same one is added again after a takeover and a hand-back.</summary>
    public long? Upgrade { get; init; }

    /// <summary>The conversations it was said in, where whoever added it knows better than the panes tell as it comes; null for any other.</summary>
    public CommsSaidIn? SaidIn { get; init; }

    /// <summary>What a message's card says of it until it is opened, worked out once as the line was added; null for a note.</summary>
    public CommsSummary? Brief { get; init; }

    /// <summary>Whether the line holds only the start of its message (<see cref="TeamCommsLog.MaxText"/>).</summary>
    public bool IsCut => Text.Length > TeamCommsLog.MaxText;

    /// <summary>Whether it is a message between agents (a task, a follow-up, a reply), not a note about a sub-agent.</summary>
    public bool IsMessage => Kind is CommsKind.Task or CommsKind.Message or CommsKind.Reply;

    public string TaskCaption => Kind != CommsKind.Task ? "" : " · task" + (Model is { } model ? " · model " + model : "") + (Detail is null ? "" : " · effort " + Detail);
}

/// <summary>
/// The conversations a line of Team Comms was said in, as the catalog names them. A call of a lead's may run on after its pane went to another conversation, and what is said of a sub-agent may come once its pane is
/// closed: the panes tell neither by then. Null for one that is as the panes tell.
/// </summary>
public sealed record CommsSaidIn(string? Lead = null, string? Child = null);

/// <summary>
/// Which reply a line of Team Comms shows, noted as the line was added: turns are counted anew for a sub-agent begun again in the same pane, and its pane may be in
/// another conversation by the time the line is used.
/// </summary>
/// <param name="Digest">Of the whole reply, of which the line may hold only the start.</param>
/// <param name="Conversation">The conversation the reply was written in, as the catalog names it; null when that was not known for certain.</param>
public sealed record ReplyOrigin(string Digest, string? Conversation)
{
    public static ReplyOrigin Of(string reply, string? conversation) => new(DigestOf(reply), conversation);

    /// <summary>Whether <paramref name="reply"/> is that very reply, to the last character.</summary>
    public bool Is(string reply) => DigestOf(reply) == Digest;

    private static string DigestOf(string reply) => Convert.ToHexStringLower(SHA256.HashData(MemoryMarshal.AsBytes(reply.AsSpan())));
}

/// <summary>
/// What a lead and its sub-agents said to each other, and what happened to them, as Team Comms shows it: kept for each lead, the
/// newest <see cref="MaxEntries"/> only, and gone when the last pane of its team goes. <see cref="TeamCommsJournal"/> has them on disk,
/// for the next launch (<see cref="Restore"/>). The transcripts in Sessions stay the record.
/// The host adds what it does itself (a spawn, a send, a close); <see cref="Observe"/> reads the rest from a sub-agent's turns as
/// they change, whatever told them (a Stop hook, a transcript, the user's keys), so nothing depends on an agent reporting back.
/// </summary>
public sealed class TeamCommsLog(Func<DateTimeOffset>? clock = null)
{
    /// <summary>The most lines kept for one lead; older ones go first.</summary>
    public const int MaxEntries = 300;

    /// <summary>The longest text kept for one line, in characters; the rest is cut with an ellipsis.</summary>
    public const int MaxText = 8000;

    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly object _gate = new();
    private readonly Dictionary<string, List<CommsEntry>> _byLead = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Seen> _seen = new(StringComparer.Ordinal);
    private long _next;

    /// <summary>What <see cref="Observe"/> last saw of a sub-agent.</summary>
    private sealed class Seen
    {
        public Dictionary<string, TurnStatus> Turns { get; } = new(StringComparer.Ordinal);
        /// <summary>The turns whose prompt for an upgrade, shown now, was told.</summary>
        public HashSet<string> Upgrades { get; } = new(StringComparer.Ordinal);
        public ChildControl Control { get; set; } = ChildControl.Lead;
        public bool Exited { get; set; }
    }

    /// <summary>Tells the conversation a sub-agent is in, by its pane, as the catalog names it: null when it is not known for certain. Asked as a reply comes (<see cref="ReplyOrigin.Conversation"/>).</summary>
    public Func<string, string?>? ConversationOf { get; set; }

    /// <summary>Raised after a line is added, with the lead it belongs to, outside the lock.</summary>
    public event Action<string, CommsEntry>? Added;

    /// <summary>Raised before <see cref="Added"/> with the same line and all of its message, of which the line may hold only the start: what is kept on disk is made of that (<see cref="TeamCommsJournal"/>). Outside the lock.</summary>
    public event Action<string, CommsEntry, string>? Recorded;

    /// <summary>Raised with the lines that are gone, the oldest past <see cref="MaxEntries"/>, one whose place another took or a lead's whole, outside the lock.</summary>
    public event Action<IReadOnlyList<long>>? Dropped;

    /// <summary>Adds a line to <paramref name="leadId"/>'s comms and returns it. A notice that a sub-agent was joined, or was not, takes the place of the one before it (<see cref="TakePlace"/>).</summary>
    public CommsEntry Add(string leadId, CommsKind kind, string childId, string role, string text, string? profile = null, string? turn = null,
        string? via = null, string? model = null, string? detail = null, ReplyOrigin? origin = null, string? summary = null, long? upgrade = null, CommsSaidIn? saidIn = null)
    {
        // Of the whole text: what a reply leaves open stands at its end, which a long one's line may not hold.
        var entry = new CommsEntry(0, _clock(), kind, childId, role, Bounded(text), profile, turn, via, model, detail) { Origin = origin, Summary = summary, Upgrade = upgrade, SaidIn = saidIn, Brief = CommsSummary.Of(kind, text, summary) };
        long[] dropped = [];
        lock (_gate)
        {
            entry = entry with { Id = ++_next };
            if (!_byLead.TryGetValue(leadId, out var entries)) _byLead[leadId] = entries = [];
            if (TakePlace(entries, entry) is { } before) dropped = [before.Id];
            entries.Add(entry);
            if (entries.Count > MaxEntries)
            {
                dropped = [.. dropped, .. entries.Take(entries.Count - MaxEntries).Select(old => old.Id)];
                entries.RemoveRange(0, entries.Count - MaxEntries);
            }
        }
        if (dropped.Length > 0) Dropped?.Invoke(dropped);
        Recorded?.Invoke(leadId, entry, text ?? "");
        Added?.Invoke(leadId, entry);
        return entry;
    }

    /// <summary>
    /// Puts back the lines <paramref name="leadId"/> had when SicTerm was closed, oldest first, under ids of this run. They are no news: neither <see cref="Added"/> nor <see cref="Recorded"/> is raised.
    /// It is for the launch, before anything is added: a lead that has lines keeps those. A prompt among them is over, so it names no turn that could be taken for one that waits now. Of the notices
    /// that a sub-agent was joined, or was not, which each launch adds one to, only the last stays where nothing else came between.
    /// </summary>
    public void Restore(string leadId, IEnumerable<CommsEntry> entries)
    {
        var lines = new List<CommsEntry>();
        foreach (var entry in entries)
        {
            TakePlace(lines, entry);
            lines.Add(entry.Kind == CommsKind.Blocked ? entry with { Turn = "" } : entry);
        }
        lock (_gate)
        {
            if (_byLead.ContainsKey(leadId)) return;
            var kept = lines.TakeLast(MaxEntries).Select(entry => entry with { Id = ++_next }).ToList();
            if (kept.Count > 0) _byLead[leadId] = kept;
        }
    }

    /// <summary>
    /// Makes room for <paramref name="next"/>, a notice that a sub-agent was joined or was not: the last line about that sub-agent goes when it is a notice of the same kind. Each launch adds one, and they would
    /// take the place of what was said.
    /// </summary>
    /// <returns>The line that went.</returns>
    private static CommsEntry? TakePlace(List<CommsEntry> lines, CommsEntry next)
    {
        if (next.Kind is not (CommsKind.Joined or CommsKind.NotJoined)) return null;
        var at = lines.FindLastIndex(line => line.ChildId == next.ChildId);
        if (at < 0 || lines[at].Kind != next.Kind) return null;
        var before = lines[at];
        lines.RemoveAt(at);
        return before;
    }

    /// <summary>The lines of <paramref name="leadId"/>'s comms, oldest first.</summary>
    public IReadOnlyList<CommsEntry> Of(string leadId)
    {
        lock (_gate) return _byLead.TryGetValue(leadId, out var entries) ? entries.ToArray() : [];
    }

    /// <summary>Whether <paramref name="leadId"/> has any lines.</summary>
    public bool Has(string leadId)
    {
        lock (_gate) return _byLead.TryGetValue(leadId, out var entries) && entries.Count > 0;
    }

    /// <summary>Whether a line is still kept.</summary>
    public bool Holds(long id)
    {
        lock (_gate) return _byLead.Values.Any(entries => entries.Exists(entry => entry.Id == id));
    }

    /// <summary>The lead whose line <paramref name="id"/> is; null once it is not kept.</summary>
    public string? LeadOf(long id)
    {
        lock (_gate) return _byLead.FirstOrDefault(lead => lead.Value.Exists(entry => entry.Id == id)).Key;
    }

    /// <summary>Drops a lead's lines, and what was seen of its sub-agents, as its pane goes.</summary>
    public void Forget(string leadId, IEnumerable<string>? childIds = null)
    {
        long[] dropped = [];
        lock (_gate)
        {
            if (_byLead.Remove(leadId, out var entries)) dropped = [.. entries.Select(entry => entry.Id)];
            foreach (var child in childIds ?? []) _seen.Remove(child);
        }
        if (dropped.Length > 0) Dropped?.Invoke(dropped);
    }

    /// <summary>
    /// Compares a sub-agent's turns and control with what was last seen of them and adds a line for each change: a turn ended
    /// with a reply, a prompt the user must answer, a takeover or a hand back, the process's end. The first look at a sub-agent
    /// sees the turn the host has just begun; it adds no line for that.
    /// </summary>
    public IReadOnlyList<CommsEntry> Observe(string leadId, string childId, string role, ChildTurns turns)
    {
        var records = turns.Turns;
        var control = turns.Control;
        var pending = new List<(CommsKind Kind, string Text, string? Turn, string? Via, string? Model, string? Detail, long? Upgrade)>();
        lock (_gate)
        {
            if (!_seen.TryGetValue(childId, out var seen)) _seen[childId] = seen = new Seen();
            foreach (var turn in records)
            {
                var before = seen.Turns.GetValueOrDefault(turn.Id, TurnStatus.Working);
                seen.Turns[turn.Id] = turn.Status;
                // A prompt for an upgrade is news of its own, told once, also where another prompt was shown before it.
                var asks = false;
                if (turn is { Status: TurnStatus.Blocked, BlockedKind: WaitAnswer.QuotaUpgrade }) asks = seen.Upgrades.Add(turn.Id);
                else seen.Upgrades.Remove(turn.Id);
                if (turn.Status == before && !asks) continue;
                switch (turn.Status)
                {
                    case TurnStatus.Done:
                        pending.Add((CommsKind.Reply, turn.Reply ?? "", turn.Id, (turn.EndedBy switch { "stop_hook" => "Stop hook", "status_and_transcript" => "transcript", var other => other })
                            + (turn.Self ? " · begun by the sub-agent" : "") + (turn.Takeover is { } takeover ? " · " + takeover : ""), turns.Model, null, null));
                        break;
                    case TurnStatus.Blocked:
                        pending.Add((CommsKind.Blocked, role + " waits on " + PromptWords(turn.BlockedKind) + ".", turn.Id, null, null, turn.BlockedKind, asks ? turn.Upgrade : null));
                        break;
                    case TurnStatus.Quota:
                        pending.Add((CommsKind.Quota, QuotaWords(role, turn.Quota?.ResetsAt, _clock()), turn.Id, turn.Quota?.SourceWord, null, turn.Quota?.Pool, null));
                        break;
                    case TurnStatus.Error:
                        pending.Add((CommsKind.TurnEnded, ErrorWords(role, turn.Error), turn.Id, turn.EndedBy == "stop_failure" ? "StopFailure hook" : turn.EndedBy, null, turn.Error, null));
                        break;
                    case TurnStatus.Exited when !seen.Exited:
                        seen.Exited = true;
                        pending.Add((CommsKind.Exited, role + " exited.", turn.Id, null, null, null, null));
                        break;
                }
            }
            if (control != seen.Control)
            {
                seen.Control = control;
                var who = string.IsNullOrWhiteSpace(role) ? "The sub-agent" : role;
                pending.Add(control == ChildControl.User
                    ? (CommsKind.TakenOver, who + " is under the user's control. Its lead can still read the conversation but cannot send to the pane or close it.", null, null, null, null, null)
                    : (CommsKind.HandedBack, who + " is back under its lead's control.", null, null, null, null, null));
            }
        }
        return [.. pending.Select(item => Add(leadId, item.Kind, childId, role, item.Text, turn: item.Turn, via: item.Via, model: item.Model, detail: item.Detail,
            origin: item.Kind == CommsKind.Reply ? ReplyOrigin.Of(item.Text, ConversationOf?.Invoke(childId)) : null, upgrade: item.Upgrade))];
    }

    /// <summary>A sub-agent was joined to its lead again: how its turns and its control stand is no news, only what changes from here on (<see cref="Observe"/>).</summary>
    public void Rejoined(string childId, ChildTurns turns)
    {
        var seen = new Seen { Control = turns.Control };
        foreach (var turn in turns.Turns) seen.Turns[turn.Id] = turn.Status;
        lock (_gate) _seen[childId] = seen;
    }

    /// <summary>The lead requested recent messages. No transcript content is copied into the notice.</summary>
    public CommsEntry? ObserveRead(string leadId, string childId, string? role, ChildTurns turns)
    {
        if (!turns.FirstReadDuringTakeover()) return null;
        var who = string.IsNullOrWhiteSpace(role) ? "The sub-agent" : role;
        return Add(leadId, CommsKind.Read, childId, who, who + "'s lead requested recent messages while the user had control.");
    }

    /// <summary>A sub-agent's process ended with no turn of the lead's working: a line once, unless a turn's end already said so.</summary>
    public CommsEntry? ObserveExit(string leadId, string childId, string role)
    {
        lock (_gate)
        {
            if (!_seen.TryGetValue(childId, out var seen)) _seen[childId] = seen = new Seen();
            if (seen.Exited) return null;
            seen.Exited = true;
        }
        return Add(leadId, CommsKind.Exited, childId, role, role + " exited.");
    }

    /// <summary>
    /// A stop at the usage limit in SicTerm's own words: "Reviewer reached its usage limit (resets 3:40 PM).", the reset's day
    /// named when it is not within the day, and left out when the signal gave none.
    /// </summary>
    public static string QuotaWords(string role, DateTimeOffset? resetsAt, DateTimeOffset now)
    {
        var who = role.Trim().Length > 0 ? role : "The sub-agent";
        if (resetsAt is not { } resets) return who + " reached its usage limit.";
        var when = resets - now < TimeSpan.FromHours(20) ? CommsLayout.FormatTime(resets) : CommsLayout.FormatDayTime(resets);
        return who + " reached its usage limit (resets " + when + ").";
    }

    /// <summary>A failed turn in SicTerm's own words: "Reviewer's turn failed (server_error)."; the error's type only, never its details.</summary>
    public static string ErrorWords(string role, string? error)
    {
        var who = role.Trim().Length > 0 ? role : "The sub-agent";
        return who + "'s turn failed" + (error is { Length: > 0 } type ? " (" + type + ")" : "") + ".";
    }

    /// <summary>A wake the lead took, as its line says it: "Wake sent · 1 result".</summary>
    public static string WakeSentWords(int results) => "Wake sent · " + results + (results == 1 ? " result" : " results");

    /// <summary>An open turn ended with no reply: "Reviewer's turn_3 was ended by its lead with no reply." (or by the user).</summary>
    public static string EndedWords(string role, string turn, bool byUser)
    {
        var who = role.Trim().Length > 0 ? role : "The sub-agent";
        return who + "'s " + turn + " was ended by " + (byUser ? "the user" : "its lead") + " with no reply.";
    }

    /// <summary>A worktree that stays: "Builder's worktree was kept: uncommitted changes remain. Folder: …", with the distribution it is in when it is not on this PC.</summary>
    /// <param name="reason">Why, as <see cref="WorktreeCleanupResult.Reason"/> has it.</param>
    public static string WorktreeKeptWords(string role, string reason, string path, string? distribution = null)
    {
        var who = role.Trim().Length > 0 ? role : "The sub-agent";
        var why = reason.StartsWith(TeamWorktrees.KeptPrefix, StringComparison.Ordinal) ? reason[TeamWorktrees.KeptPrefix.Length..] : reason;
        return who + "'s worktree was kept: " + why.TrimEnd('.') + ". Folder" + (distribution is null ? "" : " in " + distribution) + ": " + path;
    }

    /// <summary>The same on one line, without the folder: "Builder's worktree kept · uncommitted changes remain". A line made otherwise is as it is.</summary>
    public static string WorktreeKeptLine(CommsEntry entry)
    {
        const string kept = "'s worktree was kept: ";
        var at = entry.Text.IndexOf(kept, StringComparison.Ordinal);
        var folder = entry.Detail is { Length: > 0 } path && entry.Text.EndsWith(path, StringComparison.Ordinal) ? entry.Text.LastIndexOf(". Folder", entry.Text.Length - path.Length, StringComparison.Ordinal) : -1;
        return at < 0 || folder < at + kept.Length ? entry.Text : entry.Text[..at] + "'s worktree kept · " + TeamText.OneLine(entry.Text[(at + kept.Length)..folder]);
    }

    /// <summary>A blocked prompt's kind in words: "a permission prompt", "a question", "a sign-in".</summary>
    public static string PromptWords(string? kind) => kind switch
    {
        "permission" => "a permission prompt",
        "question" => "a question",
        "auth" => "a sign-in",
        WaitAnswer.QuotaUpgrade => "an upgrade prompt at its usage limit",
        _ => "a prompt"
    };

    /// <summary>
    /// The badge on a sub-agent whose prompt only the user answers, in Team Comms and in its pane header: "Waiting on Chris"
    /// with Settings → SicTeams' name (<see cref="TeamVoice.Name"/>), else "Waiting on prompt".
    /// </summary>
    public static string WaitingLabel(string? userName) => "Waiting on " + (new TeamVoice(userName).Name ?? "prompt");

    /// <summary>As much of a text as a line holds (<see cref="MaxText"/>).</summary>
    internal static string Bounded(string? text)
    {
        text ??= "";
        return text.Length <= MaxText ? text : text[..MaxText] + "…";
    }
}

/// <summary>Which side of the work area Team Comms docks against.</summary>
public enum CommsEdge { Left, Right, Top, Bottom }

/// <summary>
/// Pure presentation helpers for Team Comms: opposite-side dock resolution (side dock opposes the sidebar; edge dock opposes
/// the tab bar), collapsible preview truncation for long messages, and 12-hour local time formatting.
/// </summary>
public static class CommsLayout
{
    public const int PreviewChars = 420;
    public const int PreviewLines = 6;

    /// <summary>
    /// Resolves which edge Team Comms docks against from the saved dock axis (<c>"bottom"</c> for the horizontal edge, anything
    /// else for the vertical side) and the current chrome layout: side dock always sits opposite the sidebar, and edge dock
    /// always sits opposite the tab bar.
    /// </summary>
    public static CommsEdge ResolveEdge(string? dock, bool sidebarRight, bool tabsBottom) =>
        string.Equals(dock, "bottom", StringComparison.OrdinalIgnoreCase)
            ? (tabsBottom ? CommsEdge.Top : CommsEdge.Bottom)
            : (sidebarRight ? CommsEdge.Left : CommsEdge.Right);

    /// <summary>Whether <paramref name="edge"/> is a vertical side dock (<see cref="CommsEdge.Left"/> or <see cref="CommsEdge.Right"/>).</summary>
    public static bool IsSide(CommsEdge edge) => edge is CommsEdge.Left or CommsEdge.Right;

    /// <summary>
    /// Shortens long message text to at most <paramref name="maxLines"/> lines and <paramref name="maxChars"/> characters for
    /// collapsed Team Comms cards, returning whether the text was cut so the card can offer Show more / Show less.
    /// </summary>
    public static (string Text, bool Truncated) Preview(string? text, int maxChars = PreviewChars, int maxLines = PreviewLines)
    {
        var full = (text ?? "").Trim();
        if (full.Length == 0) return ("", false);
        var normalized = full.Replace("\r\n", "\n").Replace('\r', '\n');
        var cut = -1;
        var lines = 1;
        for (var i = 0; i < normalized.Length; i++)
        {
            if (normalized[i] == '\n')
            {
                if (lines >= maxLines) { cut = i; break; }
                lines++;
            }
            if (i >= maxChars) { cut = maxChars; break; }
        }
        if (cut < 0) return (full, false);
        var slice = normalized[..cut];
        // When cut mid-line by character limit, step back to the last space if reasonably close so words stay whole.
        if (cut == maxChars && cut < normalized.Length && !char.IsWhiteSpace(normalized[cut]))
        {
            var space = slice.LastIndexOfAny([' ', '\t', '\n']);
            if (space > maxChars * 2 / 3) slice = slice[..space];
        }
        return (slice.TrimEnd() + "…", true);
    }

    /// <summary>
    /// The line under a message card's header: the sub-agent's agent, its model and its effort, each only when known. A model read
    /// from the sub-agent's own transcript (<paramref name="verified"/>) is named plainly, with the one asked for beside it when that
    /// differs; one only asked for says so. <paramref name="effort"/> keeps its own qualifier ("high requested", "max unavailable").
    /// </summary>
    public static string Metadata(string agent, string? verified, string? requested, string? effort)
    {
        var model = verified is { Length: > 0 }
            ? verified + (requested is { Length: > 0 } && !string.Equals(requested, verified, StringComparison.OrdinalIgnoreCase) ? " (" + requested + " requested)" : "")
            : requested is { Length: > 0 } ? requested + " requested" : null;
        return string.Join(" · ", new[] { agent, model is null ? null : "model " + model, effort is { Length: > 0 } ? "effort " + effort : null }.Where(part => part is { Length: > 0 }));
    }

    /// <summary>
    /// What a card says of its sub-agent's model and effort although its details are not shown: that <paramref name="verified"/>, the model
    /// the reply names, is not the one asked for (<see cref="IsOtherModel"/>), or that the effort asked for was not to be had. Null for neither.
    /// </summary>
    public static string? Warning(string? verified, string? requested, string? effort)
    {
        var model = IsOtherModel(verified, requested) ? "Model is " + verified + ", not " + requested + " as requested" : null;
        var level = effort?.EndsWith(" unavailable", StringComparison.Ordinal) == true ? "Effort " + effort : null;
        return model is null ? level : level is null ? model : model + " · " + level;
    }

    // What an id may have or leave out and still be the same model: its maker, its effort, its context window and its state of release.
    private static readonly HashSet<string> SameModelWords = new(StringComparer.Ordinal)
    {
        "claude", "anthropic", "openai", "google", "xai", "latest", "preview", "exp", "experimental", "beta", "thinking", "fast", "1m", "low", "medium", "high", "xhigh", "max", "minimal", "none"
    };

    // Names that stand for whatever model the agent picks.
    private static readonly HashSet<string> AnyModel = new(StringComparer.Ordinal) { "default", "best", "auto", "inherit", "opusplan" };

    /// <summary>
    /// Whether <paramref name="verified"/> is certainly another model than <paramref name="requested"/>: not where one is the other's full id
    /// ("opus" and "claude-opus-5-5"), its dated one, or the same with an effort or a provider. Where that cannot be told, it is not.
    /// </summary>
    public static bool IsOtherModel(string? verified, string? requested)
    {
        if (string.IsNullOrWhiteSpace(verified) || string.IsNullOrWhiteSpace(requested)) return false;
        var (seen, asked) = (Parts(verified), Parts(requested));
        if (asked.Words.Overlaps(AnyModel) || seen.Words.Count == 0 && seen.Version.Count == 0) return false;
        // A family's name alone stands for any of its models.
        if (asked.Version.Count == 0) return !asked.Words.IsSubsetOf(seen.Words);
        if (seen.Version.Count == 0) return !seen.Words.IsSubsetOf(asked.Words);
        return !seen.Version.SequenceEqual(asked.Version) || !seen.Words.SetEquals(asked.Words);

        static (HashSet<string> Words, List<string> Version) Parts(string model)
        {
            var id = model.Trim().ToLowerInvariant().Split('#')[0];
            var parts = System.Text.RegularExpressions.Regex.Matches(id[(id.LastIndexOf('/') + 1)..], "[a-z]+[0-9]*[a-z]*|[0-9]+[a-z]*").Select(part => part.Value).Where(part => !SameModelWords.Contains(part)).ToList();
            // Six digits or more are a date.
            return ([.. parts.Where(part => !char.IsAsciiDigit(part[0]))], [.. parts.Where(part => char.IsAsciiDigit(part[0]) && part.Length < 6)]);
        }
    }

    /// <summary>A message's direction in words, for its card's tooltip and a screen reader: "Reviewer replied to Codex".</summary>
    public static string Spoken(CommsKind kind, string lead, string child) => kind switch
    {
        CommsKind.Reply => child + " replied to " + lead,
        CommsKind.Task => lead + " gave a task to " + child,
        _ => lead + " sent a message to " + child
    };

    /// <summary>What an opened card says when it does not show all of the message; null when it does.</summary>
    /// <param name="drawn">All that the line holds is drawn: a message of very many parts is not.</param>
    /// <param name="copied">The card's Copy still has the whole reply (<see cref="CommsReply.Whole"/>).</param>
    public static string? CutWords(CommsEntry entry, bool drawn, bool copied)
    {
        if (!entry.IsCut && drawn) return null;
        var start = "the first " + TeamCommsLog.MaxText.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " characters";
        return (!entry.IsCut ? "Only part of it is shown." : drawn ? "Only " + start + " are shown." : "Only part of " + start + " is shown.") + (copied ? " Copy has all of it." : "");
    }

    /// <summary>Whether the panel shows a line: a wake the lead took is routine, and shows with Show details alone. One held or not taken always does.</summary>
    public static bool Shows(CommsEntry entry, bool details) => details || entry is not { Kind: CommsKind.Wake, Detail: WakeDetail.Sent };

    /// <summary>The panel width from which a card's header has room for its time; below it the time is in the tooltip alone.</summary>
    public const double TimeFrom = 280;

    /// <summary>
    /// How many of a row's items fit in <paramref name="available"/>, in order: all of them, or as many as leave room for the
    /// <paramref name="more"/>-wide "+N" after them. At least the first, which is cut rather than left out.
    /// </summary>
    public static int FitRow(IReadOnlyList<double> widths, double spacing, double available, double more)
    {
        double used = 0;
        var fit = 0;
        for (var i = 0; i < widths.Count; i++)
        {
            used += widths[i] + (i > 0 ? spacing : 0);
            if (used + (i < widths.Count - 1 ? spacing + more : 0) <= available) fit = i + 1;
        }
        return widths.Count == 0 ? 0 : Math.Max(1, fit);
    }

    /// <summary>
    /// How many items fit, in order, on at most <paramref name="rows"/> lines of <paramref name="available"/>, wrapped as the app's
    /// TileWrapPanel wraps them (onto a new line where the next would pass the width): all of them, or as many as leave room for
    /// the <paramref name="more"/>-wide "+N" on the last line. At least the first, which is cut rather than left out.
    /// </summary>
    public static int FitRows(IReadOnlyList<double> widths, double spacing, double available, double more, int rows)
    {
        double line = 0;
        int row = 1, fit = 0;
        for (var i = 0; i < widths.Count; i++)
        {
            if (line > 0 && line + spacing + widths[i] > available) { row++; line = 0; }
            if (row > rows) break;
            line += (line > 0 ? spacing : 0) + widths[i];
            if (i == widths.Count - 1 || row < rows || line + spacing + more <= available) fit = i + 1;
        }
        return widths.Count == 0 ? 0 : Math.Max(1, fit);
    }

    /// <summary>
    /// Which of the roster's chips show on at most <paramref name="rows"/> lines, in their own order: all of them, or those left once
    /// enough gave way to a <paramref name="more"/>-wide "+N" after them. The last of the sub-agents that need nobody goes first, then
    /// the last of the <paramref name="troubled"/>. The lead, the first chip, goes only when it alone is left beside the
    /// <paramref name="chosen"/> one, which never does (-1 for none).
    /// </summary>
    public static IReadOnlyList<int> FitRoster(IReadOnlyList<double> widths, IReadOnlyList<bool> troubled, int chosen, double spacing, double available, double more, int rows)
    {
        var shown = Enumerable.Range(0, widths.Count).ToList();
        if (FitRows(widths, spacing, available, more, rows) == widths.Count) return shown;
        // Where not even one chip fits beside the count, the one left is cut by the caller.
        while (shown.Count > 1)
        {
            var gone = shown.FindLastIndex(index => index > 0 && index != chosen && !troubled[index]);
            if (gone < 0) gone = shown.FindLastIndex(index => index > 0 && index != chosen);
            if (gone < 0) gone = 0;
            shown.RemoveAt(gone);
            double[] left = [.. shown.Select(index => widths[index]), more];
            if (FitRows(left, spacing, available, more, rows) == left.Length) break;
        }
        return shown;
    }

    /// <summary>What the roster opened in place leaves to the pinned prompts: the first of them, with its Go to pane.</summary>
    public const double LeastPrompts = 72;

    /// <summary>The least height the roster opens in place in: two lines of chips, with Show less under them.</summary>
    public const double LeastOpenRoster = 89;

    /// <summary>
    /// The most height the roster takes opened in place, Show less included, in a panel of <paramref name="panel"/> with
    /// <paramref name="others"/> used by everything else but the prompts and the messages: what leaves the messages
    /// <see cref="LeastFeed"/> and, with prompts <paramref name="waiting"/>, these <see cref="LeastPrompts"/>, and never more than
    /// half the panel. Past it the chips scroll.
    /// </summary>
    public static double RosterRoom(double panel, double others, bool waiting) => Math.Max(0, Math.Min(panel / 2, panel - others - LeastFeed - (waiting ? LeastPrompts : 0)));

    /// <summary>Whether "+N" opens the roster in place; in a panel too short for that (<see cref="IsShort"/>), or with too little <paramref name="room"/> left, it opens a menu.</summary>
    public static bool RosterOpens(double panel, double room) => !IsShort(panel) && room >= LeastOpenRoster;

    /// <summary>The least height the pinned prompts take in a panel that is not short (<see cref="PinnedRoom"/>).</summary>
    public const double LeastPinned = 44;

    /// <summary>
    /// What gives way, while one sub-agent's lines alone are shown, in a panel of <paramref name="panel"/> that is not short but whose
    /// strips together would leave the messages less than <see cref="LeastFeed"/>: the filter's bar goes to the header, as in a short
    /// panel, and Jump to latest with it; where that is not enough, the tasks fold to their line of counts too.
    /// </summary>
    /// <param name="others">The header and the strips that stay, the prompts at their least and the tasks' line of counts among them.</param>
    /// <param name="tasks">The list of tasks under that line, as it is with nothing given way; 0 while it is folded.</param>
    /// <param name="bars">The filter's bar and Jump to latest, each in a row of its own.</param>
    public static (bool Lift, bool FoldTasks) FilterRoom(double panel, double others, double tasks, double bars)
    {
        var lift = panel - others - tasks - bars < LeastFeed;
        return (lift, lift && tasks > 0 && panel - others - tasks < LeastFeed);
    }

    /// <summary>The least width the filter's bar keeps for the sub-agent's name in the header.</summary>
    public const double LeastFilterName = 40;

    /// <summary>
    /// What a short panel's header shows in full with the filter's bar in it, so that the bar's Go to pane and ✕ are never cut: with
    /// too little width (<paramref name="available"/>, the header's without its buttons at the right) Go to pane keeps its icon
    /// alone, then the panel's title goes, then Jump to latest keeps its arrow and count alone.
    /// </summary>
    /// <param name="jump">Jump to latest's width; 0 while it is not shown.</param>
    public static (bool Go, bool Title, bool Jump) FilterHeader(double available, double title, double go, double goIcon, double clear, double jump)
    {
        var rest = available - LeastFilterName - clear;
        if (title + go + jump <= rest) return (true, true, true);
        if (title + goIcon + jump <= rest) return (false, true, true);
        return (false, false, goIcon + jump <= rest);
    }

    /// <summary>
    /// A team's lines as Team Comms shows them: the prompts that wait (<paramref name="waits"/>), every sub-agent's whatever the filter,
    /// which are pinned, and the others, with <paramref name="childId"/> only those about that sub-agent.
    /// </summary>
    public static (IReadOnlyList<CommsEntry> Waiting, IReadOnlyList<CommsEntry> Lines) Feed(IEnumerable<CommsEntry> entries, Func<CommsEntry, bool> waits, string? childId)
    {
        var (waiting, lines) = (new List<CommsEntry>(), new List<CommsEntry>());
        foreach (var entry in entries)
            if (waits(entry)) waiting.Add(entry);
            else if (childId is null || entry.ChildId == childId) lines.Add(entry);
        return (waiting, lines);
    }

    /// <summary>The panel height from which the roster may take a second line.</summary>
    public const double TwoRosterRowsFrom = 480;

    /// <summary>The height from which the roster may take a third line in a panel at the side, where a lead and five sub-agents then fit.</summary>
    public const double ThreeRosterRowsFrom = 640;

    /// <summary>
    /// The most lines the roster takes in a panel of <paramref name="panel"/>: one in a low panel, whose height is the messages',
    /// and a third only in a tall one at the <paramref name="side"/>, whose lines are short.
    /// </summary>
    public static int RosterRows(double panel, bool side) => panel < TwoRosterRowsFrom ? 1 : side && panel >= ThreeRosterRowsFrom ? 3 : 2;

    /// <summary>The least height left to the messages while prompts are pinned above them.</summary>
    public const double LeastFeed = 56;

    /// <summary>
    /// Whether a panel docked at the top or bottom is too short for its strips to stack above the messages: prompts then take one
    /// line each beside the status bar, the roster gives way to them, and Jump to latest goes to the header.
    /// </summary>
    public static bool IsShort(double height) => height < 220;

    /// <summary>
    /// The most height the pinned prompts take in a panel of <paramref name="panel"/> with <paramref name="others"/> used by
    /// everything else but the messages: what leaves these <see cref="LeastFeed"/>, never less than the first prompt's Go to pane needs.
    /// </summary>
    public static double PinnedRoom(double panel, double others, bool isShort) => Math.Clamp(panel - others - LeastFeed, isShort ? 28 : LeastPinned, 160);

    /// <summary>The most height the lead's tasks take, under their line of counts, in a panel of <paramref name="panel"/>: two of them at least, and past this they scroll.</summary>
    public static double TasksRoom(double panel) => Math.Clamp(panel - 240, 44, 168);

    /// <summary>12-hour local clock time (e.g. "10:35 PM").</summary>
    public static string FormatTime(DateTimeOffset at) =>
        at.ToLocalTime().ToString("h:mm tt", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>12-hour local weekday and clock time (e.g. "Thu 3:00 PM").</summary>
    public static string FormatDayTime(DateTimeOffset at) =>
        at.ToLocalTime().ToString("ddd h:mm tt", System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>
/// Whether Team Comms follows its newest line, and what came in while it does not. It follows from each opening on; scrolling up
/// past <see cref="Tolerance"/> stops it, so older lines hold still, and returning to the end or Jump to latest starts it again.
/// The panel only ever scrolls itself down to the end, so a view that moved up while its lines did not shrink was moved by the
/// reader, however they did it. Not thread-safe: the window's thread alone uses it.
/// </summary>
public sealed class CommsFollow
{
    /// <summary>How near the end still counts as at it, in pixels.</summary>
    public const double Tolerance = 24;

    // The newest line drawn while at the end; ids only rise.
    private long _seen;
    private long _newest;
    // The farthest down the view has been since it last moved up: small steps up add up against it.
    private double _low;

    public bool Following { get; private set; } = true;

    /// <summary>The view stands away from the end, not only on its way there: Jump to latest is of use.</summary>
    public bool Away { get; private set; }

    /// <summary>Lines drawn since the reader left the end.</summary>
    public int Unseen { get; private set; }

    /// <summary>Jump to latest's words, with how many lines came in meanwhile.</summary>
    public string JumpText => "↓ Jump to latest" + (Unseen > 0 ? " · " + Unseen + " new" : "");

    /// <summary>The same where there is no room for them: the arrow and the count.</summary>
    public string JumpShort => "↓" + (Unseen > 0 ? " " + Unseen : "");

    public static bool AtEnd(double offset, double scrollable) => scrollable - offset <= Tolerance;

    /// <summary>The panel opened, or shows another team or changed what every card shows: at the end, wherever the view stood before.</summary>
    public void Open()
    {
        _low = 0;
        Restart();
    }

    /// <summary>At the end again, by the reader's scroll or Jump to latest.</summary>
    public void Restart()
    {
        Following = true;
        Away = false;
        Unseen = 0;
        _seen = _newest;
    }

    /// <summary>The lines were drawn, these ids among them.</summary>
    public void Drawn(IEnumerable<long> ids)
    {
        var drawn = ids.ToList();
        // Another team's lines may all be older than the last team's.
        _newest = drawn.Count == 0 ? 0 : drawn.Max();
        if (Following) { Restart(); return; }
        Unseen = drawn.Count(id => id > _seen);
    }

    /// <summary>The lines were laid out: a view they no longer reach is moved up by that, not by the reader.</summary>
    public void Extent(double scrollable) => _low = Math.Min(_low, scrollable);

    /// <summary>
    /// The panel starts bringing the end into view, from <paramref name="offset"/>. A view already at the end reports no move, so
    /// where it stands is taken here: the reader's first move up is then told from it.
    /// </summary>
    public void Placing(double offset, double scrollable)
    {
        Extent(scrollable);
        _low = Math.Max(_low, Math.Min(offset, scrollable));
    }

    /// <summary>
    /// The view stands at <paramref name="offset"/>. While the panel is bringing the end into view (<paramref name="placing"/>) only
    /// a move up counts; one still under way (<paramref name="moving"/>) counts at once, within the tolerance too, and is judged
    /// again where it stops. True when the reader moved it up: the panel must leave the view alone.
    /// </summary>
    public bool Moved(double offset, double scrollable, bool moving = false, bool placing = false)
    {
        var up = offset < _low - 1 && scrollable - offset > 1;
        _low = up ? offset : Math.Max(_low, offset);
        var end = AtEnd(offset, scrollable);
        if (end && !(up && moving)) { Restart(); return up; }
        if (placing && !up) return false;
        Following = false;
        Away = !end;
        return up;
    }
}
