using System.Text.Json;
using System.Text.Json.Nodes;
using Sic.Core.Agents;
using Sic.Core.Hosts;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>The team record a sub-agent's pane is saved with: what is kept, what is not, and what a damaged one does.</summary>
public sealed class SavedTeamTests : IDisposable
{
    internal static readonly string Pane = new('a', 32), LeadPane = new('b', 32);
    internal const string Session = "01234567-89ab-4def-8123-456789abcdef", LeadSession = "11234567-89ab-4def-8123-456789abcdef";
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);
    private readonly string _folder = Directory.CreateTempSubdirectory("sic-saved-team-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    internal static SavedTeam Record(AgentDefinition agent, TeamProfile profile, string folder, SpawnEffort? effort = null) => new(SavedTeam.CurrentVersion, Pane, LeadPane,
        new("claude", LeadSession, @"C:\h\claude"), new(agent.ToolId, null, agent.HistoryDirectory, agent.Host), folder, folder, "Builder", SavedStart.Of(agent, profile, effort), "m4n5pq", Now,
        ChildControl.Lead, 1);

    /// <summary>A layout of these panes, as the app writes one: the current workspace's tabs are in it twice.</summary>
    internal static WorkspaceLayout Open(params SavedPane[] panes)
    {
        List<SavedTab> tabs = [new("t", "Builder", [.. panes])];
        return new() { Tabs = tabs, Workspaces = [new("w", tabs)], SelectedWorkspaceId = "w" };
    }

    private static SavedTeam Full()
    {
        var agent = new AgentDefinition("codex", "Codex", "codex", ["--model", "gpt-6-luna"], @"C:\h\codex");
        return Record(agent, TeamProfiles.Defaults().Single(item => item.Id == "codex-ask"), @"C:\work\tree\src") with
        {
            Child = new("codex", Session, @"C:\h\codex"),
            BriefFolder = "agent-" + new string('0', 32),
            Worktree = new(@"C:\work\tree", "sicterm/builder-m4n5pq", "repo", @"C:\work\repo", new string('c', 40), new string('d', 32)),
            Control = ChildControl.User,
            LastTurn = 6,
            Turns =
            [
                new(1, TurnStatus.Done, "m4n5pq", Now, 0, null, false, Now.AddMinutes(3), ReplyEnd: new(1200, 638_000_000), Takeover: TurnTakeover.Redirected),
                new(3, TurnStatus.Quota, "q2w3e4", Now.AddMinutes(5), 1200, 638_000_000, Quota: new(QuotaSource.Limits, "chatgpt:all", Now.AddHours(5))),
                new(4, TurnStatus.Error, "r5t6y7", Now.AddMinutes(9), 1300, 638_000_000, Error: "server_error"),
                new(6, TurnStatus.Interrupted, "u8i9o0", Now.AddMinutes(12), 1400, 638_000_000, Interrupted: SavedTurn.TakenOver)
            ]
        };
    }

    private static SavedPane Saved(SavedTeam? team, string? id = null) => new(id ?? Pane, "codex", "Builder", @"C:\work\tree\src", @"C:\h\codex", Session) { Team = team };

    private JsonStateStore<WorkspaceLayout> Store => new(Path.Combine(_folder, "layout.json"));

    private SavedPane Read(string teamJson)
    {
        Store.Save(new WorkspaceLayout { Tabs = [new SavedTab("t", "Builder", [Saved(Full()), Saved(null, "p2")])] });
        var file = JsonNode.Parse(File.ReadAllText(Store.FilePath))!;
        file["Tabs"]![0]!["Panes"]![0]!["Team"] = JsonNode.Parse(teamJson);
        File.WriteAllText(Store.FilePath, file.ToJsonString());
        var panes = Store.Load(() => new()).Tabs[0].Panes;
        // The rest of the file is read as ever.
        Assert.Equal("p2", panes[1].Id);
        return panes[0];
    }

    private static string Changed(Action<JsonNode> change)
    {
        var node = JsonNode.Parse(JsonSerializer.Serialize(Saved(Full())))!["Team"]!;
        change(node);
        return node.ToJsonString();
    }

    [Fact]
    public void ARecord_ComesBackAsItWasSaved()
    {
        var team = Full();
        Store.Save(new WorkspaceLayout { Tabs = [new SavedTab("t", "Builder", [Saved(team)])] });
        var pane = Store.Load(() => new()).Tabs[0].Panes[0];
        Assert.Null(SavedTeam.ProblemOf(pane, Store.Load(() => new())));
        var read = pane.Team!;
        Assert.Equal(JsonSerializer.Serialize(Saved(team)), JsonSerializer.Serialize(pane));
        Assert.Equal((team.Child, team.Lead, team.Worktree, team.Control, team.LastTurn), (read.Child, read.Lead, read.Worktree, read.Control, read.LastTurn));
        Assert.Equal(team.Turns!, read.Turns!);
        Assert.True(read.Child.Is(team.Child));
        Assert.False(read.Child.Is(team.Child with { Host = HostTarget.Wsl("Ubuntu") }));
        Assert.False((read.Child with { SessionId = null }).Is(team.Child with { SessionId = null }));
    }

    /// <summary>Puts what no SicTerm has read on every object there.</summary>
    private static void AddUnknown(JsonNode? node)
    {
        foreach (var inner in node switch { JsonObject its => its.Select(item => item.Value).ToArray(), JsonArray items => [.. items], _ => [] }) AddUnknown(inner);
        if (node is not JsonObject saved) return;
        saved["Checkpoint"] = new JsonObject { ["Summary"] = "Half done.", ["At"] = "2026-12-31T09:00:00Z" };
        saved["Transfer"] = new JsonObject { ["From"] = LeadSession, ["IsPending"] = true, ["Before"] = new JsonArray("p1") };
        saved["Continuation"] = true;
    }

    /// <summary>
    /// A preview could have a new conversation in the lead's pane take over the lead's sub-agents and tasks. Its layout is read whole, with fields that are not known here too: after the step, and while the new conversation had no name yet.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALayoutOfAPreviewThatHandedALeadsWorkOver_IsReadWithItsTeamAndTasks(bool named)
    {
        const string next = "31234567-89ab-4def-8123-456789abcdef";
        var earlier = new SavedConversation("codex", LeadSession, @"C:\h\codex");
        var now = earlier with { SessionId = named ? next : null };
        var team = Full() with { Lead = named ? now : earlier };
        var tasks = new LeadTaskList([new("t3", "Icons", LeadTaskState.Running, null, Pane, "Builder"), new("t7", "Docs", LeadTaskState.Blocked, "Icons") { BlockedBy = ["t3"] }], 9) { Session = now.SessionId };
        var lead = new SavedPane(LeadPane, "codex", "Lead", @"C:\work", @"C:\h\codex", now.SessionId) { Tasks = tasks };
        Store.Save(Open(lead, Saved(team)));
        var file = JsonNode.Parse(File.ReadAllText(Store.FilePath))!;
        AddUnknown(file);
        File.WriteAllText(Store.FilePath, file.ToJsonString());

        var layout = Store.Load(() => throw new InvalidOperationException("Not read"));
        Assert.Equal(JsonSerializer.Serialize(Open(lead, Saved(team))), JsonSerializer.Serialize(layout));
        var (leads, child) = (layout.Tabs[0].Panes[0], layout.Tabs[0].Panes[1]);
        Assert.Null(SavedTeam.ProblemOf(child, layout));
        // The list is the named conversation's, or that of the first one to be named.
        var its = leads.Tasks!.InConversation(next);
        Assert.Equal((2, 9, next), (its.Tasks.Count, its.LastId, its.Session));
        Assert.Equal(["t3"], its.Tasks[1].BlockedBy);
        // The sub-agent is joined where its record says: to the new conversation once that has its name, and until then to the earlier one, resumed.
        RejoinVerdict Joins(string session) => TeamRejoin.Decide(child.Team!, new(Pane, child.Team!.Child, true, true, Session), [new(LeadPane, earlier with { SessionId = session }, true, true, session)], new(Asked: true, ByHand: false, new(10, 1), [])).Verdict;
        Assert.Equal((named ? RejoinVerdict.Join : RejoinVerdict.Not, named ? RejoinVerdict.Not : RejoinVerdict.Join), (Joins(next), Joins(LeadSession)));
        Assert.Equal((ChildControl.User, 6, 4), (child.Team!.Control, child.Team.LastTurn, child.Team.Turns!.Count));
    }

    [Theory]
    [InlineData("7")]
    [InlineData("true")]
    [InlineData("{ \"Name\": [\"repo\"] }")]
    [InlineData("[\"repo\"]")]
    [InlineData("\"\\ud800\"")]
    [InlineData("null")]
    public void AWorktreesDamagedName_IsLeftOut_AndTheRecordIsReadAsEver(string name)
    {
        var json = Changed(node => node["Worktree"]!["Repository"] = "NAME").Replace("\"NAME\"", name, StringComparison.Ordinal);
        Assert.Contains(name, json);
        // By itself: another part of a file cannot be told from it by its place.
        var pane = JsonSerializer.Deserialize<SavedPane>(JsonSerializer.Serialize(Saved(null)).TrimEnd('}') + ",\"Team\":" + json + "}")!;
        Assert.Null(SavedTeam.ProblemOf(pane, Open(pane)));
        Assert.Equal(Full().Worktree! with { Repository = null }, pane.Team!.Worktree);
        Assert.Equal(Full().Turns!, pane.Team.Turns!);
    }

    [Fact]
    public void ARecordOfADistributionsSubAgent_ComesBackToo()
    {
        var ubuntu = HostTarget.Wsl("Ubuntu");
        var agent = new AgentDefinition("wcodex1", "Codex", "/usr/bin/codex", [], "/home/me/.codex", Tool: "codex", Host: ubuntu);
        var team = Record(agent, TeamProfiles.Defaults().Single(item => item.Id == "codex-read-only"), "/home/me/repo");
        var pane = new SavedPane(Pane, "wcodex1", "Builder", "/home/me/repo", "/home/me/.codex", Host: ubuntu) { Team = team };
        var read = JsonSerializer.Deserialize<SavedPane>(JsonSerializer.Serialize(pane))!;
        Assert.Null(SavedTeam.ProblemOf(read, Open(read)));
        Assert.Equal(ubuntu, read.Team!.Child.RunsOn);
    }

    [Fact]
    public void AnOlderFile_HasOrdinaryPanes_AndOneWithoutARecordIsWrittenAsBefore()
    {
        var pane = JsonSerializer.Deserialize<SavedPane>("""{"Id":"p1","AgentId":"claude","Title":"T","WorkingDirectory":"C:\\w","HistoryDirectory":"C:\\h"}""")!;
        Assert.Null(pane.Team);
        Assert.Null(SavedTeam.ProblemOf(pane, Open(pane)));
        Assert.DoesNotContain("Team", JsonSerializer.Serialize(pane));
        Assert.Null(TeamResume.Of(pane, new("claude", "Claude Code", "claude", [], @"C:\h"), [], Open(pane)));
    }

    public static TheoryData<string, string> Damage() => new()
    {
        { "null", "it is empty" },
        { "7", "cannot be read" },
        { "\"text\"", "cannot be read" },
        { "{}", "cannot be read" },
        { Changed(node => node["Version"] = 0), "no version" },
        { Changed(node => node["Version"] = 2), "later version" },
        { Changed(node => node["PaneId"] = "../x"), "no usable id" },
        { Changed(node => node["LeadPaneId"] = Pane), "its own lead" },
        { Changed(node => node["Child"]!["Tool"] = "other"), "not one SicTerm knows" },
        { Changed(node => node["Child"]!["Host"] = "nowhere"), "cannot be read" },
        { Changed(node => node["Child"]!["HistoryDirectory"] = "codex"), "history folder" },
        { Changed(node => node["Child"]!["SessionId"] = "latest"), "no usable id" },
        { Changed(node => node["WorkingDirectory"] = "src"), "not a full path" },
        { Changed(node => node["Start"]!["Profile"]![0]!["Values"] = new JsonArray("anything")), "options" },
        { Changed(node => node["Start"]!["Profile"]![0]!["Name"] = "--unknown"), "options" },
        { Changed(node => node["Start"]!["Profile"]!.AsArray().Add(new JsonObject { ["Name"] = "--dangerously-skip-permissions" })), "not one SicTerm saves" },
        { Changed(node => node["Start"]!["Profile"]!.AsArray().Add(new JsonObject { ["Name"] = "--yolo" })), "permission mode" },
        { Changed(node => node["Start"]!["Profile"]![1]!["Values"] = new JsonArray("danger-full-access")), "permission mode" },
        { Changed(node => node["Start"]!["Profile"] = new JsonArray()), "permission mode" },
        { Changed(node => node["Start"]!["PermissionMode"] = "Read-only"), "permission mode" },
        { Changed(node => node["Start"]!["Agent"]!.AsArray().Add(new JsonObject { ["Name"] = "--yolo" })), "not those a sub-agent is given" },
        { Changed(node => node["Start"]!["Agent"]!.AsArray().Add(new JsonObject { ["Name"] = "--sandbox", ["Values"] = new JsonArray("workspace-write") })), "not those a sub-agent is given" },
        { Changed(node => node["Start"]!["Model"] = "opus[1m]"), "not a model id" },
        { Changed(node => node["Start"]!["Agent"]![0]!["Values"] = new JsonArray("gpt:secret@host")), "not one SicTerm saves" },
        { Changed(node => node["ResolvedDirectory"] = "src"), "not a full path" },
        { Changed(node => node.AsObject().Remove("ResolvedDirectory")), "cannot be read" },
        { Changed(node => node.AsObject().Remove("Control")), "cannot be read" },
        { Changed(node => node.AsObject().Remove("LastTurn")), "cannot be read" },
        { Changed(node => node["Lead"]!["Tool"] = "grok"), "cannot lead" },
        { Changed(node => { node["Lead"]!["Host"] = "wsl:Ubuntu"; node["Lead"]!["HistoryDirectory"] = "/home/me/.claude"; }), "cannot direct" },
        { Changed(node => node["Start"]!["Profile"] = null), "cannot be read" },
        { Changed(node => node["Start"]!["Profile"]!.AsArray().Add(null)), "options" },
        { Changed(node => node["Nonce"] = "x"), "marker" },
        { Changed(node => node["BriefFolder"] = @"C:\briefs\agent-1"), "briefs" },
        { Changed(node => node["Worktree"]!["Branch"] = "main"), "worktree" },
        { Changed(node => node["Control"] = "Nobody"), "cannot be read" },
        { Changed(node => node["Worktree"]!["Path"] = "tree"), "worktree" },
        { Changed(node => node["LastTurn"] = 2), "in order" },
        { Changed(node => node["Turns"]![1]!["Number"] = 1), "in order" },
        { Changed(node => node["Turns"]![0]!["Takeover"] = "user_typed: hello"), "the end of a turn" },
        { Changed(node => node["Turns"]![0]!["ReplyEnd"]!["At"] = -1), "the end of a turn" },
        { Changed(node => node["Turns"]![1]!["Quota"]!["Pool"] = "Pro plan"), "the end of a turn" },
        { Changed(node => node["Turns"]![1]!.AsObject().Remove("Quota")), "the end of a turn" },
        { Changed(node => node["Turns"]![2]!["Error"] = "The server said no."), "the end of a turn" },
        { Changed(node => node["Turns"]![3]!["Interrupted"] = "because"), "the end of a turn" },
        { Changed(node => node["Turns"]![3]!["Status"] = "Working"), "the end of a turn" },
        { Changed(node => node["Turns"]![1]!["Marker"] = "m4n5pq"), "told from another" },
        { Changed(node => node["Turns"]![0]!["Status"] = 2), "cannot be read" }
    };

    [Theory, MemberData(nameof(Damage))]
    public void ADamagedRecord_StopsItsOwnPaneAlone_AndStaysDamagedWhenSavedAgain(string json, string says)
    {
        var pane = Read(json);
        var layout = Open(pane);
        Assert.Contains(says, SavedTeam.ProblemOf(pane, layout));
        var agent = new AgentDefinition("codex", "Codex", "codex", [], @"C:\h\codex");
        var refusal = Assert.Throws<TeamRefusal>(() => TeamResume.Of(pane, agent, TeamProfiles.Defaults(), layout));
        Assert.StartsWith("Builder was not resumed: its permission mode could not be applied. ", refusal.Message);
        Assert.Contains(says, refusal.Message);
        var again = JsonSerializer.Deserialize<SavedPane>(JsonSerializer.Serialize(pane with { Title = "Other" }))!;
        Assert.Equal(SavedTeam.ProblemOf(pane, layout), SavedTeam.ProblemOf(again, Open(again)));
        var written = JsonNode.Parse(JsonSerializer.Serialize(again))!.AsObject();
        Assert.True(written.ContainsKey("Team"));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), written["Team"]));
    }

    [Fact]
    public void ARecordOnAnotherPane_OrAPaneIdTwice_IsDamaged()
    {
        var pane = Saved(Full());
        var moved = pane with { Id = "p9" };
        Assert.Contains("another pane's", SavedTeam.ProblemOf(moved, Open(moved)));
        Assert.Contains("same id", SavedTeam.ProblemOf(pane, Open(pane, Saved(null))));
        Assert.Null(SavedTeam.ProblemOf(pane, Open(pane, Saved(null, "p2"))));
        // In another workspace too, and an older file's layout, which has none.
        var layout = Open(pane);
        layout.Workspaces!.Add(new("w2", [new("t2", "Other", [Saved(null)])]));
        Assert.Contains("same id", SavedTeam.ProblemOf(pane, layout));
        Assert.Null(SavedTeam.ProblemOf(pane, new WorkspaceLayout { Tabs = layout.Tabs }));
        // A layout without the pane shows nothing of it.
        Assert.Contains("not in the saved layout", SavedTeam.ProblemOf(pane, new WorkspaceLayout()));
    }

    [Fact]
    public void ARecordMadeInThisRun_IsCheckedAsOneThatWasRead()
    {
        var pane = Saved(Full() with { Lead = new("grok", LeadSession, @"C:\h\grok") });
        Assert.Contains("cannot lead", SavedTeam.ProblemOf(pane, Open(pane)));
    }

    [Theory]
    [InlineData("wsl:Ubuntu", "wsl:Ubuntu", true)]
    [InlineData(null, "wsl:Ubuntu", true)]
    [InlineData("wsl:Ubuntu", "wsl:Debian", false)]
    public void ALead_ReachesItsOwnDistribution_AndFromThisPcAny(string? lead, string child, bool may)
    {
        HostTarget? On(string? name) => name is null ? null : HostTarget.Wsl(name["wsl:".Length..]);
        var agent = new AgentDefinition("wcodex1", "Codex", "/usr/bin/codex", [], "/home/me/.codex", Tool: "codex", Host: On(child));
        var team = Record(agent, TeamProfiles.Defaults().Single(item => item.Id == "codex-read-only"), "/home/me/repo") with { Lead = new("claude", LeadSession, lead is null ? @"C:\h\claude" : "/home/me/.claude", On(lead)) };
        var pane = new SavedPane(Pane, "wcodex1", "Builder", "/home/me/repo", "/home/me/.codex", Host: On(child)) { Team = team };
        Assert.Equal(may, SavedTeam.ProblemOf(pane, Open(pane)) is null);
    }

    [Fact]
    public void ATurn_IsSavedWithHowItEnded_AndNothingThatWasSaid()
    {
        var turn = new TurnRecord("turn_3", TurnStatus.Done, Now, Now.AddMinutes(1), "secret reply", "stop_hook")
        {
            Expect = new("q2w3e4", 100, 7), Takeover = TurnTakeover.Redirected, UserMessages = ["secret words"], Model = "opus", ReplyEnd = new(250, 7)
        };
        var done = SavedTurn.Of(turn, collected: true)!;
        Assert.Equal(new(3, TurnStatus.Done, "q2w3e4", Now, 100, 7, true, Now.AddMinutes(1), new(250, 7), TurnTakeover.Redirected, ReplyMark: SavedTurn.MarkOf("q2w3e4", "secret reply")), done);
        Assert.Null(SavedTurn.Of(turn with { Takeover = null }, collected: true)!.ReplyMark);
        Assert.False((done with { ReplyMark = "secret reply" }).IsWhole);
        Assert.Null(SavedTurn.Of(turn with { ReplyEnd = null }, true)!.ReplyEnd);
        // A place before its own request would make the whole record one that cannot be read; in another file it may be anywhere.
        Assert.Null(SavedTurn.Of(turn with { ReplyEnd = new(99, 7) }, true)!.ReplyEnd);
        Assert.Equal(new(99, 8), SavedTurn.Of(turn with { ReplyEnd = new(99, 8) }, true)!.ReplyEnd);
        var limit = SavedTurn.Of(turn with { Status = TurnStatus.Quota, Takeover = null, Quota = new(QuotaSource.Hook, "secret pool", Now) }, false)!;
        Assert.Equal(new SavedQuota(QuotaSource.Hook, null, Now), limit.Quota);
        Assert.Equal(new QuotaStop(QuotaSource.Hook, null, Now), limit.Quota!.Stop);
        Assert.Equal("server_error", SavedTurn.Of(turn with { Status = TurnStatus.Error, Error = "server_error" }, false)!.Error);
        Assert.Equal("unknown", SavedTurn.Of(turn with { Status = TurnStatus.Error, Error = "secret error" }, false)!.Error);
        foreach (var why in new[] { SavedTurn.TakenOver, WaitAnswer.AgentEnded, WaitAnswer.NoReply, WaitAnswer.EndedByLead, WaitAnswer.EndedByUser })
            Assert.Equal(why, SavedTurn.Of(turn with { Status = TurnStatus.Interrupted, EndedBy = why }, false)!.Interrupted);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(new[] { done, limit }));
        // Work of the sub-agent's own, and a turn that could not be found again.
        Assert.Null(SavedTurn.Of(turn with { Self = true }, false));
        Assert.Null(SavedTurn.Of(turn with { Expect = null }, false));
    }

    private static string CodexLine(object payload) => JsonSerializer.Serialize(new { timestamp = "2026-12-22T09:00:00Z", type = "event_msg", payload });
    private static string Asked(string text) => CodexLine(new { type = "user_message", message = text });
    private static string Answered(string text) => CodexLine(new { type = "task_complete", last_agent_message = text });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WhereAReplyEnds_IsSavedWithIt_AsTheReadThatConfirmedItFound(bool redirected)
    {
        var path = Path.Combine(_folder, "rollout-end.jsonl");
        var began = CodexLine(new { type = "task_started" });
        File.WriteAllText(path, string.Join("\n", began, Asked("Earlier."), Answered("Früher.")) + "\n");
        var source = new TranscriptSource(path);
        var expect = new TurnExpectation("q2w3e4", TranscriptTail.Position("codex", source)!.Value, TranscriptTail.Stamp("codex", source));
        var turns = new ChildTurns(TurnSignal.StatusAndTranscript);
        var id = turns.Begin(expect);
        turns.Reported(ProgramState.Working);
        File.AppendAllText(path, string.Join("\n", began, Asked("[From Claude Code (lead) #q2w3e4] Review – thoroughly.") + "\r", Answered("Reviewed: “fine”.")) + "\n");
        if (redirected)
        {
            turns.TakeOver();
            turns.UserSubmitted();
            File.AppendAllText(path, string.Join("\n", began, CodexLine(new { type = "user_message", message = "And the lexer." }).Replace("2026-12-22T09:00:00Z", DateTimeOffset.UtcNow.AddSeconds(1).ToString("O")), Answered("Lexer too.")) + "\n");
            turns.Reported(ProgramState.Working);
            turns.Reported(ProgramState.Idle);
            turns.HandBack();
        }
        else turns.Reported(ProgramState.Idle);
        var ends = new FileInfo(path).Length;
        // Work of its own that follows before the read is no part of the reply.
        if (!redirected) File.AppendAllText(path, string.Join("\n", began, Asked("Something else."), Answered("Later words.")) + "\n");

        if (redirected)
        {
            var handed = TranscriptTail.AfterTakeover("codex", source, expect, turns.Submitted().ToArray())!.HandedBack;
            Assert.True(turns.TryEndRedirected(id, turns.EndGeneration, handed.Reply, handed.Model, handed.Requests, handed.Closed, handed.End));
        }
        else
        {
            var answer = TranscriptTail.MarkedReply("codex", source, expect)!;
            Assert.Equal("Reviewed: “fine”.", answer.Reply);
            Assert.True(turns.TryConfirmClosed(id, turns.EndGeneration, answer.Reply!, answer.Model, answer.End));
        }

        var agent = new AgentDefinition("codex", "Codex", "codex", [], @"C:\h\codex");
        var record = Record(agent, TeamProfiles.Defaults().First(item => item.Agent == "codex"), @"C:\work\repo");
        var saved = JsonNode.Parse(JsonSerializer.Serialize(Saved(record.Now(null, record.Child with { SessionId = Session }, turns))))!["Team"]!["Turns"]![0]!;
        Store.Save(Open(Saved(record.Now(null, record.Child with { SessionId = Session }, turns))));
        Assert.Equal("Done", (string?)saved["Status"]);
        Assert.Equal((ends, expect.Stamp), ((long)saved["ReplyEnd"]!["At"]!, (long?)saved["ReplyEnd"]!["Stamp"]));
        // And read again as the same.
        Assert.Equal(new(ends, expect.Stamp), Store.Load(() => new()).Tabs[0].Panes[0].Team!.Turns![0].ReplyEnd);
    }

    [Fact]
    public void WhereAReplyEnds_IsNotSaved_OnceItsTranscriptIsAnother()
    {
        var turns = new ChildTurns(TurnSignal.StatusAndTranscript);
        var id = turns.Begin(new("q2w3e4", 100, 7));
        turns.Reported(ProgramState.Working);
        turns.Reported(ProgramState.Idle);
        Assert.True(turns.TryConfirm(id, turns.EndGeneration, "Fine.", null, new(60, 7)));
        Assert.Null(SavedTurn.Of(turns.Current!, false)!.ReplyEnd);
    }

    [Fact]
    public void ARequestThatWasNotSent_GoesFromTheRecord_AlsoOnceItsLeadIsGone()
    {
        var turns = new ChildTurns(TurnSignal.StopHook);
        turns.Begin(new("m4n5pq"));
        var record = Full() with { Turns = null };
        var before = record.Now(null, record.Child, turns);
        // The lead was closed with the request in the record; its Enter was never pressed.
        var sending = before.Now(null, before.Child, turns, SavedTurn.Sending(turns.LastTurn + 1, new("q2w3e4"), Now));
        Assert.Equal((2, 2), (sending.LastTurn, sending.Turns!.Count));
        var after = sending.NotSent(turns);
        Assert.Equal(1, after.LastTurn);
        Assert.Equal("m4n5pq", Assert.Single(after.Turns!).Marker);
        Assert.Equal((sending.Lead, sending.Child, sending.Start), (after.Lead, after.Child, after.Start));
        Assert.Same(after, after.NotSent(turns));
        // One that was typed, and withdrawn when its Enter could not be written.
        var id = turns.Begin(new("e4r5t6"));
        var begun = after.Now(null, after.Child, turns);
        Assert.Contains(begun.Turns!, turn => turn.Marker == "e4r5t6");
        Assert.True(turns.Withdraw(id));
        Assert.DoesNotContain(begun.NotSent(turns).Turns!, turn => turn.Marker == "e4r5t6");
    }

    [Fact]
    public async Task NothingStarts_UntilItsRecordIsOnDisk()
    {
        var limit = TimeSpan.FromMilliseconds(50);
        await SavedTeam.RequireOnDiskAsync(Task.FromResult(true), limit);
        foreach (var save in new[] { Task.FromResult(false), new TaskCompletionSource<bool>().Task })
        {
            var refusal = await Assert.ThrowsAsync<TeamRefusal>(() => SavedTeam.RequireOnDiskAsync(save, limit));
            Assert.Equal((TeamRefusal.Unavailable, "The sub-agent's limits could not be saved, so it was not started."), (refusal.Reason, refusal.Message));
            Assert.False(await SavedTeam.OnDiskAsync(save, limit));
        }
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SavedTeam.RequireOnDiskAsync(new TaskCompletionSource<bool>().Task, limit, stop.Token));
    }

    [Fact]
    public void ATakeoverAsItHappens_IsTheReasonThatIsSaved()
    {
        var turns = new ChildTurns(TurnSignal.StopHook);
        turns.Begin(new("q2w3e4"));
        turns.Reported(ProgramState.Working);
        turns.TakeOver();
        Assert.Equal(SavedTurn.TakenOver, SavedTurn.Of(turns.Current!, false)!.Interrupted);
    }

    [Fact]
    public void OfAWorktree_OnlyWhereItIs_IsSaved()
    {
        var kept = SavedWorktree.Of(new(@"C:\work\repo", @"C:\work\tree", @"C:\work\tree\src", "sicterm/builder-m4n5pq", new string('c', 40)) { RecordId = new string('d', 32) })!;
        Assert.Equal(new(@"C:\work\tree", "sicterm/builder-m4n5pq", "repo", @"C:\work\repo", new string('c', 40), new string('d', 32)), kept);
        // The repository by its name, for the window's words, and by its folder, for the workspace the sub-agent is shown in.
        Assert.Equal(["Path", "Branch", "Repository", "SourceRoot", "BaseCommit", "RecordId"], JsonNode.Parse(JsonSerializer.Serialize(kept))!.AsObject().Select(pair => pair.Key));
        Assert.Null(SavedWorktree.Of(null));
    }

    [Fact]
    public void AWorktreeSavedBeforeItsBaseWas_IsReadAsEver_AndADamagedBaseIsNone()
    {
        const string old = """{"Path":"C:\\work\\tree","Branch":"sicterm/builder-m4n5pq","Repository":"repo","SourceRoot":"C:\\work\\repo"}""";
        var read = JsonSerializer.Deserialize<SavedWorktree>(old)!;
        Assert.Equal(new(@"C:\work\tree", "sicterm/builder-m4n5pq", "repo", @"C:\work\repo"), read);
        Assert.Equal((null, null), (read.BaseCommit, read.RecordId));
        // What is not known is not written, so an earlier version finds the file it knows.
        Assert.Equal(old, JsonSerializer.Serialize(read));
        Assert.Equal(read, JsonSerializer.Deserialize<SavedWorktree>(old.TrimEnd('}') + ",\"BaseCommit\":7,\"RecordId\":[1]}"));
    }

    [Fact]
    public void TheRecordsName_GoesToNoBridge() =>
        Assert.DoesNotContain("RecordId", JsonSerializer.Serialize(new TeamWorktree(@"C:\r", @"C:\t", @"C:\t", "sicterm/a-b", "c") { RecordId = "d" }));

    [Theory]
    [InlineData("claude", "Read-only", "--permission-mode plan --disallowedTools Edit,Write", true)]
    [InlineData("claude", "Ask", "--model opus", true)]
    [InlineData("claude", "Ask", "--permission-mode bypassPermissions", false)]
    [InlineData("claude", "Walk away", "--permission-mode bypassPermissions", true)]
    [InlineData("codex", "Auto-edit", "-sworkspace-write -anever", true)]
    [InlineData("codex", "Ask", "-c sandbox_mode=\"danger-full-access\" -a on-request", false)]
    [InlineData("codex", "Ask", "--sandbox workspace-write --ask-for-approval never", false)]
    [InlineData("agy", "Plan", "--mode auto", false)]
    [InlineData("opencode", "Default", "--auto", false)]
    [InlineData("opencode", "Configured", "--auto", false)]
    [InlineData("opencode", "Configured", "--model a/b", true)]
    public void TheOptions_GiveNoMoreThanTheWordsOfTheirMode(string tool, string mode, string words, bool fits)
    {
        var agent = new AgentDefinition(tool, tool, tool, [], tool == "agy" ? BuiltInAgents.AgyHome(LocalHostRuntime.Instance.UserHome) : @"C:\h\" + tool);
        var pane = new SavedPane(Pane, tool, "Builder", @"C:\work\repo", agent.HistoryDirectory) { Team = Record(agent, new("mine", "Mine", tool, words.Split(' '), mode, true), @"C:\work\repo") };
        if (fits) Assert.Null(SavedTeam.ProblemOf(pane, Open(pane)));
        else Assert.Contains("permission mode", SavedTeam.ProblemOf(pane, Open(pane)));
    }

    [Theory]
    [InlineData("Ask", "--permission-mode default", true)]
    [InlineData("Default", "--permission-mode default", true)]
    [InlineData("Ask", "--model grok-5", false)]
    [InlineData("Default", "--model grok-5", false)]
    [InlineData("Default", "--permission-mode auto", false)]
    [InlineData("My own words", "--model grok-5", true)]
    public void ABuiltInsOptions_NameAMode_UnderTheWordItHadBefore0982Too(string mode, string words, bool fits)
    {
        var agent = new AgentDefinition("grok", "grok", "grok", [], @"C:\h\grok");
        var pane = new SavedPane(Pane, "grok", "Builder", @"C:\work\repo", agent.HistoryDirectory) { Team = Record(agent, new("grok-default", "Grok · Default", "grok", words.Split(' '), mode, true), @"C:\work\repo") };
        if (fits) Assert.Null(SavedTeam.ProblemOf(pane, Open(pane)));
        else Assert.Contains("permission mode", SavedTeam.ProblemOf(pane, Open(pane)));
    }

    [Fact]
    public void NothingPrivate_IsInTheFile()
    {
        var agent = new AgentDefinition("claude", "Claude Code", "claude",
            ["--append-system-prompt", "secret-one", "--disallowedTools", "Bash(secret-two *)", "--mcp-config={\"key\":\"secret-three\"}", "-nsecret-four", "--system-prompt", "-secret five"], @"C:\h\claude");
        var profile = new TeamProfile("mine", "Mine", "claude", ["--permission-mode", "default", "--append-system-prompt", "secret-six", "--model", "opus"], "Ask", true);
        var json = JsonSerializer.Serialize(Saved(Record(agent, profile, @"C:\work\repo")));
        Assert.DoesNotContain("secret", json);
        // What has a word of its own is kept as that word.
        Assert.Contains("--permission-mode", json);
        Assert.Contains("opus", json);
        // The record names nothing that is a token, a text of a conversation or the briefs' full path.
        var names = Names(JsonNode.Parse(JsonSerializer.Serialize(Saved(Full())))!["Team"]!).Distinct().ToList();
        Assert.Empty(names.Except(["Version", "PaneId", "LeadPaneId", "Lead", "Child", "Tool", "SessionId", "HistoryDirectory", "WorkingDirectory", "ResolvedDirectory", "Role", "Start", "ProfileId", "ProfileName", "PermissionMode",
            "Agent", "Profile", "Salt", "Name", "Values", "Nonce", "StartedAt", "BriefFolder", "Worktree", "Path", "Branch", "Repository", "SourceRoot", "BaseCommit", "RecordId", "Control", "LastTurn", "Turns", "Number", "Status",
            "Marker", "Baseline", "Stamp", "Collected", "EndedAt", "ReplyEnd", "At", "Takeover", "Quota", "Source", "Pool", "ResetsAt", "Error", "Interrupted"]));
        Assert.DoesNotContain(@"\", (string?)JsonNode.Parse(JsonSerializer.Serialize(Saved(Full())))!["Team"]!["BriefFolder"]);
    }

    private static IEnumerable<string> Names(JsonNode? node) => node switch
    {
        JsonObject item => item.SelectMany(pair => Names(pair.Value).Prepend(pair.Key)),
        JsonArray list => list.SelectMany(Names),
        _ => []
    };

    [Fact]
    public void AFolderOfBriefs_IsFoundAgainByItsName()
    {
        var made = TaskFiles.NewChildFolder(AgentAdapters.Of("codex"), @"C:\data", @"C:\temp");
        Assert.Equal(made, TaskFiles.ChildFolder(AgentAdapters.Of("codex"), @"C:\data", @"C:\temp", Path.GetFileName(made)));
        Assert.Throws<ArgumentException>(() => TaskFiles.ChildFolder(AgentAdapters.Of("codex"), @"C:\data", @"C:\temp", @"..\other"));
    }

    [Fact]
    public void APinnedGroup_HasNoTeam()
    {
        var tab = new SavedTab("t", "Builder", [Saved(Full()), Saved(null, "p2")]);
        Assert.All(TabGroups.Put([], tab)[0].Panes, pane => Assert.Null(pane.Team));
        Assert.All(TabGroups.Clean([tab])[0].Panes, pane => Assert.Null(pane.Team));
        Assert.NotNull(tab.Panes[0].Team);
        // An open pinned tab is no other than its group for having a team, and a change of its team is none of the group's.
        Assert.True(TabGroups.Same(tab, TabGroups.Put([], tab)[0]));
        Assert.True(TabGroups.Same(tab, tab with { Panes = [Saved(Full() with { LastTurn = 9 }), tab.Panes[1]] }));
        Assert.False(TabGroups.Same(tab, tab with { Panes = [tab.Panes[0] with { Title = "Other" }, tab.Panes[1]] }));
    }

    // ---- kept current ----

    private static readonly SavedConversation Leading = new("claude", LeadSession, @"C:\h\claude"), Working = new("codex", Session, @"C:\h\codex");

    /// <summary>The record as a start makes it, with the turns it is kept by, the first one begun.</summary>
    private static (SavedTeam Record, ChildTurns Turns, string First) Begun(TurnSignal signal = TurnSignal.StopHook)
    {
        var agent = new AgentDefinition("codex", "Codex", "codex", [], @"C:\h\codex");
        var pane = Saved(null) with { SessionId = null };
        var record = SavedTeam.AtStart(pane, LeadPane, Leading, agent, TeamProfiles.Defaults().Single(item => item.Id == "codex-ask"), null, pane.WorkingDirectory, "m4n5pq", Now);
        var turns = new ChildTurns(signal);
        return (record, turns, turns.Begin(new("m4n5pq")));
    }

    private static void Finish(ChildTurns turns, string turn)
    {
        turns.Reported(ProgramState.Working);
        Assert.True(turns.StopHookFired(DateTimeOffset.UtcNow));
        Assert.True(turns.TryConfirm(turn, "secret reply"));
    }

    /// <summary>The record as the file gives it back; one that could not be gone by fails here.</summary>
    private static SavedTeam Whole(SavedTeam record)
    {
        var pane = JsonSerializer.Deserialize<SavedPane>(JsonSerializer.Serialize(Saved(record)))!;
        Assert.Null(SavedTeam.ProblemOf(pane, Open(pane)));
        return pane.Team!;
    }

    [Fact]
    public void AtItsStart_TheRecordHasAllOfIt_BeforeTheAgentRuns()
    {
        var agent = new AgentDefinition("claude", "Claude Code", "claude", ["--dangerously-skip-permissions"], @"C:\h\claude");
        var profile = TeamProfiles.Defaults().Single(item => item.Id == "claude-ask");
        var pane = new SavedPane(Pane, "claude", "Builder", @"C:\work\link", @"C:\h\claude", Session, Unsaved: true);
        var briefs = TaskFiles.NewChildFolder(AgentAdapters.Of("claude"), @"C:\data", @"C:\temp");
        var record = Whole(SavedTeam.AtStart(pane, LeadPane, Leading, agent, profile, SpawnEffort.Resolve(agent, profile, "high", "opus"), @"D:\real", "m4n5pq", Now, briefs,
            new(@"C:\work\repo", @"C:\work\link", @"C:\work\link", "sicterm/builder-m4n5pq", new string('c', 40))));
        Assert.Equal((Pane, LeadPane, @"C:\work\link", @"D:\real", "Builder", "m4n5pq", 1), (record.PaneId, record.LeadPaneId, record.WorkingDirectory, record.ResolvedDirectory, record.Role, record.Nonce, record.LastTurn));
        Assert.Equal((Leading, new SavedConversation("claude", Session, @"C:\h\claude")), (record.Lead, record.Child));
        Assert.Equal((profile.PermissionMode, "opus", "high"), (record.Start.PermissionMode, record.Start.Model, record.Start.Effort));
        Assert.Equal((Path.GetFileName(briefs), "sicterm/builder-m4n5pq"), (record.BriefFolder, record.Worktree!.Branch));
        Assert.Equal(new SavedTurn(1, TurnStatus.Working, "m4n5pq", Now), Assert.Single(record.Turns!));
    }

    [Fact]
    public void AConversationWithNoIdItsToolTakes_IsSavedAsNone()
    {
        Assert.Equal(new("codex", Session, @"C:\h\codex"), SavedConversation.Of(Saved(null), "codex", Session));
        Assert.Null(SavedConversation.Of(Saved(null), "codex", "not one").SessionId);
        Assert.Null(SavedConversation.Of(Saved(null), "codex", null).SessionId);
        var ubuntu = HostTarget.Wsl("Ubuntu");
        Assert.Equal(ubuntu, SavedConversation.Of(Saved(null) with { Host = ubuntu }, "codex", Session).Host);
    }

    [Fact]
    public void TheRecordFollowsTheTurns_AndKeepsWhatTheLeadHasNotRead()
    {
        var (record, turns, first) = Begun();
        var now = record.Now(Leading, Working with { SessionId = null }, turns);
        Assert.Equal((1, TurnStatus.Working, false), (now.LastTurn, now.Turns!.Single().Status, now.Turns!.Single().Collected));
        // Nothing new: the very same record, so nothing is written.
        Assert.Same(now, now.Now(Leading, Working with { SessionId = null }, turns));

        // Linked to its conversation, and its first request answered.
        Finish(turns, first);
        now = now.Now(null, Working, turns);
        Assert.Equal((Leading, Working), (now.Lead, now.Child));
        Assert.Equal((TurnStatus.Done, false), (now.Turns!.Single().Status, now.Turns!.Single().Collected));

        // A second one while the first is not read: both are kept. The first once read goes, the last stays, read or not.
        var second = turns.Begin(new("q2w3e4", 120, 7));
        now = Whole(now.Now(Leading, Working, turns));
        Assert.Equal([1, 2], now.Turns!.Select(turn => turn.Number));
        Assert.Equal(("q2w3e4", 120L, 7L), (now.Turns![1].Marker, now.Turns[1].Baseline, now.Turns[1].Stamp));
        turns.Answer(first);
        now = now.Now(Leading, Working, turns);
        Assert.Equal([2], now.Turns!.Select(turn => turn.Number));
        Finish(turns, second);
        turns.Answer(second);
        now = Whole(now.Now(Leading, Working, turns));
        Assert.Equal((2, true), (now.Turns!.Single().Number, now.Turns!.Single().Collected));
        Assert.Equal(2, now.LastTurn);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(Saved(now)));
    }

    [Fact]
    public void ARequestAboutToBeSent_IsInTheRecord_AndGoesAgainWhenItIsNotSent()
    {
        var (record, turns, first) = Begun();
        Finish(turns, first);
        turns.Answer(first);
        var before = record.Now(Leading, Working, turns);
        var sending = SavedTurn.Sending(turns.LastTurn + 1, new("q2w3e4", 120, 7), Now);
        var during = Whole(before.Now(Leading, Working, turns, sending));
        Assert.Equal((2, sending), (during.LastTurn, Assert.Single(during.Turns!)));
        // Not sent: as before.
        var after = during.Now(Leading, Working, turns);
        Assert.Equal((before.LastTurn, before.Turns!.Single()), (after.LastTurn, after.Turns!.Single()));
        // Sent: its turn is the one that was saved, and is not in it twice.
        turns.Begin(new("q2w3e4", 120, 7));
        var sent = during.Now(Leading, Working, turns, sending);
        Assert.Equal((2, 2, "q2w3e4"), (sent.LastTurn, sent.Turns!.Single().Number, sent.Turns!.Single().Marker));
        // Its number is not given again once it was taken back.
        Assert.True(turns.Withdraw(turns.Current!.Id));
        Assert.Equal((2, 1), (sent.Now(Leading, Working, turns).LastTurn, sent.Now(Leading, Working, turns).Turns!.Single().Number));
    }

    [Fact]
    public void WhoDrivesIt_AndHowATurnEnded_AreWholeInEveryState()
    {
        var (record, turns, _) = Begun();
        turns.Reported(ProgramState.Working);
        turns.TakeOver();
        record = Whole(record.Now(Leading, Working, turns));
        Assert.Equal((ChildControl.User, SavedTurn.TakenOver), (record.Control, record.Turns!.Single().Interrupted));
        turns.HandBack();
        record = Whole(record.Now(Leading, Working, turns));
        Assert.Equal((ChildControl.Lead, TurnStatus.Working), (record.Control, record.Turns!.Single().Status));
        turns.Reported(ProgramState.Blocked);
        Assert.Equal(TurnStatus.Blocked, Whole(record.Now(Leading, Working, turns)).Turns!.Single().Status);
        turns.Exited();
        Assert.Equal(TurnStatus.Exited, Whole(record.Now(Leading, Working, turns)).Turns!.Single().Status);
    }

    [Fact]
    public void AConversationTheRecordNames_StaysTheOneItNames_AndOneItDoesNotIsTakenOnceKnown()
    {
        var other = Working with { SessionId = LeadSession };
        var (record, turns, _) = Begun();
        // Not known yet: taken as it is found, whether it runs or has ended.
        record = record with { Lead = Leading with { SessionId = null } };
        Assert.Equal(record.Lead, record.Now(null, Working, turns).Lead);
        record = record.Now(Leading, Working, turns);
        Assert.Equal((Leading, Working), (record.Lead, record.Child));
        // Either pane goes on to another, as by /clear: that one never asked the sub-agent, nor was it asked anything there.
        var elsewhere = Leading with { SessionId = "21234567-89ab-4def-8123-456789abcdef" };
        Assert.Equal((Leading, Working), record.Now(elsewhere, other, turns) is var on ? (on.Lead, on.Child) : default);
        turns.Exited();
        Assert.Equal((Leading, Working), record.Now(elsewhere, other, turns) is var over ? (over.Lead, over.Child) : default);
        var (unknown, ended, _) = Begun();
        ended.Exited();
        Assert.Equal(Working, unknown.Now(Leading, Working, ended).Child);
    }

    [Fact]
    public void ARecordThatCannotBeRead_IsLeftAsItIs()
    {
        var pane = Read("""{"Version":99}""");
        Assert.Same(pane.Team, pane.Team!.Now(Leading, Working, new(TurnSignal.StopHook)));
    }

    [Fact]
    public void AnOlderStateOfAPane_BringsNoOlderRecordBack()
    {
        var older = Saved(Full());
        var current = older with { Team = older.Team! with { LastTurn = 9 } };
        Assert.Equal((9, "Named"), SavedTeam.Kept(current, older with { Title = "Named" }) is var kept ? (kept.Team!.LastTurn, kept.Title) : default);
        // Taken away it stays away, and only a new session takes it away.
        Assert.Null(SavedTeam.Kept(current, older with { Team = null }).Team);
        Assert.Null(SavedTeam.Kept(current with { Team = null }, older).Team);
    }

    [Fact]
    public void ATranscript_NamesItsConversation()
    {
        Assert.Equal(Session, new TranscriptSource(@"C:\h\codex\sessions\2026\12\22\rollout-2026-12-22T09-00-00-" + Session + ".jsonl").SessionOf("codex"));
        Assert.Equal(Session, new TranscriptSource(TranscriptTail.AgyTranscript(@"C:\h\agy", Session)).SessionOf("agy"));
        Assert.Equal(Session, new TranscriptSource(@"C:\h\claude\projects\p\" + Session + ".jsonl").SessionOf("claude"));
        Assert.Equal("ses_0123456789abABCDEFGHIJKLMN", new TranscriptSource(@"C:\h\opencode\opencode.db", "ses_0123456789abABCDEFGHIJKLMN").SessionOf("opencode"));
        Assert.Null(new TranscriptSource(@"C:\h\codex\sessions\rollout.jsonl").SessionOf("codex"));
        Assert.Null(new TranscriptSource("transcript.jsonl").SessionOf("agy"));
        Assert.Null(new TranscriptSource(@"C:\h\opencode\opencode.db").SessionOf("opencode"));
    }

    [Fact]
    public void ANewConversation_LeavesTheTeam_AndTheSameOneStartedAgainKeepsIt()
    {
        var pane = Saved(Full()) with { Unsaved = true };
        Assert.Null(FreshStart.Renewed(pane, "Codex · src", @"C:\h\codex", Now).Team);
        Assert.Same(pane.Team, FreshStart.ForRestart(pane, "codex", Now).Team);
        var grok = pane with { SessionId = null };
        Assert.Same(pane.Team, FreshStart.ForRestart(grok, "grok", Now, idTaken: true).Team);
    }
}
