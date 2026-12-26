using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Sic.Core.Agents;
using Sic.Core.Hosts;
using Sic.Core.State;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>What no sub-agent is started with: an option that takes it out of the folder it was allowed, and one that has Codex ask another than the user.</summary>
public sealed class LaunchFolderTests
{
    private const string Repo = @"C:\work\repo";
    private static readonly HostTarget Ubuntu = HostTarget.Wsl("Ubuntu");
    private static readonly SavedWslHost On = new("Ubuntu", 1000, "/home/me", "0.9.80", new string('a', 64), Enabled: true, Drives: "/mnt");

    // By an id of the user's own, so that it is the program that counts.
    private static AgentDefinition Agent(string tool, params string[] arguments) => new("mine", tool, tool, arguments,
        tool == "agy" ? BuiltInAgents.AgyHome(LocalHostRuntime.Instance.UserHome) : @"C:\h\" + tool, Tool: tool);

    private static AgentDefinition Far(string tool, params string[] arguments) => new("w" + tool, tool, "/usr/bin/" + tool, arguments, "/home/me/." + tool, Tool: tool, Host: Ubuntu);

    private static TeamProfile Profile(string tool, params string[] more)
    {
        var profile = TeamProfiles.Defaults().First(item => item.Agent == tool);
        return profile with { Arguments = [.. profile.Arguments, .. more] };
    }

    private static TerminalLaunchRequest Build(AgentDefinition agent, IReadOnlyList<string>? extra = null, bool follower = true, string? resumeId = null) => AgentLaunchBuilder.Build("pwsh", agent, Repo,
        resumeId, resumeId is null && AgentAdapters.Of(agent).AssignsSessionId ? agent.ToolId == "opencode" ? OpenCodeSessionIds.New(DateTimeOffset.UtcNow) : CanonicalGuid.New() : null, extraArguments: extra, follower: follower);

    private static List<string> Words(TerminalLaunchRequest request)
    {
        var script = Encoding.Unicode.GetString(Convert.FromBase64String(request.Arguments.Last()));
        return [.. Regex.Matches(script[script.LastIndexOf("& '", StringComparison.Ordinal)..], "'((?:[^']|'')*)'").Select(match => match.Groups[1].Value.Replace("''", "'")).Skip(1)];
    }

    private static string Refused(Action act, string named)
    {
        var refusal = Assert.Throws<TeamRefusal>(act);
        Assert.Equal(TeamRefusal.ToolUnsupported, refusal.Reason);
        Assert.Contains(" cannot have " + named + ".", refusal.Message);
        Assert.DoesNotContain("private", refusal.Message);
        Assert.DoesNotContain("WSL", refusal.Message);
        return refusal.Message;
    }

    // ---- the folder ----

    [Theory]
    [InlineData("codex", "--cd private", "--cd")]
    [InlineData("codex", "--cd=private", "--cd")]
    [InlineData("codex", "--cd", "--cd")]
    [InlineData("codex", "-C private", "-C")]
    [InlineData("codex", "-Cprivate", "-C")]
    [InlineData("codex", "-C=private", "-C")]
    [InlineData("codex", "-C ..", "-C")]
    [InlineData("codex", "-C . --cd private", "--cd")]
    [InlineData("codex", "--worktree", "--worktree")]
    [InlineData("codex", "--worktree=private", "--worktree")]
    [InlineData("codex", "--cloud", "--cloud")]
    [InlineData("codex", "--remote private", "--remote")]
    [InlineData("claude", "--worktree private", "--worktree")]
    [InlineData("claude", "--worktree=private", "--worktree")]
    [InlineData("claude", "-w", "-w")]
    [InlineData("claude", "-wprivate", "-w")]
    [InlineData("claude", "-w=private", "-w")]
    [InlineData("claude", "-cw", "-w")]
    [InlineData("claude", "--tmux=classic", "--tmux")]
    [InlineData("claude", "--cloud private", "--cloud")]
    [InlineData("claude", "--remote private", "--remote")]
    [InlineData("claude", "--teleport", "--teleport")]
    [InlineData("claude", "--bg", "--bg")]
    [InlineData("claude", "--background", "--background")]
    [InlineData("claude", "--desktop", "--desktop")]
    [InlineData("opencode", "private", "a folder to work in")]
    [InlineData("opencode", "--auto private", "a folder to work in")]
    [InlineData("opencode", "--model provider/model private", "a folder to work in")]
    [InlineData("opencode", "--model=provider/model private", "a folder to work in")]
    [InlineData("opencode", ". private", "a folder to work in")]
    [InlineData("opencode", "--server https://private", "--server")]
    [InlineData("agy", "--remote-agent", "--remote-agent")]
    [InlineData("agy", "-remote-agent", "--remote-agent")]
    [InlineData("agy", "--project private", "--project")]
    [InlineData("agy", "--project=private", "--project")]
    [InlineData("agy", "--new-project", "--new-project")]
    [InlineData("grok", "--worktree", "--worktree")]
    [InlineData("grok", "-w private", "-w")]
    [InlineData("grok", "--cwd private", "--cwd")]
    [InlineData("grok", "--cwd=private", "--cwd")]
    public void AnOptionThatTakesTheAgentElsewhere_IsRefused_FromBothSources_BeforeAnythingIsAsked(string tool, string options, string named)
    {
        var words = options.Split(' ');
        foreach (var (agent, profile) in new[] { (Agent(tool, words), Profile(tool)), (Agent(tool), Profile(tool, words)) })
        {
            // As a spawn is looked at first, with and without an effort of its own, and as its record is made.
            foreach (var effort in new[] { null, "high" })
                Assert.Equal("A sub-agent works in the folder it was allowed, so its options cannot have " + named + ". No sub-agent was started.",
                    Refused(() => SpawnEffort.ForStart(agent, Profile(tool), profile, effort, null), named));
            Refused(() => SavedStart.Of(agent, profile), named);
            // And once more as the launch is made. Grok's own rules say it there.
            if (tool == "grok") Assert.Contains(named, Assert.Throws<ArgumentException>(() => Build(agent, profile.Arguments)).Message);
            else Refused(() => Build(agent, profile.Arguments), named);
        }
    }

    [Theory]
    [InlineData("codex", "-C .")]
    [InlineData("codex", "-C.")]
    [InlineData("codex", "-C=.")]
    [InlineData("codex", "-C ./")]
    [InlineData("codex", "--cd .")]
    [InlineData("codex", "--cd=.\\")]
    [InlineData("opencode", ".")]
    [InlineData("opencode", "--print-logs ./")]
    public void OneThatStaysInTheFolder_IsKept(string tool, string options)
    {
        var words = options.Split(' ');
        Assert.Contains(options, string.Join(' ', Words(Build(Agent(tool, words), Profile(tool).Arguments))));
        Assert.Contains(options, string.Join(' ', Words(Build(Agent(tool), Profile(tool, words).Arguments))));
        SpawnEffort.Resolve(Agent(tool, words), Profile(tool, words), null);
    }

    [Theory]
    [InlineData("codex", "-cmodel_verbosity=low")]
    [InlineData("codex", "-c model_verbosity=low")]
    [InlineData("codex", "--image worktree.png")]
    [InlineData("claude", "-nw")]
    [InlineData("claude", "--remote-control")]
    [InlineData("claude", "--name worktree")]
    [InlineData("opencode", "--agent plan")]
    [InlineData("opencode", "--agent=plan --variant high --print-logs")]
    [InlineData("agy", "--model project")]
    [InlineData("agy", "--log-file C:\\new-project")]
    public void OneThatOnlyLooksAlike_IsKept(string tool, string options)
    {
        var words = options.Split(' ');
        Assert.Contains(options, string.Join(' ', Words(Build(Agent(tool, words), Profile(tool).Arguments))));
        Assert.Contains(options, string.Join(' ', Words(Build(Agent(tool), Profile(tool, words).Arguments))));
        SpawnEffort.Resolve(Agent(tool, words), Profile(tool, words), null);
    }

    [Theory]
    [InlineData("codex", "--cd C:\\other --worktree --approve-for-me -c approvals_reviewer=\"auto_review\"")]
    [InlineData("codex", "--profile mine")]
    [InlineData("claude", "-w other --remote-control")]
    [InlineData("opencode", "C:\\other")]
    [InlineData("agy", "--project other")]
    public void AStartOfTheUsersOwn_IsLeftAsItIs(string tool, string options)
    {
        Assert.Contains(options, string.Join(' ', Words(Build(Agent(tool, options.Split(' ')), follower: false))));
    }

    [Fact]
    public void InADistribution_TheSameHolds()
    {
        TeamProfile Asks(params string[] more) => TeamProfiles.Defaults().Single(item => item.Id == "codex-ask") is var profile ? profile with { Agent = "wcodex", Arguments = [.. profile.Arguments, .. more] } : null!;
        foreach (var words in new[] { "-C .", "--cd=." })
        {
            Assert.Contains(words, string.Join(' ', HostChildOptions.Check(Far("codex", words.Split(' ')), Asks()).Agent.Arguments));
            var kept = HostChildOptions.Check(Far("codex"), Asks(words.Split(' ')));
            var plan = LinuxLaunchPlan.Create(kept.Agent, On, "/home/me/repo", null, null, kept.For("/home/me/briefs", SavedTeamTests.Pane), follower: true);
            Assert.Contains(words, string.Join(' ', plan.Arguments));
            Assert.Single(plan.Arguments, "approvals_reviewer=\"user\"");
        }
        Refused(() => HostChildOptions.Check(Far("claude", "--remote", "private"), TeamProfiles.Defaults().Single(item => item.Id == "claude-ask")), "--remote");
    }

    /// <summary>On Linux ".\" is the name of another folder, and "./" the one it is started in.</summary>
    [Theory]
    [InlineData("--cd=.\\")]
    [InlineData("-C .\\")]
    [InlineData("-C.\\")]
    public void ABackslash_NamesTheSameFolder_OnWindowsAlone(string options)
    {
        var words = options.Split(' ');
        var named = words[0].StartsWith("--", StringComparison.Ordinal) ? "--cd" : "-C";
        TeamProfile Asks(string agent, params string[] more) => TeamProfiles.Defaults().Single(item => item.Id == "codex-ask") is var profile ? profile with { Agent = agent, Arguments = [.. profile.Arguments, .. more] } : null!;
        foreach (var (own, more) in new[] { (words, Array.Empty<string>()), ([], words) })
        {
            var (far, profile) = (Far("codex", own), Asks("wcodex", more));
            Refused(() => HostChildOptions.Check(far, profile), named);
            Refused(() => SpawnEffort.Resolve(far, profile, null), named);
            Refused(() => SavedStart.Of(far, profile), named);
            // The launch looks again, with what SicTerm has of the agent by then.
            Refused(() => LinuxLaunchPlan.Create(far, On, "/home/me/repo", null, null, more, follower: true), named);
            SavedStart.Of(Agent("codex", own), Asks("mine", more));
            string[] There(string[] at) => [.. at.Select(word => word.Replace('\\', '/'))];
            HostChildOptions.Check(Far("codex", There(own)), Asks("wcodex", There(more)));
        }
    }

    // ---- who Codex asks ----

    [Theory]
    [InlineData("-c approvals_reviewer=\"auto_review\"")]
    [InlineData("-capprovals_reviewer=auto_review")]
    [InlineData("--config=approvals_reviewer=\"user\"")]
    [InlineData("--config approvals_reviewer=\"user\"")]
    [InlineData("--config apps={x={approvals_reviewer=\"auto_review\"}}")]
    [InlineData("--approve-for-me")]
    [InlineData("--not-so-yolo")]
    [InlineData("--profile private")]
    [InlineData("--profile=private")]
    [InlineData("-p private")]
    [InlineData("-pprivate")]
    [InlineData("-p=private")]
    [InlineData("-c profile=private")]
    [InlineData("-cprofile=private")]
    public void AProfile_ThatHasCodexAskAnother_IsRefused(string options)
    {
        var profile = Profile("codex", options.Split(' '));
        var name = options.Contains("approvals_reviewer", StringComparison.Ordinal) ? "approvals_reviewer" : options.StartsWith("--", StringComparison.Ordinal) ? options.Split(' ', '=')[0] : options.StartsWith("-p", StringComparison.Ordinal) ? "-p" : "-c profile";
        foreach (var check in new Action[] { () => SpawnEffort.Resolve(Agent("codex"), profile, null), () => SpawnEffort.Resolve(Agent("codex"), profile, "high"), () => SavedStart.Of(Agent("codex"), profile) })
        {
            var refusal = Assert.Throws<TeamRefusal>(check);
            Assert.Equal(TeamRefusal.ToolUnsupported, refusal.Reason);
            Assert.Contains(name, refusal.Message);
            Assert.DoesNotContain("private", refusal.Message);
            Assert.DoesNotContain("WSL", refusal.Message);
        }
        if (options.EndsWith("approvals_reviewer=\"user\"", StringComparison.Ordinal)) return;
        Assert.Contains(name, Assert.ThrowsAny<Exception>(() => Build(Agent("codex"), profile.Arguments)).Message);
    }

    [Theory]
    [InlineData("-c approvals_reviewer=\"auto_review\"")]
    [InlineData("--config=approvals_reviewer=\"user\"")]
    [InlineData("--approve-for-me")]
    [InlineData("--not-so-yolo")]
    [InlineData("--model gpt-6-luna")]
    public void ItAsksTheUser_SaidOnce_WhateverTheAgentsOwnOptionsSay(string own)
    {
        var words = Words(Build(Agent("codex", own.Split(' ')), Profile("codex").Arguments));
        var said = Assert.Single(words, word => word.Contains("approvals_reviewer", StringComparison.Ordinal));
        Assert.Equal("approvals_reviewer=\"user\"", said);
        Assert.Equal("-c", words[words.IndexOf(said) - 1]);
        Assert.DoesNotContain("--approve-for-me", words);
        Assert.DoesNotContain("--not-so-yolo", words);
        Assert.Contains("workspace-write", words);
    }

    [Fact]
    public void WhatIsSetForOneOfCodexsApps_ByAnotherName_IsLeft() =>
        Assert.Contains("apps.x.default_tools_approval_mode=\"approve\"", Words(Build(Agent("codex"), Profile("codex", "-c", "apps.x.default_tools_approval_mode=\"approve\"").Arguments)));

    // ---- a sub-agent started before these were refused ----

    private static SavedOption Marked(string name, string salt, params string[] words) =>
        new(name, Mark: Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(salt + "\0" + string.Join('\0', words)))));

    private static SavedPane Before(AgentDefinition agent, TeamProfile profile, Func<SavedStart, SavedStart> had)
    {
        var folder = agent.Host is null ? Repo : "/home/me/repo";
        var team = SavedTeamTests.Record(agent, profile, folder);
        return new(SavedTeamTests.Pane, agent.Id, "Builder", folder, agent.HistoryDirectory, agent.ToolId switch { "opencode" => OpenCodeSessionIds.New(DateTimeOffset.UtcNow), _ => SavedTeamTests.Session }, Host: agent.Host)
            { Team = team with { Start = had(team.Start) } };
    }

    private static TeamResume Again(SavedPane pane, AgentDefinition now, TeamProfile profile) => TeamResume.Of(pane, now, [profile], SavedTeamTests.Open(pane))!;

    [Theory]
    [InlineData("codex", "--cd", "--cd", "private")]
    [InlineData("codex", "-C", "-C", "private")]
    [InlineData("codex", "-C", "-Cprivate")]
    [InlineData("codex", "--worktree", "--worktree")]
    [InlineData("claude", "--worktree", "--worktree", "private")]
    [InlineData("claude", "-w", "-wprivate")]
    [InlineData("opencode", "?", "private")]
    [InlineData("agy", "--project", "--project", "private")]
    public void ASubAgentThatHadOne_IsNotResumedWithIt_AndIsWithoutItOnceItIsOutOfSettings(string tool, string saved, params string[] words)
    {
        var named = saved == "?" ? "a folder to work in" : saved;
        // The agent's own, and the profile's.
        foreach (var own in new[] { true, false })
        {
            var pane = Before(Agent(tool), Profile(tool), start => own ? start with { Agent = [Marked(saved, start.Salt, words)] } : start with { Profile = [.. start.Profile, Marked(saved, start.Salt, words)] });
            var (agent, profile) = own ? (Agent(tool, words), Profile(tool)) : (Agent(tool), Profile(tool, words));
            var message = Refused(() => Again(pane, agent, profile), named);
            Assert.StartsWith("Builder was not resumed: its permission mode (", message);
            Assert.EndsWith("A sub-agent works in the folder it was allowed, so its options cannot have " + named + ".", message);
            var without = Again(pane, Agent(tool), Profile(tool));
            Assert.Equal([saved], without.LeftOut);
            Assert.DoesNotContain(Words(without.OnWindows(pane, Repo, "pwsh", pane.SessionId)), word => word.Contains("private", StringComparison.Ordinal) || word is "--worktree" or "-w");
        }
    }

    [Fact]
    public void AnOptionThatMayHaveBeenARestriction_StillHasToBeThere()
    {
        var pane = Before(Agent("codex"), Profile("codex"), start => start with { Agent = [Marked("?", start.Salt, "private")] });
        Assert.Contains("One of its options has changed", Assert.Throws<TeamRefusal>(() => Again(pane, Agent("codex"), Profile("codex"))).Message);
    }

    [Theory]
    [InlineData("so its options cannot set approvals_reviewer.", "-c", "approvals_reviewer=\"auto_review\"")]
    [InlineData("so its options cannot have --approve-for-me.", "--approve-for-me")]
    [InlineData("so its options cannot have --not-so-yolo.", "--not-so-yolo")]
    public void ACodexSubAgentThatHadAnotherReviewer_IsRefusedWithThatReason(string reason, string name, string? value = null)
    {
        // Its mode in words of the user's own, which set no limit to go by.
        var profile = Profile("codex") with { Id = "mine", PermissionMode = "Mine" };
        foreach (var agent in new[] { Agent("codex"), Far("codex") })
        {
            var there = profile with { Agent = agent.Id };
            var pane = Before(agent, there, start => start with { Profile = [.. start.Profile, new(name, value is null ? null : [value])] });
            var message = Assert.Throws<TeamRefusal>(() => Again(pane, agent, there)).Message;
            Assert.StartsWith("Builder was not resumed: its permission mode (Mine) could not be applied. A Codex sub-agent asks the user for approval, ", message);
            Assert.EndsWith(reason, message);
        }
    }
}
