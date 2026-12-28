using System.Diagnostics;
using Sic.Core.Agents;
using Sic.Core.Appearance;
using Sic.Core.Consult;
using Sic.Core.State;
using Sic.Core.Teams;
using Sic.Core.Terminals;

namespace Sic.App;

/// <summary>
/// Insert selection into: text picked in one pane's terminal goes into the prompt of another pane's agent, as it is and unsent. Which panes are
/// offered, what goes in and why something does not are Sic.Core's (<see cref="SendSelection"/>); this reads the panes, goes there and puts it in.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>How long a prompt that takes no paste yet is waited for: a pane whose terminal is only now loading, with all its output to show, and any other.</summary>
    private static readonly TimeSpan PromptOfLoading = TimeSpan.FromSeconds(8), PromptOfShown = TimeSpan.FromSeconds(1);

    /// <summary>The least a page is given to answer, busy as it may be with output it was sent before.</summary>
    private static readonly TimeSpan PageAnswer = TimeSpan.FromSeconds(3);

    /// <summary>How long the target's transcript may take to say whether a question is open.</summary>
    private static readonly TimeSpan QuestionRead = TimeSpan.FromSeconds(2);

    private void WireSendSelection(SessionPane pane)
    {
        pane.SendTargets = SendTargetsOf;
        pane.SendSelectionRequested += async (source, place, picked) => await InsertSelectionAsync(source, place, picked);
    }

    private SendOffer SendTargetsOf(SessionPane source)
    {
        var homes = _workspaces.Select(workspace => workspace.Home).ToList();
        var menu = SendSelection.Menu(source.Descriptor.Id, [.. _workspaces.Select(workspace => new SendWorkspace(WorkspaceName(workspace),
            [.. HostsOf(workspace).Select(host => new SendTab(TabLabels.TruncateWords(HostLabel(host), 28), [.. host.Panes.Select(SendPaneOf)]))], Workspaces.Where(workspace.Home, homes)))]);
        return new(menu, _workspaces.SelectMany(HostsOf).SelectMany(host => host.Panes).ToDictionary(pane => pane.Descriptor.Id, pane => new SendPlace(pane, pane.Terminal, pane.CurrentRunKey)));
    }

    /// <summary>The pane as it is now.</summary>
    private SendPane SendPaneOf(SessionPane pane)
    {
        var turns = _paneTeams.GetValueOrDefault(pane.Descriptor.Id)?.Turns;
        // One whose lead has closed is the user's alone.
        var led = LeadIdOf(pane) is { } lead && PaneById(lead) is not null && (turns?.Control ?? pane.Descriptor.Team?.Control) != ChildControl.User;
        return new(pane.Descriptor.Id, TabLabels.TruncateWords(pane.Label, 48), Theme.PaneAgentName(pane.Descriptor, _preferences.Agents), Shell: pane.Descriptor.AgentId == "shell",
            Running: pane is { IsRunning: true, Status: not PaneStatus.Starting } && !Leaving(pane) && !CloseDecided(pane),
            Blocked: pane.PresenceState == PaneState.Blocked || pane.Presence.Reported == ProgramState.Blocked || turns?.State == ChildState.Blocked, LeadControlled: led);
    }

    /// <summary>
    /// Shows the pane that was chosen and puts the picked text in its prompt, where the cursor is, whatever is typed there already. What
    /// speaks against it is looked at before the pane is shown, and again as the text is written. Nothing is tried a second time by itself.
    /// </summary>
    private async Task InsertSelectionAsync(SessionPane source, SendPlace place, Task<string> picked)
    {
        string? refused;
        var shown = false;
        var (target, terminal, run) = place;
        var (sourceId, targetId) = (source.Descriptor.Id, target.Descriptor.Id);
        try
        {
            (var text, refused) = SendSelection.Prepare(await picked);
            string? Off(bool? asks = false) => SendSelection.Refusal(sourceId, terminal is not null && PaneById(targetId) == target && target.Terminal == terminal && target.IsCurrentRun(run) ? SendPaneOf(target) : null, asks);
            refused ??= Off();
            if (refused is null)
            {
                // A tab started in the background loads its terminal only as it is shown, and that then goes through the output kept for it.
                var patience = terminal!.Ready.IsCompletedSuccessfully ? PromptOfShown : PromptOfLoading;
                var waited = Stopwatch.StartNew();
                GoToPane(target);
                shown = true;
                refused = await InsertWhenReadyAsync(target, terminal, text, Off, () => patience - waited.Elapsed);
            }
            // As the menu closed, the keyboard may have gone back to where it was opened.
            if (refused is null && !_closing && _activePane == target && !target.HoldsKeys()) target.FocusInput();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Diagnostics.Log("insert selection: " + exception.Message);
            refused = shown ? SendSelection.NotTaken : "The selection could not be read.";
        }
        if (refused is null || _closing) return;
        NotifyBriefly(SendSelection.NoticeTitle(refused), refused);
        if (!shown && _activePane == source && source.Terminal is { IsRunning: true } from) _ = source.ReturnKeyboardAsync(from);
    }

    /// <summary>
    /// Puts the text in the prompt of a pane that is shown, once it takes pastes; why not, when it does not in the time <paramref name="left"/> gives.
    /// </summary>
    private async Task<string?> InsertWhenReadyAsync(SessionPane target, TerminalView terminal, string text, Func<bool?, string?> off, Func<TimeSpan> left)
    {
        var agent = Theme.PaneAgentName(target.Descriptor, _preferences.Agents);
        try { await terminal.WaitForPageAsync(_lifetime.Token).WaitAsync(left() is var most && most > TimeSpan.Zero ? most : TimeSpan.Zero); }
        catch (TimeoutException) { return SendSelection.NoPrompt(agent); }
        // OpenCode's prompt is on a screen of its own; before it is drawn, text would go to nothing (ConsultInsert.ByHand).
        var onOwnScreen = ToolOfAgent(target.Descriptor.AgentId) == "opencode";
        string? refused = null;
        var asked = target.CurrentStamp;
        // Asked with the text next to be written, and nothing able to come before it. The transcript is read here and not sooner, so its answer is of
        // now and of the conversation the pane is in now, and the rest is looked at after it, in one go with the answer.
        async Task<bool> AllowedAsync()
        {
            refused = off(false) ?? off(await AsksOpenAsync(target));
            asked = target.CurrentStamp;
            return refused is null;
        }
        // And once the page has made the paste. What the transcript said is of that conversation alone.
        bool Still() => (refused = off(target.IsCurrentStamp(asked) ? false : null)) is null;
        // And right before it is written, off the window's thread: the stamp is safe from any, where the rest is not.
        bool Current() => target.IsCurrentStamp(asked);
        while (true)
        {
            if (off(false) is { } why) return why;
            var last = left() <= TimeSpan.Zero;
            // Until the time is up only as a paste: one line could go in without, but a prompt still on its way might lose it.
            TimeSpan Patience() => left() is var rest && rest > PageAnswer ? rest : PageAnswer;
            // Looked at first without holding up the pane's input, which waiting for a prompt otherwise would.
            var came = await terminal.ProbeInsertAsync(text, Patience(), onOwnScreen, onlyPaste: !last);
            if (came == ExactInsert.Ready) came = await terminal.InsertExactAsync(text, AllowedAsync, Still, Current, Patience(), onOwnScreen, onlyPaste: !last);
            switch (came)
            {
                case ExactInsert.Inserted: return null;
                case ExactInsert.Refused: return refused ?? SendSelection.NotTaken;
                case ExactInsert.Waits: return off(true) ?? SendSelection.NotTaken;
                case ExactInsert.Unconfirmed: return SendSelection.Unconfirmed;
                case ExactInsert.NoScreen when last: return SendSelection.NoPrompt(agent);
                case ExactInsert.NoPaste when last: return SendSelection.NoPaste(agent);
                case ExactInsert.Changed when last: return SendSelection.NotTaken;
                case ExactInsert.NoScreen or ExactInsert.NoPaste or ExactInsert.Changed: await Task.Delay(100, _lifetime.Token); break;
                default: return off(false) ?? SendSelection.NotTaken;
            }
        }
    }

    /// <summary>
    /// Whether the pane's agent has a question of its own open, which Claude Code, Codex and Antigravity do not always report; null when its conversation has
    /// a transcript that does not say. False where none is to be read: another agent, whose own report is all there is, or no conversation known to be the pane's.
    /// The answer is of the conversation the pane is in as this returns.
    /// </summary>
    private async Task<bool?> AsksOpenAsync(SessionPane pane)
    {
        var reading = Stopwatch.StartNew();
        while (true)
        {
            var (saved, stamp) = (pane.Descriptor, pane.CurrentStamp);
            var tool = ToolOfAgent(saved.AgentId);
            // A link that is a guess may be of another conversation, whose question is not this pane's.
            if (!TranscriptTail.Asks(tool) || saved.SessionId is not { } session || !pane.Proof.Names(session)) return false;
            bool? asks = null;
            var left = QuestionRead - reading.Elapsed;
            try
            {
                var (found, shown) = await QuestionOpenAsync(tool, saved, session).WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero);
                asks = ConsultInsert.Asks(tool, found, shown, pane.Presence.Reporting, pane.Proof.IsEmpty);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or TeamRefusal or TimeoutException) { }
            var same = pane.IsCurrentStamp(stamp) && (pane.Descriptor.AgentId, pane.Descriptor.HistoryDirectory) == (saved.AgentId, saved.HistoryDirectory);
            if (same && asks is not null) return asks;
            // A record still being written tells nothing for a moment, as a busy agent's often are, and another conversation has its own transcript.
            if (reading.Elapsed + TimeSpan.FromMilliseconds(100) >= QuestionRead) return null;
            await Task.Delay(100, _lifetime.Token);
        }
    }
}
