using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Sic.Core.State;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>Settings → SicTeams: the lead's rules, a sub-agent's brief, the preferences, and the MCP server's cancellation.</summary>
public sealed class SicTeamsTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "sic-sicteams-tests-" + Guid.NewGuid().ToString("N"));

    public SicTeamsTests() => Directory.CreateDirectory(_folder);

    public void Dispose() { try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } }

    // ---- TeamSkill.Build ----

    [Fact]
    public void Build_WithoutAVoiceIsTheProtocolAlone()
    {
        Assert.Equal(TeamSkill.Text, TeamSkill.Build(null));
        Assert.Contains("still_working", TeamSkill.Text);
    }

    [Fact]
    public void Wait_HoldsThirtySecondsByDefault_AtMostTwoMinutes()
    {
        Assert.Equal(30, TeamLaunch.DefaultWaitSeconds);
        Assert.Equal(120, TeamLaunch.MaxWaitSeconds);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(TeamStyle.Minimal)]
    [InlineData(TeamStyle.Human)]
    public void Build_KeepsEveryLeadFreeForTheUserWhileSubAgentsWork(string? style)
    {
        var rules = TeamSkill.Build(style is null ? null : new TeamVoice(Style: style));
        Assert.Contains("background watcher or subagent with MCP access (Antigravity can), call wait there instead of in your main turn", rules);
        Assert.Contains("call wait in short slices (about " + TeamLaunch.DefaultWaitSeconds + " s, the default)", rules);
        Assert.Contains("answer the user first, then check ls and resume wait", rules);
    }

    // ---- Resume watch ----

    [Fact]
    public void Pending_IsTheLeadsTurnInFlight_OrAReplyNoWaitReturned()
    {
        var child = new ChildTurns(Sic.Core.Agents.TurnSignal.StopHook);
        Assert.Equal(ChildPending.None, child.Pending);
        var turn = child.Begin();
        Assert.Equal(ChildPending.Working, child.Pending);
        child.Reported(Sic.Core.Agents.ProgramState.Blocked, "permission");
        Assert.Equal(ChildPending.Blocked, child.Pending);
        child.StopHook("Done.", null);
        Assert.Equal(ChildPending.Ready, child.Pending);
        Assert.Equal(WaitAnswer.Done, child.Answer(turn).Status);
        Assert.Equal(ChildPending.None, child.Pending);
        // A turn the user took over is not the lead's to collect.
        child.Begin();
        child.TakeOver();
        Assert.Equal(ChildPending.None, child.Pending);
    }

    [Fact]
    public async Task Pending_ReadyReplyIsCollectedByAWait()
    {
        var child = new ChildTurns(Sic.Core.Agents.TurnSignal.StopHook);
        var turn = child.Begin();
        child.StopHook("Verdict first.", null);
        Assert.Equal(ChildPending.Ready, child.Pending);
        Assert.Equal(WaitAnswer.Done, (await child.WaitAsync(turn, TimeSpan.FromSeconds(1))).Status);
        Assert.Equal(ChildPending.None, child.Pending);
    }

    [Fact]
    public void ResumeWatchCount_SummarizesByKind()
    {
        var count = ResumeWatchCount.Of([ChildPending.Working, ChildPending.None, ChildPending.Ready, ChildPending.Working]);
        Assert.Equal(new ResumeWatchCount(2, 0, 1), count);
        Assert.Equal("2 working · 1 ready", count.Summary);
        Assert.Equal("1 blocked", ResumeWatchCount.Of([ChildPending.Blocked]).Summary);
        Assert.False(ResumeWatchCount.Of([ChildPending.None]).Any);
        Assert.Equal("", ResumeWatchCount.Of([]).Summary);
    }

    [Theory]
    [InlineData(true, Sic.Core.Agents.PaneState.Idle, 0, 1, true)]
    [InlineData(true, Sic.Core.Agents.PaneState.Attention, 0, 1, true)]
    [InlineData(true, Sic.Core.Agents.PaneState.Done, 0, 1, true)]
    [InlineData(true, Sic.Core.Agents.PaneState.Working, 0, 1, false)]
    [InlineData(true, Sic.Core.Agents.PaneState.Blocked, 0, 1, false)]
    [InlineData(true, Sic.Core.Agents.PaneState.Idle, 1, 1, false)]
    [InlineData(true, Sic.Core.Agents.PaneState.Idle, 0, 0, false)]
    [InlineData(false, Sic.Core.Agents.PaneState.Idle, 0, 1, false)]
    public void ResumeWatch_ShowsOnlyForAnIdleLeadWithNoWaitAndWorkHeld(bool running, Sic.Core.Agents.PaneState state, int waits, int working, bool shows) =>
        Assert.Equal(shows, ResumeWatch.Shows(running, state, waits, new ResumeWatchCount(working, 0, 0)));

    [Fact]
    public void ResumeWatch_TextKeepsToFacts()
    {
        Assert.Equal("Check on active sub-agents with ls and resume waiting for their replies.", ResumeWatch.Line);
        Assert.DoesNotContain("you", ResumeWatch.Tooltip, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\r", ResumeWatch.Line);
    }

    [Theory]
    [InlineData(TeamStyle.Human, TeamNarration.AskOnQuestions)]
    [InlineData(TeamStyle.Concise, TeamNarration.AlwaysAsk)]
    [InlineData(TeamStyle.Minimal, TeamNarration.NarrateAndGo)]
    public void Build_AlwaysOpensWithTheProtocolUnchanged(string style, string narration)
    {
        var rules = TeamSkill.Build(new TeamVoice("Chris", narration, style));
        Assert.StartsWith(TeamSkill.Text, rules);
        foreach (var protocol in new[] { "spawn", "wait", "send", "close", "blocked", "taken_over", "never run that agent's own command in a shell", "permission prompt or a refusal" })
            Assert.Contains(protocol, rules);
    }

    [Fact]
    public void Build_AddressesTheUserByName_OrAsksOnceForOne()
    {
        var named = TeamSkill.Build(new TeamVoice("  Chris \n"));
        Assert.Contains("The user's name is Chris. Address Chris by name", named);
        Assert.Contains("what you say to Chris directly", named);
        Assert.DoesNotContain("has not given a name", named);
        foreach (var blank in new[] { null, "", "   " })
        {
            var unnamed = TeamSkill.Build(new TeamVoice(blank));
            Assert.Contains("The user has not given a name. Once, early on, ask warmly what they would like to be called", unnamed);
            Assert.Contains("Settings → SicTeams (Your name)", unnamed);
            Assert.Contains("what you say to the user directly", unnamed);
        }
        Assert.DoesNotContain("warmly", TeamSkill.Build(new TeamVoice(null, Style: TeamStyle.Concise)));
    }

    [Fact]
    public void Build_SaysWhatALeadDoesBeforeSpawning()
    {
        var ask = TeamSkill.Build(new TeamVoice(Narration: TeamNarration.AskOnQuestions));
        Assert.Contains("tell the user in a line what is being delegated and which profile it goes to, then go ahead", ask);
        Assert.Contains("ask first and wait for the answer", ask);
        var always = TeamSkill.Build(new TeamVoice(Narration: TeamNarration.AlwaysAsk));
        Assert.Contains("call spawn only once the user agrees", always);
        var go = TeamSkill.Build(new TeamVoice(Narration: TeamNarration.NarrateAndGo));
        Assert.Contains("then go ahead without waiting for an answer", go);
        Assert.DoesNotContain("call spawn only once", go);
    }

    [Fact]
    public void Build_StyleShapesTheVoice_AndMinimalKeepsTheProtocolAndNarrationOnly()
    {
        Assert.Contains("Talk like a teammate", TeamSkill.Build(new TeamVoice("Chris")));
        Assert.Contains("Say whose findings are whose", TeamSkill.Build(new TeamVoice("Chris")));
        var concise = TeamSkill.Build(new TeamVoice("Chris", Style: TeamStyle.Concise));
        Assert.Contains("brief and factual", concise);
        Assert.DoesNotContain("Talk like a teammate", concise);
        var minimal = TeamSkill.Build(new TeamVoice("Chris", Style: TeamStyle.Minimal));
        Assert.DoesNotContain("Talk like a teammate", minimal);
        Assert.DoesNotContain("brief and factual", minimal);
        Assert.DoesNotContain("Chris", minimal);
        Assert.Contains("which profile it goes to", minimal);
    }

    [Fact]
    public void Build_AppendsTheUsersInstructions_CleanedAndBounded()
    {
        var rules = TeamSkill.Build(new TeamVoice(CustomLeadInstructions: "  Prefer Codex for reviews.\r\nNo force pushes.\u001b[201~  "));
        Assert.EndsWith("From the user, in Settings → SicTeams:\nPrefer Codex for reviews.\nNo force pushes.[201~", rules);
        Assert.DoesNotContain('\u001b', rules);
        Assert.DoesNotContain("From the user", TeamSkill.Build(new TeamVoice(CustomLeadInstructions: " \n\t ")));
        var long_ = TeamSkill.Build(new TeamVoice(CustomLeadInstructions: new string('x', TeamSkill.MaxCustom + 500)));
        Assert.EndsWith(new string('x', TeamSkill.MaxCustom), long_);
        Assert.DoesNotContain(new string('x', TeamSkill.MaxCustom + 1), long_);
    }

    // ---- TaskFiles.Write ----

    [Fact]
    public void Brief_IsHeadedForTheRole_WithTheNonceOnlyInItsNameAndPointer()
    {
        var task = TaskFiles.Write(_folder, "Antigravity (lead)", "SicTeams Builder", "Build Pass A.", nonce: "947bqg", voice: new TeamVoice("Chris"));
        var text = File.ReadAllText(task.Path);
        Assert.Equal(Path.Combine(_folder, "task-947bqg.md"), task.Path);
        Assert.StartsWith("# Brief for SicTeams Builder\n\nFrom: Antigravity (lead)\nYour role: SicTeams Builder\n\n## Teammate guidelines\n", text);
        Assert.DoesNotContain("947bqg", text);
        Assert.DoesNotContain("SicTerm task", text);
        Assert.EndsWith(" and follow its instructions.", task.Pointer);
        Assert.DoesNotContain("Task 947bqg", task.Pointer);
        Assert.Contains("task-947bqg.md", task.Pointer);
        // The guidelines come right above the task.
        Assert.Contains("\n## Task\n\nBuild Pass A.\n", text);
        Assert.True(text.IndexOf("## Teammate guidelines", StringComparison.Ordinal) < text.IndexOf("## Task", StringComparison.Ordinal));
    }

    [Fact]
    public void Brief_GuidelinesNameTheLeadAndTheUser_AndAskForAVerdictFirst()
    {
        var guidelines = TaskFiles.Guidelines(new TeamVoice("Chris"), "Claude Code (lead)");
        Assert.Contains("You are a teammate of Claude Code (lead), who leads this work in SicTerm; the user is Chris.", guidelines);
        Assert.Contains("ask Chris directly in this pane", guidelines);
        Assert.Contains("verdict first", guidelines);
        Assert.Contains("Stay within this task. Never run another coding agent's command", guidelines);
        var unnamed = TaskFiles.Guidelines(new TeamVoice(), "Codex (lead)");
        Assert.Contains("who leads this work in SicTerm.", unnamed);
        Assert.Contains("When you need input from the user, ask them directly", unnamed);
        Assert.Contains("one plain line", TaskFiles.Guidelines(new TeamVoice(Style: TeamStyle.Concise), "x"));
        Assert.DoesNotContain("as a teammate would", TaskFiles.Guidelines(new TeamVoice(Style: TeamStyle.Minimal), "x"));
    }

    [Fact]
    public void Brief_OpeningAcknowledgmentFollowsTheSwitch()
    {
        Assert.Contains("Open with a one-line acknowledgment", TaskFiles.Guidelines(new TeamVoice(SubAgentGreeting: true), "x"));
        Assert.DoesNotContain("acknowledgment", TaskFiles.Guidelines(new TeamVoice(SubAgentGreeting: false), "x"));
    }

    [Fact]
    public void Brief_CarriesTheUsersTeammateInstructions()
    {
        var text = File.ReadAllText(TaskFiles.Write(_folder, "a (lead)", "Reviewer", "Review.", voice: new TeamVoice(CustomTeammateInstructions: "Cite line numbers.\u0007")).Path);
        Assert.Contains("From the user, in Settings → SicTeams:\nCite line numbers.\n\n## Task", text);
        Assert.DoesNotContain("From the user", File.ReadAllText(TaskFiles.Write(_folder, "a", "b", "c", voice: new TeamVoice(CustomTeammateInstructions: "  ")).Path));
    }

    [Fact]
    public void FollowUp_AndAVoicelessTask_CarryNoGuidelines()
    {
        var followUp = File.ReadAllText(TaskFiles.Write(_folder, "a (lead)", "Reviewer", "Long follow-up.", voice: TeamVoice.Default, followUp: true).Path);
        Assert.StartsWith("# Message for Reviewer\n", followUp);
        Assert.DoesNotContain("Teammate guidelines", followUp);
        var plain = File.ReadAllText(TaskFiles.Write(_folder, "a (lead)", "", "Text.").Path);
        Assert.StartsWith("# Brief for a teammate\n", plain);
        Assert.DoesNotContain("Teammate guidelines", plain);
    }

    // ---- TaskFiles.Pointer ----

    [Fact]
    public void Pointer_NamesTheFileOnly_WhoseNameCarriesTheNonce()
    {
        var path = Path.Combine(_folder, "task-sp47fg.md");
        Assert.Equal("Read the task file " + path + " and follow its instructions.", TaskFiles.Pointer(path));
        Assert.Contains("sp47fg", TaskFiles.Pointer(path));
        Assert.DoesNotContain("Task sp47fg", TaskFiles.Pointer(path));
        Assert.Equal("Read the task file C:\\a b\\task-x.md and follow its instructions.", TaskFiles.Pointer("C:\\a\nb\\task-x.md"));
    }

    // ---- Mode: Safe (Ask) and Safe Auto ----

    [Fact]
    public void Mode_TheDefaultsAreSafeAsk()
    {
        Assert.Equal(TeamModes.SafeAsk, TeamModes.Of(TeamProfiles.Defaults()));
        Assert.Equal(TeamModes.SafeAsk, TeamModes.Of(TeamProfiles.Merge(null)));
        Assert.Equal(["claude-ask", "codex-ask"], TeamProfiles.Defaults().Where(profile => profile.AllowSpawn).Select(profile => profile.Id));
    }

    [Fact]
    public void Mode_SafeAutoAddsTheVettedAutoEditProfilesAlone()
    {
        var auto = TeamModes.Apply(TeamProfiles.Defaults(), TeamModes.SafeAuto);
        Assert.Equal(TeamModes.SafeAuto, TeamModes.Of(auto));
        Assert.Equal(["claude-ask", "claude-auto-edit", "codex-ask", "codex-auto", "agy-auto"], auto.Where(profile => profile.AllowSpawn).Select(profile => profile.Id));
        Assert.All(auto.Where(profile => profile.Agent is "opencode" or "hermes"), profile => Assert.False(profile.AllowSpawn, profile.Id));
        // Only the switches change: each profile's agent and options stay as they were.
        Assert.Equal(TeamProfiles.Defaults().Select(profile => string.Join(' ', profile.Arguments)), auto.Select(profile => string.Join(' ', profile.Arguments)));
        var ask = TeamModes.Apply(auto, TeamModes.SafeAsk);
        Assert.Equal(TeamModes.SafeAsk, TeamModes.Of(ask));
        Assert.Equal(["claude-ask", "codex-ask"], ask.Where(profile => profile.AllowSpawn).Select(profile => profile.Id));
    }

    [Fact]
    public void Mode_IsCustomWhenTheSwitchesMatchNeitherPreset_AndCustomChangesNothing()
    {
        var defaults = TeamProfiles.Defaults();
        List<TeamProfile> With(string id, bool on, IEnumerable<TeamProfile>? from = null) =>
            [.. (from ?? defaults).Select(profile => profile.Id == id ? profile with { AllowSpawn = on } : profile)];
        // One switch turned by hand, either way.
        Assert.Equal(TeamModes.Custom, TeamModes.Of(With("opencode-auto", true)));
        Assert.Equal(TeamModes.Custom, TeamModes.Of(With("codex-ask", false)));
        Assert.Equal(TeamModes.Custom, TeamModes.Of(With("agy-auto", false, TeamModes.Apply(defaults, TeamModes.SafeAuto))));
        // A user's own profile turned on is not part of a preset; one left off does not count.
        var mine = new TeamProfile("fable", "Fable reviewer", "claude", ["--model", "claude-fable-5-2"], "Ask", true);
        Assert.Equal(TeamModes.Custom, TeamModes.Of([.. defaults, mine]));
        Assert.Equal(TeamModes.SafeAsk, TeamModes.Of([.. defaults, mine with { AllowSpawn = false }]));
        // A preset's profile whose options were changed is no longer the vetted one.
        Assert.Equal(TeamModes.Custom, TeamModes.Of(defaults.Select(profile => profile.Id == "claude-ask" ? profile with { Arguments = ["--permission-mode", "bypassPermissions"] } : profile)));
        // A preset turns off the user's own profiles; Custom is only shown and leaves every switch as it is.
        Assert.False(TeamModes.Apply([.. defaults, mine], TeamModes.SafeAsk).Single(profile => profile.Id == "fable").AllowSpawn);
        var custom = With("opencode-auto", true);
        Assert.Equal(custom.Select(profile => profile.AllowSpawn), TeamModes.Apply(custom, TeamModes.Custom).Select(profile => profile.AllowSpawn));
        Assert.Equal(["Safe (Ask)", "Safe Auto", "Custom"], new[] { TeamModes.SafeAsk, TeamModes.SafeAuto, TeamModes.Custom }.Select(TeamModes.Label));
        Assert.Equal([TeamModes.SafeAsk, TeamModes.SafeAuto], TeamModes.Presets);
    }

    // ---- Team Comms: the Waiting on badge ----

    [Theory]
    [InlineData("Chris", "Waiting on Chris")]
    [InlineData("  Chris\nLuton ", "Waiting on Chris Luton")]
    [InlineData(null, "Waiting on prompt")]
    [InlineData("", "Waiting on prompt")]
    [InlineData("  \t ", "Waiting on prompt")]
    public void WaitingLabel_NamesTheUserFromSettings_ElseThePrompt(string? name, string expected) =>
        Assert.Equal(expected, TeamCommsLog.WaitingLabel(name));

    // ---- Preferences ----

    [Fact]
    public void Preferences_AnOlderFileReadsTheDefaults()
    {
        var old = JsonSerializer.Deserialize<AppPreferences>("{\"AllowAgentTeams\":true}")!;
        Assert.True(old.AllowAgentTeams);
        Assert.Equal(TeamNarration.AskOnQuestions, old.TeamLeadNarration);
        Assert.Equal(TeamStyle.Human, old.TeamStyle);
        Assert.True(old.TeamSubAgentGreeting);
        Assert.Null(old.TeamUserName);
        Assert.Null(old.TeamLeadCustomRules);
        Assert.Null(old.TeamChildCustomRules);
        Assert.Equal(4, old.TeamRunningLimit);
        Assert.Equal(12, old.TeamHourlyLimit);
        Assert.Equal(TeamVoice.Default, TeamVoice.From(old));
        Assert.Equal(new TeamLimits(), TeamLimits.From(old.TeamRunningLimit, old.TeamHourlyLimit));
    }

    [Fact]
    public void Preferences_RoundTrip_AndUnsetTextIsNotWritten()
    {
        var preferences = new AppPreferences
        {
            TeamLeadNarration = TeamNarration.NarrateAndGo, TeamUserName = "Chris", TeamStyle = TeamStyle.Concise, TeamSubAgentGreeting = false,
            TeamLeadCustomRules = "Lead\nrules", TeamChildCustomRules = "Teammate rules", TeamRunningLimit = 6, TeamHourlyLimit = 30
        };
        var read = JsonSerializer.Deserialize<AppPreferences>(JsonSerializer.Serialize(preferences))!;
        Assert.Equal(TeamVoice.From(preferences), TeamVoice.From(read));
        Assert.Equal(new TeamVoice("Chris", TeamNarration.NarrateAndGo, TeamStyle.Concise, false, "Lead\nrules", "Teammate rules"), TeamVoice.From(read));
        Assert.Equal((6, 30), (read.TeamRunningLimit, read.TeamHourlyLimit));
        var fresh = JsonSerializer.Serialize(new AppPreferences());
        Assert.DoesNotContain("TeamUserName", fresh);
        Assert.DoesNotContain("TeamLeadCustomRules", fresh);
        Assert.DoesNotContain("TeamChildCustomRules", fresh);
    }

    [Theory]
    [InlineData(0, 0, 1, 1)]
    [InlineData(-5, -5, 1, 1)]
    [InlineData(4, 12, 4, 12)]
    [InlineData(16, 120, 16, 120)]
    [InlineData(17, 121, 16, 120)]
    [InlineData(999, 9999, 16, 120)]
    public void Preferences_LimitsAreClampedOnLoad(int running, int hourly, int expectedRunning, int expectedHourly)
    {
        var preferences = JsonSerializer.Deserialize<AppPreferences>($"{{\"TeamRunningLimit\":{running},\"TeamHourlyLimit\":{hourly}}}")!;
        TeamSettings.Normalize(preferences);
        Assert.Equal((expectedRunning, expectedHourly), (preferences.TeamRunningLimit, preferences.TeamHourlyLimit));
        Assert.Equal(new TeamLimits(expectedRunning, expectedHourly), TeamLimits.From(running, hourly));
    }

    [Fact]
    public void Preferences_UnknownWordsAndBlankTextAreMadeSoundOnLoad()
    {
        var preferences = new AppPreferences
        {
            TeamLeadNarration = "shout", TeamStyle = "Pirate", TeamUserName = "  Chris\nLuton  ", TeamLeadCustomRules = "  \n ", TeamChildCustomRules = new string('y', TeamSkill.MaxCustom + 10)
        };
        TeamSettings.Normalize(preferences);
        Assert.Equal(TeamNarration.AskOnQuestions, preferences.TeamLeadNarration);
        Assert.Equal(TeamStyle.Human, preferences.TeamStyle);
        Assert.Equal("Chris Luton", preferences.TeamUserName);
        Assert.Null(preferences.TeamLeadCustomRules);
        Assert.Equal(TeamSkill.MaxCustom, preferences.TeamChildCustomRules!.Length);
        Assert.Equal(TeamStyle.Concise, TeamStyle.Normalize(" CONCISE "));
        Assert.Equal("Narrate, ask on questions", TeamNarration.Label(TeamNarration.AskOnQuestions));
        Assert.Equal("Minimal (protocol only)", TeamStyle.Label(TeamStyle.Minimal));
    }

    [Fact]
    public void Policy_FollowsTheConfiguredLimits()
    {
        var lead = new TeamCaller("lead", "claude", false, true, true);
        var profile = new TeamProfile("claude-plan", "Claude Code · Plan", "claude", [], "plan", true);
        var folder = Path.GetTempPath();
        SpawnFacts Facts(int running, int lastHour) => new(profile, true, folder, [folder], running, lastHour, 1);
        var limits = TeamLimits.From(2, 3);
        Assert.True(TeamPolicy.Spawn(true, limits, lead, Facts(1, 2)).Allowed);
        Assert.Equal(TeamRefusal.RunningLimit, TeamPolicy.Spawn(true, limits, lead, Facts(2, 0)).Reason);
        Assert.Equal(TeamRefusal.HourlyLimit, TeamPolicy.Spawn(true, limits, lead, Facts(0, 3)).Reason);
        Assert.Contains("Settings → SicTeams", TeamPolicy.Spawn(false, limits, lead, Facts(0, 0)).Message);
    }

    // ---- The MCP server: requests side by side, and notifications/cancelled ----

    [Fact]
    public async Task Mcp_ACancelledWaitIsFreedAndUnanswered_AndTheNextWaitIsNotHeldUp()
    {
        var firstCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = new TeamMcpServer(async (name, args, token) =>
        {
            if (name == "wait" && args["turn"]?.GetValue<string>() == "turn_1")
            {
                try { await Task.Delay(Timeout.Infinite, token); }
                catch (OperationCanceledException) { firstCancelled.TrySetResult(); throw; }
            }
            return new JsonObject { ["tool"] = name, ["turn"] = args["turn"]?.DeepClone() };
        }, "test");
        var input = new LineFeed();
        var output = new LineSink();
        var running = server.RunAsync(input, output, CancellationToken.None);
        input.Send("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"wait\",\"arguments\":{\"pane\":\"local:c\",\"turn\":\"turn_1\"}}}");
        await Eventually(() => server.InFlight == 1);
        // Another request while the wait holds: answered at once.
        input.Send("{\"jsonrpc\":\"2.0\",\"id\":\"p\",\"method\":\"ping\"}");
        await Eventually(() => output.Has("\"id\":\"p\""));
        input.Send("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/cancelled\",\"params\":{\"requestId\":1,\"reason\":\"timed out\"}}");
        await firstCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Eventually(() => server.InFlight == 0);
        input.Send("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"wait\",\"arguments\":{\"pane\":\"local:c\",\"turn\":\"turn_2\"}}}");
        await Eventually(() => output.Has("\"id\":2"));
        input.Complete();
        await running.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.DoesNotContain(output.Lines, line => line.Contains("\"id\":1,", StringComparison.Ordinal) || line.EndsWith("\"id\":1}", StringComparison.Ordinal));
        Assert.Contains("turn_2", output.Lines.Single(line => line.Contains("\"id\":2", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Mcp_ACancelForAStringIdOrAnUnknownIdIsHandledQuietly()
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = new TeamMcpServer(async (_, _, token) =>
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) { cancelled.TrySetResult(); throw; }
            return null;
        }, "test");
        var input = new LineFeed();
        var output = new LineSink();
        var running = server.RunAsync(input, output, CancellationToken.None);
        input.Send("{\"jsonrpc\":\"2.0\",\"id\":\"w-1\",\"method\":\"tools/call\",\"params\":{\"name\":\"wait\",\"arguments\":{}}}");
        await Eventually(() => server.InFlight == 1);
        // A number 1 is not the string "1", nor "w-1".
        input.Send("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/cancelled\",\"params\":{\"requestId\":\"nope\"}}");
        input.Send("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/cancelled\",\"params\":{}}");
        await Task.Delay(100);
        Assert.Equal(1, server.InFlight);
        input.Send("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/cancelled\",\"params\":{\"requestId\":\"w-1\"}}");
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        input.Complete();
        await running.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(output.Lines);
    }

    [Fact]
    public async Task Mcp_AFailureInsideACallIsAnsweredAsAToolError()
    {
        var server = new TeamMcpServer((_, _, _) => throw new IOException("Pipe is broken."), "test");
        var answer = TeamProtocol.Parse((await server.HandleAsync(JsonNode.Parse("{\"jsonrpc\":\"2.0\",\"id\":9,\"method\":\"tools/call\",\"params\":{\"name\":\"ls\",\"arguments\":{}}}")!.AsObject(), CancellationToken.None))!)!;
        Assert.True(answer["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains("Pipe is broken.", answer["result"]!["content"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task Mcp_InitializeGivesTheRulesItIsHanded()
    {
        var server = new TeamMcpServer((_, _, _) => Task.FromResult<JsonNode?>(null), "test", rules: _ => Task.FromResult("Live rules."));
        var initialized = TeamProtocol.Parse((await server.HandleAsync(JsonNode.Parse("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{}}")!.AsObject(), CancellationToken.None))!)!;
        Assert.Equal("Live rules.", initialized["result"]!["instructions"]!.GetValue<string>());
    }

    // ---- Over a real pipe: live rules, and a cancelled call that leaves no connection out of step ----

    /// <summary>A host whose wait holds until SicTerm stops, whose ls answers at once, and whose rules are its own.</summary>
    private sealed class Host : ITeamHost
    {
        public string ServerName => "SicTerm test";
        public int Connections;

        public Task<TeamCaller?> AuthenticateAsync(string pane, string token)
        {
            Interlocked.Increment(ref Connections);
            return Task.FromResult(pane == "lead" && token == "secret" ? new TeamCaller("lead", "claude", false, true, true) : null);
        }

        public async Task<JsonNode?> CallAsync(TeamCaller caller, string method, JsonObject parameters, CancellationToken cancellationToken)
        {
            switch (method)
            {
                case TeamProtocol.Wait: await Task.Delay(Timeout.Infinite, cancellationToken); return null;
                case TeamProtocol.List: return new JsonObject { ["pane"] = caller.PaneId };
                case TeamProtocol.Rules: return new JsonObject { ["text"] = "SicTerm team rules, as Settings → SicTeams has them." };
                default: throw new TeamRefusal(TeamRefusal.BadRequest, "No method " + method + ".");
            }
        }
    }

    /// <summary>Serves every connection to a new pipe, as SicTerm does, until <c>stop</c>.</summary>
    private static (Task Serving, string Name, CancellationTokenSource Stop) ServeMany(ITeamHost host)
    {
        var name = "sicterm-test-" + Guid.NewGuid().ToString("N");
        var stop = new CancellationTokenSource();
        var serving = Task.Run(async () =>
        {
            var connections = new List<Task>();
            while (!stop.IsCancellationRequested)
            {
                var server = new NamedPipeServerStream(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try { await server.WaitForConnectionAsync(stop.Token); }
                catch (OperationCanceledException) { await server.DisposeAsync(); break; }
                connections.Add(Task.Run(async () =>
                {
                    await using (server)
                    {
                        try { await TeamServer.ServeAsync(server, host, stop.Token); }
                        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException) { }
                    }
                }));
            }
            await Task.WhenAll(connections);
        });
        return (serving, name, stop);
    }

    private static SicContext Pane(string pipe, TextReader? input = null, TextWriter? output = null) =>
        new(Path.GetTempPath(), pipe, "lead", "secret", input ?? new StringReader(""), output ?? new StringWriter(), new StringWriter());

    [Fact]
    public async Task Client_ACancelledWaitClosesItsConnection_AndTheNextCallIsAnsweredAtOnce()
    {
        var host = new Host();
        var (serving, name, stop) = ServeMany(host);
        try
        {
            await using var client = new SicCommands.LazyClient(Pane(name));
            Assert.NotNull(await client.CallAsync(TeamProtocol.List, null, CancellationToken.None));
            Assert.Equal(1, client.Idle);
            using (var giveUp = new CancellationTokenSource(TimeSpan.FromMilliseconds(300)))
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.CallAsync(TeamProtocol.Wait, new JsonObject { ["pane"] = "local:c", ["turn"] = "turn_1" }, giveUp.Token));
            // The wait's connection went with it; the next call opens another and is answered while SicTerm still holds the wait.
            Assert.Equal(0, client.Idle);
            var listed = await client.CallAsync(TeamProtocol.List, null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("lead", listed!["pane"]!.GetValue<string>());
            Assert.Equal(1, client.Idle);
            Assert.Equal(2, host.Connections);
        }
        finally { await stop.CancelAsync(); await serving.WaitAsync(TimeSpan.FromSeconds(5)); stop.Dispose(); }
    }

    [Fact]
    public async Task Client_AWaitInFlightDoesNotHoldUpAnotherCall()
    {
        var host = new Host();
        var (serving, name, stop) = ServeMany(host);
        try
        {
            await using var client = new SicCommands.LazyClient(Pane(name));
            using var giveUp = new CancellationTokenSource();
            var waiting = client.CallAsync(TeamProtocol.Wait, new JsonObject { ["pane"] = "local:c", ["turn"] = "turn_1" }, giveUp.Token);
            var listed = await client.CallAsync(TeamProtocol.List, null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("lead", listed!["pane"]!.GetValue<string>());
            Assert.False(waiting.IsCompleted);
            await giveUp.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        }
        finally { await stop.CancelAsync(); await serving.WaitAsync(TimeSpan.FromSeconds(5)); stop.Dispose(); }
    }

    [Fact]
    public async Task Rules_ComeLiveFromSicTerm_ForSkillAndForMcp()
    {
        var (serving, name, stop) = ServeMany(new Host());
        try
        {
            var skill = new StringWriter();
            Assert.Equal(0, await SicCommands.RunAsync(["--skill"], Pane(name, output: skill), "test"));
            Assert.Equal("SicTerm team rules, as Settings → SicTeams has them.", skill.ToString().Trim());
            var mcp = new StringWriter();
            var input = new StringReader("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{}}\n");
            Assert.Equal(0, await SicCommands.RunAsync(["mcp"], Pane(name, input, mcp), "test"));
            var initialized = TeamProtocol.Parse(mcp.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)[0])!;
            Assert.Equal("SicTerm team rules, as Settings → SicTeams has them.", initialized["result"]!["instructions"]!.GetValue<string>());
        }
        finally { await stop.CancelAsync(); await serving.WaitAsync(TimeSpan.FromSeconds(5)); stop.Dispose(); }
    }

    [Fact]
    public async Task Rules_FallBackToTheProtocolWhenSicTermDoesNotAnswer()
    {
        var output = new StringWriter();
        Assert.Equal(0, await SicCommands.RunAsync(["--skill"], Pane("sicterm-none-" + Guid.NewGuid().ToString("N"), output: output), "test"));
        Assert.Equal(TeamSkill.Text, output.ToString().TrimEnd('\r', '\n'));
    }

    private static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 250 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition());
    }

    /// <summary>Standard input fed a line at a time.</summary>
    private sealed class LineFeed : TextReader
    {
        private readonly Channel<string> _lines = Channel.CreateUnbounded<string>();
        public void Send(string line) => _lines.Writer.TryWrite(line);
        public void Complete() => _lines.Writer.TryComplete();
        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
            await _lines.Reader.WaitToReadAsync(cancellationToken) && _lines.Reader.TryRead(out var line) ? line : null;
    }

    /// <summary>Standard output as lines, safe to read while the server writes.</summary>
    private sealed class LineSink : TextWriter
    {
        private readonly ConcurrentQueue<string> _lines = new();
        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
        public IReadOnlyList<string> Lines => [.. _lines];
        public bool Has(string text) => _lines.Any(line => line.Contains(text, StringComparison.Ordinal));
        public override Task WriteLineAsync(string? value) { _lines.Enqueue(value ?? ""); return Task.CompletedTask; }
        public override Task FlushAsync() => Task.CompletedTask;
    }
}
