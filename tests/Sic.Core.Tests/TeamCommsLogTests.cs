using Sic.Core.Agents;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

public sealed class TeamCommsLogTests
{
    [Fact]
    public void Observe_ReadsAConversationFromTheTurns()
    {
        var log = new TeamCommsLog();
        var turns = new ChildTurns(TurnSignal.StopHook);
        var added = new List<CommsEntry>();
        log.Added += (lead, entry) => { Assert.Equal("lead", lead); added.Add(entry); };

        var first = turns.Begin();
        log.Add("lead", CommsKind.Task, "child", "Reviewer", "Read README.md", profile: "codex-ask", turn: first, via: "task file");
        Assert.Empty(log.Observe("lead", "child", "Reviewer", turns));
        turns.Reported(ProgramState.Working);
        Assert.Empty(log.Observe("lead", "child", "Reviewer", turns));
        turns.Reported(ProgramState.Blocked, "permission");
        var blocked = Assert.Single(log.Observe("lead", "child", "Reviewer", turns));
        Assert.Equal(CommsKind.Blocked, blocked.Kind);
        Assert.Equal("Reviewer waits on a permission prompt.", blocked.Text);
        Assert.Equal("permission", blocked.Detail);
        turns.Reported(ProgramState.Working);
        turns.StopHook("Three things.", "gpt-6-luna");
        var reply = Assert.Single(log.Observe("lead", "child", "Reviewer", turns));
        Assert.Equal((CommsKind.Reply, "Three things.", first, "Stop hook", "gpt-6-luna"), (reply.Kind, reply.Text, reply.Turn, reply.Via, reply.Model));
        Assert.True(reply.IsMessage);
        Assert.Empty(log.Observe("lead", "child", "Reviewer", turns));

        var second = turns.Begin();
        log.Add("lead", CommsKind.Message, "child", "Reviewer", "Now the tests.", turn: second, via: "typed line");
        turns.Reported(ProgramState.Working);
        turns.Confirmed("Tests pass.");
        Assert.Equal("transcript", Assert.Single(log.Observe("lead", "child", "Reviewer", turns)).Via);

        Assert.Equal([CommsKind.Task, CommsKind.Blocked, CommsKind.Reply, CommsKind.Message, CommsKind.Reply], log.Of("lead").Select(entry => entry.Kind));
        Assert.Equal(log.Of("lead"), added);
        Assert.True(log.Of("lead").Select(entry => entry.Id).SequenceEqual(log.Of("lead").Select(entry => entry.Id).Order()));
    }

    [Fact]
    public void Observe_NotesTakeoverHandBackAndExitOnce()
    {
        var log = new TeamCommsLog();
        var turns = new ChildTurns(TurnSignal.StopHook);
        turns.Begin();
        log.Observe("lead", "child", "Fixer", turns);
        turns.TakeOver();
        Assert.Equal(CommsKind.TakenOver, Assert.Single(log.Observe("lead", "child", "Fixer", turns)).Kind);
        turns.HandBack();
        Assert.Equal(CommsKind.HandedBack, Assert.Single(log.Observe("lead", "child", "Fixer", turns)).Kind);
        turns.Begin();
        turns.Exited();
        Assert.Equal(CommsKind.Exited, Assert.Single(log.Observe("lead", "child", "Fixer", turns)).Kind);
        Assert.Null(log.ObserveExit("lead", "child", "Fixer"));
        Assert.NotNull(log.ObserveExit("lead", "other", "Idle one"));

        var working = new ChildTurns(TurnSignal.StopHook);
        working.Begin();
        log.Observe("lead", "third", "Writer", working);
        Assert.NotNull(log.ObserveExit("lead", "third", "Writer"));
        working.Exited();
        Assert.Empty(log.Observe("lead", "third", "Writer", working));
    }

    [Fact]
    public void Log_IsBoundedForEachLeadAndForgotten()
    {
        var log = new TeamCommsLog();
        for (var i = 0; i < TeamCommsLog.MaxEntries + 20; i++) log.Add("a", CommsKind.Message, "c", "R", "m" + i);
        log.Add("b", CommsKind.Message, "d", "R", new string('x', TeamCommsLog.MaxText + 50));
        Assert.Equal(TeamCommsLog.MaxEntries, log.Of("a").Count);
        Assert.Equal("m20", log.Of("a")[0].Text);
        Assert.Equal(TeamCommsLog.MaxText + 1, log.Of("b")[0].Text.Length);
        Assert.EndsWith("…", log.Of("b")[0].Text);
        log.Forget("a", ["c"]);
        Assert.Empty(log.Of("a"));
        Assert.False(log.Has("a"));
        Assert.True(log.Has("b"));
    }

    [Theory]
    [InlineData("permission", "a permission prompt")]
    [InlineData("question", "a question")]
    [InlineData("auth", "a sign-in")]
    [InlineData(null, "a prompt")]
    public void PromptWords_NameTheKind(string? kind, string words) => Assert.Equal(words, TeamCommsLog.PromptWords(kind));
}
