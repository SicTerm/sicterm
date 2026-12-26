using Sic.Core.Agents;

namespace Sic.Core.Teams;

/// <summary>What SicTerm knows of whether a lead's agent loaded SicTerm's tools.</summary>
public enum ToolsVerdict
{
    /// <summary>No hello yet, and the agent is still starting, signing in, or within its grace.</summary>
    Pending,
    /// <summary>The pane's <c>sic mcp</c> said hello over the control pipe with the pane's token.</summary>
    Connected,
    /// <summary>The agent was ready and its grace passed with no hello: its tools did not load.</summary>
    Missing
}

/// <summary>
/// The check that a lead pane's agent actually loaded the MCP server SicTerm attached at launch (<c>sic mcp</c>, or Antigravity's
/// plugin). The server asks SicTerm for the lead's rules as its client initializes it (<see cref="SicCommands.RulesAsync"/>), so
/// the pane's token says hello over the control pipe as <see cref="TeamProtocol.McpClient"/> as soon as the agent loads it; a
/// <c>sic</c> typed in a shell says hello as <see cref="TeamProtocol.CliClient"/> and counts for nothing here.
/// <para>
/// The clock starts when the agent first reports itself ready over OSC 7501 (idle, or done), and only then: a pane still
/// starting, or waiting on a sign-in or a trust question (blocked), is never judged. Once started the clock keeps running
/// through later work; a blocked report pauses it, keeping the grace already used, and the next report that the agent goes on
/// (ready, or working) resumes it with the rest. An agent that loads its servers only for its first turn
/// (<see cref="StartsOnFirstTurn"/>) starts the clock at the end of that turn instead, and keeps it running through every later
/// turn. An agent that reports no state over OSC 7501 is never judged. A hello at any time, before the verdict or after it, is
/// <see cref="ToolsVerdict.Connected"/>.
/// </para>
/// Times are on a monotonic clock (<see cref="Clock"/>), so a change of the PC's wall clock cannot move a deadline.
/// Not thread-safe: the window's thread alone uses it.
/// </summary>
public sealed class TeamToolsCheck(bool startsOnFirstTurn, TimeSpan? grace = null)
{
    /// <summary>Now, on the monotonic clock the check's times are on: time since the PC started, unmoved by wall-clock changes.</summary>
    public static TimeSpan Clock => TimeSpan.FromMilliseconds(Environment.TickCount64);

    /// <summary>How long after the agent is ready its server has to say hello.</summary>
    public static readonly TimeSpan DefaultGrace = TimeSpan.FromSeconds(30);

    /// <summary>The notice in Team Comms, and the Direct switch's tooltip, while the tools are missing.</summary>
    public const string MissingText = "SicTerm tools did not connect in this pane.";

    /// <summary>Team Comms' line when a hello comes after <see cref="MissingText"/>.</summary>
    public const string ConnectedText = "SicTerm tools connected in this pane.";

    /// <summary>The <see cref="CommsEntry.Detail"/> of a <see cref="CommsKind.Tools"/> line: which of the two it is.</summary>
    public const string MissingDetail = "missing", ConnectedDetail = "connected";

    /// <summary>
    /// Whether <paramref name="tool"/> may start its MCP servers only when its first turn needs their tools. Claude Code and Codex
    /// start theirs with the session. OpenCode's servers come from a config layer and Antigravity's from a plugin, and neither has
    /// been measured starting before a first turn, so each is given until that turn ends: a false warning in every such pane would
    /// cost more than a warning that waits for the first turn.
    /// </summary>
    public static bool StartsOnFirstTurn(string tool) => tool is "opencode" or "agy";

    /// <summary>The check for a lead pane of <paramref name="tool"/>.</summary>
    public static TeamToolsCheck For(string tool) => new(StartsOnFirstTurn(tool));

    public TimeSpan Grace { get; } = grace ?? DefaultGrace;

    /// <summary>The agent may start its servers only for its first turn.</summary>
    public bool LazyStart { get; } = startsOnFirstTurn;

    public ToolsVerdict Verdict { get; private set; }

    /// <summary>The clock has started: the agent was ready (for a lazy agent, its first turn ended). It stays started.</summary>
    public bool Started { get; private set; }

    /// <summary>Whether the clock runs now: started, and not paused on a prompt.</summary>
    public bool Running => _runningSince is not null;

    /// <summary>When <see cref="Evaluate"/> would find the tools missing, on <see cref="Clock"/>; null once judged, or while the clock is stopped or paused.</summary>
    public TimeSpan? DueAt => Verdict == ToolsVerdict.Pending && _runningSince is { } since ? since + (Grace - _used) : null;

    /// <summary>The grace used before the clock last paused.</summary>
    private TimeSpan _used;
    /// <summary>When the clock last started or resumed; null while it is stopped or paused.</summary>
    private TimeSpan? _runningSince;
    private bool _worked;

    /// <summary>The agent reported <paramref name="state"/> for itself (OSC 7501's root record) at <paramref name="now"/>. True when <see cref="DueAt"/> changed.</summary>
    public bool Reported(ProgramState state, TimeSpan now)
    {
        if (Verdict != ToolsVerdict.Pending) return false;
        var before = DueAt;
        switch (state)
        {
            case ProgramState.Blocked:
                // A sign-in, a trust question, a permission: the user is wanted, and the clock waits for them, keeping what it used.
                if (_runningSince is { } since) _used += now - since;
                _runningSince = null;
                break;
            case ProgramState.Working:
                _worked = true;
                // The agent goes on, a prompt answered: a started clock resumes. Before it starts, a lazy agent's first turn is under way.
                if (Started) _runningSince ??= now;
                break;
            case ProgramState.Idle or ProgramState.Done:
                if (Started || !LazyStart || _worked)
                {
                    Started = true;
                    _runningSince ??= now;
                }
                break;
        }
        return DueAt != before;
    }

    /// <summary>The pane's server said hello. True when it clears a <see cref="ToolsVerdict.Missing"/> verdict.</summary>
    public bool Hello()
    {
        var cleared = Verdict == ToolsVerdict.Missing;
        Verdict = ToolsVerdict.Connected;
        _runningSince = null;
        return cleared;
    }

    /// <summary>Judges the check at <paramref name="now"/>, on <see cref="Clock"/>. True when it has just found the tools missing.</summary>
    public bool Evaluate(TimeSpan now)
    {
        if (DueAt is not { } due || now < due) return false;
        Verdict = ToolsVerdict.Missing;
        return true;
    }
}
