using System.Text.Json.Nodes;
using Sic.Core.Agents;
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
        Assert.Contains("When work arrives, and each time before you start to wait for sub-agents, by ending your turn or with wait, collect the results that are ready, close finished sub-agents you no longer need, " +
            "then go through the open work the user has approved, with what the results unlocked", TeamSkill.LeadPosture);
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
        // After a wake the results come first, and then what they leave to tidy and to go on with.
        Assert.True(TeamSkill.WakeRule.IndexOf("collect each pending result with wait", StringComparison.Ordinal) is > 0 and var collect
            && collect < TeamSkill.WakeRule.IndexOf("Then close finished sub-agents you no longer need, and look at the approved work the results unlocked.", StringComparison.Ordinal));
        // It tidies, and has no lead fill its slots.
        foreach (var rule in new[] { TeamSkill.LeadPosture, TeamSkill.WakeRule, TeamSkill.ParallelRule }) Assert.DoesNotContain("slot", rule);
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
        Assert.NotNull(ParallelWork.Note(true, 1, TeamPolicy.Room(limits, 1, 2, limits.PanesRunning - 1)));
        foreach (var (full, reason) in new[]
        {
            (TeamPolicy.Room(limits, 2, 2, 5), TeamRefusal.RunningLimit), (TeamPolicy.Room(limits, 1, 3, 5), TeamRefusal.HourlyLimit),
            (TeamPolicy.Room(limits, 1, 2, limits.PanesRunning), TeamRefusal.PaneLimit)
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

    [Fact]
    public void Start_BeginsAsItDid_WithinWhatCodexPromises()
    {
        // Codex reads the first 512 characters for certain: when to call ls, and what it says.
        var start = TeamSkill.Start(TeamVoice.Default);
        Assert.StartsWith("SicTerm team rules. You can start sub-agents in visible panes beside yours, where the user watches them work and reads them in Team Comms, and work with them.\n"
            + "- Call ls before starting any task that will change files, before spawning, and when an answer has a rules_note: while Direct is on it gives your posture and these rules as they stand now (rules), the user's own instructions whole; follow those over any older copy. "
            + "It also says whether Direct is on in this pane (direct, may_direct).", start);
        Assert.True(start.IndexOf(TeamSkill.LeadPosture, StringComparison.Ordinal) > 512);
    }

    [Fact]
    public void Slots_CountAnIdleSubAgentLeftOpen_AgainstTheLimit()
    {
        var slots = Count(1, new(ChildState.Working, ChildControl.Lead), new(ChildState.Blocked, ChildControl.Lead), new(ChildState.Idle, ChildControl.Lead), new(ChildState.Exited, ChildControl.Lead));
        Assert.Equal(new SlotCounts(Active: 4, Working: 3, IdleOpen: 1, Max: 6, Free: 2), slots);
        Assert.Equal("""{"active":4,"working":3,"idle_open":1,"done_uncollected":0,"max":6,"free":2}""", slots.Json().ToJsonString());
        // One at its usage limit, or the user's, holds a slot, and is not one the lead is told to close as finished.
        Assert.Equal(new SlotCounts(3, 0, 0, 6, 3), Count(0, new(ChildState.Quota, ChildControl.Lead), new(ChildState.Idle, ChildControl.User), new(null, null)));
        // The limit was lowered since they started.
        Assert.Equal(0, SlotCounts.Of(0, [new(ChildState.Working, ChildControl.Lead), new(ChildState.Working, ChildControl.Lead)], TeamLimits.From(1, 60), 0, 3).Free);
        Assert.Equal(new SlotCounts(0, 0, 0, 6, 6), Count(0));
    }

    private static readonly TeamLimits Defaults = new();

    private static SlotCounts Count(int starting, params SlotChild[] open) => SlotCounts.Of(starting, open, Defaults, 0, 1 + starting + open.Length);

    [Fact]
    public void Slots_NeverCallOneWithAResultToCollect_OneToClose()
    {
        var turns = new ChildTurns(TurnSignal.StatusAndTranscript);
        var turn = turns.Begin();
        turns.Reported(ProgramState.Working);
        turns.Reported(ProgramState.Done);
        Assert.True(turns.TryConfirm(turn, turns.EndGeneration, "The reply."));
        SlotChild Now() => new(turns.State, turns.Control, turns.Uncollected.Count > 0);
        // An ls before the wait.
        var before = Count(0, Now());
        Assert.Equal(new SlotCounts(1, 0, 0, 6, 5) { DoneUncollected = 1 }, before);
        Assert.Equal("""{"active":1,"working":0,"idle_open":0,"done_uncollected":1,"max":6,"free":5}""", before.Json().ToJsonString());
        Assert.Equal(WaitAnswer.Done, turns.Answer(turn).Status);
        Assert.Equal(new SlotCounts(1, 0, 1, 6, 5), Count(0, Now()));
        // One of another conversation is neither this one's to collect nor, before that one did, to close.
        Assert.Equal(new SlotCounts(2, 0, 1, 6, 4), Count(0, new(ChildState.Idle, ChildControl.Lead, Uncollected: true, Elsewhere: true), new(ChildState.Idle, ChildControl.Lead, Elsewhere: true)));
    }

    [Theory]
    [InlineData(ChildState.Starting)]
    [InlineData(ChildState.Working)]
    [InlineData(ChildState.Blocked)]
    [InlineData(ChildState.Idle)]
    public void Slots_OneTheUserHasTakenOver_HoldsASlotAndNothingElse(ChildState state)
    {
        var slots = Count(0, new SlotChild(state, ChildControl.User));
        Assert.Equal(new SlotCounts(1, 0, 0, 6, 5), slots);
    }

    [Theory]
    [InlineData(0, 2, 5, null)]
    [InlineData(57, 2, 3, TeamRefusal.HourlyLimit)]
    [InlineData(60, 2, 0, TeamRefusal.HourlyLimit)]
    [InlineData(75, 2, 0, TeamRefusal.HourlyLimit)]
    [InlineData(0, 62, 2, TeamRefusal.PaneLimit)]
    [InlineData(0, 64, 0, TeamRefusal.PaneLimit)]
    [InlineData(0, 70, 0, TeamRefusal.PaneLimit)]
    [InlineData(59, 62, 1, TeamRefusal.HourlyLimit)]
    public void Slots_AreFreeOnlyWhereEveryCountLimitLeavesRoom(int lastHour, int panes, int free, string? by)
    {
        var limits = Defaults;
        var slots = SlotCounts.Of(0, [new(ChildState.Working, ChildControl.Lead)], limits, lastHour, panes);
        Assert.Equal((free, by), (slots.Free, slots.FreeLimitedBy));
        Assert.Equal(by, (string?)slots.Json()["free_limited_by"]);
        Assert.Equal(by is not null, slots.Json().ContainsKey("free_limited_by"));
        // The slots and the policy never disagree on whether another may start.
        Assert.Equal(TeamPolicy.Room(limits, 1, lastHour, panes).Allowed, slots.Free > 0);
    }

    [Fact]
    public void Ls_MakesTheSubAgentsBeforeWhatIsSaidOfThem()
    {
        // The window has no unit tests: a look at a sub-agent takes a reset usage limit off it, and must come before the slots, the reminder and the tasks are counted.
        var window = File.ReadAllText(RigExclusionTests.Repo("src", "Sic.App", "MainWindow.Teams.cs")).ReplaceLineEndings("\n");
        var list = window[window.IndexOf("private JsonNode List(LeadCall call", StringComparison.Ordinal)..];
        var made = list.IndexOf("            return (JsonNode)item;\n        }).ToArray();", StringComparison.Ordinal);
        Assert.InRange(list.IndexOf("TakeQuotaReset(id, child);", StringComparison.Ordinal), 0, made);
        foreach (var field in new[] { "[\"slots\"]", "[\"parallel\"]", "[\"tasks\"]", "[\"children\"] = new JsonArray(children)" })
            Assert.True(list.IndexOf(field, StringComparison.Ordinal) > made, field);
    }
}
