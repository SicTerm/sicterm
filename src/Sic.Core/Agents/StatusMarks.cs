namespace Sic.Core.Agents;

/// <summary>What stands for a session's state in the sidebar, on a tab and in a pane's header: one language for all three.</summary>
public enum StatusMark
{
    /// <summary>No mark: running and ready, which needs nobody. The hover card and the accessibility name still say it.</summary>
    None,
    /// <summary>A quiet hollow circle: restored, exited, or not started.</summary>
    NotRunning,
    /// <summary>The spinning ring: working, or starting.</summary>
    Working,
    /// <summary>A yellow dot: a turn or a result waits unseen.</summary>
    YourTurn,
    /// <summary>A red dot: the agent waits for an answer, or failed.</summary>
    NeedsYou
}

/// <summary>Which mark a state has, and what a tab, a workspace or a folder shows of the several sessions in it.</summary>
public static class StatusMarks
{
    /// <param name="state">What the agent is doing, as its pane last read it.</param>
    /// <param name="running">Whether its process runs.</param>
    /// <param name="starting">Whether it is being started.</param>
    /// <param name="failed">Whether it could not start or ended in an error.</param>
    public static StatusMark Of(PaneState state, bool running, bool starting, bool failed) => With(state, failed) switch
    {
        PaneState.Blocked or PaneState.Error => StatusMark.NeedsYou,
        PaneState.Attention or PaneState.Done => StatusMark.YourTurn,
        PaneState.Working => StatusMark.Working,
        _ => starting ? StatusMark.Working : !running ? StatusMark.NotRunning : StatusMark.None
    };

    /// <summary>
    /// A session's state with its process counted in: one that could not start or ended in an error is a failure, whatever its
    /// agent was doing before, and stands above a finished turn as every failure does. Only an agent waiting for an answer is more urgent.
    /// </summary>
    public static PaneState With(PaneState state, bool failed) => failed && Rank(state) < Rank(PaneState.Error) ? PaneState.Error : state;

    /// <summary>Whether a name beside the mark is bold: a session waits for the user, holds a result unseen, or failed.</summary>
    public static bool Wanted(StatusMark mark) => mark is StatusMark.YourTurn or StatusMark.NeedsYou;

    /// <summary>
    /// A state's place in a summary of several, the most urgent highest. <see cref="PaneState"/>'s own order has Attention above
    /// Error, the reverse of their colors, so a yellow dot could stand over a session that failed; here a failure is above it.
    /// </summary>
    public static int Rank(PaneState state) => state switch
    {
        PaneState.Blocked => 5,
        PaneState.Error => 4,
        PaneState.Attention => 3,
        PaneState.Done => 2,
        PaneState.Working => 1,
        _ => 0
    };

    /// <summary>The state that stands for several: the most urgent; idle for none.</summary>
    public static PaneState MostUrgent(IEnumerable<PaneState> states)
    {
        ArgumentNullException.ThrowIfNull(states);
        var most = PaneState.Idle;
        foreach (var state in states) if (Rank(state) > Rank(most)) most = state;
        return most;
    }

    /// <summary>
    /// What a folded workspace's row says beside its tab count: only what is out of the ordinary, in the words of its most urgent
    /// session, and how many are so ("2 waiting", "1 failed", "1 done"); null when nothing is. The mark is that session's.
    /// </summary>
    public static (string Text, StatusMark Mark)? Exception(IReadOnlyCollection<PaneState> sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        return MostUrgent(sessions) switch
        {
            PaneState.Blocked => (Waiting(sessions), StatusMark.NeedsYou),
            PaneState.Error => (Failed(sessions), StatusMark.NeedsYou),
            PaneState.Attention => (Waiting(sessions), StatusMark.YourTurn),
            PaneState.Done => (Done(sessions), StatusMark.YourTurn),
            _ => null
        };
    }

    /// <summary>Every state worth naming among a workspace's sessions, for its tooltip and accessibility name: "2 waiting, 1 failed, 1 working"; empty for none.</summary>
    public static string Summary(IReadOnlyCollection<PaneState> sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        var parts = new List<string>();
        if (sessions.Any(IsWaiting)) parts.Add(Waiting(sessions));
        if (sessions.Contains(PaneState.Error)) parts.Add(Failed(sessions));
        if (sessions.Contains(PaneState.Done)) parts.Add(Done(sessions));
        if (sessions.Count(state => state == PaneState.Working) is > 0 and var working) parts.Add(working + " working");
        return string.Join(", ", parts);
    }

    /// <summary>A folder's open sessions in words, for its badge's tooltip and its row's accessibility name: "3 sessions: 1 waiting, 1 working"; empty for none.</summary>
    public static string Count(IReadOnlyCollection<PaneState> sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        if (sessions.Count == 0) return "";
        return sessions.Count + (sessions.Count == 1 ? " session" : " sessions") + (Summary(sessions) is { Length: > 0 } states ? ": " + states : "");
    }

    /// <summary>
    /// The status bar's words for the whole window: how many sessions run, then each state worth naming among them, and the
    /// current workspace's tabs: "16 running · 2 working · 2 waiting · 1 failed · 4 tabs".
    /// </summary>
    /// <param name="running">Sessions whose process runs.</param>
    /// <param name="sessions">Every session's state (<see cref="SessionState"/>).</param>
    public static string Line(int running, IReadOnlyCollection<PaneState> sessions, int tabs)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        var parts = new List<string>();
        if (running > 0) parts.Add(running + " running");
        if (sessions.Count(state => state == PaneState.Working) is > 0 and var working) parts.Add(working + " working");
        if (sessions.Any(IsWaiting)) parts.Add(Waiting(sessions));
        if (sessions.Contains(PaneState.Error)) parts.Add(Failed(sessions));
        if (sessions.Contains(PaneState.Done)) parts.Add(Done(sessions));
        parts.Add(tabs + (tabs == 1 ? " tab" : " tabs"));
        if (running == 0) parts.Add("nothing running");
        return string.Join(" · ", parts);
    }

    /// <summary>The words for a window where nothing is asked of the user.</summary>
    public const string AllCaughtUp = "All caught up";

    /// <summary>
    /// Whether the window may say so: sessions run, and none of them, nor one that ended, waits, failed or has a result not yet seen. One
    /// still working asks for nothing.
    /// </summary>
    public static bool CaughtUp(int running, IReadOnlyCollection<PaneState> sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        return running > 0 && !sessions.Any(state => IsWaiting(state) || state is PaneState.Error or PaneState.Done);
    }

    private static bool IsWaiting(PaneState state) => state is PaneState.Blocked or PaneState.Attention;
    private static string Waiting(IEnumerable<PaneState> sessions) => sessions.Count(IsWaiting) + " waiting";
    private static string Failed(IEnumerable<PaneState> sessions) => sessions.Count(state => state == PaneState.Error) + " failed";
    private static string Done(IEnumerable<PaneState> sessions) => sessions.Count(state => state == PaneState.Done) + " done";
}
