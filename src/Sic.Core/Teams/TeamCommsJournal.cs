using Sic.Core.Shell;

namespace Sic.Core.Teams;

/// <summary>
/// Keeps Team Comms on disk as they come (<see cref="TeamCommsStore"/>). All of it is done by one queue off the window's thread, in the order it was asked for: a line is looked through for keys, tokens
/// and passwords (<see cref="SavedCommsEntry.Of"/>), a team's file is written once its lines have been quiet for <see cref="Quiet"/>, or <see cref="Longest"/> after the first of them, and the file of a
/// team that closed is deleted. No write that was asked for before a delete can come after it. What could not be written or deleted is tried again.
/// </summary>
/// <remarks>Its methods are called on one thread, the window's.</remarks>
public sealed class TeamCommsJournal : IDisposable
{
    public static readonly TimeSpan Quiet = TimeSpan.FromSeconds(1), Longest = TimeSpan.FromSeconds(5);

    /// <summary>The longest wait before what failed is tried again.</summary>
    private static readonly TimeSpan MostWait = TimeSpan.FromMinutes(1);

    private readonly TeamCommsStore _store;
    private readonly TimeProvider _clock;
    private readonly Action<string> _log;
    private readonly Func<string, (SecretVerdict Verdict, Redacted Clean)> _look;
    private readonly ITimer _timer;

    private readonly object _gate = new();
    private Task _work = Task.CompletedTask;
    /// <summary>When the first line came that no write was asked for yet.</summary>
    private long? _first;
    private volatile bool _frozen;
    private bool _disposed;

    // The queue's alone.
    private readonly Dictionary<string, Team> _teams = new(StringComparer.Ordinal);
    private readonly HashSet<string> _leftAlone = new(StringComparer.Ordinal), _deletes = new(StringComparer.Ordinal);
    private readonly List<(IReadOnlySet<string> Conversations, IReadOnlySet<string> Panes)> _purges = [];
    /// <summary>The conversations deleted in this run, but for those seen to be imported again (<see cref="DropGone"/>).</summary>
    private readonly HashSet<string> _gone = new(StringComparer.Ordinal);
    /// <summary>The files of leads that are not open are still to be looked through (<see cref="PurgeEarlier"/>).</summary>
    private bool _earlier;
    private int _failures;

    private sealed class Team
    {
        /// <summary>The lines, oldest first.</summary>
        public List<SavedCommsEntry> Lines { get; set; } = [];
        /// <summary>Those that came after the freeze. They are not written, and take no line's place, unless it thaws.</summary>
        public List<SavedCommsEntry> Held { get; set; } = [];
        public Dictionary<string, string> Agents { get; } = new(StringComparer.Ordinal);
        /// <summary>The sub-agents that are open or that a line is about, in the order they started, and the same to look one up.</summary>
        public List<string> Members { get; } = [];
        public HashSet<string> Known { get; } = new(StringComparer.Ordinal);
        /// <summary>The sub-agents that were open when the last line came.</summary>
        public IReadOnlyList<string> Open { get; set; } = [];
        public bool Dirty { get; set; }
    }

    /// <param name="log">Told what went wrong, never what a line says.</param>
    public TeamCommsJournal(TeamCommsStore store, TimeProvider? clock = null, Action<string>? log = null) : this(store, clock, log, RedactedCopy.LookAtMarkdown) { }

    /// <param name="look">Looks a text through for keys, tokens and passwords.</param>
    internal TeamCommsJournal(TeamCommsStore store, TimeProvider? clock, Action<string>? log, Func<string, (SecretVerdict Verdict, Redacted Clean)> look)
    {
        (_store, _clock, _log, _look) = (store, clock ?? TimeProvider.System, log ?? (_ => { }), look);
        _timer = _clock.CreateTimer(_ => { lock (_gate) _first = null; Enqueue(WriteDue); }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Those of some conversations that are deleted from SicTerm by now, as the catalog has it. The queue asks.</summary>
    public Func<IEnumerable<string>, IReadOnlySet<string>>? Deleted { get; init; }

    /// <summary>All that was asked for until now, done.</summary>
    internal Task Settled { get { lock (_gate) return _work; } }

    // ---- what the window asks for ----

    /// <summary>Goes on from what a lead's file holds. A lead that has lines here keeps those.</summary>
    /// <param name="open">The lead's sub-agents that have a pane. Any other the file names is closed, and stays only as long as a line is about it.</param>
    public void Restore(SavedComms saved, IReadOnlyList<string>? open = null) => Enqueue(() =>
    {
        if (_teams.ContainsKey(saved.LeadPaneId)) return;
        var team = _teams[saved.LeadPaneId] = new Team();
        foreach (var line in saved.Entries) Append(team.Lines, line);
        // In the order they started; one the file does not name yet comes last.
        foreach (var member in saved.Members) if (team.Known.Add(member)) team.Members.Add(member);
        Join(team, saved.LeadPaneId, open ?? [], saved.Agents);
    });

    /// <summary>A lead's file could not be read, and may hold what would be lost: nothing is written over it in this run.</summary>
    public void LeaveAlone(string leadPaneId) => Enqueue(() => _leftAlone.Add(leadPaneId));

    /// <summary>A line was added to a lead's comms (<see cref="TeamCommsLog.Recorded"/>).</summary>
    /// <param name="whole">All of its message.</param>
    /// <param name="open">The lead's sub-agents that are open, in the order they started.</param>
    /// <param name="agents">The agents of these panes, of the lead's and of the line's.</param>
    /// <param name="leadConversation">The conversation the lead's pane is in, as the catalog names it; null while that is not known. The line is of the one it names itself, where it does (<see cref="CommsEntry.SaidIn"/>).</param>
    /// <param name="conversation">The same of the sub-agent the line is about.</param>
    public void Record(string leadPaneId, CommsEntry entry, string whole, IReadOnlyList<string> open, IReadOnlyDictionary<string, string> agents, string? leadConversation = null, string? conversation = null)
    {
        if (!TeamCommsStore.IsLead(leadPaneId)) return;
        var held = _frozen;
        // What is said of the lead itself is of the lead's conversation alone.
        var its = entry.ChildId == leadPaneId ? null : entry.Origin?.Conversation ?? entry.SaidIn?.Child ?? conversation;
        Enqueue(() =>
        {
            if (_leftAlone.Contains(leadPaneId)) return;
            var line = SavedCommsEntry.Of(entry, whole, _look, entry.SaidIn?.Lead ?? leadConversation, its);
            _teams.TryGetValue(leadPaneId, out var team);
            // Said late, of a conversation that was deleted meanwhile: no later purge would take it. It takes no line's place either.
            if (DropGone(leadPaneId, team, line)) return;
            if (team is null) _teams[leadPaneId] = team = new Team();
            Append(held ? team.Held : team.Lines, line);
            // Those before it are of the conversation the pane is in, whichever this one was said in.
            Learn(team, leadPaneId, leadPaneId, leadConversation);
            Learn(team, leadPaneId, entry.ChildId, its);
            DropGone(leadPaneId, team);
            Join(team, leadPaneId, open, agents);
            if (held) return;
            // It is a team again, whose file takes the place of the one that could not be deleted.
            _deletes.Remove(leadPaneId);
            team.Dirty = true;
        });
        if (!held) WriteSoon();
    }

    /// <summary>
    /// The conversation of a lead or a sub-agent became known, or its pane is about to leave it: the lines that came before that are of it, and go with it when it is deleted, whether the pane is open then or not.
    /// </summary>
    /// <param name="paneId">The lead's own pane, or the sub-agent's.</param>
    /// <param name="conversation">As the catalog names it.</param>
    public void Learn(string leadPaneId, string paneId, string conversation) => Enqueue(() =>
    {
        if (!_teams.TryGetValue(leadPaneId, out var team)) return;
        team.Dirty |= Learn(team, leadPaneId, paneId, conversation);
        DropGone(leadPaneId, team);
        if (team.Dirty && !_frozen) WriteSoon();
    });

    /// <summary>The last pane of a lead's team closed: its file goes. Not for a quit, which closes every pane.</summary>
    public void Delete(string leadPaneId) => Enqueue(() =>
    {
        _teams.Remove(leadPaneId);
        _leftAlone.Remove(leadPaneId);
        _deletes.Add(leadPaneId);
        WriteDue();
    });

    /// <summary>
    /// Conversations were deleted from SicTerm: their lines go from every file at once (<see cref="SavedComms.Gone"/>), also while the journal is frozen, and from those of leads that are not open.
    /// </summary>
    /// <param name="conversations">As the catalog names them.</param>
    /// <param name="panes">The panes linked to one of them.</param>
    public void Purge(IEnumerable<string> conversations, IEnumerable<string> panes)
    {
        var (gone, linked) = (conversations.ToHashSet(StringComparer.Ordinal), panes.ToHashSet(StringComparer.Ordinal));
        Enqueue(() =>
        {
            foreach (var (lead, team) in _teams)
            {
                // As one: a request's reply may be among those that are held.
                Drop(team, SavedComms.Gone([.. team.Lines, .. team.Held], lead, gone, linked));
            }
            _gone.UnionWith(gone);
            _purges.Add((gone, linked));
            WriteDue();
        });
    }

    /// <summary>
    /// The files of leads that are not open lose what is of conversations deleted before this run (<see cref="Deleted"/>): a purge that could not be done until SicTerm closed is known to nobody else.
    /// For the launch, after the leads that are open were restored; the window asks for the lines of those itself, before it shows them.
    /// </summary>
    public void PurgeEarlier() => Enqueue(() => { _earlier = Deleted is not null; WriteDue(); });

    /// <summary>Deletes the files whose time is up (<see cref="TeamCommsStore.Prune"/>).</summary>
    /// <param name="leads">The leads that have a pane, or a sub-agent with one.</param>
    public void Prune(IEnumerable<string> leads)
    {
        var open = leads.ToHashSet(StringComparer.Ordinal);
        Enqueue(() =>
        {
            open.UnionWith(_teams.Keys);
            if (_store.Prune(open, _clock.GetUtcNow()) is > 0 and var removed) _log(removed + " old files removed");
        });
    }

    /// <summary>SicTerm is to quit: what comes from here on is of agents that were asked to exit, and is held back.</summary>
    public void Freeze() => _frozen = true;

    /// <summary>The quit came to nothing: what was held back is kept after all.</summary>
    public void Thaw()
    {
        if (!_frozen) return;
        _frozen = false;
        Enqueue(() =>
        {
            foreach (var (lead, team) in _teams.Where(entry => entry.Value.Held.Count > 0))
            {
                foreach (var line in team.Held) Append(team.Lines, line);
                team.Held = [];
                _deletes.Remove(lead);
                team.Dirty = true;
            }
        });
        WriteSoon();
    }

    /// <summary>Writes what is still waiting and returns once it is on disk, or after <paramref name="limit"/>. Whether all of it is.</summary>
    public bool Flush(TimeSpan? limit = null)
    {
        lock (_gate)
        {
            _first = null;
            SetTimer(Timeout.InfiniteTimeSpan);
        }
        if (Enqueue(WriteDue).Wait(limit ?? TimeSpan.FromSeconds(10))) return Volatile.Read(ref _failures) == 0;
        _log("the last lines were not written in time");
        return false;
    }

    /// <summary>Ends its timer: nothing is written by itself any more, only by a <see cref="Flush"/>.</summary>
    public void Dispose()
    {
        lock (_gate) _disposed = true;
        _timer.Dispose();
    }

    // ---- the queue ----

    private Task Enqueue(Action work)
    {
        lock (_gate)
            return _work = _work.ContinueWith(_ =>
            {
                try { work(); }
                catch (Exception exception) when (exception is not OutOfMemoryException) { _log("failed: " + exception.GetType().Name + ": " + exception.Message); }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    /// <summary>Under the gate.</summary>
    private void SetTimer(TimeSpan wait) { if (!_disposed) _timer.Change(wait, Timeout.InfiniteTimeSpan); }

    /// <summary>Adds a line as Team Comms does (<see cref="TeamCommsLog.Add"/>): a notice that a sub-agent was joined, or was not, takes the place of the same one before it, and the oldest go past the most.</summary>
    private static void Append(List<SavedCommsEntry> lines, SavedCommsEntry line)
    {
        if (line.Kind is nameof(CommsKind.Joined) or nameof(CommsKind.NotJoined) && lines.FindLastIndex(before => before.ChildId == line.ChildId) is >= 0 and var at && lines[at].Kind == line.Kind) lines.RemoveAt(at);
        lines.Add(line);
        if (lines.Count > TeamCommsLog.MaxEntries) lines.RemoveRange(0, lines.Count - TeamCommsLog.MaxEntries);
    }

    private static void Join(Team team, string lead, IReadOnlyList<string> open, IEnumerable<KeyValuePair<string, string>> agents)
    {
        team.Open = open;
        foreach (var member in open) if (team.Known.Add(member)) team.Members.Add(member);
        foreach (var (pane, agent) in agents) team.Agents[pane] = agent;
        Trim(team, lead);
    }

    /// <summary>Lets go of the panes that are closed and that no line is about any more: a lead may have had very many.</summary>
    private static void Trim(Team team, string lead)
    {
        var named = team.Lines.Concat(team.Held).Select(line => line.ChildId).Concat(team.Open).Append(lead).ToHashSet(StringComparer.Ordinal);
        if (team.Known.RemoveWhere(member => !named.Contains(member)) > 0) team.Members.RemoveAll(member => !named.Contains(member));
        foreach (var pane in team.Agents.Keys.Where(pane => !named.Contains(pane)).ToList()) team.Agents.Remove(pane);
    }

    /// <summary>Notes a pane's conversation on the lines that have none yet: a lead's on all, a sub-agent's on those about it. Whether there were any that are on disk.</summary>
    private static bool Learn(Team team, string lead, string pane, string? conversation)
    {
        if (conversation is null) return false;
        Fill(team.Held);
        return Fill(team.Lines);

        bool Fill(List<SavedCommsEntry> lines)
        {
            var learned = false;
            for (var at = 0; at < lines.Count; at++)
            {
                var line = lines[at];
                if (pane == lead ? line.LeadConversation is not null : line.ChildId != pane || line.Conversation is not null) continue;
                lines[at] = pane == lead ? line with { LeadConversation = conversation } : line with { Conversation = conversation };
                learned = true;
            }
            return learned;
        }
    }

    /// <summary>Takes lines from a team, those that are held after the others.</summary>
    private static void Drop(Team team, bool[] drop)
    {
        var lines = team.Lines.Count;
        team.Dirty |= drop.AsSpan(0, lines).Contains(true);
        team.Lines = [.. team.Lines.Where((_, at) => !drop[at])];
        team.Held = [.. team.Held.Where((_, at) => !drop[lines + at])];
    }

    /// <summary>
    /// Takes from a team what is of a conversation deleted in this run, by the rules of its purge (<see cref="SavedComms.Gone"/>): a line may come, or its conversation become known, only after that. A conversation that
    /// was imported again meanwhile may have lines again: the catalog is asked (<see cref="Deleted"/>), once something would go.
    /// </summary>
    /// <param name="next">A line that is not the team's yet.</param>
    /// <returns>Whether that one is not to be kept.</returns>
    private bool DropGone(string lead, Team? team, SavedCommsEntry? next = null)
    {
        if (_gone.Count == 0) return false;
        List<SavedCommsEntry> all = [.. team?.Lines ?? [], .. team?.Held ?? []];
        if (next is not null) all.Add(next);
        var none = new HashSet<string>();
        var drop = SavedComms.Gone(all, lead, _gone, none);
        if (!drop.Contains(true)) return false;
        var named = all.SelectMany(line => new[] { line.Conversation, line.LeadConversation }).OfType<string>().Where(_gone.Contains).ToHashSet(StringComparer.Ordinal);
        try { if (Deleted?.Invoke(named) is { } still) named.ExceptWith(still); else named.Clear(); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Not known to be back, it counts as deleted.
            named.Clear();
            _log("whether a conversation is deleted could not be asked: " + exception.GetType().Name + ": " + exception.Message);
        }
        if (named.Count > 0)
        {
            _gone.ExceptWith(named);
            drop = SavedComms.Gone(all, lead, _gone, none);
        }
        if (team is not null)
        {
            Drop(team, drop);
            // A purge is not held back by a quit.
            if (team.Dirty && _frozen) WriteDue();
        }
        return next is not null && drop[^1];
    }

    private void WriteSoon()
    {
        lock (_gate)
        {
            _first ??= _clock.GetTimestamp();
            var left = Longest - _clock.GetElapsedTime(_first.Value);
            SetTimer(left < TimeSpan.Zero ? TimeSpan.Zero : left < Quiet ? left : Quiet);
        }
    }

    /// <summary>Does all that is to be done on disk. What fails stays to be done, and is tried again later.</summary>
    private void WriteDue()
    {
        var failed = false;
        // First: no purge has to look through a file that goes.
        foreach (var lead in _deletes.ToArray()) if (Did("deleted", () => _store.Delete(lead))) _deletes.Remove(lead);
        foreach (var purge in _purges.ToArray()) if (Did("purged", () => PurgeOthers(purge.Conversations, purge.Panes))) _purges.Remove(purge);
        if (_earlier && Did("purged", PurgeOthersOfEarlier)) _earlier = false;
        foreach (var (lead, team) in _teams) if (team.Dirty && Did("written", () => Write(lead, team))) team.Dirty = false;
        Volatile.Write(ref _failures, failed ? _failures + 1 : 0);
        if (!failed) return;
        lock (_gate)
            // One that is to come does it.
            if (_first is null) SetTimer(TimeSpan.FromSeconds(Math.Min(MostWait.TotalSeconds, 1 << Math.Min(_failures, 6))));

        bool Did(string what, Action work)
        {
            try { work(); return true; }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // Once, and not again each time.
                if (_failures == 0) _log("a file could not be " + what + ", and is tried again: " + exception.GetType().Name + ": " + exception.Message);
                failed = true;
                return false;
            }
        }
    }

    private void Write(string lead, Team team)
    {
        if (team.Lines.Count == 0) { _store.Delete(lead); return; }
        Trim(team, lead);
        _store.Write(new(SavedComms.CurrentVersion, lead, _clock.GetUtcNow(), team.Agents, team.Members, team.Lines));
    }

    /// <summary>Takes the lines of deleted conversations from the files of leads whose lines are not kept here. A newer SicTerm's file is left to that. One that fails keeps no other from it.</summary>
    /// <exception cref="IOException">Some could not be done. All others are.</exception>
    private void PurgeOthers(IReadOnlySet<string> conversations, IReadOnlySet<string> panes)
    {
        var (failed, first) = (0, (Exception?)null);
        foreach (var lead in _store.Leads().Where(lead => !_teams.ContainsKey(lead))) Try(() => PurgeOther(lead, conversations, panes));
        // Last: a damaged one may have been put aside just now.
        Try(_store.DropAside);
        if (first is not null) throw new IOException((failed == 1 ? "" : failed + " of them, the first: ") + first.Message, first);

        void Try(Action work)
        {
            try { work(); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { failed++; first ??= exception; }
        }
    }

    /// <exception cref="IOException">Some could not be done. All others are.</exception>
    private void PurgeOthersOfEarlier()
    {
        var (held, named) = (false, new HashSet<string>(StringComparer.Ordinal));
        foreach (var lead in _store.Leads().Where(lead => !_teams.ContainsKey(lead)))
        {
            var (file, saved) = _store.Load(lead);
            held |= file == CommsFile.Locked;
            if (saved is not null) named.UnionWith(saved.Conversations());
        }
        if (named.Count > 0 && Deleted!(named) is { Count: > 0 } gone) PurgeOthers(gone, new HashSet<string>());
        if (held) throw new IOException("A lead's file is held.");
    }

    private void PurgeOther(string lead, IReadOnlySet<string> conversations, IReadOnlySet<string> panes)
    {
        var (file, saved) = _store.Load(lead);
        if (file == CommsFile.Locked) throw new IOException("The file of " + lead + " is held.");
        if (saved is null) return;
        var left = saved.Without(conversations, panes);
        if (ReferenceEquals(left, saved)) return;
        // None of its panes is open here, so it names only those that a line is about still.
        if (left.Entries.Count > 0) _store.Write(left.NamingOnly(), keepTime: true);
        else _store.Delete(lead);
    }
}
