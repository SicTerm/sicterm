using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Sic.Core.Appearance;
using Sic.Core.Sessions;
using Sic.Core.Shell;
using Sic.Core.State;
using Sic.Core.Teams;

namespace Sic.App;

/// <summary>
/// Clean Copy: an agent's finished reply on the clipboard, as its own record of the conversation has it and never as the screen shows it. What counts as finished
/// is <see cref="FinishedReplyReader"/>'s, the formats are <see cref="CleanCopy"/>'s, and the replies copied lately are kept in memory by <see cref="RecentCopies"/>.
/// Copies of a selection, of a program's and of anything else go their own way and are not seen here.
/// </summary>
internal sealed partial class MainWindow
{
    private const string CopyGlyph = "\uE8C8", MoreGlyph = "\uE712";
    private const string CopyReplyKeys = "Ctrl+Shift+Y";

    /// <summary>The replies copied in this window, until it closes.</summary>
    private readonly RecentCopies _recentCopies = new();

    /// <summary>Counts the copies asked for: one that is still being read when another is asked for is not made.</summary>
    private long _copyAsked;

    /// <summary>Each reply that comes to Team Comms is noted with the conversation it was written in, so that a copy of it goes when that conversation is deleted.</summary>
    private void WireCommsCopies() => _comms.ConversationOf = ConversationOfChild;

    private void WireCleanCopy(SessionPane pane)
    {
        pane.CopyReplyRequested += async source => await CopyReplyAsync(source);
        pane.AddingCopyItems += AddCopyItems;
    }

    // ---- the menu ----

    /// <summary>The pane's reply with its formatting, and one list with the rest. A shell has neither.</summary>
    private void AddCopyItems(SessionPane source, MenuFlyout menu)
    {
        if (source.Descriptor.AgentId == "shell") return;
        var linked = source.Descriptor is { SessionId: not null, RemovedFromSicTerm: false };
        var copy = CopyItem("Copy last reply", () => CopyReplyAsync(source));
        copy.Icon = new FontIcon { Glyph = CopyGlyph, FontFamily = Theme.Icons };
        copy.KeyboardAcceleratorTextOverride = CopyReplyKeys;
        copy.IsEnabled = linked;
        ToolTipService.SetToolTip(copy, "Copy the last completed reply with formatting.");
        menu.Items.Add(copy);
        menu.Items.Add(MoreCopyItem(source, linked));
    }

    /// <summary>The other formats, and the replies copied lately as they are when the menu opens. The latter are any pane's, so they are there in one that is not linked too.</summary>
    private MenuFlyoutSubItem MoreCopyItem(SessionPane source, bool linked)
    {
        var more = new MenuFlyoutSubItem { Text = "More copy options", Icon = new FontIcon { Glyph = MoreGlyph, FontFamily = Theme.Icons } };
        var markdown = CopyItem("Copy last reply as Markdown", () => CopyReplyAsync(source, CleanCopyFormat.Markdown));
        var plain = CopyItem("Copy last reply as plain text", () => CopyReplyAsync(source, CleanCopyFormat.Plain));
        markdown.IsEnabled = plain.IsEnabled = linked;
        more.Items.Add(markdown);
        more.Items.Add(plain);
        more.Items.Add(new MenuFlyoutSeparator());
        var kept = _recentCopies.Entries;
        if (kept.Count > 0)
        {
            more.Items.Add(new MenuFlyoutItem { Text = "Recent copies", IsEnabled = false });
            foreach (var entry in kept)
            {
                var again = CopyItem(entry.Agent + " · " + CleanCopy.Preview(entry.Markdown, 48), () => CopyAgainAsync(entry.Id));
                ToolTipService.SetToolTip(again, "Copied " + entry.CopiedAt.ToLocalTime().ToString("t"));
                more.Items.Add(again);
            }
            more.Items.Add(new MenuFlyoutSeparator());
            var clear = new MenuFlyoutItem { Text = "Clear recent copies" };
            clear.Click += (_, _) => _recentCopies.Clear();
            more.Items.Add(clear);
        }
        var keep = new ToggleMenuFlyoutItem { Text = "Keep recent copies", IsChecked = _recentCopies.Enabled };
        keep.Click += (_, _) => _recentCopies.Enabled = keep.IsChecked;
        ToolTipService.SetToolTip(keep, "Replies you copy stay here for up to 30 minutes, in memory only. Turning this off clears existing entries.");
        more.Items.Add(keep);
        return more;
    }

    private static MenuFlyoutItem CopyItem(string text, Func<Task> copy)
    {
        var item = new MenuFlyoutItem { Text = text };
        // Each says itself what went wrong.
        item.Click += async (_, _) => await copy();
        return item;
    }

    // ---- a pane's reply ----

    /// <summary>
    /// Copies the newest finished reply of the pane's conversation. With a newer turn that has none (it runs, failed or was stopped), the notice says the reply is
    /// an earlier one. Nothing is started for it: no agent, and no distribution that is stopped.
    /// </summary>
    private Task CopyReplyAsync(SessionPane pane, CleanCopyFormat format = CleanCopyFormat.Formatted) => CopyingAsync(async copying =>
    {
        var agent = AgentName(pane.Descriptor.AgentId);
        var (read, refused) = await FinishedReplyOfAsync(pane);
        if (!copying.IsNewest(this)) return;
        if (read is not { Found: { Replies: [var reply, ..] } found }) { NotifyBriefly("Not copied", refused); return; }
        var earlier = !found.NewerWorkInProgress ? null : "The newest turn has no finished reply. This one is from before it" + (reply.EndedAt is { } ended ? ", " + ended.ToLocalTime().ToString("g") : "") + ".";
        // It was read where its agent keeps it, just now: a deletion before that is over.
        _recentCopies.Returned(read.Origin.Key!);
        await PutReplyAsync(copying, read.Origin with { Agent = agent }, reply.Markdown, format, earlier, reply.Woken ? "It answers a wake from SicTerm." : null);
    });

    /// <summary>Where a reply that is being copied is from.</summary>
    /// <param name="Key">Its conversation, as the catalog names it; null when that is not known for certain, and the copy is then not kept.</param>
    /// <param name="Stands">Whether the reply may still be copied: asked on the window's thread right before it goes on the clipboard, with nothing awaited between that and what is kept of it.</param>
    /// <param name="Exists">Whether the catalog still has the conversation, asked on another thread once the reply is ready; null when there is nothing to ask.</param>
    private sealed record CopyOrigin(string? Key, string Agent, Func<bool> Stands, Func<bool>? Exists = null);

    private sealed record ReplyRead(FinishedReplyResult Found, CopyOrigin Origin);

    /// <summary>
    /// The newest finished reply of the conversation the pane is in, or why there is none. A pane with a terminal has to be known to be in that conversation, before the
    /// read and after it (<see cref="Sic.Core.Consult.PaneProof"/>); one that was not resumed has its saved conversation checked as a resume checks it.
    /// </summary>
    private async Task<(ReplyRead? Read, string Refused)> FinishedReplyOfAsync(SessionPane pane)
    {
        const string uncertain = "It is not known for certain which conversation the pane is in now.";
        var (saved, stamp) = (pane.Descriptor, pane.CurrentStamp);
        if (saved.AgentId == "shell") return (null, "The pane is a terminal, with no agent in it.");
        if (saved.SessionId is not { } session) return (null, "The pane is not linked to a saved conversation.");
        if (saved.RemovedFromSicTerm) return (null, "The conversation was removed in its agent and from SicTerm.");
        if (_preferences.Agents.FirstOrDefault(each => each.Id == saved.AgentId) is not { } agent) return (null, "SicTerm has no agent " + AgentName(saved.AgentId) + ".");
        agent = agent with { HistoryDirectory = saved.HistoryDirectory };
        var key = TabLabels.Key(saved.AgentId, session);
        var header = await Task.Run(() => _catalog.GetHeader(key));
        // Before anything of it is looked at, by the check of a resume too: a look at a distribution's share would start one that is stopped.
        if (agent.Host is null && !FinishedReplyReader.MayLook(saved.HistoryDirectory, header)) return (null, "The conversation's history is in a WSL distribution, reached from Windows. A copy does not start one.");
        var running = pane.Terminal is not null;
        // In the same run and conversation, with nothing newly asked in it, and the conversation not deleted.
        bool Stands() => pane.IsCurrentStamp(stamp) && pane.Descriptor is { RemovedFromSicTerm: false } now && now.AgentId == saved.AgentId && now.SessionId == session
            && running == (pane.Terminal is not null) && (!running || pane.Proof.Holds(session));
        if (running)
        {
            if (!pane.Proof.Names(session)) return (null, uncertain);
            // The conversation's own messages are read only where what is known of the pane does not say it.
            if (!pane.Proof.Holds(session) && !await ConfirmAsync(pane, saved, session, await PaneMessagesAsync(agent, saved, session), stamp)) return (null, uncertain);
        }
        else
        {
            var verdict = agent.Host is null ? await Task.Run(() => FinishedReplyReader.Check(agent, header, session)) : await _hostHistory.CheckAsync(agent, header, session, _lifetime.Token);
            if (verdict != ResumeVerdict.Ready)
                return (null, verdict switch
                {
                    ResumeVerdict.SourceMissing or ResumeVerdict.SessionMissing => "The saved conversation was not found in its agent's history.",
                    ResumeVerdict.IdentityChanged => "The saved conversation's file now holds a different session.",
                    ResumeVerdict.RemovedInAgent => "The conversation was removed in its agent.",
                    ResumeVerdict.Offline => HostWords(agent.Host) + " is not connected.",
                    _ => "The saved conversation could not be read just now."
                });
        }
        var found = agent.Host is null
            ? await Task.Run(() => FinishedReplyReader.Read(agent.ToolId, saved.HistoryDirectory, session, header?.SourcePath, cancellationToken: _lifetime.Token))
            : await _hostHistory.FinishedRepliesAsync(agent, header ?? new(agent.Id, session, "", null, default, default, "", saved.HistoryDirectory, ""), cancellationToken: _lifetime.Token);
        // What was read may not be the pane's newest.
        if (!Stands()) return (null, "The pane went on while its conversation was read.");
        if (found.Status == FinishedReplyStatus.Ready)
        {
            // A distribution's times are of its own clock.
            if (agent.Host is { } on && _bridges.ClockOf(on)?.Best is { } clock)
                found = found with { Replies = [.. found.Replies.Select(reply => reply with { EndedAt = reply.EndedAt - TimeSpan.FromMicroseconds(clock.Offset) })] };
            return (new(found, new(key, "", Stands, header is null ? null : () => _catalog.GetHeader(key) is not null)), "");
        }
        return (null, found.Status switch
        {
            FinishedReplyStatus.None => found.HasEarlier ? "The newest part of the conversation has no finished reply." : "The conversation has no finished reply yet.",
            FinishedReplyStatus.Missing => "The conversation was not found in its agent's history.",
            FinishedReplyStatus.Offline => HostWords(agent.Host) + " is not connected.",
            FinishedReplyStatus.TooLong => "The reply is longer than " + HostWords(agent.Host) + " can pass on.",
            _ => "The conversation could not be read just now."
        });
    }

    private static string HostWords(Sic.Core.Hosts.HostTarget? host) => host?.Name ?? "This PC";

    // ---- a reply in Team Comms ----

    /// <summary>The Copy of a reply's card; null for any other card. It is off when only a part of the reply is left.</summary>
    private FrameworkElement? CommsCopyButton(CommsEntry entry)
    {
        if (entry.Kind != CommsKind.Reply || string.IsNullOrWhiteSpace(entry.Text)) return null;
        var there = WholeReply(entry) is not null;
        var tip = there ? "Copy reply" : "Only the start of this reply is kept, so it cannot be copied whole";
        var copy = _theme.IconButton(CopyGlyph, tip, 20, 11);
        AutomationProperties.SetName(copy, "Copy reply");
        copy.IsEnabled = there;
        copy.Click += async (_, _) => await CopyCommsReplyAsync(entry);
        if (there) return copy;
        // A button that is off shows no tooltip of its own.
        var place = new Border { Child = copy, Background = _theme.Transparent, VerticalAlignment = VerticalAlignment.Center };
        ToolTipService.SetToolTip(place, tip);
        return place;
    }

    private string? WholeReply(CommsEntry entry) => CommsReply.Whole(entry, _paneTeams.GetValueOrDefault(entry.ChildId)?.Turns?.Turns);

    private Task CopyCommsReplyAsync(CommsEntry entry) => CopyingAsync(async copying =>
    {
        if (WholeReply(entry) is not { } whole) { NotifyBriefly("Not copied", "Only the start of this reply is still kept."); return; }
        var agent = _commsAgents.GetValueOrDefault(entry.ChildId) is { Length: > 0 } id ? TeamAgentName(id) : entry.Role;
        // The conversation it was written in, never the one its pane is in now. One deleted before leaves the card, which may be copied and is not kept.
        var key = entry.Origin?.Conversation;
        var deleted = key is not null && _recentCopies.IsDeleted(key);
        await PutReplyAsync(copying, new(key, agent, () => key is null || _recentCopies.IsDeleted(key) == deleted), whole, CleanCopyFormat.Formatted);
    });

    /// <summary>
    /// The conversation a sub-agent's pane is in, for certain: the one the pane is linked to, where the transcript its replies are read from is that conversation's, or,
    /// with no transcript known, where the pane is proved to be in it. Null for any other.
    /// </summary>
    private string? ConversationOfChild(string childId)
    {
        if (PaneById(childId) is not { ConversationKey: { } key, Descriptor.SessionId: { } session } pane || _paneTeams.GetValueOrDefault(childId) is not { } child) return null;
        return (child.Transcript is { } transcript ? string.Equals(transcript.SessionOf(child.Tool), session, StringComparison.OrdinalIgnoreCase) : pane.Proof.Holds(session)) ? key : null;
    }

    // ---- the clipboard ----

    private Task CopyAgainAsync(long id) => CopyingAsync(async copying =>
    {
        if (_recentCopies.Find(id) is not { } copy) { NotifyBriefly("Not copied", "It is no longer among the recent copies."); return; }
        // Cleared, or its conversation deleted, while it is made ready: it is not put back.
        await PutReplyAsync(copying, new(copy.Source, copy.Agent, () => _recentCopies.Find(id) is not null), copy.Markdown, CleanCopyFormat.Formatted);
    });

    /// <summary>One copy under way: which it is, and what the clipboard held as it was asked for.</summary>
    private readonly record struct Copying(long Asked, uint Sequence)
    {
        internal bool IsNewest(MainWindow window) => !window._closing && window._copyAsked == Asked;
        /// <summary>Nothing was asked for or put on the clipboard since, by SicTerm or any other program.</summary>
        internal bool IsWanted(MainWindow window) => IsNewest(window) && ClipboardWrite.Sequence == Sequence;
    }

    private async Task CopyingAsync(Func<Copying, Task> copy)
    {
        if (_closing) return;
        var copying = new Copying(++_copyAsked, ClipboardWrite.Sequence);
        try { await copy(copying); }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Diagnostics.Log("copy reply: " + exception.GetType().Name + ": " + exception.Message);
            if (copying.IsNewest(this)) Notify(InfoBarSeverity.Error, "Not copied", exception.HResult == ClipboardRetry.CantOpen ? "The clipboard is in use by another program." : exception.Message);
        }
    }

    /// <summary>
    /// Puts a reply on the clipboard and, once it is there, among the recent copies. What looks like a key is copied as it was asked for, and kept neither there
    /// nor in the clipboard history of Windows.
    /// </summary>
    /// <param name="earlier">What to say when it is not the newest turn's reply; null when it is.</param>
    /// <param name="note">Anything else there is to say of it.</param>
    private async Task PutReplyAsync(Copying copying, CopyOrigin origin, string reply, CleanCopyFormat format, string? earlier = null, string? note = null)
    {
        const string gone = "The pane went on, or the conversation was deleted, before the reply was ready.";
        var (markdown, content, verdict, exists) = await Task.Run(() =>
        {
            var normalized = CleanCopy.Normalize(reply);
            var (made, looked) = (CleanCopy.Of(normalized, format), CleanCopy.Look(normalized));
            return (normalized, made, looked, origin.Exists?.Invoke() ?? true);
        });
        if (!copying.IsNewest(this)) return;
        // From here to what is kept nothing is awaited, so what is found now holds for both.
        if (!exists || !origin.Stands()) { NotifyBriefly("Not copied", gone); return; }
        var secret = verdict != SecretVerdict.Clear;
        if (!ClipboardWrite.SetFormats(WinRT.Interop.WindowNative.GetWindowHandle(this), content.Text, content.Html, secret, () => copying.IsWanted(this) && origin.Stands()))
        {
            NotifyBriefly("Not copied", origin.Stands() ? "Something else was copied meanwhile." : gone);
            return;
        }
        var outcome = _recentCopies.Record(origin.Key, origin.Agent, markdown, verdict);
        var hidden = verdict switch
        {
            SecretVerdict.Clear when outcome == RecentCopyOutcome.NoSource => "It is not in Recent copies: which conversation it is from is not known for certain.",
            SecretVerdict.Clear when outcome == RecentCopyOutcome.Deleted => "It is not in Recent copies: its conversation was deleted.",
            SecretVerdict.Clear when outcome == RecentCopyOutcome.TooLong => "It is too long to keep in Recent copies.",
            SecretVerdict.Found => "It seems to hold a key or a password, so it is not in Recent copies or the Windows clipboard history.",
            SecretVerdict.Unread => "It could not be checked for keys in time, so it is not in Recent copies or the Windows clipboard history.",
            _ => null
        };
        // What was made, not what was asked for: a long reply may not be had in every format.
        var made = content.Format switch { CleanCopyFormat.Markdown => " as Markdown", CleanCopyFormat.Plain => " as plain text", _ => "" };
        NotifyBriefly((earlier is null ? "Reply copied" : "Earlier reply copied") + made, string.Join(" ", new[] { earlier, note, hidden }.OfType<string>()));
    }
}
