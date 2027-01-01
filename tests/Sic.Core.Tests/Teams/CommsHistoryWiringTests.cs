using Xunit;

namespace Sic.Core.Tests;

/// <summary>The window has no tests of its own, so when it writes, deletes and puts back Team Comms is read from its source.</summary>
public sealed class CommsHistoryWiringTests
{
    private static string App(string file) => File.ReadAllText(RigExclusionTests.Repo("src", "Sic.App", file)).ReplaceLineEndings("\n");

    /// <summary>A member's source, from its first line to its last.</summary>
    private static string Member(string source, string start)
    {
        var at = source.IndexOf(start, StringComparison.Ordinal);
        Assert.True(at >= 0, start);
        return source[at..source.IndexOf("\n    }\n", at, StringComparison.Ordinal)];
    }

    private static void InOrder(string source, params string[] parts)
    {
        var at = 0;
        foreach (var part in parts)
        {
            var next = source.IndexOf(part, at, StringComparison.Ordinal);
            Assert.True(next >= 0, "Not there, or not in its place: " + part);
            at = next + part.Length;
        }
    }

    /// <summary>A quit closes every pane, and so every team: it is no reason to delete anything.</summary>
    [Fact]
    public void AQuitDeletesNoHistory()
    {
        var record = App("MainWindow.TeamRecord.cs");
        Assert.Contains("private bool RecordsHeld => _teamRecordsFrozen || _exitDecided || _closing;", record);
        Assert.Contains("if (!RecordsHeld) _commsJournal.Delete(closed.LeadId);", Member(record, "private void CloseMembership(string paneId)"));
        // Nowhere else is a team's file deleted.
        var all = Directory.GetFiles(RigExclusionTests.Repo("src", "Sic.App"), "MainWindow*.cs", SearchOption.AllDirectories).Sum(path => File.ReadAllText(path).Split("_commsJournal.Delete(").Length - 1);
        Assert.Equal(1, all);
    }

    /// <summary>With no sub-agent's pane open there is no record to save, and a lead's lines are written all the same.</summary>
    [Fact]
    public void AQuitWritesTheLastLinesFirst()
    {
        var record = App("MainWindow.TeamRecord.cs");
        var freeze = Member(record, "private void FreezeTeamRecords()");
        InOrder(freeze, "if (_teamRecordsFrozen) { FlushComms(); return; }", "NoteTeamRecords(lead)", "_teamRecordsFrozen = true;", "FreezeComms();", "if (!AllPanes.Any(pane => pane.Descriptor.Team is not null)) return;");
        Assert.Equal(2, freeze.Split("return;").Length - 1);
        InOrder(Member(App("MainWindow.CommsHistory.cs"), "private void FreezeComms()"), "_commsJournal.Freeze();", "FlushComms();");
        InOrder(Member(record, "private void ThawTeamRecords()"), "_teamRecordsFrozen = false;", "_commsJournal.Thaw();");
        Assert.Contains("FlushComms();", Member(App("MainWindow.Saves.cs"), "private void FlushState()"));
    }

    [Fact]
    public void TheLinesAreBackOnceTheirPanesAre()
    {
        InOrder(App("MainWindow.cs"), "WireCommsCopies();", "StartCommsHistory();", "RestoreLayout(_layoutStore.Load(", "RestoreCommsHistory();");
        var history = App("MainWindow.CommsHistory.cs");
        Assert.Contains("catch (Exception exception) when (exception is not OutOfMemoryException)", Member(history, "private void RestoreCommsHistory()"));
        var restore = Member(history, "private void RestoreComms(string leadId");
        InOrder(restore, "_commsJournal.LeaveAlone(leadId);", "if (saved?.Without(deleted, without).ToEntries() is not { Count: > 0 } entries) return;", "var open = children.Select(pane => pane.Descriptor.Id).ToList();", "_commsJournal.Restore(saved, open);", "_comms.Restore(leadId, entries);", "_commsAgents", "_teamMembers.Restore(leadId, lead is not null,", "_orphans[");
        // They are no news.
        Assert.DoesNotContain("_commsUnseen", history);
    }

    /// <summary>A purge may not have been done before SicTerm closed, so the catalog says what was deleted, before a line is shown. Where it cannot be asked, none is.</summary>
    [Fact]
    public void WhatWasDeletedIsAskedBeforeALineIsBack()
    {
        var history = App("MainWindow.CommsHistory.cs");
        Assert.Contains("{ Deleted = _catalog.DeletedKeys };", Member(history, "private void StartCommsHistory()"));
        InOrder(Member(history, "private void RestoreCommsHistory()"), "LikelyConversationOf(pane)", "_catalog.DeletedKeys(files.SelectMany(", "_commsJournal.LeaveAlone(lead); throw;", "RestoreComms(lead, load, deleted, without,",
            "_commsJournal.Purge(deleted, without);", "_commsJournal.PurgeEarlier();", "_commsJournal.Prune(leads);");
    }

    /// <summary>Whatever else the window does of a deletion depends on whether it closes; this does not.</summary>
    [Fact]
    public void ADeletedConversationsLinesGoInAQuitToo()
    {
        InOrder(Member(App("MainWindow.RemovedSessions.cs"), "private void ForgetDeleted("), "PurgeComms(gone);", "if (_closing) return;");
        // The close follows the last deletions before it writes for the last time.
        InOrder(Member(App("MainWindow.Close.cs"), "private async Task CloseAsync("), "DrainDropped();", "FlushState();", "pane.DisposeAsync()", "_commsJournal?.Dispose();", "Close();");
    }

    /// <summary>A line goes with the conversations it was said in, so both are noted with it, and at the latest as a pane leaves one: by then nothing else may tell.</summary>
    [Fact]
    public void ALineIsNotedWithTheConversationsItWasSaidIn()
    {
        var history = App("MainWindow.CommsHistory.cs");
        var keep = Member(history, "private void KeepComms(");
        Assert.Contains("ConversationOfLead(leadId), entry.ChildId == leadId ? null : ConversationOfChild(entry.ChildId));", keep);
        // Those that closed long ago are not named with each line.
        Assert.Contains("_teamMembers.OpenMembersOf(leadId)", keep);
        InOrder(Member(history, "private string? ConversationOfLead("), "team.Transfer is { IsPending: true }) return null;", ".Told(team.Carrier, LeadIsIn(leadId))");
        InOrder(Member(App("MainWindow.TeamRejoin.cs"), "private void KeepRecord("), "NoteCommsConversation(pane, leaves: true);", "return;");
        InOrder(App("MainWindow.Start.cs"), "KeepRecord(pane);", "pane.UpdateIdentity(renewed);", "LeaveTeam(pane);");
        InOrder(App("MainWindow.Teams.cs"), "KeepClosed(source);", "CloseMembership(id);");
        InOrder(Member(App("MainWindow.LeadContinuation.cs"), "private SavedPane TakeOver("), "_commsJournal.Learn(id, id, Sic.Core.Appearance.TabLabels.Key(was.AgentId, from));", "NoteCommsConversation(pane, leaves: true);", "pane.UpdateIdentity(renewed);");
        Assert.Contains("NoteCommsConversation(pane);", Member(App("MainWindow.TeamRecord.cs"), "private void NoteTeam(string paneId)"));
    }

    /// <summary>A call that Codex names runs on while its lead's pane shows another conversation: what it says is of the one that called.</summary>
    [Fact]
    public void WhatACallSays_IsNotedWithTheConversationThatCalled()
    {
        var history = App("MainWindow.CommsHistory.cs");
        var called = Member(history, "private string? ConversationOfCall(");
        // The word of a fresh lead's pane is of the one before until it has a name; the agent's own word holds.
        InOrder(called, "call.Named is null && team.Transfer is { IsPending: true }) return null;", "call.Caller(LeadIsIn(call.Lead))");
        Assert.Contains("new(ConversationOfCall(call), child?.LeftConversation);", history);
        var teams = App("MainWindow.Teams.cs");
        foreach (var kind in new[] { "Task", "Message", "Closed" })
            Assert.Contains("saidIn: SaidIn(call", teams.Split('\n').Single(line => line.Contains("_comms.Add(paneId, CommsKind." + kind + ",")));
        Assert.Contains("saidIn: SaidIn(call, child));", Member(teams, "private async Task<JsonNode> EndTurnAsync("));
    }

    [Fact]
    public void ASubAgentThatIsKnownButNotLinked_IsNotedWithItsOwnConversation()
    {
        Assert.Contains("ChildLink.CertainSession(child.Tool, pane.Descriptor.SessionId, child.KnownSession, child.Transcript, pane.Proof.Holds)", Member(App("MainWindow.CleanCopy.cs"), "private string? ConversationOfChild("));
        // Noted as soon as it is known, linked or not.
        InOrder(Member(App("MainWindow.TeamRecord.cs"), "private void LinkVerified("), "child.KnownSession = session;", "Unlink(pane);", "QueueTeamNote(childId);");
        var history = App("MainWindow.CommsHistory.cs");
        InOrder(history, "private string? LikelyConversationOf(SessionPane pane) =>", "?.KnownSession ?? pane.Descriptor.SessionId ??", "record.Child.SessionId");
        Assert.Contains("leaves && LikelyConversationOf(pane) is { } likely", Member(history, "private void NoteCommsConversation("));
        Assert.Contains("AllPanes.Where(pane => LikelyConversationOf(pane) is { } key && conversations.Contains(key))", history);
    }

    /// <summary>Its pane tells nothing by then, so what is said of it takes along the conversation it left.</summary>
    [Fact]
    public void WhatIsSaidOfASubAgentThatLeft_IsNotedWithTheConversationItLeft()
    {
        // Before a quit is looked at, which may come to nothing.
        InOrder(Member(App("MainWindow.TeamRejoin.cs"), "private void KeepRecord("), "left.LeftConversation = ConversationOfChild(id) ?? LikelyConversationOf(pane);", "if (RecordsHeld");
        var teams = App("MainWindow.Teams.cs");
        InOrder(Member(teams, "private async Task<JsonNode?> CloseChildAsync("), "await ClosePaneAsync(", "saidIn: SaidIn(call, closing));", "earlier, Kept, SaidIn(call, closing));", "wt, cleanup.Reason, SaidIn(call, closing));");
        InOrder(teams, "KeepClosed(source);", "\"its pane was not closed by its lead\", new(Child: ended.LeftConversation));", "CloseMembership(id);");
        InOrder(Member(teams, "private void DetachIfLeadGone("), "var conversation = ConversationOfChild(childId);", "_paneTeams.Remove(childId", "new(Child: conversation));");
        Assert.Contains("new(Child: child.LeftConversation));", Member(App("MainWindow.TeamRecord.cs"), "private void LeaveTeam("));
        Assert.Contains("detail: worktree.Path, saidIn: saidIn);", Member(teams, "private void NoteWorktreeKept("));
    }

    [Fact]
    public void OnlyTheFilesThatAreThereAreLookedFor_AndNoneForARecordThatIsOfNoUse()
    {
        var restore = Member(App("MainWindow.CommsHistory.cs"), "private void RestoreCommsHistory()");
        InOrder(restore, "Team is { Problem: null }", "children.Select(team => team.Key)", "_commsStore.LeadsAtOnce();", "leads.Where(lead => kept?.Contains(lead) != false)", "_commsStore.Load(lead)", "RestoreComms(");
        Assert.DoesNotContain("Team?.LeadPaneId", restore);
    }
}
