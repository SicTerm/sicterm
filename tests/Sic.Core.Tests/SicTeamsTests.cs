using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Sic.Core.Agents;
using Sic.Core.Hosts;
using Sic.Core.Limits;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>Settings → SicTeams: the lead's rules, a sub-agent's brief, the preferences, and the MCP server's cancellation.</summary>
[Collection(RealTimeLimits.Name)]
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
        // A finished sub-agent is closed by default, its reply kept, and never one the user has taken over.
        Assert.EndsWith("\n- " + TeamSkill.CloseRule, TeamSkill.Text);
        Assert.StartsWith("Close each finished sub-agent with close once you have collected its result", TeamSkill.CloseRule);
        Assert.Contains("stays readable in Team Comms", TeamSkill.CloseRule);
        Assert.Contains("Never close one that is taken_over", TeamSkill.CloseRule);
        Assert.DoesNotContain("may stay open", TeamSkill.Text);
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
        Assert.Contains(TeamSkill.WakeRule, rules);
        Assert.Contains(TeamSkill.StayRule, rules);
        Assert.Contains("answer the user first", rules);
    }

    // ---- What a sub-agent holds for its lead ----

    [Fact]
    public void Pending_IsTheLeadsTurnInFlight_OrAReplyNoWaitReturned()
    {
        var child = new ChildTurns(Sic.Core.Agents.TurnSignal.StopHook);
        Assert.Equal(ChildPending.None, child.Pending);
        var turn = child.Begin();
        Assert.Equal(ChildPending.Working, child.Pending);
        child.Reported(Sic.Core.Agents.ProgramState.Blocked, "permission");
        Assert.Equal(ChildPending.Blocked, child.Pending);
        child.Reported(Sic.Core.Agents.ProgramState.Working);
        child.StopHookFired(DateTimeOffset.UtcNow);
        Assert.True(child.TryConfirm(child.Current!.Id, "Done."));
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
        child.StopHookFired(DateTimeOffset.UtcNow);
        Assert.True(child.TryConfirm(child.Current!.Id, "Verdict first."));
        Assert.Equal(ChildPending.Ready, child.Pending);
        Assert.Equal(WaitAnswer.Done, (await child.WaitAsync(turn, TimeSpan.FromSeconds(1))).Status);
        Assert.Equal(ChildPending.None, child.Pending);
    }

    [Theory]
    [InlineData(TeamStyle.Human, TeamNarration.AskOnQuestions)]
    [InlineData(TeamStyle.Concise, TeamNarration.AlwaysAsk)]
    [InlineData(TeamStyle.Minimal, TeamNarration.NarrateAndGo)]
    public void Build_AlwaysOpensWithTheEssentials_AndEndsWithTheProtocolUnchanged(string style, string narration)
    {
        var rules = TeamSkill.Build(new TeamVoice("Chris", narration, style));
        Assert.StartsWith(TeamSkill.Essentials, rules);
        Assert.EndsWith(TeamSkill.Protocol, rules);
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
    public void Build_HasTheUsersInstructionsAfterTheEssentials_CleanedAndBounded()
    {
        var rules = TeamSkill.Build(new TeamVoice(CustomLeadInstructions: "  Prefer Codex for reviews.\r\nNo force pushes.\u001b[201~  "));
        Assert.StartsWith(TeamSkill.Essentials + "\n\n" + TeamSkill.LeadHeading + "\nPrefer Codex for reviews.\nNo force pushes.[201~\n\nWorking with the user:", rules);
        Assert.DoesNotContain('\u001b', rules);
        Assert.DoesNotContain("From the user", TeamSkill.Build(new TeamVoice(CustomLeadInstructions: " \n\t ")));
        var long_ = TeamSkill.Build(new TeamVoice(CustomLeadInstructions: new string('x', TeamSkill.MaxCustom + 500)));
        Assert.Contains(new string('x', TeamSkill.MaxCustom), long_);
        Assert.DoesNotContain(new string('x', TeamSkill.MaxCustom + 1), long_);
    }

    // ---- TaskFiles.Write ----

    [Fact]
    public void Brief_IsHeadedForTheRole_WithTheNonceOnlyInItsNameAndPointer()
    {
        var task = TaskFiles.Write(_folder, "Antigravity (lead)", "SicTeams Builder", "Build Pass A.", nonce: "947bqg", voice: new TeamVoice("Chris"));
        var text = File.ReadAllText(task.Path);
        Assert.Equal(Path.Combine(_folder, "sicteams-builder-build-pass-a-947bqg.md"), task.Path);
        Assert.StartsWith("# Brief for SicTeams Builder\n\nFrom: Antigravity (lead)\nYour role: SicTeams Builder\n\n## Teammate guidelines\n", text);
        Assert.DoesNotContain("947bqg", text);
        Assert.DoesNotContain("SicTerm task", text);
        Assert.Equal("[From Antigravity (lead) -> SicTeams Builder] Build Pass A - full brief at " + task.Path + "; read it and follow its instructions.", task.Pointer);
        Assert.DoesNotContain("Task 947bqg", task.Pointer);
        Assert.EndsWith("-947bqg.md", task.Path);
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
        Assert.Contains("- Start by confirming receipt from Codex (lead) and briefly summarizing the ask in 1–2 sentences (what you are doing and which files or folders you are working in) so Chris watching this pane sees the handoff clearly and can find this session later, then get to work.\n", TaskFiles.Guidelines(new TeamVoice("Chris", SubAgentGreeting: true), "Codex (lead)"));
        Assert.Contains("confirming receipt from the lead and briefly summarizing the ask in 1–2 sentences (what you are doing and which files or folders you are working in) so the user watching", TaskFiles.Guidelines(new TeamVoice(SubAgentGreeting: true), ""));
        Assert.DoesNotContain("confirming receipt", TaskFiles.Guidelines(new TeamVoice(SubAgentGreeting: false), "x"));
    }

    [Fact]
    public void Brief_CarriesTheUsersTeammateInstructions()
    {
        var text = File.ReadAllText(TaskFiles.Write(_folder, "a (lead)", "Reviewer", "Review.", voice: new TeamVoice(CustomTeammateInstructions: "Cite line numbers.\u0007")).Path);
        Assert.Contains(TeamSkill.TeammateHeading + "\nCite line numbers.\n\n## Task", text);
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
    public void Pointer_NamesLeadRoleAskAndFile_WhoseNameCarriesTheNonce()
    {
        var path = Path.Combine(_folder, "reviewer-audit-sp47fg.md");
        var pointer = TaskFiles.Pointer(path, "Codex (lead)", "Reviewer", "Audit the leader screens");
        Assert.Equal("[From Codex (lead) -> Reviewer] Audit the leader screens - full brief at " + path + "; read it and follow its instructions.", pointer);
        Assert.Contains("sp47fg", pointer);
        Assert.DoesNotContain("Task sp47fg", pointer);
        Assert.Equal("[From the lead -> teammate] Full brief at C:\\a b\\x-sp47fg.md; read it and follow its instructions.", TaskFiles.Pointer("C:\\a\nb\\x-sp47fg.md"));
        Assert.Equal("[From a -> R] Follow-up: s - full message at C:\\x.md; read it and follow its instructions.", TaskFiles.Pointer("C:\\x.md", "a", "R", "s", followUp: true));
    }

    // ---- Mode: Safe (Ask) and Safe Auto ----

    [Fact]
    public void Mode_TheDefaultsAreSafeAsk()
    {
        Assert.Equal(TeamModes.SafeAsk, TeamModes.Of(TeamProfiles.Defaults()));
        Assert.Equal(TeamModes.SafeAsk, TeamModes.Of(TeamProfiles.Merge(null)));
        Assert.Equal(["claude-ask", "codex-ask", "codex-read-only"], TeamProfiles.Defaults().Where(profile => profile.AllowSpawn).Select(profile => profile.Id));
    }

    [Fact]
    public void Profiles_CodexReadOnlyAndAntigravityPlanAreDefinedAsProbed()
    {
        var readOnly = Default("codex-read-only");
        Assert.Equal(("Codex · Read-only", "codex", "Read-only", true), (readOnly.Name, readOnly.Agent, readOnly.PermissionMode, readOnly.AllowSpawn));
        Assert.Equal(["--sandbox", "read-only", "--ask-for-approval", "never"], readOnly.Arguments);
        Assert.Equal("Codex · Read-only", readOnly.Label);
        Assert.Equal(TeamLevel.ReadOnly, TeamTiers.Level(readOnly));
        Assert.Equal(TeamLevel.ReadOnly, TeamTiers.Level(readOnly, "codex"));
        Assert.Equal(TeamLevel.Custom, TeamTiers.Level(readOnly, "claude"));
        var plan = Default("agy-plan");
        Assert.Equal(("Antigravity · Plan", "agy", "Plan", false), (plan.Name, plan.Agent, plan.PermissionMode, plan.AllowSpawn));
        Assert.Equal(["--mode", "plan"], plan.Arguments);
        Assert.Equal(TeamLevel.Auto, TeamTiers.Level(plan));
        // Every preset lets agents start Codex · Read-only; none Antigravity · Plan, and Custom changes nothing.
        foreach (var mode in TeamModes.Presets)
        {
            Assert.Contains("codex-read-only", TeamModes.Profiles(mode));
            Assert.DoesNotContain("agy-plan", TeamModes.Profiles(mode));
            var applied = TeamModes.Apply(TeamProfiles.Defaults(), mode);
            Assert.True(applied.Single(profile => profile.Id == "codex-read-only").AllowSpawn, mode);
            Assert.False(applied.Single(profile => profile.Id == "agy-plan").AllowSpawn, mode);
        }
        Assert.Empty(TeamModes.Profiles(TeamModes.Custom));
        // Changed options, or another tool behind the codex id, are no longer vouched for, so no preset turns them on.
        var changed = readOnly with { Arguments = ["--sandbox", "workspace-write", "--ask-for-approval", "never"] };
        Assert.False(TeamModes.Apply([changed], TeamModes.SafeAsk).Single().AllowSpawn);
        Assert.Equal(TeamLevel.Custom, TeamTiers.Level(changed));
        Assert.False(TeamModes.Vouched(readOnly, _ => "claude"));
    }

    [Fact]
    public void Merge_AddsCodexReadOnly_KeepingTheSavedPresetAndEveryUserProfile()
    {
        // Saved lists from before the two profiles existed.
        List<TeamProfile> Saved(string mode) => [.. TeamModes.Apply(TeamProfiles.Defaults(), mode).Where(profile => profile.Id is not ("codex-read-only" or "agy-plan"))
            .Select(profile => profile with { AllowSpawn = TeamModes.Profiles(mode).Contains(profile.Id) && profile.Id != "codex-read-only" })];
        foreach (var mode in TeamModes.Presets)
        {
            var merged = TeamProfiles.Merge(Saved(mode));
            Assert.Equal(mode, TeamModes.Of(merged));
            Assert.True(merged.Single(profile => profile.Id == "codex-read-only").AllowSpawn, mode);
            Assert.False(merged.Single(profile => profile.Id == "agy-plan").AllowSpawn, mode);
            Assert.Equal(TeamProfiles.Defaults().Count, merged.Count);
        }
        // A Custom list, every switch off included, gains codex-read-only Manual only: nothing new for agents to start.
        var allOff = Saved(TeamModes.SafeAsk).Select(profile => profile with { AllowSpawn = false }).ToList();
        var mergedOff = TeamProfiles.Merge(allOff);
        Assert.DoesNotContain(mergedOff, profile => profile.AllowSpawn);
        var hand = Saved(TeamModes.SafeAuto).Select(profile => profile.Id == "agy-accept-edits" ? profile with { AllowSpawn = false } : profile).ToList();
        var mergedHand = TeamProfiles.Merge(hand);
        Assert.False(mergedHand.Single(profile => profile.Id == "codex-read-only").AllowSpawn);
        Assert.Equal(TeamModes.Custom, TeamModes.Of(mergedHand));
        // The user's own profiles and changed defaults stay exactly as saved, in their order, ahead of the added defaults.
        var mine = new TeamProfile("my-codex", "My Codex", "codex", ["--sandbox", "read-only"], "Mine", true);
        var tuned = Default("codex-ask") with { Arguments = ["--ask-for-approval", "on-request", "--sandbox", "workspace-write", "--model", "gpt-6-sol"], AllowSpawn = false };
        var saved = new List<TeamProfile> { mine, tuned };
        var mergedMine = TeamProfiles.Merge(saved);
        Assert.Equal((mine.Id, mine.Name, mine.Agent, mine.PermissionMode, mine.AllowSpawn), (mergedMine[0].Id, mergedMine[0].Name, mergedMine[0].Agent, mergedMine[0].PermissionMode, mergedMine[0].AllowSpawn));
        Assert.Equal(mine.Arguments, mergedMine[0].Arguments);
        Assert.Equal(tuned.Arguments, mergedMine[1].Arguments);
        Assert.False(mergedMine[1].AllowSpawn);
        Assert.False(mergedMine.Single(profile => profile.Id == "codex-read-only").AllowSpawn);
        // A saved codex-read-only, switched off or changed by the user, is kept as saved.
        var savedOff = TeamProfiles.Merge([.. Saved(TeamModes.SafeAsk), Default("codex-read-only") with { AllowSpawn = false }]);
        Assert.False(savedOff.Single(profile => profile.Id == "codex-read-only").AllowSpawn);
        Assert.Equal(TeamModes.Custom, TeamModes.Of(savedOff));
        var renamed = TeamProfiles.Merge([Default("codex-read-only") with { Name = "Reviewer" }]);
        Assert.Equal("Reviewer", renamed.Single(profile => profile.Id == "codex-read-only").Name);
        // A fresh install (nothing saved) is Safe (Ask), Codex · Read-only included.
        Assert.True(TeamProfiles.Merge(null).Single(profile => profile.Id == "codex-read-only").AllowSpawn);
    }

    [Fact]
    public void Merge_DroppingARemovedAgentsProfiles_TurnsNothingOn()
    {
        static TeamProfile Removed(string id, bool on) => new(id, "Hermes", "hermes", [], "Configured approvals", on);
        static IEnumerable<string> Startable(IEnumerable<TeamProfile> profiles) => profiles.Where(profile => profile.AllowSpawn).Select(profile => profile.Id);
        // Safe (Ask) as saved before Codex · Read-only, with the removed agent's profile on: Custom, so Codex · Read-only is Manual only.
        var older = TeamProfiles.Defaults().Where(profile => profile.Id is not ("codex-read-only" or "agy-plan")).ToList();
        var merged = TeamProfiles.Merge([.. older, Removed("hermes-smart", on: true)]);
        Assert.Equal(["claude-ask", "codex-ask"], Startable(merged));
        // The same with it off is Safe (Ask) and stays that preset.
        Assert.Equal(TeamModes.SafeAsk, TeamModes.Of(TeamProfiles.Merge([.. older, Removed("hermes-smart", on: false)])));
        // Its profile alone: every default is added, Manual only.
        merged = TeamProfiles.Merge([Removed("hermes-smart", on: true)]);
        Assert.Empty(Startable(merged));
        Assert.Equal(TeamProfiles.Defaults().Select(profile => profile.Id), merged.Select(profile => profile.Id));
        // One under a default's id, on or off: that default is back, Manual only.
        foreach (var on in new[] { true, false })
        {
            merged = TeamProfiles.Merge([.. TeamProfiles.Defaults().Where(profile => profile.Id != "claude-ask"), Removed("claude-ask", on)]);
            Assert.Equal(["codex-ask", "codex-read-only"], Startable(merged));
            Assert.Equal("claude", merged.Single(profile => profile.Id == "claude-ask").Agent);
        }
        // Saved again without them, the list gains nothing on the next start either.
        Assert.Empty(Startable(TeamProfiles.Merge(TeamProfiles.Merge([Removed("hermes-smart", on: true)]))));
    }

    [Fact]
    public void Mode_SafeAutoAddsTheVettedAutoEditProfilesAlone()
    {
        var auto = TeamModes.Apply(TeamProfiles.Defaults(), TeamModes.SafeAuto);
        Assert.Equal(TeamModes.SafeAuto, TeamModes.Of(auto));
        Assert.Equal(["agy-accept-edits", "claude-ask", "claude-auto-edit", "codex-ask", "codex-auto", "codex-read-only"], auto.Where(profile => profile.AllowSpawn).Select(profile => profile.Id));
        Assert.All(auto.Where(profile => profile.Agent == "opencode"), profile => Assert.False(profile.AllowSpawn, profile.Id));
        // Only the switches change: each profile's agent and options stay as they were.
        Assert.Equal(TeamProfiles.Defaults().Select(profile => string.Join(' ', profile.Arguments)), auto.Select(profile => string.Join(' ', profile.Arguments)));
        var ask = TeamModes.Apply(auto, TeamModes.SafeAsk);
        Assert.Equal(TeamModes.SafeAsk, TeamModes.Of(ask));
        Assert.Equal(["claude-ask", "codex-ask", "codex-read-only"], ask.Where(profile => profile.AllowSpawn).Select(profile => profile.Id));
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
        Assert.Equal(TeamModes.Custom, TeamModes.Of(With("agy-accept-edits", false, TeamModes.Apply(defaults, TeamModes.SafeAuto))));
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
        Assert.Equal(["Safe (Ask)", "Safe Auto", "Auto (walk away)", "Custom"], new[] { TeamModes.SafeAsk, TeamModes.SafeAuto, TeamModes.Auto, TeamModes.Custom }.Select(TeamModes.Label));
        Assert.Equal([TeamModes.SafeAsk, TeamModes.SafeAuto, TeamModes.Auto], TeamModes.Presets);
    }

    [Fact]
    public void Profiles_ClaudeAutoIsClassifierAutoAndManualOnlyByDefault()
    {
        var auto = TeamProfiles.Defaults().Single(profile => profile.Id == "claude-auto");
        Assert.Equal(("Claude Code · Auto", "claude", "Auto", false), (auto.Name, auto.Agent, auto.PermissionMode, auto.AllowSpawn));
        Assert.Equal(["--permission-mode", "auto"], auto.Arguments);
        // Never the mode that skips every check.
        Assert.All(TeamProfiles.Defaults(), profile => Assert.DoesNotContain("bypassPermissions", profile.Arguments));
        Assert.DoesNotContain(TeamProfiles.Defaults(), profile => profile.Arguments.Contains("--dangerously-skip-permissions"));
        // A saved list from before it existed gains it, off.
        var merged = TeamProfiles.Merge([TeamProfiles.Defaults()[0]]);
        Assert.False(merged.Single(profile => profile.Id == "claude-auto").AllowSpawn);
    }

    [Fact]
    public void Mode_AutoAddsClaudeAutoAndAntigravityOpus_OpenCodeStaysManual()
    {
        var walk = TeamModes.Apply(TeamProfiles.Defaults(), TeamModes.Auto);
        Assert.Equal(TeamModes.Auto, TeamModes.Of(walk));
        Assert.Equal(["agy-accept-edits", "agy-auto", "agy-opus", "claude-ask", "claude-auto-edit", "claude-auto", "codex-ask", "codex-auto", "codex-read-only"], walk.Where(profile => profile.AllowSpawn).Select(profile => profile.Id));
        Assert.All(walk.Where(profile => profile.Agent == "opencode"), profile => Assert.False(profile.AllowSpawn, profile.Id));
        // Safe Auto is not mistaken for it, nor it for Safe Auto.
        Assert.Equal(TeamModes.SafeAuto, TeamModes.Of(TeamModes.Apply(walk, TeamModes.SafeAuto)));
        Assert.Equal(TeamModes.Custom, TeamModes.Of(walk.Select(profile => profile.Id == "agy-opus" ? profile with { AllowSpawn = false } : profile)));
    }

    // ---- First-spawn tiers ----

    private static TeamProfile Default(string id) => TeamProfiles.Defaults().Single(profile => profile.Id == id);

    [Fact]
    public void Levels_CoverEveryBuiltIn_AndOnlyUnchangedProfiles()
    {
        var profiles = TeamProfiles.Defaults();
        string[] At(TeamLevel level) => [.. profiles.Where(item => TeamTiers.Level(item) == level).Select(item => item.Id)];
        Assert.Equal(["codex-read-only"], At(TeamLevel.ReadOnly));
        Assert.Equal(["claude-ask", "codex-ask", "grok-default"], At(TeamLevel.Ask));
        Assert.Equal(["agy-accept-edits", "claude-auto-edit", "codex-auto", "grok-auto-edit"], At(TeamLevel.AutoEdit));
        // Antigravity · Plan counts as Auto: plan mode is a workflow, not a sandbox, so no lower ceiling starts it.
        Assert.Equal(["agy-auto", "agy-opus", "agy-plan", "claude-auto", "grok-auto", "opencode-default", "opencode-auto"], At(TeamLevel.Auto));
        Assert.Empty(At(TeamLevel.Custom));
        Assert.Equal("Read-only", TeamTiers.LevelLabel(TeamLevel.ReadOnly));
        foreach (var profile in profiles)
        {
            Assert.Equal(TeamTiers.Level(profile), TeamTiers.Level(profile with { AllowSpawn = !profile.AllowSpawn }));
            Assert.Equal(TeamLevel.Custom, TeamTiers.Level(profile with { Name = "Mine" }));
            Assert.Equal(TeamLevel.Custom, TeamTiers.Level(profile with { PermissionMode = "Ask only" }));
            Assert.Equal(TeamLevel.Custom, TeamTiers.Level(profile with { Arguments = [.. profile.Arguments, "--model", "pinned"] }));
            Assert.Equal(TeamLevel.Custom, TeamTiers.Level(profile, "other"));
        }
    }

    // Every built-in switched on, so each row shows what the ceiling alone decides; Manual only substitutes are tested below.
    private static List<TeamProfile> AllOn() => [.. TeamProfiles.Defaults().Select(profile => profile with { AllowSpawn = true })];

    [Theory]
    [InlineData("claude-ask", null, "claude-ask", "claude-ask")]
    [InlineData("claude-auto-edit", null, "claude-ask", "claude-auto-edit")]
    [InlineData("claude-auto", null, "claude-ask", "claude-auto-edit")]
    [InlineData("codex-read-only", "codex-read-only", "codex-read-only", "codex-read-only")]
    [InlineData("codex-ask", "codex-read-only", "codex-ask", "codex-ask")]
    [InlineData("codex-auto", "codex-read-only", "codex-ask", "codex-auto")]
    [InlineData("agy-auto", null, null, "agy-accept-edits")]
    [InlineData("agy-opus", null, null, "agy-accept-edits")]
    [InlineData("agy-plan", null, null, null)]
    [InlineData("agy-accept-edits", null, null, "agy-accept-edits")]
    [InlineData("grok-default", null, "grok-default", "grok-default")]
    [InlineData("grok-auto-edit", null, "grok-default", "grok-auto-edit")]
    [InlineData("grok-auto", null, "grok-default", "grok-auto-edit")]
    [InlineData("opencode-default", null, null, null)]
    [InlineData("opencode-auto", null, null, null)]
    public void Tier_IsACeiling(string id, string? readOnly, string? ask, string? edit)
    {
        var request = Default(id) with { AllowSpawn = true };
        Assert.Equal(readOnly, TeamTiers.Resolve(request, TeamTiers.ReadOnly, AllOn())?.Id);
        Assert.Equal(ask, TeamTiers.Resolve(request, TeamTiers.Ask, AllOn())?.Id);
        Assert.Equal(edit, TeamTiers.Resolve(request, TeamTiers.AutoEdit, AllOn())?.Id);
        Assert.Same(request, TeamTiers.Resolve(request, TeamTiers.Auto, AllOn()));
    }

    [Theory]
    [InlineData("claude-auto")]
    [InlineData("claude-ask")]
    [InlineData("agy-auto")]
    [InlineData("agy-accept-edits")]
    [InlineData("grok-default")]
    [InlineData("grok-auto")]
    [InlineData("opencode-default")]
    public void Tier_ReadOnlyRefusesEveryAgentWithoutAReadOnlyProfile(string id)
    {
        // Even with every profile switched on, nothing below Ask is put in its place: never Ask, Auto or Antigravity · Plan.
        Assert.Null(TeamTiers.Resolve(Default(id) with { AllowSpawn = true }, TeamTiers.ReadOnly, AllOn()));
        Assert.Null(TeamTiers.Resolve(Default(id) with { AllowSpawn = true }, TeamTiers.ReadOnly, TeamProfiles.Defaults()));
    }

    [Fact]
    public void Tier_ReadOnlyRefusesCustomProfiles_NewlyTickedOrApprovedBefore()
    {
        var agents = BuiltInAgents.Create(_folder).Select(agent => agent with { Enabled = true }).ToList();
        var codex = agents.Single(agent => agent.Id == "codex");
        var custom = new TeamProfile("codex-mine", "Codex · Mine", "codex", ["--sandbox", "workspace-write", "--ask-for-approval", "never"], "Mine", true);
        var profiles = TeamModes.Apply(TeamProfiles.Defaults(), TeamModes.SafeAsk);
        profiles.Add(custom);
        // Ask, Auto-edit and Auto keep it as asked, for its own tick; Read-only refuses it.
        foreach (var tier in new[] { TeamTiers.Ask, TeamTiers.AutoEdit, TeamTiers.Auto }) Assert.Same(custom, TeamTiers.Resolve(custom, tier, profiles, "codex"));
        Assert.Null(TeamTiers.Resolve(custom, TeamTiers.ReadOnly, profiles, "codex"));
        // Newly asked at Read-only: no row for it, so nothing to tick, and a tick passed anyway approves nothing.
        var readOnly = SpawnChoice.ForTier(agents, profiles, TeamTiers.ReadOnly);
        Assert.DoesNotContain(readOnly, choice => choice.Profile.Id == custom.Id);
        Assert.False(new TeamConsent(TeamTiers.ReadOnly, readOnly, [custom.Id]).Covers(custom, codex, null));
        var forced = new TeamConsent(TeamTiers.ReadOnly, [new SpawnChoice(custom, codex)], [custom.Id]);
        Assert.False(forced.Covers(custom, codex, null));
        // Approved before at Ask, then asked again at Read-only: the new approval, which replaces the old one, does not cover it.
        var earlier = new TeamConsent(TeamTiers.Ask, SpawnChoice.ForTier(agents, profiles, TeamTiers.Ask), [custom.Id]);
        Assert.True(earlier.Covers(custom, codex, null));
        var conversation = new TeamConversation("session");
        conversation.Approve(earlier, "session", allowRest: false);
        conversation.Approve(new TeamConsent(TeamTiers.ReadOnly, readOnly, [custom.Id]), "session", allowRest: false);
        Assert.Equal(SpawnQuestion.First, conversation.QuestionFor(custom, codex, null, "session", askEverySpawn: false));
        Assert.True(conversation.Consent!.Covers(Default("codex-read-only"), codex, null));
        // A built-in above the ceiling is never approved either, even if it was among the choices given.
        Assert.False(new TeamConsent(TeamTiers.ReadOnly, [new SpawnChoice(Default("codex-ask"), codex)], []).Covers(Default("codex-ask"), codex, null));
        Assert.True(new TeamConsent(TeamTiers.Ask, [new SpawnChoice(Default("codex-ask"), codex)], []).Covers(Default("codex-ask"), codex, null));
    }

    [Fact]
    public void Tier_AntigravityPlanIsRefusedBelowAuto_NeverStartedAsAnEditor()
    {
        var plan = Default("agy-plan") with { AllowSpawn = true };
        Assert.Contains("agy-plan", TeamTiers.NoStandIn);
        foreach (var tier in new[] { TeamTiers.ReadOnly, TeamTiers.Ask, TeamTiers.AutoEdit })
        {
            Assert.Null(TeamTiers.Resolve(plan, tier, AllOn(), "agy"));
            // With Antigravity · Auto-edit Manual only, the question offers nothing for a plan request below Auto.
            Assert.Empty(SpawnChoice.ForTier([new AgentDefinition("agy", "Antigravity", "agy", [], _folder)], [plan, Default("agy-accept-edits")], tier));
        }
        Assert.Same(plan, TeamTiers.Resolve(plan, TeamTiers.Auto, AllOn(), "agy"));
        // Other Antigravity profiles still lower to Auto-edit.
        Assert.Equal("agy-accept-edits", TeamTiers.Resolve(Default("agy-auto") with { AllowSpawn = true }, TeamTiers.AutoEdit, AllOn(), "agy")?.Id);
    }

    [Fact]
    public void Merge_ReadsThePresetWithTheToolEachAgentStarts()
    {
        // Saved Safe (Ask) switches from before codex-read-only, with one agent id pointed at another tool by a settings file.
        var saved = TeamModes.Apply(TeamProfiles.Defaults(), TeamModes.SafeAsk).Where(profile => profile.Id is not ("codex-read-only" or "agy-plan"))
            .Select(profile => profile with { AllowSpawn = profile.Id is "claude-ask" or "codex-ask" }).ToList();
        foreach (var remapped in new[] { "claude", "codex" })
        {
            string? ToolOf(string id) => id == remapped ? "opencode" : id;
            var merged = TeamProfiles.Merge(saved, ToolOf);
            Assert.False(merged.Single(profile => profile.Id == "codex-read-only").AllowSpawn, remapped);
            Assert.Equal(TeamModes.Custom, TeamModes.Of(merged, ToolOf));
            // The saved switches themselves are untouched.
            Assert.True(merged.Single(profile => profile.Id == "claude-ask").AllowSpawn);
            Assert.True(merged.Single(profile => profile.Id == "codex-ask").AllowSpawn);
        }
        // Each agent on its own tool, the same list stays Safe (Ask) with codex-read-only on.
        var plain = TeamProfiles.Merge(saved, id => id);
        Assert.True(plain.Single(profile => profile.Id == "codex-read-only").AllowSpawn);
        Assert.Equal(TeamModes.SafeAsk, TeamModes.Of(plain, id => id));
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    public void Merge_NothingSaved_ARemappedAgentLeavesCodexReadOnlyManualOnly(string remapped)
    {
        // A settings file with no saved profiles whose agent id points at another tool: Settings reads it as Custom.
        string? ToolOf(string id) => id == remapped ? "opencode" : id;
        var merged = TeamProfiles.Merge(null, ToolOf);
        Assert.False(merged.Single(profile => profile.Id == "codex-read-only").AllowSpawn);
        Assert.Equal(TeamModes.Custom, TeamModes.Of(merged, ToolOf));
        // Every other default keeps the switch it has always had.
        Assert.Equal(TeamProfiles.Defaults().Where(profile => profile.Id != "codex-read-only").Select(profile => (profile.Id, profile.AllowSpawn)),
            merged.Where(profile => profile.Id != "codex-read-only").Select(profile => (profile.Id, profile.AllowSpawn)));
        Assert.True(merged.Single(profile => profile.Id == "claude-ask").AllowSpawn);
        Assert.True(merged.Single(profile => profile.Id == "codex-ask").AllowSpawn);
        Assert.Equal(TeamProfiles.Defaults().Count, merged.Count);
    }

    [Fact]
    public void Merge_NothingSaved_EachAgentOnItsOwnToolIsSafeAskWithCodexReadOnly()
    {
        Assert.Equal(["codex-read-only"], TeamProfiles.LaterDefaults);
        foreach (var merged in new[] { TeamProfiles.Merge(null), TeamProfiles.Merge(null, id => id), TeamProfiles.Merge(null, id => id == "grok" ? "opencode" : id) })
        {
            Assert.True(merged.Single(profile => profile.Id == "codex-read-only").AllowSpawn);
            Assert.Equal(TeamProfiles.Defaults().Select(profile => (profile.Id, profile.AllowSpawn)), merged.Select(profile => (profile.Id, profile.AllowSpawn)));
        }
        Assert.Equal(TeamModes.SafeAsk, TeamModes.Of(TeamProfiles.Merge(null, id => id), id => id));
    }

    [Fact]
    public void Save_OnlyClaudeAutoOn_AskPreviewsAndStartsClaudeAskOnceSaved()
    {
        var agents = BuiltInAgents.Create(_folder).Select(agent => agent with { Enabled = true }).ToList();
        var claude = agents.Single(agent => agent.Id == "claude");
        var profiles = TeamProfiles.Defaults().Select(profile => profile with { AllowSpawn = profile.Id == "claude-auto" }).ToList();
        var named = profiles.Single(profile => profile.Id == "claude-auto");
        // Unticked: claude-ask is Manual only, so nothing starts under Ask.
        Assert.Null(TeamTiers.Resolve(named, TeamTiers.Ask, TeamTiers.Effective(profiles, TeamTiers.Ask, false), "claude"));
        // Ticked: previewed against Safe (Ask) as it will be saved, so claude-ask shows and is approved.
        var preview = TeamTiers.Effective(profiles, TeamTiers.Ask, true);
        var shown = TeamTiers.Resolve(named, TeamTiers.Ask, preview, "claude");
        Assert.Equal("claude-ask", shown?.Id);
        var consent = new TeamConsent(TeamTiers.Ask, SpawnChoice.ForTier(agents, preview, TeamTiers.Ask), []);
        // The preset saved (SetTeamMode), the launch resolves the same profile from the saved list, and the approval covers it.
        var saved = TeamModes.Apply(profiles, TeamTiers.ModeOf(TeamTiers.Ask)!);
        var starts = TeamTiers.Resolve(named, TeamTiers.Ask, saved, "claude");
        Assert.Equal(shown!.Id, starts?.Id);
        Assert.True(consent.Covers(starts!, claude, null));
        Assert.Equal(TeamTiers.Effective(profiles, TeamTiers.Ask, true).Select(profile => profile.AllowSpawn), saved.Select(profile => profile.AllowSpawn));
    }

    [Fact]
    public void Save_CodexAskOff_AskPreviewsReadOnlyUnticked_AndCodexAskTicked_EachAsItStarts()
    {
        var agents = BuiltInAgents.Create(_folder).Select(agent => agent with { Enabled = true }).ToList();
        var codex = agents.Single(agent => agent.Id == "codex");
        var profiles = TeamProfiles.Defaults().Select(profile => profile with { AllowSpawn = profile.Id is "codex-auto" or "codex-read-only" }).ToList();
        var named = profiles.Single(profile => profile.Id == "codex-auto");
        // Unticked: codex-ask is Manual only, so Ask lowers codex-auto to codex-read-only, and that is what starts.
        var asIs = TeamTiers.Effective(profiles, TeamTiers.Ask, false);
        Assert.Equal("codex-read-only", TeamTiers.Resolve(named, TeamTiers.Ask, asIs, "codex")?.Id);
        Assert.Equal("codex-read-only", TeamTiers.Resolve(named, TeamTiers.Ask, profiles, "codex")?.Id);
        var untickedConsent = new TeamConsent(TeamTiers.Ask, SpawnChoice.ForTier(agents, asIs, TeamTiers.Ask), []);
        Assert.True(untickedConsent.Covers(Default("codex-read-only"), codex, null));
        Assert.False(untickedConsent.Covers(Default("codex-ask"), codex, null));
        // Ticked: Safe (Ask) turns codex-ask on, so the preview is codex-ask, and the launch from the saved list is the same.
        var preview = TeamTiers.Effective(profiles, TeamTiers.Ask, true);
        var shown = TeamTiers.Resolve(named, TeamTiers.Ask, preview, "codex");
        Assert.Equal("codex-ask", shown?.Id);
        var consent = new TeamConsent(TeamTiers.Ask, SpawnChoice.ForTier(agents, preview, TeamTiers.Ask), []);
        var saved = TeamModes.Apply(profiles, TeamModes.SafeAsk);
        var starts = TeamTiers.Resolve(named, TeamTiers.Ask, saved, "codex");
        Assert.Equal(shown!.Id, starts?.Id);
        Assert.True(consent.Covers(starts!, codex, null));
        // Read-only has no preset, so ticking Save changes nothing there.
        Assert.Equal(profiles.Select(profile => profile.AllowSpawn), TeamTiers.Effective(profiles, TeamTiers.ReadOnly, true).Select(profile => profile.AllowSpawn));
    }

    [Fact]
    public void Tier_NeverPutsAManualOnlyProfileInARequestsPlace()
    {
        // As SicTerm ships them, codex-read-only may be started by agents, so a Read-only ceiling lowers Codex to it.
        Assert.Equal("codex-read-only", TeamTiers.Resolve(Default("codex-auto"), TeamTiers.ReadOnly, TeamProfiles.Defaults())?.Id);
        Assert.Equal("codex-read-only", TeamTiers.Resolve(Default("codex-ask"), TeamTiers.ReadOnly, TeamProfiles.Defaults())?.Id);
        // Switched to Manual only, it is never the fallback: Codex is refused under Read-only rather than started at Ask.
        var manual = TeamProfiles.Defaults().Select(profile => profile.Id == "codex-read-only" ? profile with { AllowSpawn = false } : profile).ToList();
        Assert.Null(TeamTiers.Resolve(Default("codex-ask"), TeamTiers.ReadOnly, manual));
        Assert.Null(TeamTiers.Resolve(Default("codex-auto") with { AllowSpawn = true }, TeamTiers.ReadOnly, manual));
        // The same at every ceiling: with codex-ask Manual only, an Ask ceiling refuses codex-auto.
        var noAsk = TeamModes.Apply(TeamProfiles.Defaults(), TeamModes.SafeAuto).Select(profile => profile.Id == "codex-ask" ? profile with { AllowSpawn = false } : profile).ToList();
        Assert.Equal("codex-read-only", TeamTiers.Resolve(Default("codex-auto"), TeamTiers.Ask, noAsk)?.Id);
        Assert.Null(TeamTiers.Resolve(Default("claude-auto") with { AllowSpawn = true }, TeamTiers.AutoEdit,
            [.. TeamProfiles.Defaults().Select(profile => profile.Agent == "claude" ? profile with { AllowSpawn = profile.Id == "claude-auto" } : profile)]));
        // Grok as shipped: grok-default is Manual only, so it never stands in for grok-auto under Ask.
        Assert.Null(TeamTiers.Resolve(Default("grok-auto") with { AllowSpawn = true }, TeamTiers.Ask, TeamProfiles.Defaults()));
        // Antigravity · Plan, Manual only as shipped, is never chosen for an Antigravity request at any ceiling, Auto included.
        var agy = TeamModes.Apply(TeamProfiles.Defaults(), TeamModes.Auto);
        foreach (var tier in TeamTiers.Choices)
            foreach (var request in agy.Where(profile => profile.Agent == "agy" && profile.AllowSpawn))
                Assert.NotEqual("agy-plan", TeamTiers.Resolve(request, tier, agy)?.Id);
        // An unknown tier word is no wider than Ask.
        Assert.Equal(TeamLevel.Ask, TeamTiers.Ceiling("other"));
        Assert.Equal(TeamLevel.ReadOnly, TeamTiers.Ceiling(TeamTiers.ReadOnly));
    }

    [Fact]
    public void Consent_SummarizesEachAgentOnce_ByWhatAllowCovers()
    {
        var agents = BuiltInAgents.Create(_folder).Select(agent => agent with { Enabled = true }).ToList();
        var custom = new TeamProfile("mine", "Fast", "claude", ["--permission-mode", "auto", "--model", "x"], "Auto", true);
        var profiles = TeamModes.Apply(TeamProfiles.Defaults(), TeamModes.Auto).Append(custom).ToList();
        foreach (var tier in TeamTiers.Choices)
        {
            var choices = SpawnChoice.ForTier(agents, profiles, tier);
            var coverage = SpawnCoverage.Of(choices);
            var consent = new TeamConsent(tier, choices, []);
            Assert.Equal(coverage.Count, coverage.Select(item => item.Agent.Id).Distinct().Count());
            Assert.All(coverage, item => Assert.True(item.Highest <= TeamTiers.Ceiling(tier)));
            // The number shown is the number Allow covers with no custom profile ticked.
            foreach (var item in coverage)
                Assert.Equal(item.Profiles, choices.Count(choice => choice.Agent.Id == item.Agent.Id && consent.Covers(choice.Profile, choice.Agent, choice.Preview?.ConsentModel)));
            Assert.Equal(coverage.Sum(item => item.Profiles), choices.Count(choice => consent.Covers(choice.Profile, choice.Agent, choice.Preview?.ConsentModel)));
        }
        var codex = Assert.Single(SpawnCoverage.Of(SpawnChoice.ForTier(agents, profiles, TeamTiers.ReadOnly)));
        Assert.Equal(("Codex", "up to Read-only (1 profile)"), (codex.Agent.Name, codex.Text));
        Assert.Equal("up to Auto-edit (3 profiles)", SpawnCoverage.Of(SpawnChoice.ForTier(agents, profiles, TeamTiers.Auto)).Single(item => item.Agent.Id == "codex").Text);
        // A custom profile alone gives its agent no line of its own.
        Assert.Empty(SpawnCoverage.Of(SpawnChoice.ForTier(agents, [custom], TeamTiers.Auto)));
        // Headed by name: the agent's, once.
        Assert.Equal("Antigravity · Auto-edit", TeamProfiles.FullName(Default("agy-accept-edits"), "Antigravity"));
        Assert.Equal("Claude Code · Fast · Auto", TeamProfiles.FullName(custom, "Claude Code"));
    }

    [Fact]
    public void Coverage_ByLevel_HighestFirst_SkipsEmptyLevels_AndNamesTheUncovered()
    {
        var agents = BuiltInAgents.Create(_folder).Select(agent => agent with { Enabled = true }).ToList();
        var profiles = TeamProfiles.Defaults().Select(profile => profile with
            { AllowSpawn = profile.Id is "claude-ask" or "claude-auto" or "codex-auto" or "codex-read-only" or "grok-auto" or "agy-auto" }).ToList();
        List<SpawnChoice> At(string tier) => SpawnChoice.ForTier(agents, profiles, tier);
        string[] Rows(string tier) => [.. SpawnCoverage.ByLevel(SpawnCoverage.Of(At(tier))).Select(row => TeamTiers.LevelLabel(row.Level) + ": " + string.Join(", ", row.Agents.Select(item => item.Agent.Name)))];
        List<string> Uncovered(string tier) => SpawnCoverage.Uncovered(agents, profiles, At(tier), tier).None;

        // No agent reaches only Ask at Auto, so there is no Ask row; the agents keep the order they are shown in.
        Assert.Equal(["Auto: Antigravity, Claude Code, Grok", "Auto-edit: Codex"], Rows(TeamTiers.Auto));
        Assert.Empty(Uncovered(TeamTiers.Auto));
        Assert.Equal(["Auto-edit: Codex", "Ask: Claude Code"], Rows(TeamTiers.AutoEdit));
        Assert.Equal(["Antigravity", "Grok"], Uncovered(TeamTiers.AutoEdit));
        Assert.Equal(["Ask: Claude Code", "Read-only: Codex"], Rows(TeamTiers.Ask));
        Assert.Equal(["Antigravity", "Grok"], Uncovered(TeamTiers.Ask));
        // Under Read-only, OpenCode is named too, though agents may start none of its profiles.
        Assert.Equal(["Read-only: Codex"], Rows(TeamTiers.ReadOnly));
        Assert.Equal(["Antigravity", "Claude Code", "Grok", "OpenCode"], Uncovered(TeamTiers.ReadOnly).Order());
        Assert.Empty(SpawnCoverage.ByLevel([]));

        var claude = SpawnCoverage.Of(At(TeamTiers.Auto)).Single(item => item.Agent.Id == "claude");
        Assert.Equal("Claude Code · up to Auto · 2 profiles", claude.Spoken);
        Assert.Equal("Claude Code · up to Ask · 1 profile", SpawnCoverage.Of(At(TeamTiers.Ask)).Single(item => item.Agent.Id == "claude").Spoken);

        // An agent with a custom profile alone: its own tick covers it where the ceiling admits one, and nothing does under Read-only.
        List<TeamProfile> mine = [new("mine", "Mine", "claude", ["--model", "x"], "Ask", true)];
        Assert.Empty(SpawnCoverage.Uncovered(agents, mine, SpawnChoice.ForTier(agents, mine, TeamTiers.Ask), TeamTiers.Ask).None);
        Assert.Contains("Claude Code", SpawnCoverage.Uncovered(agents, mine, SpawnChoice.ForTier(agents, mine, TeamTiers.ReadOnly), TeamTiers.ReadOnly).None);
    }

    [Fact]
    public void Coverage_EveryAgentIsCoveredOrNamed_ThoughNoneOfItsProfilesCanStart()
    {
        // Claude Code's own options name a settings file, which no sub-agent of SicTerm's is started with: every preview of it is refused.
        var agents = BuiltInAgents.Create(_folder).Select(agent => agent with { Enabled = true, Arguments = agent.Id == "claude" ? ["--settings", "x.json"] : agent.Arguments }).ToList();
        var custom = new TeamProfile("mine", "Mine", "claude", ["--model", "x"], "Ask", true);
        var all = TeamModes.Apply(TeamProfiles.Defaults(), TeamModes.Auto).Select(profile => profile with { AllowSpawn = profile.AllowSpawn || profile.Agent is "grok" or "opencode" }).ToList();
        foreach (var profiles in new List<TeamProfile>[] { all, [.. all, custom] })
            foreach (var tier in TeamTiers.Choices)
            {
                var choices = SpawnChoice.ForTier(agents, profiles, tier);
                var (none, cannotStart) = SpawnCoverage.Uncovered(agents, profiles, choices, tier);
                // Once each, in one of the three.
                Assert.Equal(agents.Where(agent => AgentAdapters.Of(agent).CanBeChild).Select(agent => agent.Name).Order(),
                    SpawnCoverage.Of(choices).Select(item => item.Agent.Name).Concat(none).Concat(cannotStart).Order());
                Assert.Equal(tier == TeamTiers.ReadOnly ? [] : ["Claude Code"], cannotStart);
            }
        // Its custom profile alone, which cannot start either, is named as well.
        List<TeamProfile> alone = [custom];
        Assert.Equal(["Claude Code"], SpawnCoverage.Uncovered(agents, alone, SpawnChoice.ForTier(agents, alone, TeamTiers.Ask), TeamTiers.Ask).CannotStart);
    }

    [Fact]
    public void Refusal_SaysWhyThePlanProfileIsNotReplaced_ThoughItsAgentIsCovered()
    {
        var agents = BuiltInAgents.Create(_folder).Select(agent => agent with { Enabled = true }).ToList();
        var profiles = TeamProfiles.Defaults().Select(profile => profile with { AllowSpawn = profile.Id is "agy-plan" or "agy-accept-edits" }).ToList();
        var plan = profiles.Single(profile => profile.Id == "agy-plan");
        Assert.Null(TeamTiers.Resolve(plan, TeamTiers.AutoEdit, profiles, "agy"));
        // The row under it has Antigravity up to Auto-edit, so the refusal is not that it has no profile there.
        Assert.Equal(TeamLevel.AutoEdit, Assert.Single(SpawnCoverage.Of(SpawnChoice.ForTier(agents, profiles, TeamTiers.AutoEdit))).Highest);
        Assert.Equal("Antigravity · Plan starts only under Auto. A profile that edits files is never started in its place.", TeamTiers.Refusal(plan, TeamTiers.AutoEdit, "Antigravity", "agy"));
        Assert.Equal(plan.Id, TeamTiers.Resolve(plan, TeamTiers.Auto, profiles, "agy")?.Id);
        // Nor for a custom profile under Read-only, where Codex · Read-only may be covered.
        var mine = new TeamProfile("mine", "Mine", "codex", ["--sandbox", "read-only"], "Own", true);
        Assert.Null(TeamTiers.Resolve(mine, TeamTiers.ReadOnly, [.. profiles, mine], "codex"));
        Assert.Equal("Codex · Mine · Own is a custom profile. Read-only starts only built-in profiles.", TeamTiers.Refusal(mine, TeamTiers.ReadOnly, "Codex", "codex"));
        Assert.Equal("Grok has no built-in profile at or below Read-only.", TeamTiers.Refusal(Default("grok-auto"), TeamTiers.ReadOnly, "Grok", "grok"));
    }

    [Fact]
    public void Save_KeepsEnabledProfilesInNoPreset_AndTheQuestionPreviewsWhatIsSaved()
    {
        var agents = BuiltInAgents.Create(_folder).Select(agent => agent with { Enabled = true }).ToList();
        var custom = new TeamProfile("mine", "Mine", "claude", ["--permission-mode", "auto", "--model", "x"], "Auto", true);
        // A preset's profile the user gave a model is the user's own too.
        var changed = Default("codex-auto") with { Arguments = [.. Default("codex-auto").Arguments, "--model", "y"], AllowSpawn = true };
        List<TeamProfile> profiles = [.. TeamProfiles.Defaults().Select(profile => profile.Id == "codex-auto" ? changed
            : profile with { AllowSpawn = profile.Id is "agy-plan" or "claude-ask" or "claude-auto" or "grok-auto" or "grok-default" or "opencode-auto" }), custom, custom with { Id = "off", AllowSpawn = false }];
        string[] others = ["agy-plan", "codex-auto", "grok-auto", "grok-default", "mine", "opencode-auto"];
        foreach (var tier in new[] { TeamTiers.Ask, TeamTiers.AutoEdit, TeamTiers.Auto })
        {
            var saved = TeamTiers.Effective(profiles, tier, saveAsDefault: true);
            // The preset's own built-ins, those above it off, and every other switch as it was.
            var preset = TeamModes.Profiles(TeamTiers.ModeOf(tier)!).Where(id => id != "codex-auto");
            Assert.Equal(preset.Concat(others).Order(StringComparer.Ordinal), saved.Where(profile => profile.AllowSpawn).Select(profile => profile.Id).Order(StringComparer.Ordinal));
            Assert.Equal(profiles.Select(profile => profile with { AllowSpawn = false }), saved.Select(profile => profile with { AllowSpawn = false }));
            // Grok is covered with the save as it is without it, and never named as having no profile.
            var choices = SpawnChoice.ForTier(agents, saved, tier);
            Assert.Contains(SpawnCoverage.Of(choices), item => item.Agent.Id == "grok");
            Assert.DoesNotContain("Grok", SpawnCoverage.Uncovered(agents, saved, choices, tier).None);
            // Saved again, nothing more changes.
            Assert.Equal(saved.Select(profile => profile.AllowSpawn), TeamTiers.Effective(saved, tier, saveAsDefault: true).Select(profile => profile.AllowSpawn));
        }
        // Picking a mode in Settings is still the preset alone.
        Assert.DoesNotContain(TeamModes.Apply(profiles, TeamModes.Auto), profile => profile.AllowSpawn && others.Contains(profile.Id));
        // An agent id pointed at another tool makes its profile custom, whose switch a save leaves alone.
        Assert.True(TeamTiers.Effective(profiles, TeamTiers.Ask, true, id => id == "claude" ? "grok" : id).Single(profile => profile.Id == "claude-auto").AllowSpawn);
    }

    [Fact]
    public void Opening_IsTheSavedCeilingWhateverOtherProfilesAreOn_AndNeverBelowTheRequest()
    {
        List<TeamProfile> With(string mode, params string[] on) => [.. TeamModes.Apply(TeamProfiles.Defaults(), mode).Select(profile => on.Contains(profile.Id) ? profile with { AllowSpawn = true } : profile)];
        // Saved at Auto with Grok on, the list reads as Custom, and the next question still opens on Auto.
        var saved = TeamTiers.Effective(With(TeamModes.SafeAsk, "grok-auto"), TeamTiers.Auto, saveAsDefault: true);
        Assert.Equal((TeamModes.Custom, TeamModes.Auto), (TeamModes.Of(saved), TeamModes.OfPresetProfiles(saved)));
        Assert.Equal(TeamTiers.Auto, TeamTiers.Opening(saved, Default("claude-ask")));
        // A request above it opens on its own level, so the choice as it is starts it.
        var ask = With(TeamModes.SafeAsk, "grok-auto");
        Assert.Equal(TeamTiers.Auto, TeamTiers.Opening(ask, Default("grok-auto")));
        Assert.Equal(TeamTiers.Ask, TeamTiers.Opening(ask, Default("claude-ask")));
        Assert.Equal(TeamTiers.Ask, TeamTiers.Opening(ask, new TeamProfile("mine", "Mine", "claude", ["--model", "x"], "Auto", true)));
        // A plain preset opens as it always has, and switches that match none on the request's own level.
        foreach (var mode in TeamModes.Presets)
            Assert.All(With(mode).Where(profile => profile.AllowSpawn), profile => Assert.Equal(TeamTiers.Of(mode, profile), TeamTiers.Opening(With(mode), profile)));
        List<TeamProfile> hand = [.. TeamProfiles.Defaults().Select(profile => profile with { AllowSpawn = profile.Id == "claude-auto" })];
        Assert.Equal(TeamModes.Custom, TeamModes.OfPresetProfiles(hand));
        Assert.Equal(TeamTiers.Auto, TeamTiers.Opening(hand, hand.Single(profile => profile.Id == "claude-auto")));
        Assert.Equal(TeamModes.Custom, TeamModes.OfPresetProfiles([]));
    }

    [Fact]
    public void CustomTicks_HoldThroughTheCeilingAndSave_AndStartFromTheApproval()
    {
        var agents = BuiltInAgents.Create(_folder).Select(agent => agent with { Enabled = true }).ToList();
        List<TeamProfile> profiles = [.. TeamProfiles.Defaults(), new("mine", "Mine", "claude", ["--model", "x"], "Ask", true), new("held", "Held", "codex", ["--model", "y"], "Ask", true)];
        var ticks = new CustomTicks();
        // The rows as the question makes them for a ceiling and Save: each custom profile offered, ticked or not. The approval that holds covers "held".
        string[] Ticked(string tier, bool save) => [.. SpawnChoice.ForTier(agents, TeamTiers.Effective(profiles, tier, save), tier)
            .Where(choice => choice.Level == TeamLevel.Custom && ticks.IsTicked(choice.Profile.Id, approved: choice.Profile.Id == "held")).Select(choice => choice.Profile.Id).Order()];
        Assert.Equal(["held"], Ticked(TeamTiers.Ask, false));
        ticks.Set("mine", true);
        foreach (var tier in new[] { TeamTiers.Ask, TeamTiers.AutoEdit, TeamTiers.Auto })
            foreach (var save in new[] { false, true })
                Assert.Equal(["held", "mine"], Ticked(tier, save));
        // Read-only offers no custom profile; back above it, the tick is as it was.
        Assert.Empty(Ticked(TeamTiers.ReadOnly, false));
        Assert.Equal(["held", "mine"], Ticked(TeamTiers.Ask, false));
        // One cleared by hand stays cleared, though the approval covers it.
        ticks.Set("held", false);
        Assert.Equal(["mine"], Ticked(TeamTiers.Auto, true));
    }

    [Fact]
    public void Lowered_NamesTheProfileAskedFor_InALaterStartsQuestionToo()
    {
        var agents = BuiltInAgents.Create(_folder).Select(agent => agent with { Enabled = true }).ToList();
        var claude = agents.Single(agent => agent.Id == "claude");
        var profiles = TeamModes.Apply(TeamProfiles.Defaults(), TeamModes.Auto);
        var conversation = new TeamConversation("one");
        conversation.Approve(new TeamConsent(TeamTiers.Ask, SpawnChoice.ForTier(agents, profiles, TeamTiers.Ask), []), "one", allowRest: false);
        // Under Every time a later claude-auto is lowered by the approval's ceiling, and gets its own question.
        var tier = conversation.ConsentOn(claude.RunsOn)!.Tier;
        var named = profiles.Single(profile => profile.Id == "claude-auto");
        var starts = TeamTiers.Resolve(named, tier, profiles, claude.ToolId)!;
        Assert.Equal(SpawnQuestion.Start, conversation.QuestionFor(starts, claude, null, "one", askEverySpawn: true));
        Assert.Equal("Claude Code · Auto was requested; the Ask ceiling lowers it.", TeamTiers.Lowered(named, starts, claude.Name, tier));
        Assert.Null(TeamTiers.Lowered(starts, starts, claude.Name, tier));
        Assert.Equal("Codex · Auto-edit was requested; the Read-only ceiling lowers it.", TeamTiers.Lowered(Default("codex-auto"), Default("codex-read-only"), "Codex", TeamTiers.ReadOnly));
        // The question is handed the profile the lead named and the approval's ceiling, not the lowered one alone.
        var source = File.ReadAllText(RigExclusionTests.Repo("src", "Sic.App", "MainWindow.Teams.cs"));
        Assert.Contains("ConfirmNextSpawnAsync(lead, named, profile, conversation.ConsentOn(target)!.Tier,", source);
    }

    [Fact]
    public void Consent_ReadOnlyShowsOnlyCodexReadOnly_AndNamesTheAgentsWithNone()
    {
        var agents = BuiltInAgents.Create(_folder).Select(agent => agent with { Enabled = true }).ToList();
        var profiles = TeamModes.Apply(TeamProfiles.Defaults(), TeamModes.Auto);
        var shown = SpawnChoice.ForTier(agents, profiles, TeamTiers.ReadOnly);
        Assert.Equal(["codex-read-only"], shown.Select(choice => choice.Profile.Id));
        Assert.All(shown, choice => Assert.Equal(TeamLevel.ReadOnly, choice.Level));
        var consent = new TeamConsent(TeamTiers.ReadOnly, shown, []);
        var codex = agents.Single(agent => agent.Id == "codex");
        Assert.True(consent.Covers(Default("codex-read-only"), codex, null));
        Assert.False(consent.Covers(Default("codex-ask"), codex, null));
        Assert.False(consent.Covers(Default("claude-ask"), agents.Single(agent => agent.Id == "claude"), null));
        var (covered, uncovered) = SpawnChoice.ReadOnlyCoverage(agents, profiles);
        Assert.Equal(["Codex"], covered);
        Assert.DoesNotContain("Codex", uncovered);
        Assert.Contains("Claude Code", uncovered);
        Assert.Contains("Antigravity", uncovered);
        // Codex · Read-only switched to Manual only, or Codex off: nothing shows, and Codex has none either.
        var manual = profiles.Select(profile => profile.Id == "codex-read-only" ? profile with { AllowSpawn = false } : profile).ToList();
        Assert.Empty(SpawnChoice.ForTier(agents, manual, TeamTiers.ReadOnly));
        Assert.Empty(SpawnChoice.ReadOnlyCoverage(agents, manual).Covered);
        Assert.Contains("Codex", SpawnChoice.ReadOnlyCoverage(agents, manual).Uncovered);
        var codexOff = agents.Select(agent => agent.Id == "codex" ? agent with { Enabled = false } : agent).ToList();
        Assert.DoesNotContain("Codex", SpawnChoice.ReadOnlyCoverage(codexOff, profiles).Uncovered);
        Assert.Empty(SpawnChoice.ReadOnlyCoverage(codexOff, profiles).Covered);
    }

    [Fact]
    public void Tier_SkipsChangedDefaults_AndNeverFallsBackAboveTheCeiling()
    {
        var changed = Default("claude-auto-edit") with { Arguments = ["--permission-mode", "bypassPermissions"] };
        var request = Default("claude-auto");
        Assert.Equal("claude-ask", TeamTiers.Resolve(request, TeamTiers.AutoEdit, [request, changed, Default("claude-ask")])?.Id);
        Assert.Null(TeamTiers.Resolve(request, TeamTiers.AutoEdit, [request, changed]));
        Assert.Null(TeamTiers.Resolve(Default("agy-opus"), TeamTiers.AutoEdit, [Default("agy-accept-edits") with { Agent = "claude", AllowSpawn = true }]));
        Assert.Same(changed, TeamTiers.Resolve(changed, TeamTiers.Ask, [changed]));
    }

    [Fact]
    public void Consent_CoversEachDistinctLaunchAndOnlyTickedCustomProfiles()
    {
        var profiles = TeamModes.Apply(TeamProfiles.Defaults(), TeamModes.Auto);
        var agents = BuiltInAgents.Create(_folder).Select(agent => agent with { Enabled = true }).ToList();
        var codex = agents.Single(agent => agent.Id == "codex");
        var mine = Default("codex-ask") with { Id = "mine" };
        var changed = Default("claude-ask") with { Name = "Changed" };
        profiles.RemoveAll(item => item.Id == changed.Id);
        profiles.AddRange([mine, changed]);
        var shown = SpawnChoice.ForTier(agents, profiles, TeamTiers.Auto);
        var consent = new TeamConsent(TeamTiers.Auto, shown, [mine.Id]);
        Assert.True(consent.Covers(Default("codex-ask"), codex, null));
        Assert.True(consent.Covers(Default("codex-auto"), codex, null));
        Assert.True(consent.Covers(mine, codex, null));
        Assert.False(consent.Covers(changed, agents.Single(item => item.Id == "claude"), null));
        Assert.False(consent.Covers(mine with { Id = "other" }, codex, null));
        Assert.False(consent.Covers(mine, codex with { Arguments = ["--model", "another"] }, null));
        Assert.False(consent.Covers(mine, codex with { Executable = "other" }, null));
        mine.Arguments[0] = "changed";
        Assert.False(consent.Covers(mine, codex, null));
        var lower = SpawnChoice.ForTier([codex], profiles, TeamTiers.Ask);
        Assert.Equal(["codex-ask", "codex-read-only", "mine"], lower.Select(choice => choice.Profile.Id));
        Assert.Empty(SpawnChoice.ForTier([codex with { Enabled = false }], profiles, TeamTiers.Auto));
    }

    [Fact]
    public void Consent_RequiresTheLaunchModelShownForEachRow()
    {
        var agent = new AgentDefinition("agy", "Antigravity", "agy", [], _folder);
        var profile = Default("agy-opus") with { AllowSpawn = true };
        var choices = SpawnChoice.ForTier([agent], [profile], TeamTiers.Auto, "medium");
        var consent = new TeamConsent(TeamTiers.Auto, choices, []);
        Assert.Equal("claude-opus-5-5", Assert.Single(choices).Preview!.LaunchModel);
        // Antigravity's Opus profile runs another model for an effort request: a different model, so a new question.
        Assert.True(consent.Covers(profile, agent, SpawnEffort.Resolve(agent, profile, "medium").ConsentModel));
        Assert.False(consent.Covers(profile, agent, SpawnEffort.Resolve(agent, profile, null).ConsentModel));
    }

    [Fact]
    public void Consent_OpenCodeEffortVariantAloneAsksNothingNew_AnotherModelDoes()
    {
        var agent = new AgentDefinition("opencode", "OpenCode", "opencode", ["--model=provider/model"], _folder);
        var profile = Default("opencode-default") with { AllowSpawn = true };
        var choices = SpawnChoice.ForTier([agent], [profile], TeamTiers.Auto, "high");
        var consent = new TeamConsent(TeamTiers.Auto, choices, []);
        Assert.Equal("provider/model#high", Assert.Single(choices).Preview!.LaunchModel);
        Assert.Equal("provider/model", Assert.Single(choices).Preview!.ConsentModel);
        // Effort is not a permission: another effort, or none, is covered by the same answer.
        Assert.True(consent.Covers(profile, agent, SpawnEffort.Resolve(agent, profile, "low").ConsentModel));
        Assert.True(consent.Covers(profile, agent, SpawnEffort.Resolve(agent, profile, null).ConsentModel));
        var other = agent with { Arguments = ["--model=provider/other"] };
        Assert.False(consent.Covers(profile, other, SpawnEffort.Resolve(other, profile, "high").ConsentModel));
    }

    [Fact]
    public void Consent_NewCodexRolloutClearsThePreviousConversation()
    {
        var at = DateTimeOffset.UtcNow;
        var folder = Path.Combine(_folder, "sessions", at.ToString("yyyy"), at.ToString("MM"), at.ToString("dd"));
        Directory.CreateDirectory(folder);
        string Rollout(int seconds)
        {
            var id = Guid.NewGuid().ToString("D");
            var record = new { type = "session_meta", payload = new { id, cwd = _folder, timestamp = at.AddSeconds(seconds) } };
            File.WriteAllText(Path.Combine(folder, $"rollout-{id}.jsonl"), JsonSerializer.Serialize(record));
            return id;
        }
        var first = Rollout(-5);
        var pane = new SavedPane("pane", "codex", "", _folder, _folder, first);
        var conversation = new TeamConversation(first);
        conversation.Approve(new TeamConsent(TeamTiers.Auto, [], []), first, allowRest: true);
        var other = Rollout(0);
        string? Discover() => LeadSession.Current(pane, "codex", _folder, at.AddMinutes(-1), null, new HashSet<string> { other });
        Assert.Equal(first, Discover());
        var next = Rollout(-2);
        Assert.Equal(next, Discover());
        var moved = conversation.Observe(Discover()!);
        Assert.Equal(next, moved.SessionId);
        Assert.Null(moved.Consent);
        Assert.False(moved.AllowRest);
        Rollout(-1);
        Assert.Null(Discover());
    }

    [Fact]
    public void Consent_ResumedLeadKeepsItsConversationUntilAnotherBegins_AndUntrackedAgentsAreUnknown()
    {
        var at = DateTimeOffset.UtcNow;
        var folder = Path.Combine(_folder, "sessions", at.ToString("yyyy"), at.ToString("MM"), at.ToString("dd"));
        Directory.CreateDirectory(folder);
        // A resumed Codex conversation began before this launch, so no rollout since the launch is its own.
        var resumed = new SavedPane("pane", "codex", "", _folder, _folder, "resumed-session");
        Assert.Equal("resumed-session", LeadSession.Current(resumed, "codex", _folder, at.AddMinutes(-1), null, new HashSet<string>()));
        var id = Guid.NewGuid().ToString("D");
        var record = new { type = "session_meta", payload = new { id, cwd = _folder, timestamp = at.AddSeconds(-1) } };
        File.WriteAllText(Path.Combine(folder, $"rollout-{id}.jsonl"), JsonSerializer.Serialize(record));
        Assert.Equal(id, LeadSession.Current(resumed, "codex", _folder, at.AddMinutes(-1), null, new HashSet<string>()));
        // The only new one there may be another program's: not where it has to be certain.
        Assert.Null(LeadSession.Current(resumed, "codex", _folder, at.AddMinutes(-1), null, new HashSet<string>(), certain: true));
        // Claude Code without status readings, and OpenCode, leave nothing that shows a switch made in place.
        Assert.Null(LeadSession.Current(resumed with { AgentId = "claude" }, "claude", _folder, at.AddMinutes(-1), null, new HashSet<string>()));
        Assert.Null(LeadSession.Current(resumed with { AgentId = "opencode" }, "opencode", _folder, at.AddMinutes(-1), null, new HashSet<string>()));
    }

    [Fact]
    public void Consent_HistoryNotReadInFullIsUnknown_NeverThePreviousConversation()
    {
        var at = DateTimeOffset.UtcNow;
        var launched = at.AddMinutes(-1);
        var none = new HashSet<string>();
        // Codex: no sessions folder at all, then a rollout written since the launch whose first line cannot be read yet.
        var codexHome = Path.Combine(_folder, "codex-home");
        Directory.CreateDirectory(codexHome);
        var codex = new SavedPane("pane", "codex", "", _folder, codexHome, "linked-session");
        Assert.Null(LeadSession.Current(codex, "codex", _folder, launched, null, none));
        var day = Path.Combine(codexHome, "sessions", at.ToString("yyyy"), at.ToString("MM"), at.ToString("dd"));
        Directory.CreateDirectory(day);
        Assert.Equal("linked-session", LeadSession.Current(codex, "codex", _folder, launched, null, none));
        File.WriteAllText(Path.Combine(day, $"rollout-{Guid.NewGuid():D}.jsonl"), "{\"type\":\"session_me");
        Assert.Null(LeadSession.Current(codex, "codex", _folder, launched, null, none));
        // Read in full but never linked: still unknown.
        var unlinked = codex with { HistoryDirectory = Path.Combine(_folder, "codex-unlinked"), SessionId = null };
        Directory.CreateDirectory(Path.Combine(unlinked.HistoryDirectory, "sessions"));
        Assert.Null(LeadSession.Current(unlinked, "codex", _folder, launched, null, none));
        // Antigravity without its history file.
        var empty = Path.Combine(_folder, "empty-home");
        Directory.CreateDirectory(empty);
        Assert.Null(LeadSession.Current(new SavedPane("pane", "agy", "", _folder, empty, "linked-session"), "agy", Path.Combine(_folder, "agy-data"), launched, null, none));
        // A status report written since the launch that cannot be read may be this pane's newest, even when the history, read
        // in full, shows nothing new.
        var agyHome = Path.Combine(_folder, "agy-home");
        Directory.CreateDirectory(agyHome);
        File.WriteAllText(Path.Combine(agyHome, AgyHistoryReader.HistoryFile), "");
        var agy = new SavedPane("pane", "agy", "", _folder, agyHome, "linked-session");
        var data = Path.Combine(_folder, "status-data");
        Directory.CreateDirectory(ClaudeStatusLine.ContextFolder(data));
        Assert.Equal("linked-session", LeadSession.Current(agy, "agy", data, launched, null, none));
        File.WriteAllText(ClaudeStatusLine.ContextFile(data, Guid.NewGuid().ToString("D"))!, "{ not json");
        Assert.Null(LeadSession.Current(agy, "agy", data, launched, null, none));
    }

    [Fact]
    public void Consent_StatusReadingsBelongToThisPaneProcessAndLaunch()
    {
        var pane = new SavedPane("pane", "claude", "", _folder, _folder);
        Directory.CreateDirectory(ClaudeStatusLine.ContextFolder(_folder));
        var at = DateTimeOffset.UtcNow.AddMinutes(-1);
        string Report(string source, int pid, int seconds)
        {
            var id = Guid.NewGuid().ToString("D");
            var context = new ContextReading(id, null, null, null, null, at.AddSeconds(seconds), source, pid);
            File.WriteAllText(ClaudeStatusLine.ContextFile(_folder, id)!, ContextWindow.Serialize(context));
            return id;
        }
        Report("pane", 1, -1);
        Report("pane", 2, 15);
        Report("other", 1, 12);
        string? Discover() => LeadSession.Current(pane, "claude", _folder, at, 1, new HashSet<string>());
        Assert.Null(Discover());
        Report("pane", 1, 2);
        Assert.Equal(Report("pane", 1, 5), Discover());
    }

    [Fact]
    public void Consent_ANewApprovalCarriesItsOwnAnswer_PlainAllowEndsAnEarlierAllowForTheRest()
    {
        var conversation = new TeamConversation("session");
        conversation.Approve(new TeamConsent(TeamTiers.Ask, [], []), "session", allowRest: true);
        Assert.True(conversation.AllowRest);
        // A later first question for a profile the approval did not cover, answered with plain Allow: Every time again.
        var replacement = new TeamConsent(TeamTiers.AutoEdit, [], []);
        conversation.Approve(replacement, "session", allowRest: false);
        Assert.Same(replacement, conversation.Consent);
        Assert.False(conversation.AllowRest);
        // Answered with Allow for the rest, after an earlier one: kept, for a conversation confirmed throughout the question.
        conversation.Approve(new TeamConsent(TeamTiers.Auto, [], []), "session", allowRest: true);
        Assert.True(conversation.AllowRest);
        conversation.Approve(new TeamConsent(TeamTiers.Auto, [], []), null, allowRest: true);
        Assert.False(conversation.AllowRest);
        // The next start's question follows the same rule.
        conversation.Approve(new TeamConsent(TeamTiers.Auto, [], []), "session", allowRest: false);
        conversation.Allowed("session", allowRest: true);
        Assert.True(conversation.AllowRest);
        conversation.Allowed(null, allowRest: true);
        Assert.False(conversation.AllowRest);
        conversation.Allowed("session", allowRest: false);
        Assert.False(conversation.AllowRest);
    }

    // An Auto ceiling with a ticked custom profile, for the approval tests below.
    private (AgentDefinition Agent, TeamProfile Auto, TeamProfile Custom, TeamConsent Approval) AutoAndCustom()
    {
        var agent = new AgentDefinition("claude", "Claude Code", "claude", [], _folder);
        var custom = new TeamProfile("mine", "Mine", "claude", ["--permission-mode", "default"], "Default", true);
        var auto = Default("claude-auto") with { AllowSpawn = true };
        var ask = Default("claude-ask") with { AllowSpawn = true };
        return (agent, auto, custom, new TeamConsent(TeamTiers.Auto, SpawnChoice.ForTier([agent], [auto, ask, custom], TeamTiers.Auto, null), ["mine"]));
    }

    private static SpawnQuestion Question(TeamConversation conversation, AgentDefinition agent, TeamProfile profile, string? confirmedFor, bool askEverySpawn = false) =>
        conversation.QuestionFor(profile, agent, SpawnEffort.Resolve(agent, profile, null).ConsentModel, confirmedFor, askEverySpawn);

    [Fact]
    public void Consent_AnAnswerIsForTheConversationConfirmedBothWhenItsQuestionOpenedAndWhenItWasAnswered()
    {
        Assert.Equal("session", TeamConversation.Confirmed("session", "session"));
        Assert.Null(TeamConversation.Confirmed(null, "session"));
        Assert.Null(TeamConversation.Confirmed("session", null));
        Assert.Null(TeamConversation.Confirmed("session", "other"));
        Assert.Null(TeamConversation.Confirmed(null, null));
    }

    [Fact]
    public void Consent_AConversationBoundWhileTheFirstQuestionIsOpen_TheAnswerCoversOnlyItsOwnStart()
    {
        var (agent, auto, custom, approval) = AutoAndCustom();
        // An unlinked Codex lead: the first question opens with no conversation confirmed.
        var conversation = new TeamConversation();
        string? opened = null;
        // The id arrives while the question is open, and is confirmed when it is answered.
        conversation.Bind("bound-while-open");
        Assert.Equal("bound-while-open", conversation.SessionId);
        conversation.Approve(approval, TeamConversation.Confirmed(opened, conversation.SessionId), allowRest: true);
        Assert.Null(conversation.GrantedFor);
        Assert.False(conversation.AllowRest);
        // The next start, in that confirmed conversation, asks the first question again, under either setting.
        Assert.Equal(SpawnQuestion.First, Question(conversation, agent, auto, "bound-while-open"));
        Assert.Equal(SpawnQuestion.First, Question(conversation, agent, custom, "bound-while-open"));
        Assert.Equal(SpawnQuestion.First, Question(conversation, agent, auto, "bound-while-open", askEverySpawn: true));
        // A later bind cannot reach it: the id is already there.
        conversation.Bind("another");
        Assert.Equal("bound-while-open", conversation.SessionId);
        Assert.Equal(SpawnQuestion.First, Question(conversation, agent, auto, "bound-while-open"));
    }

    [Fact]
    public void Consent_TrackingRecoveredOnALinkedConversation_AnApprovalGrantedWithoutItDoesNotCover()
    {
        var (agent, auto, custom, approval) = AutoAndCustom();
        var conversation = new TeamConversation("linked");
        // The history could not be read when the question opened; it is read again by the answer.
        conversation.Approve(approval, TeamConversation.Confirmed(null, "linked"), allowRest: true);
        Assert.Equal(SpawnQuestion.First, Question(conversation, agent, auto, "linked"));
        Assert.Equal(SpawnQuestion.First, Question(conversation, agent, custom, "linked"));
        // The other way round: confirmed when it opened, unreadable by the answer.
        conversation.Approve(approval, TeamConversation.Confirmed("linked", null), allowRest: true);
        Assert.Equal(SpawnQuestion.First, Question(conversation, agent, auto, "linked"));
        Assert.False(conversation.RestHolds("linked"));
    }

    [Fact]
    public void Consent_AnApprovalGivenBeforeAConversationIsLinkedDoesNotCoverItsStarts()
    {
        // Two Codex sessions in one folder: the lead is unlinked, and the user approves the Auto ceiling and a custom profile
        // under Once per conversation.
        var (agent, auto, custom, approval) = AutoAndCustom();
        var ask = Default("claude-ask") with { AllowSpawn = true };
        var conversation = new TeamConversation();
        conversation.Approve(approval, TeamConversation.Confirmed(null, null), allowRest: false);
        // Its own start is the one it was asked for; any later one, unconfirmed, asks the first question again.
        Assert.Equal(SpawnQuestion.First, Question(conversation, agent, auto, null));
        // The lead moves to another conversation, and the user links it with Link: the ceiling and the custom tick cover nothing in it.
        conversation.Bind("linked-later");
        Assert.Equal("linked-later", conversation.SessionId);
        Assert.False(conversation.Holds("linked-later"));
        Assert.Equal(SpawnQuestion.First, Question(conversation, agent, auto, "linked-later"));
        Assert.Equal(SpawnQuestion.First, Question(conversation, agent, custom, "linked-later"));
        Assert.Equal(SpawnQuestion.First, Question(conversation, agent, ask, "linked-later"));
        // A start's own plain Allow, for the confirmed conversation, does not make it hold.
        conversation.Allowed("linked-later", allowRest: false);
        Assert.Equal(SpawnQuestion.First, Question(conversation, agent, auto, "linked-later"));
        // The same when the id comes from a session found on its own (Observe), not from Link.
        var observed = new TeamConversation();
        observed.Approve(approval, null, allowRest: false);
        var found = observed.Observe("found-later");
        Assert.Same(observed, found);
        Assert.Equal(SpawnQuestion.First, Question(found, agent, custom, "found-later"));
    }

    [Fact]
    public void Consent_ATrackedApprovalCoversLaterStartsInTheSameConversation_NotAfterAMove()
    {
        var (agent, auto, custom, approval) = AutoAndCustom();
        var conversation = new TeamConversation("session");
        conversation.Approve(approval, TeamConversation.Confirmed("session", "session"), allowRest: false);
        Assert.Equal("session", conversation.GrantedFor);
        Assert.Equal(SpawnQuestion.None, Question(conversation, agent, auto, "session"));
        Assert.Equal(SpawnQuestion.None, Question(conversation, agent, custom, "session"));
        // Every time asks each start until Allow for the rest is given for this conversation.
        Assert.Equal(SpawnQuestion.Start, Question(conversation, agent, auto, "session", askEverySpawn: true));
        conversation.Allowed("session", allowRest: true);
        Assert.Equal(SpawnQuestion.None, Question(conversation, agent, auto, "session", askEverySpawn: true));
        // Unconfirmed for a moment: the first question, and Allow for the rest does not hold.
        Assert.Equal(SpawnQuestion.First, Question(conversation, agent, auto, null));
        Assert.False(conversation.RestHolds(null));
        // Confirmed in the same conversation again: covered again.
        Assert.Equal(SpawnQuestion.None, Question(conversation, agent, custom, "session", askEverySpawn: true));
        // A resume of the same conversation keeps it.
        Assert.Same(conversation, conversation.Relaunch("session", resume: true));
        // After a move, a new conversation with nothing of it.
        var moved = conversation.Observe("moved");
        Assert.NotSame(conversation, moved);
        Assert.Null(moved.Consent);
        Assert.Equal(SpawnQuestion.First, Question(moved, agent, auto, "moved"));
        // The old one's approval does not hold for the moved conversation either.
        Assert.Equal(SpawnQuestion.First, Question(conversation, agent, auto, "moved"));
    }

    [Fact]
    public void Consent_TheFinalLaunchCheckNeedsTheSameApprovalStillCoveringTheStart()
    {
        var agent = new AgentDefinition("claude", "Claude Code", "claude", [], _folder);
        var custom = new TeamProfile("mine", "Mine", "claude", ["--permission-mode", "default"], "Default", true);
        var builtIn = Default("claude-ask") with { AllowSpawn = true };
        var choices = SpawnChoice.ForTier([agent], [builtIn, custom], TeamTiers.Ask, null);
        var granted = new TeamConsent(TeamTiers.Ask, choices, ["mine"]);
        var conversation = new TeamConversation("session");
        conversation.Approve(granted, "session", allowRest: false);
        var model = SpawnEffort.Resolve(agent, custom, null).ConsentModel;
        Assert.True(conversation.StillAllows(granted, custom, agent, model));
        Assert.True(conversation.StillAllows(granted, builtIn, agent, SpawnEffort.Resolve(agent, builtIn, null).ConsentModel));
        // The custom profile's options changed since its tick.
        Assert.False(conversation.StillAllows(granted, custom with { Arguments = ["--permission-mode", "acceptEdits"] }, agent, model));
        // The approval was replaced, even by one at the same ceiling without the custom tick.
        var unticked = new TeamConsent(TeamTiers.Ask, choices, []);
        conversation.Approve(unticked, "session", allowRest: false);
        Assert.False(conversation.StillAllows(granted, custom, agent, model));
        Assert.False(conversation.StillAllows(unticked, custom, agent, model));
    }

    // Two starts at once before the lead's conversation is confirmed: each is asked for by a question of its own, and the second answer replaces the first approval
    // while the first launch is still prepared.
    [Theory]
    [InlineData(null, null)]
    [InlineData(null, "session")]
    [InlineData("session", null)]
    [InlineData("session", "session")]
    public void Consent_AnotherStartsAnswerMeanwhile_LeavesALaunchItCoversToo(string? firstFor, string? secondFor)
    {
        var (agent, auto, custom, first) = AutoAndCustom();
        var (_, _, _, second) = AutoAndCustom();
        var conversation = new TeamConversation("session");
        conversation.Approve(first, firstFor, allowRest: false);
        conversation.Approve(second, secondFor, allowRest: false);
        Assert.NotSame(first, conversation.Consent);
        foreach (var profile in new[] { auto, custom }) Assert.True(Stands(conversation, first, agent, profile));
        // And one more after that.
        var (_, _, _, third) = AutoAndCustom();
        conversation.Approve(third, secondFor, allowRest: false);
        Assert.True(Stands(conversation, first, agent, auto));
        Assert.True(Stands(conversation, second, agent, auto));
    }

    [Fact]
    public void Consent_AnotherStartsAnswerMeanwhile_EndsALaunchItDoesNotCover()
    {
        var (agent, auto, custom, first) = AutoAndCustom();
        var ask = Default("claude-ask") with { AllowSpawn = true };
        TeamConversation After(TeamConsent second)
        {
            var conversation = new TeamConversation();
            conversation.Approve(first, null, allowRest: false);
            conversation.Approve(second, null, allowRest: false);
            return conversation;
        }
        // A lower ceiling: what is above it stops, what is under it goes on.
        var lower = After(new(TeamTiers.Ask, SpawnChoice.ForTier([agent], [auto, ask, custom], TeamTiers.Ask, null), ["mine"]));
        Assert.False(Stands(lower, first, agent, auto));
        Assert.True(Stands(lower, first, agent, ask));
        // The custom profile's tick left out.
        var unticked = After(new(TeamTiers.Auto, SpawnChoice.ForTier([agent], [auto, ask, custom], TeamTiers.Auto, null), []));
        Assert.False(Stands(unticked, first, agent, custom));
        Assert.True(Stands(unticked, first, agent, auto));
        // A profile, a model or options the second question did not show.
        Assert.False(Stands(After(new(TeamTiers.Auto, SpawnChoice.ForTier([agent], [ask, custom], TeamTiers.Auto, null), ["mine"])), first, agent, auto));
        var modelled = agent with { Arguments = ["--model", "opus"] };
        Assert.False(Stands(After(new(TeamTiers.Auto, SpawnChoice.ForTier([modelled], [auto, ask, custom], TeamTiers.Auto, null), ["mine"])), first, agent, auto));
        // What allows nothing.
        Assert.False(Stands(After(new(TeamTiers.Auto, [], [])), first, agent, auto));
    }

    [Fact]
    public void Consent_AWiderAnswerMeanwhile_AllowsNothingTheLaunchsOwnDidNot()
    {
        var (agent, auto, _, wide) = AutoAndCustom();
        var ask = Default("claude-ask") with { AllowSpawn = true };
        var own = new TeamConsent(TeamTiers.Ask, SpawnChoice.ForTier([agent], [auto, ask], TeamTiers.Ask, null), []);
        var conversation = new TeamConversation();
        conversation.Approve(own, null, allowRest: false);
        conversation.Approve(wide, null, allowRest: false);
        Assert.True(Stands(conversation, own, agent, ask));
        Assert.False(Stands(conversation, own, agent, auto));
    }

    [Fact]
    public void Consent_ASettingChangedMeanwhile_EndsALaunch_ThoughTheSecondAnswerHasTheNewOne()
    {
        var (agent, auto, custom, first) = AutoAndCustom();
        var conversation = new TeamConversation();
        conversation.Approve(first, null, allowRest: false);
        var changed = custom with { Arguments = ["--permission-mode", "acceptEdits"] };
        var moved = agent with { Executable = "elsewhere" };
        conversation.Approve(new(TeamTiers.Auto, [new(auto, moved), new(changed, agent)], ["mine"]), null, allowRest: false);
        Assert.False(Stands(conversation, first, agent, changed));
        Assert.False(Stands(conversation, first, moved, auto));
    }

    [Fact]
    public void Consent_OfAnotherConversationOrHost_OrWithdrawn_IsNoLaunchs()
    {
        var (agent, auto, _, first) = AutoAndCustom();
        var (_, _, _, second) = AutoAndCustom();
        var before = new TeamConversation("session");
        before.Approve(first, "session", allowRest: false);
        // The lead went on to another conversation, or was started anew: its approval is gone, whatever is answered there.
        foreach (var now in new[] { before.Observe("other"), before.Relaunch("session", resume: false) })
        {
            Assert.False(Stands(now, first, agent, auto));
            now.Approve(second, now.SessionId, allowRest: false);
            Assert.False(Stands(now, first, agent, auto));
            Assert.True(Stands(now, second, agent, auto));
        }
        // An answer for another host neither gives nor takes.
        var ubuntu = HostTarget.Wsl("Ubuntu");
        var there = agent with { Host = ubuntu };
        before.Approve(new(TeamTiers.Ask, [], []), "session", allowRest: false, ubuntu);
        Assert.True(Stands(before, first, agent, auto));
        Assert.False(Stands(before, first, there, auto));
        before.Approve(new(TeamTiers.Auto, [new(auto, there)], []), "session", allowRest: false, ubuntu);
        Assert.False(Stands(before, first, there, auto));
    }

    [Fact]
    public void Consent_ALaunchThatAnotherAnswerLeavesOut_NeverBegins()
    {
        var (agent, auto, _, first) = AutoAndCustom();
        var conversation = new TeamConversation();
        conversation.Approve(first, null, allowRest: false);
        var (allowed, held, excluded) = (new FirstLaunch(), new FirstLaunch(), new FirstLaunch());
        bool Allows() => Stands(conversation, first, agent, auto);
        Assert.True(conversation.TryBegin(allowed, Allows));
        Assert.False(allowed.Hold());
        // SicTerm is to quit, which is another reason.
        held.Hold();
        Assert.False(conversation.TryBegin(held, Allows));
        conversation.Approve(new(TeamTiers.Auto, [], []), null, allowRest: false);
        Assert.Null(conversation.TryBegin(excluded, Allows));
        // Nothing of it has begun.
        Assert.True(excluded.Hold());
    }

    [Fact]
    public async Task Consent_NoAnswerComesBetweenTheLastLookAndTheBeginning()
    {
        var (agent, auto, _, first) = AutoAndCustom();
        var conversation = new TeamConversation();
        conversation.Approve(first, null, allowRest: false);
        var launch = new FirstLaunch();
        var answers = Task.CompletedTask;
        var begun = conversation.TryBegin(launch, () =>
        {
            var allows = Stands(conversation, first, agent, auto);
            answers = Task.Run(() => conversation.Approve(new(TeamTiers.Auto, [], []), null, allowRest: false));
            // Given now, it waits until the launch has begun.
            Assert.False(answers.Wait(TimeSpan.FromMilliseconds(200)));
            return allows && Stands(conversation, first, agent, auto);
        });
        Assert.True(begun);
        await answers.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(Stands(conversation, first, agent, auto));
    }

    [Fact]
    public void Consent_ALaunchWithNoQuestionOfItsOwn_NeedsTheReplacementToHoldForItsConversationToo()
    {
        var (agent, auto, _, first) = AutoAndCustom();
        var (_, _, _, second) = AutoAndCustom();
        var conversation = new TeamConversation("session");
        conversation.Approve(first, "session", allowRest: true);
        Assert.Equal(SpawnQuestion.None, Question(conversation, agent, auto, "session", askEverySpawn: true));
        // The second start was answered while the conversation could not be confirmed: it covers that start alone.
        conversation.Approve(second, null, allowRest: false);
        Assert.Equal(SpawnQuestion.First, Question(conversation, agent, auto, "session"));
        // Confirmed, but without Allow for the rest: under Every time this one is to be asked.
        conversation.Approve(second, "session", allowRest: false);
        Assert.Equal(SpawnQuestion.Start, Question(conversation, agent, auto, "session", askEverySpawn: true));
        Assert.Equal(SpawnQuestion.None, Question(conversation, agent, auto, "session"));
    }

    [Fact]
    public void Consent_DirectOffOrSicTeamsOff_RefusesALead_WhateverWasApproved()
    {
        Assert.True(TeamPolicy.Lead(true, new TeamCaller("lead", "claude", IsChild: false, DirectOn: true)).Allowed);
        Assert.False(TeamPolicy.Lead(true, new TeamCaller("lead", "claude", IsChild: false, DirectOn: false)).Allowed);
        Assert.False(TeamPolicy.Lead(false, new TeamCaller("lead", "claude", IsChild: false, DirectOn: true)).Allowed);
    }

    /// <summary>Whether a start of <paramref name="profile"/> approved by <paramref name="granted"/> goes ahead at its last check.</summary>
    private static bool Stands(TeamConversation conversation, TeamConsent granted, AgentDefinition agent, TeamProfile profile) =>
        conversation.StillAllows(granted, profile, agent, SpawnEffort.Resolve(agent, profile, null).ConsentModel);

    [Fact]
    public void Consent_UnreadableHistoryFromSinceTheLaunchAsksAgainDespiteAnExistingApproval()
    {
        var at = DateTimeOffset.UtcNow;
        var launched = at.AddMinutes(-1);
        var none = new HashSet<string>();
        var conversation = new TeamConversation("linked-session");
        conversation.Approve(new TeamConsent(TeamTiers.Auto, [], []), "linked-session", allowRest: true);
        bool AsksAgain(string? current) => !conversation.Holds(current);

        // Antigravity: a malformed record after every record from before the launch may be a new conversation.
        var agyHome = Path.Combine(_folder, "agy-malformed");
        Directory.CreateDirectory(agyHome);
        var history = Path.Combine(agyHome, AgyHistoryReader.HistoryFile);
        var old = launched.AddHours(-1).ToUnixTimeMilliseconds();
        var agy = new SavedPane("pane", "agy", "", _folder, agyHome, "linked-session");
        var data = Path.Combine(_folder, "agy-malformed-data");
        File.WriteAllText(history, $"{{\"conversationId\":\"old\",\"timestamp\":{old}}}\n");
        Assert.Equal("linked-session", LeadSession.Current(agy, "agy", data, launched, null, none));
        Assert.False(AsksAgain(LeadSession.Current(agy, "agy", data, launched, null, none)));
        File.AppendAllText(history, "{\"conversationId\":\"cut\n");
        Assert.True(AsksAgain(LeadSession.Current(agy, "agy", data, launched, null, none)));
        // A record with an ID but no time is as unreadable.
        File.WriteAllText(history, $"{{\"conversationId\":\"old\",\"timestamp\":{old}}}\n{{\"conversationId\":\"untimed\"}}\n");
        Assert.True(AsksAgain(LeadSession.Current(agy, "agy", data, launched, null, none)));
        // One followed by a record from before the launch is older, and changes nothing.
        File.WriteAllText(history, $"not json\n{{\"conversationId\":\"old\",\"timestamp\":{old}}}\n");
        Assert.False(AsksAgain(LeadSession.Current(agy, "agy", data, launched, null, none)));

        // Codex: a rollout begun since the launch that records no folder may be this pane's.
        var codexHome = Path.Combine(_folder, "codex-no-folder");
        var day = Path.Combine(codexHome, "sessions", at.ToString("yyyy"), at.ToString("MM"), at.ToString("dd"));
        Directory.CreateDirectory(day);
        var codex = new SavedPane("pane", "codex", "", _folder, codexHome, "linked-session");
        Assert.False(AsksAgain(LeadSession.Current(codex, "codex", _folder, launched, null, none)));
        var id = Guid.NewGuid().ToString("D");
        var record = new { type = "session_meta", payload = new { id, timestamp = at.AddSeconds(-1) } };
        File.WriteAllText(Path.Combine(day, $"rollout-{id}.jsonl"), JsonSerializer.Serialize(record));
        Assert.True(AsksAgain(LeadSession.Current(codex, "codex", _folder, launched, null, none)));
    }

    [Fact]
    public void Consent_SurvivesOnlyAResumeOfTheSameConversation()
    {
        var conversation = new TeamConversation();
        conversation.Bind("first");
        conversation.Approve(new TeamConsent(TeamTiers.Auto, [], []), "first", allowRest: true);
        var resumed = conversation.Relaunch("first", resume: true);
        Assert.Same(conversation, resumed);
        Assert.Equal(TeamTiers.Auto, resumed.Consent?.Tier);
        Assert.True(resumed.AllowRest);
        foreach (var next in new[] { conversation.Relaunch("first", false), conversation.Relaunch(null, false), conversation.Relaunch("other", true) })
        {
            Assert.Null(next.Consent);
            Assert.False(next.AllowRest);
        }
    }

    [Theory]
    [InlineData("{}", true)]
    [InlineData("{\"AllowAgentTeams\": false}", false)]
    [InlineData("{\"teamprofiles\": []}", false)]
    [InlineData("{\"TeamRunningLimit\": 4}", false)]
    [InlineData("{\"TeamAskEverySpawn\": true, \"TeamCommsOpen\": true}", true)]
    [InlineData("{\"TeamAskEverySpawn\": false}", false)]
    public void ConfirmationFrequency_MigratesOnlyExistingTeamSettings(string json, bool every)
    {
        var store = new JsonStateStore<AppPreferences>(Path.Combine(_folder, "settings.json"));
        Assert.True(store.Load(() => new()).TeamAskEverySpawn);
        File.WriteAllText(store.FilePath, json);
        var settings = store.Load(() => new());
        Assert.Equal(every, settings.TeamAskEverySpawn);
        store.Save(settings);
        Assert.Equal(every, store.Load(() => new()).TeamAskEverySpawn);
    }

    [Fact]
    public void Unasked_SaysCodexAutoEditRunsCommandsWithoutAsking()
    {
        Assert.Equal("Codex works without asking inside its workspace sandbox and never asks, so anything outside the sandbox fails.", TeamTiers.Unasked(Default("codex-auto")));
        Assert.Equal("Codex runs edits and commands without asking (sandbox danger-full-access).",
            TeamTiers.Unasked(Default("codex-auto") with { Arguments = ["-a", "never", "-s", "danger-full-access"] }));
        Assert.All(TeamProfiles.Defaults(), profile => Assert.NotNull(TeamTiers.Unasked(profile)));
    }

    [Fact]
    public void Profiles_AntigravityAutoEditIsAcceptEdits_InSafeAutoAndAuto_ManualOnlyByDefault()
    {
        var acceptEdits = Default("agy-accept-edits");
        Assert.Equal(("Antigravity · Auto-edit", "agy", "Auto-edit", false), (acceptEdits.Name, acceptEdits.Agent, acceptEdits.PermissionMode, acceptEdits.AllowSpawn));
        Assert.Equal(["--mode", "accept-edits"], acceptEdits.Arguments);
        // Safe Auto starts Antigravity's Auto-edit, never its Auto; Auto (walk away) starts all three.
        Assert.Contains("agy-accept-edits", TeamModes.Profiles(TeamModes.SafeAuto));
        Assert.DoesNotContain("agy-auto", TeamModes.Profiles(TeamModes.SafeAuto));
        Assert.DoesNotContain("agy-opus", TeamModes.Profiles(TeamModes.SafeAuto));
        Assert.Equal(["agy-accept-edits", "agy-auto", "agy-opus"], TeamModes.Profiles(TeamModes.Auto).Where(id => id.StartsWith("agy-", StringComparison.Ordinal)));
        Assert.DoesNotContain(TeamModes.Profiles(TeamModes.SafeAsk), id => id.StartsWith("agy-", StringComparison.Ordinal));
        // A saved list from before it existed gains it, off; a saved Safe Auto that had agy-auto on now reads as Custom.
        Assert.False(TeamProfiles.Merge([Default("claude-ask")]).Single(profile => profile.Id == "agy-accept-edits").AllowSpawn);
        var oldSafeAuto = TeamProfiles.Defaults().Select(profile => profile with { AllowSpawn = profile.Id is "claude-ask" or "codex-ask" or "claude-auto-edit" or "codex-auto" or "agy-auto" });
        Assert.Equal(TeamModes.Custom, TeamModes.Of(oldSafeAuto));
        // Custom starts the question on the tier the profile runs at.
        Assert.Equal(TeamTiers.AutoEdit, TeamTiers.Of(TeamModes.Custom, acceptEdits));
    }

    [Fact]
    public void Unasked_CodexAskSaysItWorksInsideItsSandboxUnasked()
    {
        const string sandboxed = "Codex works without asking inside its workspace sandbox and asks before leaving it.";
        Assert.Equal(sandboxed, TeamTiers.Unasked(Default("codex-ask")));
        // The approval option left out is on-request too; the short forms count.
        Assert.Equal(sandboxed, TeamTiers.Unasked(Default("codex-ask") with { Arguments = ["--sandbox", "workspace-write"] }));
        Assert.Equal(sandboxed, TeamTiers.Unasked(Default("codex-ask") with { Arguments = ["-a", "on-request", "-s", "workspace-write"] }));
        // Other sandboxes or approval policies say nothing here, and never stays as it was.
        Assert.Null(TeamTiers.Unasked(Default("codex-ask") with { Arguments = ["--ask-for-approval", "on-request", "--sandbox", "read-only"] }));
        Assert.Null(TeamTiers.Unasked(Default("codex-ask") with { Arguments = ["--ask-for-approval", "untrusted", "--sandbox", "workspace-write"] }));
        Assert.Null(TeamTiers.Unasked(Default("codex-ask") with { Arguments = [] }));
        Assert.Equal("Codex works without asking inside its workspace sandbox and never asks, so anything outside the sandbox fails.", TeamTiers.Unasked(Default("codex-auto")));
        const string readOnly = "Codex reads files and runs read-only commands without asking, inside its read-only sandbox. It cannot change workspace files.";
        Assert.Equal(readOnly, TeamTiers.Unasked(Default("codex-auto") with { Arguments = ["--ask-for-approval", "never", "--sandbox", "read-only"] }));
        Assert.Equal(readOnly, TeamTiers.Unasked(Default("codex-read-only")));
        Assert.Equal("Codex runs edits and commands without asking.", TeamTiers.Unasked(Default("codex-auto") with { Arguments = ["--ask-for-approval", "never"] }));
        // codex-ask stays Ask, agent-startable, inside Safe (Ask), with its options unchanged.
        Assert.Equal((true, "Ask"), (Default("codex-ask").AllowSpawn, Default("codex-ask").PermissionMode));
        Assert.Equal(["--ask-for-approval", "on-request", "--sandbox", "workspace-write"], Default("codex-ask").Arguments);
        Assert.Contains("codex-ask", TeamModes.Profiles(TeamModes.SafeAsk));
    }

    [Fact]
    public void Unasked_SaysWhatOpenCodeDoesOnItsOwn()
    {
        Assert.Contains("without asking", TeamTiers.Unasked(Default("opencode-default")));
        Assert.Contains("automatically", TeamTiers.Unasked(Default("opencode-auto")));
    }

    [Fact]
    public void Tier_StartsOnTheModesTier_AndSavesAsItsPreset()
    {
        Assert.Equal(TeamTiers.Ask, TeamTiers.Of(TeamModes.SafeAsk, Default("claude-ask")));
        Assert.Equal(TeamTiers.AutoEdit, TeamTiers.Of(TeamModes.SafeAuto, Default("claude-ask")));
        Assert.Equal(TeamTiers.Auto, TeamTiers.Of(TeamModes.Auto, Default("codex-ask")));
        // Custom: the tier the requested profile already runs at, so leaving the choice starts what was asked for.
        Assert.Equal(TeamTiers.Auto, TeamTiers.Of(TeamModes.Custom, Default("agy-auto")));
        Assert.Equal(TeamTiers.AutoEdit, TeamTiers.Of(TeamModes.Custom, Default("codex-auto")));
        Assert.Equal(TeamTiers.Auto, TeamTiers.Of(TeamModes.Custom, Default("opencode-default")));
        Assert.Equal(TeamTiers.ReadOnly, TeamTiers.Of(TeamModes.Custom, Default("codex-read-only")));
        Assert.Equal(TeamTiers.Auto, TeamTiers.Of(TeamModes.Custom, Default("agy-plan")));
        // Read-only matches no preset, so it is never saved as the default.
        Assert.Equal([null, TeamModes.SafeAsk, TeamModes.SafeAuto, TeamModes.Auto], TeamTiers.Choices.Select(TeamTiers.ModeOf));
        Assert.Equal(["Read-only", "Ask", "Auto-edit", "Auto"], TeamTiers.Choices.Select(TeamTiers.ShortLabel));
        // One plain sentence each; what a profile does without asking is its own line (Unasked).
        Assert.Equal(["Only profiles that cannot change workspace files start.",
                "Each agent asks by its own rules; Codex edits inside its sandbox without asking.",
                "File edits run without asking; commands follow each agent's own rules.",
                "Edits and commands run without asking."],
            TeamTiers.Choices.Select(TeamTiers.Label));
        // Each built-in level names its agent, Antigravity's included.
        Assert.Equal("Antigravity edits files and runs basic file commands without asking.", TeamTiers.Unasked(Default("agy-accept-edits")));
        Assert.Equal("Claude Code asks before edits and commands.", TeamTiers.Unasked(Default("claude-ask")));
        // Antigravity · Plan is described as the workflow it is, never as asking or as read-only.
        var plan = TeamTiers.Unasked(Default("agy-plan"))!;
        Assert.Equal("Antigravity plans before it works. Plan mode is a workflow, not a sandbox, so edits and commands can run without asking.", plan);
        Assert.DoesNotContain("asks before", plan);
        Assert.Null(TeamTiers.Unasked(Default("agy-plan") with { Arguments = ["--mode", "plan", "--model", "x"] }));
        // A ceiling lowers a codex-auto request to codex-ask at Ask and leaves it at Auto-edit; it never raises a codex-ask request,
        // which keeps asking before leaving the sandbox at every ceiling.
        Assert.Equal("codex-ask", TeamTiers.Resolve(Default("codex-auto"), TeamTiers.Ask, TeamProfiles.Defaults())?.Id);
        Assert.Equal("codex-auto", TeamTiers.Resolve(Default("codex-auto"), TeamTiers.AutoEdit, TeamProfiles.Defaults())?.Id);
        Assert.Equal("codex-ask", TeamTiers.Resolve(Default("codex-ask"), TeamTiers.Auto, TeamProfiles.Defaults())?.Id);
    }

    // ---- Team Comms: the Waiting on badge ----

    [Theory]
    [InlineData("Alex", "Waiting on Alex")]
    [InlineData("  Alex\nRivera ", "Waiting on Alex Rivera")]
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
        var lead = new TeamCaller("lead", "claude", false, true);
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
        Assert.Equal("Live rules.\n- " + TeamSkill.ReportRule, initialized["result"]!["instructions"]!.GetValue<string>());
    }

    // ---- Over a real pipe: live rules, and a cancelled call that leaves no connection out of step ----

    /// <summary>A host whose wait holds until SicTerm stops, whose ls answers at once, and whose rules are its own.</summary>
    private sealed class Host : ITeamHost
    {
        public string ServerName => "SicTerm test";
        public int Connections;
        /// <summary>The client each accepted hello named, in order.</summary>
        public System.Collections.Concurrent.ConcurrentQueue<string> Greetings { get; } = new();

        public Task<TeamCaller?> AuthenticateAsync(string pane, string token)
        {
            Interlocked.Increment(ref Connections);
            return Task.FromResult(pane == "lead" && token == "secret" ? new TeamCaller("lead", "claude", false, true) : null);
        }

        public void Greeted(TeamCaller caller, string client) => Greetings.Enqueue(client);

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

    /// <summary>How long <see cref="StopServingAsync"/> waits for the connections to end once stopped.</summary>
    private static readonly TimeSpan StopBound = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Stops <see cref="ServeMany"/> and waits for its every connection to end, each test's teardown. Each connection honours the
    /// stop at once (TeamServer.ServeAsync), but under the full suite's load the pool threads that finish the cancelled reads and
    /// the disposals can be seconds in coming, so the bound is generous: a slow teardown is not a fault, and a server that never
    /// ends its connections still fails here, by name. The source is disposed only once nothing serving can still read it.
    /// </summary>
    private static async Task StopServingAsync(Task serving, CancellationTokenSource stop)
    {
        await stop.CancelAsync();
        try { await serving.WaitAsync(StopBound); }
        catch (TimeoutException) { throw new TimeoutException($"The test server's connections did not end within {StopBound.TotalSeconds:0} seconds of being stopped."); }
        finally { if (serving.IsCompleted) stop.Dispose(); }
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
        finally { await StopServingAsync(serving, stop); }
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
        finally { await StopServingAsync(serving, stop); }
    }

    /// <summary>Takes a send and the wait made from it, and keeps what each came with.</summary>
    private sealed class SendHost : ITeamHost
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<(string Method, JsonObject Parameters)> Calls = new();
        public string ServerName => "SicTerm test";
        public Task<TeamCaller?> AuthenticateAsync(string pane, string token) => Task.FromResult<TeamCaller?>(new TeamCaller("lead", "codex", false, true));
        public Task<JsonNode?> CallAsync(TeamCaller caller, string method, JsonObject parameters, CancellationToken cancellationToken)
        {
            Calls.Enqueue((method, (JsonObject)parameters.DeepClone()));
            return Task.FromResult<JsonNode?>(new JsonObject { ["turn"] = "turn_2" });
        }
    }

    /// <summary>A send that waits is one call of the agent's: the wait made from it says whose it is as the send did, a turn from the queue's too. Without such a word it has none either.</summary>
    [Fact]
    public async Task Send_ThatWaits_WaitsForTheConversationThatSent()
    {
        var host = new SendHost();
        var (serving, name, stop) = ServeMany(host);
        try
        {
            await using var client = new SicCommands.LazyClient(Pane(name));
            var of = new JsonObject { ["session"] = "01a2a684-f494-73d2-9828-7a05562b8269", ["user_turn"] = false };
            foreach (var named in new[] { of, null })
            {
                var arguments = new JsonObject { ["pane"] = "local:c", ["message"] = "Carry on.", ["wait"] = true };
                if (named is not null) arguments[CodexCall.Field] = named.DeepClone();
                await SicCommands.CallAsync(client, Pane(name), TeamProtocol.Send, arguments, CancellationToken.None);
                Assert.True(host.Calls.TryDequeue(out var sent));
                Assert.True(host.Calls.TryDequeue(out var waited));
                Assert.True(host.Calls.IsEmpty);
                Assert.Equal((TeamProtocol.Send, TeamProtocol.Wait), (sent.Method, waited.Method));
                Assert.Equal(("local:c", "turn_2"), ((string?)waited.Parameters["pane"], (string?)waited.Parameters["turn"]));
                foreach (var parameters in new[] { sent.Parameters, waited.Parameters })
                {
                    Assert.Equal(named is not null, parameters.ContainsKey(CodexCall.Field));
                    Assert.True(JsonNode.DeepEquals(named, parameters[CodexCall.Field]));
                }
            }
        }
        finally { await StopServingAsync(serving, stop); }
    }

    /// <summary>
    /// How long the live-rules test lets SicTerm answer: the test proves the rules come from SicTerm, not that they come within
    /// <see cref="SicCommands.RulesTimeout"/> on a machine busy with the rest of the suite.
    /// </summary>
    private static readonly TimeSpan LiveRulesWait = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task Hello_NamesTheMcpServer_ApartFromTheCommand()
    {
        var host = new Host();
        var (serving, name, stop) = ServeMany(host);
        try
        {
            // sic ls from a shell: the command's hello, which the tools check does not count.
            Assert.Equal(0, await SicCommands.RunAsync(["ls"], Pane(name), "test"));
            Assert.Equal([TeamProtocol.CliClient], host.Greetings);
            // sic mcp, as an agent loads it: initialize asks for the rules, so the server says hello at once, before any tool call.
            var input = new StringReader("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{}}\n");
            Assert.Equal(0, await SicCommands.RunAsync(["mcp"], Pane(name, input, new StringWriter()), "test"));
            Assert.Equal([TeamProtocol.CliClient, TeamProtocol.McpClient], host.Greetings);
        }
        finally { await StopServingAsync(serving, stop); }
    }

    [Fact]
    public async Task Hello_ARefusedTokenGreetsNoOne()
    {
        var host = new Host();
        var (serving, name, stop) = ServeMany(host);
        try
        {
            var wrong = new SicContext(Path.GetTempPath(), name, "lead", "not-the-token", new StringReader(""), new StringWriter(), new StringWriter());
            Assert.Equal(1, await SicCommands.RunAsync(["ls"], wrong, "test"));
            Assert.Equal(1, host.Connections);
            Assert.Empty(host.Greetings);
        }
        finally { await StopServingAsync(serving, stop); }
    }

    [Fact]
    public async Task Rules_ComeLiveFromSicTerm_ForSkillAndForMcp()
    {
        Assert.Equal(SicCommands.RulesTimeout, Pane("any").RulesWait);
        var (serving, name, stop) = ServeMany(new Host());
        try
        {
            var skill = new StringWriter();
            Assert.Equal(0, await SicCommands.RunAsync(["--skill"], Pane(name, output: skill) with { RulesWait = LiveRulesWait }, "test"));
            Assert.Equal("SicTerm team rules, as Settings → SicTeams has them.", skill.ToString().Trim());
            var mcp = new StringWriter();
            var input = new StringReader("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{}}\n");
            Assert.Equal(0, await SicCommands.RunAsync(["mcp"], Pane(name, input, mcp) with { RulesWait = LiveRulesWait }, "test"));
            var initialized = TeamProtocol.Parse(mcp.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)[0])!;
            Assert.Equal("SicTerm team rules, as Settings → SicTeams has them.\n- " + TeamSkill.ReportRule, initialized["result"]!["instructions"]!.GetValue<string>());
        }
        finally { await StopServingAsync(serving, stop); }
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
