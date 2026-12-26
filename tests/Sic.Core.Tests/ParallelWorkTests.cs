using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>A lead looks for other approved work before it waits: the posture and rules that say so, and the line that reminds it.</summary>
public sealed class ParallelWorkTests
{
    private static readonly TeamDecision Room = TeamPolicy.Room(TeamLimits.From(4, 12), 1, 1, 2);

    [Fact]
    public void Posture_LooksForApprovedWorkBeforeEachWait_AndInventsNone()
    {
        Assert.Contains("When work arrives, and each time before you start to wait for sub-agents, by ending your turn or with wait, go through the open work the user has approved", TeamSkill.LeadPosture);
        Assert.Contains("start what is independent and safe beside what is running", TeamSkill.LeadPosture);
        Assert.Contains("each parallel writer in a worktree of its own, reviews and research read-only", TeamSkill.LeadPosture);
        Assert.Contains("If nothing else fits, explain why once before waiting; repeat only if the reason changes.", TeamSkill.LeadPosture);
        Assert.Contains("Never invent work, widen the scope, start what the user has not approved or add agents for the sake of numbers", TeamSkill.LeadPosture);
        Assert.Contains("keep to the usage limits and budgets", TeamSkill.LeadPosture);
        // The user's own instructions still have the last word.
        Assert.EndsWith("Custom orchestrator instructions from Settings take precedence over this posture.", TeamSkill.LeadPosture);
        // The end of a turn follows the look.
        Assert.True(TeamSkill.WakeRule.IndexOf("start the other approved work that fits", StringComparison.Ordinal) is > 0 and var look
            && look < TeamSkill.WakeRule.IndexOf("end your turn", StringComparison.Ordinal));
    }

    [Fact]
    public void Posture_IsWholeInTheStartOfTheInstructions()
    {
        // Claude Code cuts a server's instructions, at 2,048 characters in its older versions.
        var rules = TeamSkill.Marked(TeamSkill.Build(TeamVoice.Default), TeamSkill.NewMark());
        Assert.Contains(TeamSkill.LeadPosture, rules[..2048]);
    }

    [Fact]
    public void Note_SaysHowManyRun_AndThatApprovedWorkMayStart()
    {
        Assert.Equal("1 sub-agent is running. Other work the user has already approved can start now if it is independent and safe beside it, within the usage limits and budgets.",
            ParallelWork.Note(true, 1, Room));
        Assert.StartsWith("3 sub-agents are running. ", ParallelWork.Note(true, 3, Room));
        Assert.Contains("safe beside them", ParallelWork.Note(true, 3, Room));
        Assert.DoesNotContain("\n", ParallelWork.Note(true, 3, Room));
    }

    [Fact]
    public void Note_IsNone_WithDirectOff_NothingRunning_OrNoRoomForAnother()
    {
        Assert.Null(ParallelWork.Note(false, 1, Room));
        Assert.Null(ParallelWork.Note(true, 0, Room));
        var limits = TeamLimits.From(2, 3);
        Assert.NotNull(ParallelWork.Note(true, 1, TeamPolicy.Room(limits, 1, 2, 31)));
        foreach (var (full, reason) in new[]
        {
            (TeamPolicy.Room(limits, 2, 2, 5), TeamRefusal.RunningLimit), (TeamPolicy.Room(limits, 1, 3, 5), TeamRefusal.HourlyLimit),
            (TeamPolicy.Room(limits, 1, 2, 32), TeamRefusal.PaneLimit)
        })
        {
            Assert.Equal(reason, full.Reason);
            Assert.Null(ParallelWork.Note(true, 1, full));
        }
    }

    [Theory]
    [InlineData(ChildState.Starting, true)]
    [InlineData(ChildState.Working, true)]
    [InlineData(ChildState.Blocked, true)]
    [InlineData(ChildState.Idle, false)]
    [InlineData(ChildState.Quota, false)]
    [InlineData(ChildState.Exited, false)]
    public void AtWork_CountsOpenTurns_NotSubAgentsLeftOpen(ChildState state, bool counts) => Assert.Equal(counts, ParallelWork.AtWork(state));

    [Fact]
    public void Wait_IsRemindedOncePerTurn_OnlyWhileStillWorking()
    {
        var note = ParallelWork.Note(true, 1, Room)!;
        var parallel = new ParallelWork();
        // No room at the first poll: the turn's reminder is still to come.
        Assert.Null(parallel.ForWait("turn_1", null));
        Assert.Equal(note, parallel.ForWait("turn_1", note));
        Assert.Null(parallel.ForWait("turn_1", note));
        Assert.Equal(note, parallel.ForWait("turn_2", note));

        string? Next(string status, string? told) => (string?)TeamProtocol.WaitJson(new WaitAnswer(status, "turn_1"), ChildControl.Lead, told)["next"];
        const string again = "While ls shows auto_wake.available: true, end your turn; otherwise call wait again with the same turn.";
        Assert.Equal(note + " " + again, Next(WaitAnswer.StillWorking, note));
        Assert.Equal(again, Next(WaitAnswer.StillWorking, null));
        Assert.DoesNotContain(note, Next(WaitAnswer.Blocked, note));
        Assert.EndsWith(" in Team Comms. " + again, Next(WaitAnswer.Blocked, null));
        Assert.Null(Next(WaitAnswer.Done, note));
    }

    [Fact]
    public void SpawnAndSend_RemindBeforeTheyOfferTheYield()
    {
        var note = ParallelWork.Note(true, 1, Room)!;
        Assert.Equal(note + " " + TeamProtocol.StartedNext, ParallelWork.Before(note, TeamProtocol.StartedNext));
        Assert.Equal(TeamProtocol.StartedNext, ParallelWork.Before(null, TeamProtocol.StartedNext));
    }
}
