using System.Text;
using System.Text.Json.Nodes;
using Sic.Core.Agents;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

public sealed class SpawnEffortTests
{
    private static AgentDefinition Agent(string tool, params string[] args) =>
        new(tool, tool, tool, args, tool == "agy" ? BuiltInAgents.AgyHome(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
            : Path.Combine(Path.GetTempPath(), tool));

    private static TeamProfile Profile(string tool, params string[] args) =>
        new("custom", "Custom", tool, args, "Ask", true);

    private static TerminalLaunchRequest Launch(AgentDefinition agent, TeamProfile profile, SpawnEffort effort, bool resume = false)
    {
        var id = agent.ToolId == "opencode" ? OpenCodeSessionIds.New(DateTimeOffset.UtcNow) : CanonicalGuid.New();
        return AgentLaunchBuilder.Build("pwsh", agent, Path.GetTempPath(), follower: !resume, effort: effort,
            newSessionId: !resume && AgentAdapters.Of(agent.ToolId).AssignsSessionId ? id : null, resumeId: resume ? id : null,
            extraArguments: resume ? null : profile.Arguments, firstPrompt: resume ? null : "Read the brief.", startWord: Path.Combine(Path.GetTempPath(), "word.json"));
    }

    private static string Script(TerminalLaunchRequest request) => Encoding.Unicode.GetString(Convert.FromBase64String(request.Arguments.Last()));

    [Fact]
    public void EffortIsOptionalAndOnlyAcceptsTheFiveLevels()
    {
        var schema = TeamMcpServer.Tools().Single(tool => tool!["name"]!.GetValue<string>() == "spawn")!["inputSchema"]!;
        var levels = schema["properties"]!["effort"]!["enum"]!.AsArray().Select(node => node!.GetValue<string>());
        Assert.Equal(["low", "medium", "high", "xhigh", "max"], levels);
        Assert.Contains(SpawnEffort.Rule, TeamSkill.Text);
        Assert.Contains(SpawnEffort.Rule, AgyPlugin.Rules);
        Assert.Null(SpawnEffort.Read(new JsonObject()));
        foreach (var level in levels) Assert.Equal(level, SpawnEffort.Read(new JsonObject { ["effort"] = level }));
        Assert.Null(SpawnEffort.Read(new JsonObject { ["effort"] = null }));
        foreach (var value in new JsonNode?[] { false, 1, "", "HIGH", "high --auto", "ultra" })
            Assert.Throws<TeamRefusal>(() => SpawnEffort.Read(new JsonObject { ["effort"] = value }));
    }

    [Theory]
    [InlineData("claude", "claude-opus-4-6", "xhigh", "high")]
    [InlineData("claude", "claude-sonnet-4-6", "max", "max")]
    [InlineData("claude", "claude-opus-5-5", "xhigh", "xhigh")]
    [InlineData("agy", "claude-sonnet-5-5", "xhigh", "high")]
    [InlineData("agy", "gemini-4-carbon", "max", "high")]
    [InlineData("agy", "gemini-4-neon", "max", "xhigh")]
    [InlineData("agy", "gemini-4-hydrogen", "max", "xhigh")]
    [InlineData("agy", "gemini-4-helium", "medium", "medium")]
    public void KnownModelsGetTheClosestSupportedLevel(string tool, string model, string request, string expected)
    {
        var agent = Agent(tool);
        var profile = Profile(tool, "--model=" + model);
        var effort = SpawnEffort.Resolve(agent, profile, request);
        Assert.Equal(request, effort.Report()["requested"]!.GetValue<string>());
        if (tool == "claude")
        {
            Assert.Null(effort.Report()["applied"]);
            Assert.Equal("requested", effort.Report()["status"]!.GetValue<string>());
            Assert.Contains(expected, effort.Label);
        }
        else
        {
            Assert.Equal(expected, effort.Report()["applied"]!.GetValue<string>());
            Assert.Equal(expected == request ? "applied" : "substituted", effort.Report()["status"]!.GetValue<string>());
        }
        Assert.Contains($"'--effort' '{expected}'", Script(Launch(agent, profile, effort)));
    }

    [Fact]
    public void NoLowerLevelLeavesTheModelAtDefault()
    {
        Assert.Null(SpawnEffort.AtOrBelow("medium", ["max", "high"]));
        var agent = Agent("agy", "--effort=high");
        var profile = Profile("agy", "--model", "orchestrator-neon");
        var effort = SpawnEffort.Resolve(agent, profile, "low");
        Assert.Equal("unavailable", effort.Report()["status"]!.GetValue<string>());
        Assert.Equal("default", effort.Report()["applied"]!.GetValue<string>());
        Assert.DoesNotContain("--effort", Script(Launch(agent, profile, effort)));
    }

    [Fact]
    public void OnlyAgyOpusChangesItsModelOnRequest()
    {
        var agent = Agent("agy", "--sandbox");
        var profile = TeamProfiles.Defaults().Single(item => item.Id == "agy-opus");
        var effort = SpawnEffort.Resolve(agent, profile, "xhigh");
        var script = Script(Launch(agent, profile, effort));
        Assert.Contains("'--sandbox' '--mode' 'auto' '--model' 'claude-opus-5-5' '--effort' 'high' '--prompt-interactive'", script);
        Assert.Contains("claude-opus-5-5-high", effort.Report()["note"]!.GetValue<string>());
        Assert.Equal("claude-opus-5-5-high", profile.Model);
        Assert.Equal("claude-opus-5-5", effort.LaunchModel);
        Assert.DoesNotContain("claude-opus-5-5-high", profile.NameAndMode);
        Assert.Equal("xhigh → high", effort.Display);
        Assert.Contains("'claude-opus-5-5-high'", Script(Launch(agent, profile, SpawnEffort.Resolve(agent, profile, null))));
        var custom = Profile("agy", "-m", "custom-high");
        Assert.Contains("'custom-high' '--effort' 'low'", Script(Launch(agent, custom, SpawnEffort.Resolve(agent, custom, "low"))));
    }

    [Fact]
    public void ClaudeClearsEffortAfterTheShellProfileOnlyOnRequest()
    {
        var agent = Agent("claude", "--effort=medium", "--disallowedTools", "Edit");
        var profile = Profile("claude", "--effort", "max", "--permission-mode", "default");
        var effort = SpawnEffort.Resolve(agent, profile, "low", name => name == SpawnEffort.ClaudeVariable ? "high" : null);
        var request = Launch(agent, profile, effort);
        Assert.Null(request.Environment![SpawnEffort.ClaudeVariable]);
        Assert.Contains("$env:CLAUDE_CODE_EFFORT_LEVEL = $null;", Script(request));
        Assert.Contains("'--disallowedTools' 'Edit' '--permission-mode' 'default' '--effort' 'low' 'Read the brief.'", Script(request));
        var note = effort.Report()["note"]!.GetValue<string>();
        Assert.Contains("Settings --effort", note);
        Assert.Contains("profile --effort", note);
        Assert.Contains(SpawnEffort.ClaudeVariable, note);
        var absent = SpawnEffort.Resolve(agent, profile, "low", _ => null);
        Assert.DoesNotContain(SpawnEffort.ClaudeVariable, absent.Report()["note"]!.GetValue<string>());
        Assert.Contains("$env:CLAUDE_CODE_EFFORT_LEVEL = $null;", Script(Launch(agent, profile, absent)));
        var unchanged = Launch(agent, profile, SpawnEffort.Resolve(agent, profile, null));
        Assert.DoesNotContain(SpawnEffort.ClaudeVariable, unchanged.Environment!.Keys);
        Assert.DoesNotContain(SpawnEffort.ClaudeVariable, Script(unchanged));
        Assert.Contains("'--effort=medium'", Script(unchanged));
    }

    [Fact]
    public void TwoGrokChildrenKeepSeparateEffortsAndOnlyOneAlias()
    {
        var agent = Agent("grok", "--effort=max", "--reasoning-effort", "medium", "--sandbox", "enabled");
        var profile = Profile("grok", "--effort", "medium", "--permission-mode", "default");
        var low = SpawnEffort.Resolve(agent, profile, "low");
        var high = SpawnEffort.Resolve(agent, profile, "high");
        var launches = new[] { low, high }.AsParallel().AsOrdered().Select(e => Script(Launch(agent, profile, e))).ToArray();
        Assert.Contains("'--reasoning-effort' 'low'", launches[0]);
        Assert.Contains("'--reasoning-effort' 'high'", launches[1]);
        foreach (var script in launches)
        {
            Assert.DoesNotContain("--effort", script);
            Assert.Equal(2, script.Split("--reasoning-effort").Length);
            Assert.Contains("'--sandbox' 'enabled' '--permission-mode' 'default'", script);
            Assert.Contains("'Read the brief.';", script);
        }
        Assert.Equal("requested", low.Report()["status"]!.GetValue<string>());
        Assert.Null(low.Report()["applied"]);
        Assert.Contains("'--reasoning-effort' 'low'", Script(Launch(agent, profile, low, resume: true)));
    }

    [Fact]
    public void CodexOverridesBothEffortKeysAndDoesNotReplayProfilePermissionsOnResume()
    {
        var agent = Agent("codex", "-cmodel_reasoning_effort=medium", "-c=model_reasoning_effort=high", "-C", ".", "--config", "model_verbosity=low",
            "--config=model_reasoning_effort=max", "-cplan_mode_reasoning_effort=low", "--yolo");
        var profile = Profile("codex", "-c", "model_reasoning_effort = \"low\"", "--config=plan_mode_reasoning_effort=medium", "--sandbox", "workspace-write");
        var effort = SpawnEffort.Resolve(agent, profile, "xhigh");
        var script = Script(Launch(agent, profile, effort));
        Assert.Contains("'-C' '.' '--config' 'model_verbosity=low' '--sandbox' 'workspace-write' '-c' 'model_reasoning_effort=\"xhigh\"' '-c' 'plan_mode_reasoning_effort=\"xhigh\"' '-c' 'approvals_reviewer=\"user\"' '-c' 'notice.hide_rate_limit_model_nudge=true' 'Read the brief.'", script);
        Assert.Equal(2, script.Split("model_reasoning_effort").Length);
        Assert.Equal(2, script.Split("plan_mode_reasoning_effort").Length);
        Assert.Contains("profile plan_mode_reasoning_effort", effort.Report()["note"]!.GetValue<string>());
        Assert.DoesNotContain("--yolo", script);
        var resumed = Script(Launch(Agent("codex"), profile, effort, resume: true));
        Assert.Contains("'-c' 'model_reasoning_effort=\"xhigh\"' '-c' 'plan_mode_reasoning_effort=\"xhigh\"' 'resume'", resumed);
        Assert.DoesNotContain("--sandbox", resumed);
        Assert.Throws<TeamRefusal>(() => SpawnEffort.Resolve(Agent("codex", "-punsafe"), profile, "low"));
    }

    [Fact]
    public void OpenCodeUsesTheSelectedAgentAndOneConsistentModelVariant()
    {
        var agent = Agent("opencode", "--agent=plan", "--variant", "medium");
        var profile = Profile("opencode", "-m", "provider/model#max");
        var effort = SpawnEffort.Resolve(agent, profile, "low", _ => null);
        Assert.Contains("opencode.json", effort.Report()["note"]!.GetValue<string>());
        var launch = Launch(agent, profile, effort);
        Assert.DoesNotContain("--model", Script(launch));
        Assert.Equal("provider/model#low", effort.Model);
        Assert.DoesNotContain("--variant", Script(launch));
        var config = launch.Environment![TeamLaunch.OpenCodeConfigVariable];
        Assert.Equal("provider/model#low", JsonNode.Parse(config!)!["agents"]!["plan"]!["model"]!.GetValue<string>());
        Assert.Equal("provider/model#low", JsonNode.Parse(config!)!["model"]!.GetValue<string>());
        var resumed = JsonNode.Parse(Launch(agent, profile, effort, resume: true).Environment![TeamLaunch.OpenCodeConfigVariable]!)!;
        Assert.Equal(("provider/model#low", "provider/model#low"), (resumed["model"]!.GetValue<string>(), resumed["agents"]!["plan"]!["model"]!.GetValue<string>()));
        Assert.Equal("requested", effort.Report()["status"]!.GetValue<string>());
    }

    [Fact]
    public void OpenCodeWithoutAModelPinsTheConfigLayerItWasResolvedWith()
    {
        var agent = Agent("opencode");
        var profile = Profile("opencode");
        const string layer = "{\"model\":\"provider/model\"}";
        foreach (var requested in new string?[] { null, "high" })
        {
            // The layer read at resolve time goes with the child, whatever the variable holds when it starts.
            var pinned = Launch(agent, profile, SpawnEffort.Resolve(agent, profile, requested, _ => layer)).Environment!;
            Assert.True(pinned.ContainsKey(TeamLaunch.OpenCodeConfigVariable));
            Assert.Contains("provider/model", pinned[TeamLaunch.OpenCodeConfigVariable]);
            // None at resolve time: none for the child either.
            var absent = Launch(agent, profile, SpawnEffort.Resolve(agent, profile, null, _ => null)).Environment!;
            Assert.Equal(["plugins"], JsonNode.Parse(absent[TeamLaunch.OpenCodeConfigVariable]!)!.AsObject().Select(entry => entry.Key));
        }
        // A model in the options goes into that layer.
        var modelled = Agent("opencode", "--model=provider/other");
        Assert.Contains("provider/other", Launch(modelled, profile, SpawnEffort.Resolve(modelled, profile, null, _ => layer)).Environment![TeamLaunch.OpenCodeConfigVariable]);
    }

    [Fact]
    public void OpenCodeMergesUserSettingsButLeavesTheLeadServerBehind()
    {
        var existing = TeamLaunch.OpenCodeConfigContent("sic.exe", "{\"agents\":{\"build\":{\"model\":\"provider/model#medium\",\"color\":\"blue\"}},\"mcp\":{\"servers\":{\"other\":{}}}}");
        foreach (var level in new[] { "high", "low" })
        {
            var layer = OpenCodeEffort.For(null, null, level, existing);
            var root = JsonNode.Parse(layer.Config!)!;
            Assert.Equal(level, root["agents"]!["build"]!["model"]!["variant"]!.GetValue<string>());
            Assert.Equal("blue", root["agents"]!["build"]!["color"]!.GetValue<string>());
            Assert.NotNull(root["mcp"]!["servers"]!["other"]);
            Assert.Null(root["mcp"]!["servers"]!["sicterm"]);
        }
        Assert.Contains("sicterm", existing);
        Assert.DoesNotContain("sicterm", OpenCodeEffort.For(null, null, null, existing).Config);
    }

    [Fact]
    public void NoRequestLeavesTheAgyModelAndProfilePermissionsBehindOnResume()
    {
        var agent = Agent("agy");
        var profile = TeamProfiles.Defaults().Single(item => item.Id == "agy-opus");
        var original = SpawnEffort.Resolve(agent, profile, null);
        var resumed = Script(Launch(agent, profile, original, resume: true));
        Assert.DoesNotContain("--model", resumed);
        Assert.DoesNotContain("claude-opus-5-5-high", resumed);
        Assert.DoesNotContain("--mode'", resumed);
        Assert.DoesNotContain("--effort", resumed);
        var plain = Profile("agy");
        var unchanged = SpawnEffort.Resolve(agent, plain, null);
        Assert.Equal("default", unchanged.Report()["applied"]!.GetValue<string>());
        Assert.Null(unchanged.Report()["requested"]);
        Assert.Equal(Script(AgentLaunchBuilder.Build("pwsh", agent, Path.GetTempPath(), follower: true, firstPrompt: "Read the brief.")),
            Script(Launch(agent, plain, unchanged)));
    }

    [Theory]
    [InlineData("claude", "--effort=max")]
    [InlineData("codex", "--config=model_reasoning_effort=max")]
    [InlineData("grok", "--reasoning-effort=max")]
    [InlineData("opencode", "--model=provider/model#max")]
    public void UnrequestedLaunchAndResumeHaveTheOriginalArgumentsAndEnvironment(string tool, string pin)
    {
        var agent = Agent(tool);
        var profile = Profile(tool, pin);
        var effort = SpawnEffort.Resolve(agent, profile, null, _ => null);
        var id = tool == "opencode" ? OpenCodeSessionIds.New(DateTimeOffset.UtcNow) : CanonicalGuid.New();
        foreach (var resume in new[] { false, true })
        {
            TerminalLaunchRequest Build(SpawnEffort? option) => AgentLaunchBuilder.Build("pwsh", agent, Path.GetTempPath(),
                newSessionId: !resume && AgentAdapters.Of(tool).AssignsSessionId ? id : null, resumeId: resume ? id : null,
                follower: !resume, extraArguments: resume ? null : profile.Arguments, firstPrompt: resume ? null : "Read the brief.", effort: option, startWord: Path.Combine(Path.GetTempPath(), "word.json"));
            var baseline = Build(null);
            var actual = Build(effort);
            Assert.Equal(baseline.Arguments, actual.Arguments);
            // A variable that is taken away is none, whether the launch says so or not.
            Assert.Equal(baseline.Environment!.Where(pair => pair.Value is not null).ToDictionary(), actual.Environment!.Where(pair => pair.Value is not null).ToDictionary());
            if (resume) Assert.DoesNotContain(pin, Script(actual));
        }
    }

    [Theory]
    [InlineData("gemini-4-neon-high")]
    [InlineData("claude-opus-5-5-high")]
    [InlineData("gemini-4-carbon-max")]
    public void CustomLevelSuffixIsPreservedAndUnconfirmed(string model)
    {
        var agent = Agent("agy", "--model", model);
        var profile = Profile("agy");
        var effort = SpawnEffort.Resolve(agent, profile, "max");
        Assert.Equal(model, effort.LaunchModel);
        Assert.Contains($"'--model' '{model}' '--effort' 'max'", Script(Launch(agent, profile, effort)));
        var report = effort.Report();
        Assert.Equal("max", report["requested"]!.GetValue<string>());
        Assert.Equal("requested", report["status"]!.GetValue<string>());
        Assert.True(report.ContainsKey("applied"));
        Assert.Null(report["applied"]);
        Assert.Contains("unconfirmed", report["note"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("not JSON")]
    [InlineData("[]")]
    [InlineData("{\"model\":\"a/b\",\"model\":\"c/d\"}")]
    [InlineData("{\"agents\":{\"build\":{\"model\":1,\"model\":2}}}")]
    [InlineData("{\"unrelated\":{\"x\":1,\"x\":2}}")]
    public void UnreadableOpenCodeLayerPassesThroughWithoutAnOverride(string config)
    {
        var agent = Agent("opencode", "--model=provider/model");
        var profile = Profile("opencode");
        foreach (var level in new string?[] { null, "high" })
        {
            var effort = SpawnEffort.Resolve(agent, profile, level, _ => config);
            // A first prompt needs the layer for its plugin; without one, as when resumed, the layer goes as it is.
            Assert.Contains("could not be read", Assert.Throws<ArgumentException>(() => Launch(agent, profile, effort)).Message);
            var launch = Launch(agent, profile, effort, resume: true);
            Assert.Equal(config, OpenCodeEffort.For("provider/model", null, level, config).Config);
            Assert.Equal(config, launch.Environment![TeamLaunch.OpenCodeConfigVariable]);
            Assert.Contains("'--model=provider/model'", Script(launch));
            Assert.Equal(level is null ? "default" : "unavailable", effort.Report()["status"]!.GetValue<string>());
            if (level is not null) Assert.Contains("left it unchanged", effort.Report()["note"]!.GetValue<string>());
        }
    }

    [Theory]
    [InlineData(null, " · task")]
    [InlineData("xhigh", " · task · effort xhigh → high")]
    [InlineData("low", " · task · effort low")]
    public void HandoffOnlyShowsExplicitEffort(string? requested, string expected)
    {
        var profile = TeamProfiles.Defaults().Single(item => item.Id == "agy-opus");
        var effort = SpawnEffort.Resolve(Agent("agy"), profile, requested);
        var log = new TeamCommsLog();
        log.Add("lead", CommsKind.Task, "child", "Role", "Task", detail: effort.Label);
        Assert.Equal(expected, Assert.Single(log.Of("lead")).TaskCaption);
    }

    [Fact]
    public void OpenCodeDoesNotGuessTheProvider()
    {
        var agent = Agent("opencode", "--model=unqualified");
        var profile = Profile("opencode");
        var effort = SpawnEffort.Resolve(agent, profile, "max");
        Assert.Equal("unavailable", effort.Report()["status"]!.GetValue<string>());
        Assert.Contains("opencode.json", effort.Report()["note"]!.GetValue<string>());
        Assert.DoesNotContain("#max", Script(Launch(agent, profile, effort, resume: true)));
        Assert.Contains("unqualified is not", Assert.Throws<ArgumentException>(() => Launch(agent, profile, effort)).Message);
        Assert.False(OpenCodeEffort.For(null, null, "low", null).Available);
    }
}
