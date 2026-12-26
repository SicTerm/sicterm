using System.Diagnostics;
using Sic.Core.Terminals;

namespace Sic.Core.Agents;

/// <summary>How an agent is asked to end its session.</summary>
public enum ExitStrategy
{
    /// <summary>The line cleared, a command typed, then Enter as its own keystroke (<see cref="AgentExit.SendAsync"/>).</summary>
    SlashCommand,
    /// <summary>
    /// A quit chord pressed twice, a pause apart, and nothing else: no Enter and no line clearing. Grok quits on Ctrl+Q pressed
    /// twice within a second (its keyboard guide, 2.0.25), and its Ctrl+E and Ctrl+U are not line edits.
    /// </summary>
    DoubleChord
}

/// <summary>
/// How SIC asks an agent to end its own session, so it writes its history and releases any "open elsewhere" marker before
/// the console goes away. For <see cref="ExitStrategy.SlashCommand"/>, <see cref="ClearLine"/> empties the input line first:
/// typed onto an unsent draft, the command would be submitted to the model as part of it. Enter goes as its own keystroke
/// after a pause, because Codex reads an Enter that arrives with or right behind typed text as a pasted newline and
/// leaves the command sitting in the box. For <see cref="ExitStrategy.DoubleChord"/>, <see cref="Command"/> is the chord.
/// Withdrawing an unsent line is not exiting: that is <see cref="AgentInput.ClearDraft"/>, which never sends a quit chord.
/// </summary>
/// <param name="Seen">
/// Enter is pressed only while the agent shows the command in its input (<see cref="DrawnText.Input"/>). An agent that asks something has a list in front
/// of its input, which passes over the typed command and takes Enter for the answer it has marked: Codex's offer of an update began an installation that
/// way (0.179, December 23, 2026), and a folder would be trusted or a command allowed by it. Known to hold for Claude Code and Codex, which show what is
/// typed also while they work. How the others draw it is not known: they are given the first Enter unseen, and no other.
/// </param>
public sealed record AgentExit(string ClearLine, string Command, ExitStrategy Strategy = ExitStrategy.SlashCommand, bool Seen = false)
{
    // Ctrl+E then Ctrl+U: end of line, then delete to its start. Escape would interrupt Claude Code or Codex mid-turn.
    internal const string EmacsClear = "\x05\x15";
    // PSReadLine's default Windows edit mode binds Escape to RevertLine and leaves Ctrl+E and Ctrl+U unbound.
    internal const string PowerShellClear = "\x1b";
    /// <summary>Ctrl+Q, Grok's quit key.</summary>
    public const string CtrlQ = "\x11";

    /// <summary>Between the clear and the command.</summary>
    public static readonly TimeSpan ClearPause = TimeSpan.FromMilliseconds(200);
    /// <summary>Between the command and Enter: well past the moment in which an Enter behind typed text is read as part of a paste.</summary>
    public static readonly TimeSpan EnterPause = TimeSpan.FromMilliseconds(500);
    /// <summary>How long after Enter the command is typed anew, for an Enter that still landed as a newline under load.</summary>
    public static readonly TimeSpan EnterRetry = TimeSpan.FromSeconds(2);
    /// <summary>
    /// Between two looks for the command, how many there are each time it is typed, and how often that is: an agent under load draws late, and
    /// one that showed its transcript over its input takes the first keys to close that.
    /// </summary>
    public static readonly TimeSpan LookPause = TimeSpan.FromMilliseconds(400);
    public const int Looks = 4, Tries = 2;
    /// <summary>Between a quit chord's two presses: well inside Grok's one-second window, and long enough to be read as two.</summary>
    public static readonly TimeSpan ChordPause = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Null when the agent has no known exit command. A shell has one only on this PC, where it is PowerShell: whatever runs in the front
    /// of another host's shell would take the keys for its own, so its supervisor ends that one (<see cref="Hosts.HostBridgeManager.EndAsync"/>).
    /// </summary>
    public static AgentExit? For(string agentId, Hosts.HostTarget? host = null) => agentId switch
    {
        // Ends in under a second, with code 0 (agy 1.5.30, December 13, 2026).
        "agy" => new(EmacsClear, "/exit"),
        "claude" => new(EmacsClear, "/exit", Seen: true),
        "codex" => new(EmacsClear, "/quit", Seen: true),
        "opencode" => new(EmacsClear, "/exit"),
        // Grok's /quit may archive a session attached to its dashboard instead of quitting; Ctrl+Q twice quits.
        "grok" => new("", CtrlQ, ExitStrategy.DoubleChord),
        "shell" when host is null or { IsLocal: true } => new(PowerShellClear, "exit"),
        _ => null
    };

    /// <summary>
    /// Asks the agent to exit within <paramref name="budget"/>. A slash command clears the line, types the command and presses Enter. Whether the
    /// command still stands in the agent's input, with no question drawn since, is looked at as that Enter is written (<paramref name="press"/>), and
    /// without it none is. An agent still running <see cref="EnterRetry"/> later is not given Enter again for the same command, which may have
    /// brought up a question by then: the line is cleared and the command typed once more, and only one seen in the input is entered. An agent
    /// that is given none is left running, for its caller to end. A double chord presses the
    /// chord, waits <see cref="ChordPause"/>, presses it again and waits out the budget. Every pause waits on the process, so an
    /// agent that ends early ends the sequence. True when it ended within the budget.
    /// </summary>
    /// <param name="press">Writes Enter if what it is given still holds once nothing else can be written before it (<see cref="ConPtySession.WriteInputGuardedAsync"/>).</param>
    /// <param name="drawn">What the agent draws. It is given all of the agent's output meanwhile.</param>
    /// <param name="blocked">Whether the agent itself reports that it waits for the user (<see cref="OutputWatch.Waits"/>); asked on any thread.</param>
    public async Task<bool> SendAsync(Func<string, Task> write, Func<Func<bool>, Task<GuardedWrite>> press, Func<TimeSpan, Task<bool>> waitForExit, TimeSpan budget, DrawnText drawn,
        Func<bool>? blocked = null)
    {
        var clock = Stopwatch.StartNew();
        TimeSpan Left() => budget > clock.Elapsed ? budget - clock.Elapsed : TimeSpan.Zero;
        if (Strategy == ExitStrategy.DoubleChord)
        {
            await write(Command);
            if (await waitForExit(Left() < ChordPause ? Left() : ChordPause)) return true;
            if (Left() == TimeSpan.Zero) return false;
            await write(Command);
            return await waitForExit(Left());
        }
        var entered = false;
        for (var attempt = 1; attempt <= Tries && Left() > ClearPause + EnterPause; attempt++)
        {
            // Asked something since its Enter: nothing more is typed at that.
            if (entered && (blocked?.Invoke() == true || drawn.Input().Asks)) break;
            drawn.Restart(Command);
            await write(ClearLine);
            // An Enter that landed as a newline left the command on a line above, which the keys reach the second time.
            if (entered) await write(ClearLine);
            if (await waitForExit(ClearPause)) return true;
            // An agent that draws its whole screen at each key draws an earlier line of the conversation that is the command too.
            var before = drawn.Input().Lines;
            drawn.Restart(Command);
            await write(Command);
            if (await waitForExit(EnterPause)) return true;
            var unseen = !Seen && !entered;
            bool Stands() => blocked?.Invoke() != true && (unseen || drawn.Input() is { Asks: false, Settled: true } input && input.Lines > before);
            var pressed = false;
            for (var look = 1; ; look++)
            {
                // One whose write failed on the way may have arrived, and counts as pressed.
                if (Stands() && await press(Stands) != GuardedWrite.RejectedBeforeWrite) { pressed = true; break; }
                if (look == Looks || Left() == TimeSpan.Zero) break;
                if (await waitForExit(Left() < LookPause ? Left() : LookPause)) return true;
            }
            if (!pressed) continue;
            entered = true;
            drawn.Restart(Command);
            if (await waitForExit(Left() < EnterRetry ? Left() : EnterRetry)) return true;
        }
        // One that was given its Enter may still be on its way out.
        return entered && Left() > TimeSpan.Zero && await waitForExit(Left());
    }
}

/// <summary>Keystrokes that edit what is typed in an agent's input box, apart from asking it to exit.</summary>
public static class AgentInput
{
    /// <summary>
    /// What empties an unsent line typed into <paramref name="tool"/>'s input box, as a withdrawn follow-up is taken back; null
    /// where no sequence is known to do only that. Grok has none: its Ctrl+E and Ctrl+U scroll or fold instead, Escape twice may
    /// open its rewind picker, Ctrl+C on a permission card answers it, and Ctrl+Q quits. A caller given null leaves the line
    /// where it is and says so. Never a quit chord. A shell on another host than this PC's Windows is the user's own choice of one, with keys
    /// of their own choosing, so what empties its line is not known either.
    /// </summary>
    public static string? ClearDraft(string tool, Hosts.HostTarget? host = null) => tool switch
    {
        "grok" => null,
        "shell" => host is null or { IsLocal: true } ? AgentExit.PowerShellClear : null,
        _ => AgentExit.EmacsClear
    };
}
