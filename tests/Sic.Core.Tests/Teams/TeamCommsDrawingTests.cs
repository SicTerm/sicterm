using Xunit;

namespace Sic.Core.Tests;

/// <summary>The window has no tests of its own, so how Team Comms is drawn is read from its source.</summary>
public sealed class TeamCommsDrawingTests
{
    private static string App(string file) => File.ReadAllText(RigExclusionTests.Repo("src", "Sic.App", file)).ReplaceLineEndings("\n");

    /// <summary>The part of a source from one text up to the next place another is in.</summary>
    private static string Part(string source, string start, string end)
    {
        var from = source.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, start);
        var to = source.IndexOf(end, from, StringComparison.Ordinal);
        Assert.True(to >= 0, end);
        return source[from..to];
    }

    /// <summary>An exception that leaves the queued callback ends SicTerm, so none does: it is logged, and WinUI's own failure is drawn again a few times.</summary>
    [Fact]
    public void ADrawerThatCannotBeDrawnEndsNothing()
    {
        var comms = App("MainWindow.TeamComms.cs");
        var queued = Part(comms, "private void QueueCommsRefresh()", "private void RenderComms(long? toggled)");
        Assert.Contains("try { RenderComms(); }\n            catch (Exception exception) { CommsFailed(exception, retry: false); }", queued);
        var render = Part(comms, "private void RenderComms(long? toggled)", "private void CommsFailed(");
        Assert.Contains("DrawComms(toggled);\n            _commsFailures = 0;", render);
        Assert.Contains("catch (COMException exception) when (exception.HResult == unchecked((int)0x80004005)) { CommsFailed(exception, retry: true); }", render);
        Assert.Contains("retry = retry && !_closing && _commsFailures < CommsRetries;", comms);
    }

    /// <summary>What a card is made of is held until every card is in the window: an object only C# made that is collected before then fails the card's adding.</summary>
    [Fact]
    public void WhatACardIsMadeOfIsHeldUntilItIsInTheWindow()
    {
        var comms = App("MainWindow.TeamComms.cs");
        var draw = Part(comms, "private void DrawComms(long? toggled)", "private void RenderComms() => RenderComms(null);");
        Assert.Contains("MessageCard(entry, leadAgent ?? \"\", metadata, warning, keepAlive);", draw);
        Assert.Contains("NoteCard(entry, latest, keep: keepAlive);", draw);
        Assert.True(draw.IndexOf("GC.KeepAlive(keepAlive);", StringComparison.Ordinal) > draw.IndexOf("RenderCommsPinned(waiting, keepAlive);", StringComparison.Ordinal));
        Assert.Contains("keep.AddRange([more, foot]);", comms);
        Assert.Contains("compact: true, keep: keep)", comms);
        Assert.Contains("GC.KeepAlive(keep);", Part(App("MainWindow.TeamSpine.cs"), "private void RenderCommsPinned(", "\n    }\n"));
    }

    /// <summary>
    /// A saved line names the pane its file says, which may be another lead's sub-agent: by the source, each button on a card that acts on a sub-agent asks whose it is, as it is drawn and as it is clicked.
    /// What the click then does, only a window shows.
    /// </summary>
    [Fact]
    public void AButtonOnACardActsOnlyOnASubAgentOfItsOwnLead()
    {
        var comms = App("MainWindow.TeamComms.cs");
        Assert.Contains("_comms.LeadOf(entry.Id) is { } lead && _paneTeams.GetValueOrDefault(entry.ChildId) is { LeadId: { } its } child && its == lead ? child : null;", comms);
        var note = Part(comms, "private FrameworkElement NoteCard(", "private Border PromptCard(");
        Assert.Contains("latest && ChildOfCard(entry)?.Turns is { Control: ChildControl.User }", note);
        var click = Part(note, "action.Click += (_, _) =>", "};");
        Assert.True(click.IndexOf("if (ChildOfCard(entry) is not { } its) return;", StringComparison.Ordinal) is >= 0 and var asked && asked < click.IndexOf("handed.HandBack();", StringComparison.Ordinal));
        Assert.Contains("if (ChildOfCard(entry) is not null && PaneById(entry.ChildId) is { } target) GoToPane(target);", Part(comms, "private Border PromptCard(", "\n    }\n"));
        Assert.Contains("latest && ChildOfCard(entry)?.Turns is { } turns", Part(App("MainWindow.TeamSpine.cs"), "private bool StillBlocked(", ";\n"));
        Assert.Contains("CommsReply.Whole(entry, ChildOfCard(entry)?.Turns?.Turns);", App("MainWindow.CleanCopy.cs"));
    }

    /// <summary>Lines that could not be drawn are not seen: the unread mark goes only after them.</summary>
    [Fact]
    public void TheUnreadMarkGoesOnlyOnceTheLinesAreDrawn()
    {
        var draw = Part(App("MainWindow.TeamComms.cs"), "private void DrawComms(long? toggled)", "private void RenderComms() => RenderComms(null);");
        Assert.True(draw.IndexOf("_commsUnseen.Remove(lead);", StringComparison.Ordinal) > draw.IndexOf("GC.KeepAlive(keepAlive);", StringComparison.Ordinal));
    }
}
