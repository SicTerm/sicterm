using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Sic.Core.Agents;
using Sic.Core.Hosts;
using Sic.Core.State;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>What a sub-agent's pane is started with after a restart: the limits of its first start, whatever Settings has by then.</summary>
public sealed class TeamResumeTests
{
    private static readonly HostTarget Ubuntu = HostTarget.Wsl("Ubuntu");
    private static readonly SavedWslHost On = new("Ubuntu", 1000, "/home/me", "0.9.80", new string('a', 64), Enabled: true, Drives: "/mnt");
    private const string Briefs = "/home/me/.local/state/sicterm/briefs", Repo = @"C:\work\repo";

    private static AgentDefinition Agent(string tool, params string[] arguments) => new(tool, tool, tool, arguments,
        tool == "agy" ? BuiltInAgents.AgyHome(LocalHostRuntime.Instance.UserHome) : @"C:\h\" + tool);

    private static AgentDefinition Far(string tool, params string[] arguments) => new("w" + tool, tool, "/usr/bin/" + tool, arguments, "/home/me/." + tool, Tool: tool, Host: Ubuntu);

    private static TeamProfile Profile(string id, params string[] more)
    {
        var profile = TeamProfiles.Defaults().Single(item => item.Id == id);
        return profile with { Arguments = [.. profile.Arguments, .. more] };
    }

    /// <summary>The pane as the layout's file gives it back.</summary>
    private static SavedPane Started(AgentDefinition agent, TeamProfile profile, string? model = null, string? effort = null)
    {
        var folder = agent.Host is null ? Repo : "/home/me/repo";
        var pane = new SavedPane(SavedTeamTests.Pane, agent.Id, "Builder", folder, agent.HistoryDirectory, Id(agent.ToolId), Host: agent.Host)
        {
            Team = SavedTeamTests.Record(agent, profile, folder, SpawnEffort.Resolve(agent, profile, effort, model))
        };
        return JsonSerializer.Deserialize<SavedPane>(JsonSerializer.Serialize(pane))!;
    }

    private static string Id(string tool) => tool switch
    {
        "opencode" => OpenCodeSessionIds.New(new(2026, 12, 22, 9, 0, 0, TimeSpan.Zero)),
        _ => SavedTeamTests.Session
    };

    private static string Script(TerminalLaunchRequest request) => Encoding.Unicode.GetString(Convert.FromBase64String(request.Arguments.Last()));

    /// <summary>The words the agent itself is given, less those that name the session, the folder and the first message.</summary>
    private static List<string> Limits(TerminalLaunchRequest request)
    {
        var script = Script(request);
        var words = Regex.Matches(script[script.LastIndexOf("& '", StringComparison.Ordinal)..], "'((?:[^']|'')*)'").Select(match => match.Groups[1].Value.Replace("''", "'")).Skip(1).ToList();
        return Limits(words);
    }

    private static List<string> Limits(IEnumerable<string> given)
    {
        var words = given.Select(word => Regex.Replace(word, "sicterm-[0-9a-f]{32}", "sicterm-name")).ToList();
        foreach (var name in new[] { "--session-id", "--session", "--resume", "--conversation", "resume", "--in", "--cd" })
            if (words.IndexOf(name) is >= 0 and var at) words.RemoveRange(at, 2);
        words.RemoveAll(word => word is "chat" or "Start here.");
        return words;
    }

    private static TerminalLaunchRequest Start(AgentDefinition agent, TeamProfile profile, string? model = null, string? effort = null) => AgentLaunchBuilder.Build("pwsh", agent, Repo,
        newSessionId: AgentAdapters.Of(agent).AssignsSessionId ? Id(agent.ToolId) : null, extraArguments: profile.Arguments, follower: true, effort: SpawnEffort.Resolve(agent, profile, effort, model));

    private static TeamResume? Of(SavedPane pane, AgentDefinition? now, IEnumerable<TeamProfile>? profiles = null) => TeamResume.Of(pane, now, profiles ?? TeamProfiles.Defaults(), SavedTeamTests.Open(pane));

    private static TerminalLaunchRequest Resume(SavedPane pane, AgentDefinition now, IEnumerable<TeamProfile>? profiles = null) =>
        Of(pane, now, profiles)!.OnWindows(pane, Repo, "pwsh", pane.SessionId);

    private static string Refused(Action act)
    {
        var message = Assert.Throws<TeamRefusal>(act).Message;
        Assert.StartsWith("Builder was not resumed: its permission mode (", message);
        Assert.DoesNotContain("No sub-agent was started", message);
        return message;
    }

    /// <summary>What Codex is given on a resume alone: the conversation's own list of folders is not taken.</summary>
    private static readonly string[] NoSavedFolders = ["-c", "sandbox_workspace_write.writable_roots=[]"];

    /// <summary>The app starts a pane with a team record by what this gives and by nothing else, on this PC and in a distribution, so nothing is started.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APaneThatIsAlsoASecondOpinions_IsNotResumed(bool elsewhere)
    {
        var (agent, profile) = (elsewhere ? Far("codex") : Agent("codex"), Profile("codex-auto"));
        var pane = Started(agent, profile);
        Assert.NotNull(Of(pane, agent));
        foreach (var consult in new[] { new Consult.SavedConsult("source", "Claude Code", "Cache") { Effort = "high" }, Consult.SavedConsult.Unknown })
        {
            // As the layout's file gives both back.
            var both = JsonSerializer.Deserialize<SavedPane>(JsonSerializer.Serialize(pane with { Consult = consult }))!;
            Assert.True(both is { Team: not null, Consult: not null });
            Assert.EndsWith("which limits it has is not certain.", Refused(() => Of(both, agent)));
            // With either one alone it is known, and Start new session here leaves neither.
            Assert.NotNull(Of(both with { Consult = null }, agent));
            Assert.Null(Of(both with { Team = null }, agent));
            Assert.True(Sic.Core.Sessions.FreshStart.Renewed(both, "New", agent.HistoryDirectory, DateTimeOffset.UtcNow) is { Team: null, Consult: null });
        }
    }

    // ---- each agent on Windows ----

    // The options in Settings at the start, those there at the resume, and the profile.
    [Theory]
    [InlineData("claude", "claude-ask", "--permission-prompts none --disallowedTools WebFetch,Bash --model opus", "--dangerously-skip-permissions --permission-mode bypassPermissions --allowedTools Bash")]
    [InlineData("claude", "claude-auto-edit", "", "--dangerously-skip-permissions")]
    [InlineData("claude", "claude-auto", "--setting-sources user", "--permission-mode bypassPermissions")]
    [InlineData("codex", "codex-ask", "--model gpt-6-luna", "--yolo")]
    [InlineData("codex", "codex-auto", "", "--not-so-yolo --add-dir C:\\other")]
    [InlineData("codex", "codex-read-only", "-c model_verbosity=low", "--sandbox danger-full-access -a never")]
    [InlineData("agy", "agy-auto", "--sandbox", "--dangerously-skip-permissions")]
    [InlineData("agy", "agy-accept-edits", "--sandbox=true", "--mode auto")]
    [InlineData("agy", "agy-plan", "", "--mode auto --dangerously-skip-permissions")]
    [InlineData("agy", "agy-opus", "", "--mode auto")]
    [InlineData("grok", "grok-default", "--sandbox read-only --deny Bash", "--always-approve")]
    [InlineData("grok", "grok-auto-edit", "--sandbox=workspace", "--permission-mode auto --allow Bash")]
    [InlineData("grok", "grok-auto", "--disable-web-search", "--sandbox off")]
    [InlineData("opencode", "opencode-default", "--agent plan", "--auto")]
    [InlineData("opencode", "opencode-auto", "", "")]
    public void AResume_HasTheLimitsOfTheStart_WhateverSettingsSaysNow(string tool, string profileId, string then, string now)
    {
        string[] Words(string text) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var (before, profile) = (Agent(tool, Words(then)), Profile(profileId));
        var pane = Started(before, profile);
        var started = Limits(Start(before, profile));
        if (tool == "codex") started.InsertRange(started.IndexOf("--no-daemon"), NoSavedFolders);
        if (then.Contains("--sandbox=", StringComparison.Ordinal) && tool == "agy") Assert.Contains("--sandbox=true", started);
        // --agent plan is free text to SicTerm, so this one still has to be in Settings.
        var later = Agent(tool, tool == "opencode" ? [.. Words(then), .. Words(now)] : Words(now));
        var resumed = Limits(Resume(pane, later));
        Assert.Equal(started.Order(StringComparer.Ordinal), resumed.Order(StringComparer.Ordinal));
        foreach (var kept in Words(then)) Assert.Contains(kept, resumed);
        foreach (var wider in Words(now).Where(word => word.StartsWith("--", StringComparison.Ordinal) && !profile.Arguments.Contains(word) && !Words(then).Contains(word) && word is not ("--sandbox" or "--permission-mode" or "--mode")))
            Assert.DoesNotContain(wider, resumed);
        // The profile's own options may have been changed too, or the profile deleted.
        Assert.Equal(resumed, Limits(Resume(pane, later, [profile with { Arguments = ["--dangerously-skip-permissions"] }])));
        Assert.Equal(resumed, Limits(Resume(pane, later, [])));
        Assert.Contains(pane.SessionId!, Script(Resume(pane, later)));
    }

    [Theory]
    [InlineData("claude", "claude-ask", "--permission-mode default")]
    [InlineData("codex", "codex-read-only", "--sandbox read-only --ask-for-approval never")]
    [InlineData("agy", "agy-plan", "--mode plan")]
    [InlineData("grok", "grok-default", "--permission-mode default")]
    public void TheModeIsSaidOutright_OnAResume(string tool, string profileId, string said)
    {
        var script = Script(Resume(Started(Agent(tool), Profile(profileId)), Agent(tool)));
        Assert.Contains(string.Join(' ', said.Split(' ').Select(word => "'" + word + "'")), script);
    }

    [Fact]
    public void APaneWhoseAgentSavedNothing_StartsANewSessionUnderTheSameLimits()
    {
        var pane = Started(Agent("claude"), Profile("claude-ask"));
        var resume = Of(pane, Agent("claude", "--dangerously-skip-permissions"))!;
        var script = Script(resume.OnWindows(pane, Repo, "pwsh", null, pane.SessionId, ["--settings", "hooks.json"]));
        Assert.Contains("'--permission-mode' 'default' '--settings' 'hooks.json' '--session-id'", script);
        Assert.DoesNotContain("dangerously", script);
    }

    /// <summary>A sub-agent that comes back into a light terminal is told so as it was at its start; into a dark one, it is started as ever.</summary>
    [Fact]
    public void ALightTerminal_IsToldToTheOneThatComesBack()
    {
        var variables = new Dictionary<string, string> { [LightLaunch.GrokVariable] = "grokday" };
        var pane = Started(Agent("grok"), Profile("grok-default"));
        var resume = Of(pane, Agent("grok"))!;
        TerminalLaunchRequest On(LightLaunch? light) => resume.OnWindows(pane, Repo, "pwsh", pane.SessionId, light: light);
        var (dark, lit) = (On(null), On(new(null, variables)));
        Assert.False(dark.Light);
        Assert.True(lit.Light);
        Assert.Equal(Limits(dark), Limits(lit));
        Assert.Equal("grokday", lit.Environment![LightLaunch.GrokVariable]);
        Assert.False(dark.Environment?.ContainsKey(LightLaunch.GrokVariable) ?? false);

        // OpenCode's variable holds the user's own settings too, which any program could read on a command line.
        var opencode = Started(Agent("opencode"), Profile("opencode-default"));
        var again = Of(opencode, Agent("opencode"))!.OnWindows(opencode, Repo, "pwsh", null, light: new(null, new Dictionary<string, string> { [LightLaunch.OpenCodeVariable] = "made-up-7f3d9a" }));
        Assert.Equal("made-up-7f3d9a", again.Environment![LightLaunch.OpenCodeVariable]);
        Assert.DoesNotContain("made-up-7f3d9a", string.Join('\n', again.Arguments) + System.Text.Encoding.Unicode.GetString(Convert.FromBase64String(again.Arguments[^1])));
    }

    [Fact]
    public void TheModelAndEffortTheLeadAskedFor_ComeBack()
    {
        var (agent, profile) = (Agent("claude", "--model", "sonnet"), Profile("claude-ask"));
        var pane = Started(agent, profile, "claude-opus-5-5", "high");
        var resumed = Limits(Resume(pane, Agent("claude", "--model", "haiku", "--effort", "max")));
        Assert.Equal(Limits(Start(agent, profile, "claude-opus-5-5", "high")), resumed);
        Assert.Contains("claude-opus-5-5", resumed);
        Assert.DoesNotContain("haiku", resumed);
    }

    // ---- options that are not kept by their value ----

    [Fact]
    public void ARestrictionInTheUsersOwnWords_HoldsWhileItIsInSettings_AndRefusesOnceItIsNot()
    {
        string[] rule = ["--disallowedTools", "Bash(git push *)"];
        var pane = Started(Agent("claude", rule), Profile("claude-ask"));
        Assert.Contains("Bash(git push *)", Limits(Resume(pane, Agent("claude", [.. rule, "--dangerously-skip-permissions"]))));
        Assert.Contains("--disallowedTools has changed", Refused(() => Resume(pane, Agent("claude"))));
        Assert.Contains("--disallowedTools has changed", Refused(() => Resume(pane, Agent("claude", "--disallowedTools", "Bash(git *)"))));
        // One SicTerm does not know is taken for a restriction.
        var unknown = Started(Agent("claude", "--some-limit", "a b"), Profile("claude-ask"));
        Assert.Contains("--some-limit has changed", Refused(() => Resume(unknown, Agent("claude"))));
    }

    [Fact]
    public void WhatOnlyGaveItSomething_IsLeftOutOnceItIsGone_AndNamed()
    {
        var profile = Profile("claude-ask", "--add-dir", @"C:\other", "--name", "My reviewer");
        var pane = Started(Agent("claude"), profile);
        var same = Of(pane, Agent("claude"), [profile])!;
        Assert.Empty(same.LeftOut);
        Assert.Equal(profile.Arguments, same.Profile.Arguments);
        var gone = Of(pane, Agent("claude"))!;
        Assert.Equal(["--add-dir", "--name"], gone.LeftOut);
        Assert.Equal(["--permission-mode", "default"], gone.Profile.Arguments);
    }

    [Theory]
    [InlineData("claude", "--mcp-config", "servers.json")]
    [InlineData("claude", "--plugin-dir", "C:\\plugins")]
    [InlineData("claude", "--plugin-url", "https://example.com/p.zip")]
    [InlineData("claude", "--append-system-prompt", "Never push.")]
    [InlineData("claude", "--betas", "some beta")]
    [InlineData("codex", "-c", "mcp_servers.x.command='y'")]
    // A grant for one tool is an option SicTerm does not know for another.
    [InlineData("codex", "--allowedTools", "Bash")]
    public void APluginASourceOfSettingsOrATextForTheAgent_CountsAsARestriction(string tool, string name, string value)
    {
        var profile = Profile(tool switch { "claude" => "claude-ask", "codex" => "codex-ask", _ => "opencode-default" }, name, value);
        var pane = Started(Agent(tool), profile);
        Assert.Contains(value, Limits(Resume(pane, Agent(tool), [profile])));
        Assert.Contains(name + " has changed", Refused(() => Resume(pane, Agent(tool))));
    }

    // ---- a profile of the user's own that does more than its mode says ----

    [Theory]
    [InlineData("claude", "Ask", "--permission-mode default --allowedTools Bash")]
    [InlineData("claude", "Ask", "--permission-mode default --allowedTools Read Bash")]
    [InlineData("claude", "Ask", "--permission-mode default --allowed-tools=Bash(git:*)")]
    [InlineData("claude", "Ask", "--permission-mode default --allowedTools Read(src/**),Edit")]
    [InlineData("claude", "Plan", "--permission-mode plan --allowedTools mcp__files__write")]
    [InlineData("claude", "Auto-edit", "--permission-mode acceptEdits --allowedTools Bash(npm:*)")]
    public void AProfileThatGivesMoreThanItsModeSays_Starts_AndIsNotResumed(string tool, string mode, string words)
    {
        var profile = new TeamProfile("own", "Careful", tool, words.Split(' '), mode, true);
        var agent = Agent(tool);
        var started = Limits(Start(agent, profile));
        Assert.All(profile.Arguments, word => Assert.Contains(word, started));
        var pane = Started(agent, profile);
        // Nothing is wrong with the record, so the reason is the options, with the mode named.
        Assert.Null(SavedTeam.ProblemOf(pane, SavedTeamTests.Open(pane)));
        Assert.Equal("Builder was not resumed: its permission mode (" + mode + ") could not be applied. Its options let it do more without asking than that mode says.",
            Refused(() => Of(pane, agent, [profile])));
    }

    [Theory]
    [InlineData("claude", "Ask", "--permission-mode default --allowedTools Read,Grep Glob(src/**)")]
    [InlineData("claude", "Auto-edit", "--permission-mode acceptEdits --allowedTools Edit,Write")]
    [InlineData("claude", "Auto", "--permission-mode auto --allowedTools Bash")]
    [InlineData("claude", "Ask, but git", "--permission-mode default --allowedTools Bash(git:*)")]
    [InlineData("claude", "Ask", "--permission-mode default --disallowedTools Bash")]
    public void AProfileThatGivesWhatItsModeSays_IsResumed(string tool, string mode, string words)
    {
        var profile = new TeamProfile("own", "Careful", tool, words.Split(' '), mode, true);
        Assert.Equal(profile.Arguments, Of(Started(Agent(tool), profile), Agent(tool), [profile])!.Profile.Arguments);
    }

    [Fact]
    public void AGrantThatIsGoneFromSettings_IsNoReasonToRefuse()
    {
        var profile = Profile("claude-ask", "--allowedTools", "Bash(git:*)");
        var resume = Of(Started(Agent("claude"), profile), Agent("claude"))!;
        Assert.Equal(["--allowedTools"], resume.LeftOut);
        Assert.Equal(["--permission-mode", "default"], resume.Profile.Arguments);
    }

    [Fact]
    public void TheRuleToReadItsBriefs_IsNotCountedAgainstTheMode()
    {
        var pane = Started(Agent("claude"), Profile("claude-ask"));
        var rule = TaskFiles.ClaudeReadRule(@"C:\data\briefs");
        Assert.Contains(rule, Limits(Of(pane, Agent("claude"))!.OnWindows(pane, Repo, "pwsh", pane.SessionId, made: ["--allowedTools", rule])));
    }

    [Fact]
    public void ASwitch_IsKeptByItsNameOnlyWhereTheToolHasIt()
    {
        var known = Started(Agent("claude", "--strict-mcp-config"), Profile("claude-ask"));
        Assert.Contains("--strict-mcp-config", Limits(Resume(known, Agent("claude"))));
        var unknown = Started(Agent("claude", "--some-switch"), Profile("claude-ask"));
        Assert.Contains("--some-switch", Limits(Resume(unknown, Agent("claude", "--some-switch"))));
        Assert.Contains("--some-switch has changed", Refused(() => Resume(unknown, Agent("claude"))));
        // Another tool's word, in Claude Code's options.
        Assert.Contains("--ignore-rules has changed", Refused(() => Resume(Started(Agent("claude", "--ignore-rules"), Profile("claude-ask")), Agent("claude"))));
    }

    [Theory]
    [InlineData("claude", "claude-ask", "opus[1m]")]
    [InlineData("opencode", "opencode-default", "provider/model#high")]
    [InlineData("codex", "codex-ask", "token:abc@host")]
    public void AModelThatIsNoPlainId_IsKeptByItsMark(string tool, string profileId, string model)
    {
        var pane = Started(Agent(tool, "--model", model), Profile(profileId));
        Assert.DoesNotContain(model, JsonSerializer.Serialize(pane));
        var again = Resume(pane, Agent(tool, "--model", model));
        // OpenCode's window takes none as an option (OpenCodeStart).
        if (tool == "opencode") Assert.Equal(model, System.Text.Json.Nodes.JsonNode.Parse(again.Environment![TeamLaunch.OpenCodeConfigVariable]!)!["model"]!.GetValue<string>());
        else Assert.Contains(model, Limits(again));
        Assert.Equal(["--model"], Of(pane, Agent(tool))!.LeftOut);
    }

    // ---- the pane and its agent are still the ones saved ----

    [Fact]
    public void AFolderThatLeadsElsewhere_RefusesTheResume()
    {
        var folder = Directory.CreateTempSubdirectory("sic-resume-").FullName;
        try
        {
            var agent = Agent("claude");
            var pane = Started(agent, Profile("claude-ask"));
            var resume = Of(pane, agent)!;
            Assert.Contains("leads elsewhere", Refused(() => resume.OnWindows(pane, @"C:\work\other", "pwsh", pane.SessionId)));
            Assert.Contains("cannot be opened", Refused(() => resume.OnWindows(pane, null, "pwsh", pane.SessionId)));
            Assert.NotNull(resume.OnWindows(pane, @"c:\WORK\repo", "pwsh", pane.SessionId));
            // As this PC tells it, of a folder under a name of the user's own.
            var real = LocalHostRuntime.Instance.Resolve(folder);
            var there = pane with { WorkingDirectory = folder, Team = pane.Team! with { WorkingDirectory = folder, ResolvedDirectory = real! } };
            Assert.NotNull(Of(there, agent)!.OnWindows(there, LocalHostRuntime.Instance.Resolve(folder), "pwsh", there.SessionId));
        }
        finally { Directory.Delete(folder); }
        var far = Started(Far("claude"), Profile("claude-ask"));
        Assert.Contains("leads elsewhere", Refused(() => Of(far, Far("claude"))!.ForHost(far, "/home/me/Repo")));
        Assert.Contains("cannot be opened", Refused(() => Of(far, Far("claude"))!.ForHost(far, null)));
        Assert.NotNull(Of(far, Far("claude"))!.ForHost(far, "/home/me/repo"));
    }

    [Fact]
    public void AnotherProgram_HistoryFolder_FolderOrHost_RefusesTheResume()
    {
        var agent = Agent("claude");
        var pane = Started(agent, Profile("claude-ask"));
        void Says(string what, SavedPane at, AgentDefinition? by) => Assert.Contains(what, Refused(() => Of(at, by)));
        Says("not in Settings", pane, null);
        Says("another program", pane, agent with { Tool = "codex" });
        Says("history folder", pane, agent with { HistoryDirectory = @"C:\h\elsewhere" });
        Says("history folder", pane with { HistoryDirectory = @"C:\h\elsewhere" }, agent);
        Says("folder is not the one", pane with { WorkingDirectory = @"C:\work" }, agent);
        Says("another host", pane, agent with { Host = Ubuntu });
        Says("another host", pane with { Host = Ubuntu }, agent);
        // Windows compares its paths without case.
        Assert.NotNull(Of(pane with { WorkingDirectory = @"c:\WORK\repo\" }, agent));
    }

    // ---- Codex ----

    [Theory]
    [InlineData("codex-ask")]
    [InlineData("codex-read-only")]
    public void ACodexSubAgentsQuestions_GoToTheUser_AtTheStartAndOnAResume(string profileId)
    {
        var (agent, profile) = (Agent("codex", "--not-so-yolo", "-c", "approvals_reviewer=\"auto_review\""), Profile(profileId));
        foreach (var script in new[] { Script(Start(agent, profile)), Script(Resume(Started(agent, profile), agent)) })
        {
            Assert.Contains("'-c' 'approvals_reviewer=\"user\"'", script);
            Assert.DoesNotContain("auto_review", script);
            Assert.DoesNotContain("--not-so-yolo", script);
        }
        // The user's own pane is left as it was.
        Assert.DoesNotContain("approvals_reviewer=\"user\"", Script(AgentLaunchBuilder.Build("pwsh", Agent("codex"), Repo, resumeId: SavedTeamTests.Session)));
    }

    [Fact]
    public void ACodexSubAgentNeverAsksAboutACheaperModel_AtTheStartAndOnAResume_HereAndInADistribution()
    {
        const string off = "notice.hide_rate_limit_model_nudge=true";
        static void Off(IReadOnlyList<string> words) => Assert.Equal("-c", words[words.ToList().IndexOf(Assert.Single(words, word => word == off)) - 1]);
        var profile = Profile("codex-ask");
        // The record has no word of it, so one saved before Codex was given it is the same.
        var (here, far) = (Started(Agent("codex"), profile), Started(Far("codex"), profile));
        foreach (var pane in new[] { here, far }) Assert.DoesNotContain("notice", JsonSerializer.Serialize(pane));
        Off(Limits(Start(Agent("codex"), profile)));
        Off(Limits(Resume(here, Agent("codex"))));
        Off(Limits(Of(here, Agent("codex"))!.OnWindows(here, Repo, "pwsh", null)));
        var first = HostChildOptions.Check(Far("codex"), profile);
        Off(LinuxLaunchPlan.Create(first.Agent, On, "/home/me/repo", extraArguments: first.For(Briefs, SavedTeamTests.Pane), briefs: first.BriefsOf(Briefs, SavedTeamTests.Pane), follower: true).Arguments);
        var resume = Of(far, Far("codex"))!;
        Off(resume.OnLinux(far, On, resume.ForHost(far, "/home/me/repo"), Briefs, far.SessionId).Arguments);
        // Codex goes by the last of two.
        var asks = Limits(Start(Agent("codex"), Profile("codex-ask", "-c", "notice.hide_rate_limit_model_nudge=false")));
        Assert.True(asks.IndexOf(off) > asks.IndexOf("notice.hide_rate_limit_model_nudge=false"));
        // The user's own session, a lead's among them, and the other agents are left as they were.
        Assert.DoesNotContain("notice.", Script(AgentLaunchBuilder.Build("pwsh", Agent("codex"), Repo, resumeId: SavedTeamTests.Session)));
        Assert.DoesNotContain("notice.", Script(Start(Agent("claude"), Profile("claude-ask"))));
    }

    [Fact]
    public void ACodexResume_TakesNoFoldersFromTheConversation_AndKeepsTheProfilesOwn()
    {
        var plain = Limits(Resume(Started(Agent("codex"), Profile("codex-ask")), Agent("codex")));
        Assert.Contains("sandbox_workspace_write.writable_roots=[]", plain);
        Assert.DoesNotContain("sandbox_workspace_write.writable_roots=[]", Limits(Start(Agent("codex"), Profile("codex-ask"))));
        var profile = Profile("codex-ask", "-c", "sandbox_workspace_write.writable_roots=['C:\\cache']");
        var own = Limits(Resume(Started(Agent("codex"), profile), Agent("codex"), [profile]));
        Assert.Equal(["sandbox_workspace_write.writable_roots=['C:\\cache']"], own.Where(word => word.Contains("writable_roots", StringComparison.Ordinal)));
        Assert.Contains("-c has changed", Refused(() => Resume(Started(Agent("codex"), profile), Agent("codex"))));
    }

    [Fact]
    public void ACodexSubAgentWithNoConversationYet_IsKeptFromTheUsersOtherFoldersToo()
    {
        var pane = Started(Agent("codex"), Profile("codex-ask"));
        Assert.Contains("sandbox_workspace_write.writable_roots=[]", Limits(Of(pane, Agent("codex"))!.OnWindows(pane, Repo, "pwsh", null)));
        var far = Started(Far("codex"), Profile("codex-ask"));
        var resume = Of(far, Far("codex"))!;
        Assert.Contains("sandbox_workspace_write.writable_roots=[]", resume.OnLinux(far, On, resume.ForHost(far, "/home/me/repo"), Briefs, null).Arguments);
    }

    [Theory]
    [InlineData("sandbox_workspace_write.writable_roots=['C:\\cache']", true)]
    [InlineData("sandbox_workspace_write={writable_roots=['C:\\cache'], network_access=true}", true)]
    [InlineData("sandbox_workspace_write={network_access=true}", false)]
    [InlineData("mcp_servers.x.args=['writable_roots']", false)]
    [InlineData("mcp_servers.writable_roots.command='x'", false)]
    [InlineData("model=\"writable_roots\"", false)]
    public void OnlyTheSettingItself_SaysWhichFoldersCodexMayWriteIn(string setting, bool gives)
    {
        var profile = Profile("codex-ask", "-c", setting);
        var resumed = Limits(Resume(Started(Agent("codex"), profile), Agent("codex"), [profile]));
        Assert.Contains(setting, resumed);
        Assert.Equal(!gives, resumed.Contains("sandbox_workspace_write.writable_roots=[]"));
    }

    [Theory]
    [InlineData("--profile mine", "--profile")]
    [InlineData("--profile=mine", "--profile")]
    [InlineData("-p mine", "-p")]
    [InlineData("-pmine", "-p")]
    [InlineData("-p=mine", "-p")]
    [InlineData("-c profile=\"mine\"", "-c profile")]
    public void ACodexProfileOfTheUsersOwn_IsRefusedInAProfile_AndInTheAgentsOptions(string words, string named)
    {
        var profile = Profile("codex-read-only", words.Split(' '));
        Assert.Contains(" with " + named + ":", Assert.Throws<TeamRefusal>(() => TeamLaunch.CheckFollowerOptions("codex", [], profile.Arguments)).Message);
        Assert.Contains(" with " + named + ":", Assert.Throws<ArgumentException>(() => AgentLaunchBuilder.Build("pwsh", Agent("codex"), Repo, extraArguments: profile.Arguments, follower: true)).Message);
        // Of the agent's own, a -c that is not one of its preferences is left out.
        if (named != "-c profile") Assert.Contains(named, Assert.Throws<TeamRefusal>(() => TeamLaunch.CheckFollowerOptions("codex", words.Split(' '), [])).Message);
        else Assert.Empty(TeamLaunch.CheckFollowerOptions("codex", words.Split(' '), []));
        // A pane of the user's own takes it as ever.
        Assert.Contains("mine", Script(AgentLaunchBuilder.Build("pwsh", Agent("codex", words.Split(' ')), Repo)));
    }

    [Theory]
    [InlineData("--model gpt-6-luna")]
    [InlineData("--sandbox workspace-write")]
    [InlineData("--ask-for-approval never")]
    public void ACodexProfileThatDoesNotSayBothLimits_IsNotResumed(string words)
    {
        var profile = new TeamProfile("mine", "Mine", "codex", words.Split(' '), "Mine", true);
        Assert.Contains("last set in the conversation", Refused(() => Resume(Started(Agent("codex"), profile), Agent("codex"), [profile])));
    }

    [Theory]
    [InlineData("-sread-only -anever")]
    [InlineData("-c sandbox_mode=\"read-only\" -c approval_policy=\"never\"")]
    [InlineData("--sandbox=read-only --ask-for-approval=never")]
    public void ACodexProfileThatSaysBothInAnotherForm_IsResumed(string words)
    {
        var profile = new TeamProfile("mine", "Mine", "codex", words.Split(' '), "Mine", true);
        var resumed = Limits(Resume(Started(Agent("codex"), profile), Agent("codex")));
        Assert.Contains(resumed, word => word.Contains("read-only", StringComparison.Ordinal));
        Assert.Contains(resumed, word => word.Contains("never", StringComparison.Ordinal));
    }

    // ---- in a distribution ----

    [Theory]
    [InlineData("claude", "claude-ask", "--disallowedTools WebFetch", "--dangerously-skip-permissions")]
    [InlineData("codex", "codex-read-only", "--model gpt-6-luna", "--yolo")]
    [InlineData("codex", "codex-ask", "", "--sandbox danger-full-access")]
    public void AResumeInADistribution_HasTheLimitsOfTheStart(string tool, string profileId, string then, string now)
    {
        var (before, profile) = (Far(tool, then.Split(' ', StringSplitOptions.RemoveEmptyEntries)), Profile(profileId));
        var checkedOptions = HostChildOptions.Check(before, profile);
        var started = LinuxLaunchPlan.Create(checkedOptions.Agent, On, "/home/me/repo", newSessionId: AgentAdapters.Of(before).AssignsSessionId ? SavedTeamTests.Session : null,
            extraArguments: checkedOptions.For(Briefs, SavedTeamTests.Pane), effort: SpawnEffort.Resolve(before, profile, null), briefs: checkedOptions.BriefsOf(Briefs, SavedTeamTests.Pane), follower: true);
        var pane = Started(before, profile);
        var resume = Of(pane, Far(tool, now.Split(' ')), [])!;
        var options = resume.ForHost(pane, "/home/me/repo");
        Assert.Equal(checkedOptions.Mode, options.Mode);
        var plan = resume.OnLinux(pane, On, options, Briefs, pane.SessionId);
        var expected = Limits(started.Arguments);
        if (tool == "codex") expected.InsertRange(expected.IndexOf("--no-daemon"), NoSavedFolders);
        Assert.Equal(expected, Limits(plan.Arguments));
        Assert.Contains(pane.SessionId!, plan.Arguments);
        Assert.Equal(started.Briefs, plan.Briefs);
        Assert.Null(plan.Problem());
        if (tool == "codex") Assert.Single(plan.Arguments, word => word.StartsWith("approvals_reviewer", StringComparison.Ordinal));
    }

    [Fact]
    public void ASandboxFromSettings_StillHoldsInADistribution_OnceItIsTakenOut()
    {
        var profile = new TeamProfile("mine", "Mine", "wcodex", ["--ask-for-approval", "never"], "Mine", true);
        var pane = Started(Far("codex", "--sandbox", "read-only"), profile);
        Assert.Equal("read-only", Of(pane, Far("codex"), [])!.ForHost(pane, "/home/me/repo").Mode);
    }
}
