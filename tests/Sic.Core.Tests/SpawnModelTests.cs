using System.Text;
using System.Text.Json.Nodes;
using Sic.Core.Agents;
using Sic.Core.Limits;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

public sealed class SpawnModelTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);
    private static readonly string OpenCodeId = OpenCodeSessionIds.New(Now);

    private static AgentDefinition Agent(string tool, params string[] args) =>
        new(tool, tool, tool, args, tool == "agy" ? BuiltInAgents.AgyHome(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
            : Path.Combine(Path.GetTempPath(), tool));

    private static TeamProfile Default(string id) => TeamProfiles.Defaults().Single(item => item.Id == id);

    private static TeamProfile Custom(string tool, params string[] args) => new("custom", "Custom", tool, args, "Auto", true);

    private static SpawnEffort Resolve(AgentDefinition agent, TeamProfile profile, string? effort, string? model) =>
        SpawnEffort.Resolve(agent, profile, effort, _ => null, model);

    private static TerminalLaunchRequest Request(AgentDefinition agent, TeamProfile profile, SpawnEffort effort, bool resume = false)
    {
        var id = agent.ToolId == "opencode" ? OpenCodeId : "0b7e1a52-9c4f-4d8e-a1b2-3c4d5e6f7a8b";
        return AgentLaunchBuilder.Build("pwsh", agent, Path.GetTempPath(), follower: !resume, effort: effort,
            newSessionId: !resume && AgentAdapters.Of(agent.ToolId).AssignsSessionId ? id : null, resumeId: resume ? id : null,
            extraArguments: resume ? null : profile.Arguments, firstPrompt: resume ? null : "Read the brief.", startWord: Path.Combine(Path.GetTempPath(), "word.json"));
    }

    private static string Script(AgentDefinition agent, TeamProfile profile, SpawnEffort effort, bool resume = false)
    {
        var request = Request(agent, profile, effort, resume);
        return Encoding.Unicode.GetString(Convert.FromBase64String(request.Arguments.Last()));
    }

    private static int Count(string text, string part) => text.Split(part).Length - 1;

    [Fact]
    public void ModelIsAnOptionalStringInTheSchemaAndTheRules()
    {
        var spawn = TeamMcpServer.Tools().Single(tool => tool!["name"]!.GetValue<string>() == "spawn")!;
        var model = spawn["inputSchema"]!["properties"]!["model"]!;
        Assert.Equal("string", model["type"]!.GetValue<string>());
        Assert.Null(model["enum"]);
        Assert.DoesNotContain("model", spawn["inputSchema"]!["required"]!.AsArray().Select(node => node!.GetValue<string>()));
        Assert.Contains("model_request", spawn["description"]!.GetValue<string>());
        foreach (var rules in new[] { TeamSkill.Text, AgyPlugin.Rules })
        {
            Assert.Contains(SpawnModel.Rule, rules);
            // On effort's line, so the Antigravity rules stay a handful of lines.
            Assert.Contains("- " + SpawnEffort.Rule + " " + SpawnModel.Rule + "\n", rules);
        }
        Assert.DoesNotMatch(@"\b[Yy]ou(r)?\b", SpawnModel.Rule);
    }

    [Theory]
    [InlineData("claude-opus-5-5")]
    [InlineData("claude-opus-5-5-high")]
    [InlineData("gpt-6.3-astra")]
    [InlineData("openai/gpt-6-3")]
    [InlineData("anthropic/claude-opus-5-5")]
    [InlineData("openrouter/anthropic/claude-sonnet-5-5")]
    [InlineData("Model_1.2-b")]
    [InlineData("9")]
    public void SafeModelIdsAreRead(string model)
    {
        Assert.True(SpawnModel.IsSafe(model));
        Assert.Equal(model, SpawnModel.Read(new JsonObject { ["model"] = model }));
    }

    public static TheoryData<string> UnsafeModels() =>
    [
        "", " ", "-m", "--model", "-cmodel=x", "--yolo", "a b", " a", "a ", "a\tb", "a\nb", "a\rb", "a\0b", "a\u001bb",
        "a\"b", "a'b", "a`b", "a\\b", "C:\\x", "a/../b", "..", "a..b", "../a", "a;b", "a|b", "a&b", "a>b", "a<b", "$(x)", "${x}",
        "a$b", "a%b", "a^b", "a!b", "a*b", "a?b", "a(b)", "a{b}", "a[b]", "a,b", "a=b", "a@b", "a:b", "a#high", "p/m#max",
        "/a", "a/", "a//b", "/", ".a", "_a", "a/.b", "a/-b", "é", "a\u00a0b", new string('a', 161)
    ];

    [Theory]
    [MemberData(nameof(UnsafeModels))]
    public void UnsafeModelsAreRefusedAsBadRequests(string model)
    {
        Assert.False(SpawnModel.IsSafe(model));
        var refusal = Assert.Throws<TeamRefusal>(() => SpawnModel.Read(new JsonObject { ["model"] = model }));
        Assert.Equal(TeamRefusal.BadRequest, refusal.Reason);
        Assert.DoesNotMatch(@"\b[Yy]ou(r)?\b", refusal.Message);
        // The resolver refuses it too, whoever calls it.
        Assert.Equal(TeamRefusal.BadRequest, Assert.Throws<TeamRefusal>(() => Resolve(Agent("claude"), Default("claude-ask"), null, model)).Reason);
    }

    [Fact]
    public void ModelLengthAndTypeAreChecked()
    {
        Assert.True(SpawnModel.IsSafe(new string('a', 160)));
        Assert.True(SpawnModel.IsSafe("p/" + new string('a', 158)));
        Assert.Null(SpawnModel.Read(new JsonObject()));
        Assert.Null(SpawnModel.Read(new JsonObject { ["model"] = null }));
        foreach (var value in new JsonNode?[] { 1, false, new JsonArray("a"), new JsonObject { ["id"] = "a" } })
            Assert.Throws<TeamRefusal>(() => SpawnModel.Read(new JsonObject { ["model"] = value }));
    }

    // Each agent: spawn's model replaces every model spelling in Settings → Agents on an unpinned profile, before the effort is mapped.
    [Theory]
    [InlineData("claude", "claude-auto", "claude-opus-5-5", "high", "'--permission-mode' 'auto' '--model' 'claude-opus-5-5' '--effort' 'high' 'Read the brief.'", "sonnet-old", "--model=sonnet-old")]
    [InlineData("codex", "codex-auto", "gpt-6-3-astra", "xhigh", "'--model' 'gpt-6-3-astra' '-c' 'model_reasoning_effort=\"xhigh\"' '-c' 'plan_mode_reasoning_effort=\"xhigh\"'", "gpt-old", "-m", "gpt-old", "-cmodel=gpt-old", "--config=model=\"gpt-old\"", "-c", "model_provider=openai", "--config", "model_verbosity=low")]
    [InlineData("agy", "agy-auto", "gemini-4-neon", "max", "'--mode' 'auto' '--model' 'gemini-4-neon' '--effort' 'xhigh'", "gemini-4-carbon", "--model", "gemini-4-carbon")]
    [InlineData("grok", "grok-default", "grok-5", "low", "'--model' 'grok-5' '--reasoning-effort' 'low'", "grok-old", "-m", "grok-old")]
    [InlineData("opencode", "opencode-auto", "openai/gpt-6-3", "high", "'--auto' '--session'", "old/m", "--model=old/m#low")]
    public void SpawnModelReplacesTheSettingsModelForEveryAgent(string tool, string profileId, string model, string effort, string expected, string old, params string[] settings)
    {
        var agent = Agent(tool, settings);
        var profile = Default(profileId);
        var resolved = Resolve(agent, profile, effort, model);
        var script = Script(agent, profile, resolved);
        Assert.Contains(expected, script);
        Assert.DoesNotContain(old, script);
        // OpenCode's window has no such option: its config layer says the model.
        Assert.Equal(tool == "opencode" ? 0 : 1, Count(script, "'--model'"));
        Assert.DoesNotContain("'-m'", script);
        if (tool == "codex")
        {
            // Provider and unrelated configuration stay; only the model keys and effort keys are replaced.
            Assert.Contains("'-c' 'model_provider=openai'", script);
            Assert.Contains("'--config' 'model_verbosity=low'", script);
            Assert.DoesNotContain("model=", script.Replace("model_reasoning_effort=", "").Replace("plan_mode_reasoning_effort=", "").Replace("model_provider=", "").Replace("model_verbosity=", ""));
        }
        var report = resolved.ModelReport()!;
        Assert.Equal(model, report["requested"]!.GetValue<string>());
        Assert.Equal(tool == "opencode" ? model + "#high" : model, report["applied"]!.GetValue<string>());
        Assert.Equal("Overrode the model in Settings → Agents.", report["note"]!.GetValue<string>());
        Assert.DoesNotContain(old, report.ToJsonString());
        Assert.DoesNotContain(old, resolved.Report().ToJsonString());
        Assert.Equal(model, resolved.BudgetModel);
        Assert.Equal(tool == "opencode" ? model + "#high" : model, resolved.LaunchModel);
        Assert.Equal(effort, resolved.Report()["requested"]!.GetValue<string>());
        if (tool == "opencode")
        {
            var config = Request(agent, profile, resolved).Environment![TeamLaunch.OpenCodeConfigVariable];
            Assert.Equal("openai/gpt-6-3#high", JsonNode.Parse(config!)!["agents"]!["build"]!["model"]!.GetValue<string>());
            Assert.DoesNotContain(old, config);
        }
    }

    // A model alone: no effort is mapped or added, and Settings' effort options stay; the model follows a resume, as an effort does.
    [Theory]
    [InlineData("claude", "claude-ask", "claude-sonnet-5-5", "'--effort=medium'", "sonnet-old", "--effort=medium", "--model", "sonnet-old")]
    [InlineData("codex", "codex-ask", "gpt-6-3-astra", "'-c' 'model_reasoning_effort=high'", "gpt-old", "-c", "model=\"gpt-old\"", "-c", "model_reasoning_effort=high")]
    [InlineData("agy", "agy-accept-edits", "gemini-4-neon", "'--effort' 'high'", "gemini-4-carbon", "--effort", "high", "-m", "gemini-4-carbon")]
    [InlineData("grok", "grok-default", "grok-5", "'--reasoning-effort' 'low'", "grok-old", "--reasoning-effort", "low", "--model=grok-old")]
    public void ModelWithoutEffortLeavesEffortOptionsAndFollowsAResume(string tool, string profileId, string model, string kept, string old, params string[] settings)
    {
        var agent = Agent(tool, settings);
        var profile = Default(profileId);
        var resolved = Resolve(agent, profile, null, model);
        Assert.Null(resolved.Report()["requested"]);
        foreach (var resume in new[] { false, true })
        {
            var script = Script(agent, profile, resolved, resume);
            Assert.Contains("'--model' '" + model + "'", script);
            Assert.Equal(1, Count(script, "'--model'"));
            Assert.DoesNotContain(old, script);
            Assert.DoesNotContain("#", script.Split("'--model'")[1].Split(' ')[1]);
            Assert.Contains(kept, script);
            Assert.DoesNotContain("CLAUDE_CODE_EFFORT_LEVEL", script);
        }
        Assert.Equal(model, resolved.Model);
        Assert.Equal(model, resolved.LaunchModel);
        Assert.Equal(model, resolved.ModelLabel);
    }

    // No model asked for: the arguments each agent got before spawn took a model, spelled out, Settings' model and the profile's pin
    // both left in place (the pin last, so it counts), and replaced only when an effort needs Antigravity's plain Opus.
    [Theory]
    [InlineData("claude-ask", null, "'--model' 'settings-model' '--permission-mode' 'default' 'Read the brief.'")]
    [InlineData("claude-ask", "high", "'--model' 'settings-model' '--permission-mode' 'default' '--effort' 'high' 'Read the brief.'")]
    [InlineData("codex-ask", null, "'--model' 'settings-model' '--ask-for-approval' 'on-request' '--sandbox' 'workspace-write' '-c' 'approvals_reviewer=\"user\"' '-c' 'notice.hide_rate_limit_model_nudge=true' 'Read the brief.'")]
    [InlineData("agy-opus", null, "'--model' 'settings-model' '--mode' 'auto' '--model' 'claude-opus-5-5-high' '--prompt-interactive'")]
    [InlineData("agy-opus", "high", "'--mode' 'auto' '--model' 'claude-opus-5-5' '--effort' 'high' '--prompt-interactive'")]
    [InlineData("agy-auto", "low", "'--model' 'settings-model' '--mode' 'auto' '--effort' 'low' '--prompt-interactive'")]
    [InlineData("grok-default", null, "'--cwd' '.' '--model' 'settings-model' '--permission-mode' 'default'")]
    public void NoModelLeavesTheArgumentsAsTheyWere(string profileId, string? effort, string expected)
    {
        var profile = Default(profileId);
        var agent = Agent(profile.Agent, "--model", "settings-model");
        var resolved = Resolve(agent, profile, effort, null);
        Assert.Null(resolved.ModelReport());
        Assert.Null(resolved.ModelLabel);
        Assert.Null(resolved.RequestedModel);
        Assert.Contains(expected, Script(agent, profile, resolved));
        // The pin is the public model; Settings' never is.
        Assert.Equal(profileId == "agy-opus" ? effort is null ? "claude-opus-5-5-high" : "claude-opus-5-5" : null, resolved.Model);
    }

    [Theory]
    [InlineData("gemini-4-neon")]
    [InlineData("claude-opus-5-5-low")]
    [InlineData("claude-sonnet-5-5")]
    [InlineData("claude-opus-5-5-high-x")]
    public void AModelPinnedProfileRefusesAnotherModel(string model)
    {
        var refusal = Assert.Throws<TeamRefusal>(() => Resolve(Agent("agy"), Default("agy-opus"), "high", model));
        Assert.Equal(TeamRefusal.BadRequest, refusal.Reason);
        Assert.Equal("Profile agy-opus pins the model claude-opus-5-5-high. Another model needs a profile without a pinned model, such as agy-auto. No sub-agent was started.", refusal.Message);
        // The consent question's preview is never asked for a model, so the pinned profile still shows there.
        Assert.Null(new SpawnChoice(Default("agy-opus"), Agent("agy"), "high").Problem);
    }

    [Theory]
    [InlineData("claude-opus-5-5-high", null, "'--model' 'claude-opus-5-5-high' '--prompt-interactive'", "claude-opus-5-5-high", null)]
    [InlineData("CLAUDE-OPUS-5-5-HIGH", null, "'--model' 'claude-opus-5-5-high' '--prompt-interactive'", "claude-opus-5-5-high", "Profile agy-opus pins claude-opus-5-5-high.")]
    [InlineData("claude-opus-5-5", null, "'--model' 'claude-opus-5-5-high' '--prompt-interactive'", "claude-opus-5-5-high", "Profile agy-opus pins claude-opus-5-5-high.")]
    [InlineData("claude-opus-5-5", "xhigh", "'--model' 'claude-opus-5-5' '--effort' 'high' '--prompt-interactive'", "claude-opus-5-5", "Profile agy-opus pins claude-opus-5-5-high.")]
    [InlineData("claude-opus-5-5-high", "low", "'--model' 'claude-opus-5-5' '--effort' 'low' '--prompt-interactive'", "claude-opus-5-5", null)]
    public void ThePinnedModelOrItsBaseIsAllowed(string model, string? effort, string expected, string applied, string? note)
    {
        var agent = Agent("agy");
        var profile = Default("agy-opus");
        var resolved = Resolve(agent, profile, effort, model);
        var script = Script(agent, profile, resolved);
        Assert.Contains(expected, script);
        Assert.Equal(1, Count(script, "'--model'"));
        // The same launch as with no model asked for.
        Assert.Equal(Script(agent, profile, Resolve(agent, profile, effort, null)), script);
        var report = resolved.ModelReport()!;
        Assert.Equal(model, report["requested"]!.GetValue<string>());
        Assert.Equal(applied, report["applied"]!.GetValue<string>());
        Assert.Equal(note, report["note"]?.GetValue<string>());
        Assert.Equal(applied, resolved.LaunchModel);
    }

    [Fact]
    public void CustomProfilesPinWithAnyModelSpelling()
    {
        var codex = Custom("codex", "-c", "model=\"gpt-pinned-high\"", "--sandbox", "workspace-write");
        Assert.Throws<TeamRefusal>(() => Resolve(Agent("codex"), codex, null, "gpt-other"));
        Assert.NotNull(Resolve(Agent("codex"), codex, null, "gpt-pinned"));
        var refusal = Assert.Throws<TeamRefusal>(() => Resolve(Agent("codex"), codex, null, "gpt-other"));
        Assert.Contains("such as codex-ask", refusal.Message);

        var openCode = Custom("opencode", "-m", "provider/model#max");
        Assert.Throws<TeamRefusal>(() => Resolve(Agent("opencode"), openCode, "low", "provider/other"));
        var same = Resolve(Agent("opencode"), openCode, "low", "provider/model");
        Assert.Contains("\"model\":\"provider/model#low\"", Request(Agent("opencode"), openCode, same).Environment![TeamLaunch.OpenCodeConfigVariable]);

        var claude = Custom("claude", "--model=claude-sonnet-5-5");
        Assert.Throws<TeamRefusal>(() => Resolve(Agent("claude"), claude, null, "claude-opus-5-5"));
        var grok = Custom("grok", "-mgrok-pinned");
        Assert.Throws<TeamRefusal>(() => Resolve(Agent("grok"), grok, null, "grok-5"));

        // A model only in Settings → Agents pins nothing.
        Assert.NotNull(Resolve(Agent("claude", "--model", "claude-sonnet-5-5"), Default("claude-ask"), null, "claude-opus-5-5"));
    }

    [Fact]
    public void AgyOpusHighAskedForOnAnUnpinnedProfileTakesTheEffortAsPlainOpus()
    {
        var agent = Agent("agy", "--model", "gemini-4-carbon");
        var profile = Default("agy-auto");
        var withEffort = Resolve(agent, profile, "xhigh", "claude-opus-5-5-high");
        Assert.Contains("'--mode' 'auto' '--model' 'claude-opus-5-5' '--effort' 'high'", Script(agent, profile, withEffort));
        Assert.Contains("Overrode the requested claude-opus-5-5-high with claude-opus-5-5.", withEffort.Report()["note"]!.GetValue<string>());
        Assert.Equal("claude-opus-5-5", withEffort.ModelReport()!["applied"]!.GetValue<string>());
        Assert.Equal("substituted", withEffort.Report()["status"]!.GetValue<string>());
        var alone = Resolve(agent, profile, null, "claude-opus-5-5-high");
        var script = Script(agent, profile, alone);
        Assert.Contains("'--model' 'claude-opus-5-5-high'", script);
        Assert.DoesNotContain("--effort", script);
        // Other level suffixes are the agent's to read, as they are from Settings.
        var neon = Resolve(agent, profile, "max", "gemini-4-neon-high");
        Assert.Contains("'--model' 'gemini-4-neon-high' '--effort' 'max'", Script(agent, profile, neon));
        Assert.Equal("requested", neon.Report()["status"]!.GetValue<string>());
    }

    [Fact]
    public void TheModelDecidesTheEffortMapping()
    {
        // Settings' Opus 4.6 would cap xhigh at high; spawn's Opus 5.5 takes xhigh.
        var agent = Agent("claude", "--model", "claude-opus-4-6");
        var profile = Default("claude-ask");
        Assert.Contains("high", Resolve(agent, profile, "xhigh", null).Label);
        Assert.Equal("xhigh requested", Resolve(agent, profile, "xhigh", "claude-opus-5-5").Label);
        Assert.Equal("xhigh → high requested", Resolve(Agent("claude", "--model", "claude-opus-5-5"), profile, "xhigh", "claude-opus-4-6").Label);
        // OpenCode looks up no model without its provider.
        foreach (var level in new string?[] { null, "high" })
            Assert.Equal(TeamRefusal.BadRequest, Assert.Throws<TeamRefusal>(() => Resolve(Agent("opencode"), Default("opencode-auto"), level, "unqualified")).Reason);
    }

    [Fact]
    public void TheBudgetIsCheckedForSpawnsModel()
    {
        var groups = new AgyQuotaGroups([new("Gemini Models", "Gemini 4 Neon, Gemini 4 Carbon", ["gemini"]), new("Claude and GPT models", "Claude Opus 5.5, GPT-6", ["3p"])], Now);
        LimitWindow Window(double used) => new(used, Now + TimeSpan.FromHours(2), TimeSpan.FromHours(5));
        var pools = new List<QuotaPool> { new("gemini", "Gemini Models", Window(30), null), new("3p", "Claude and GPT models", Window(92), null) };
        var agyReadings = new Dictionary<string, LimitReading> { ["gemini"] = new(null, null, Now, pools) };
        var thresholds = new Dictionary<string, int> { ["gemini"] = 90, ["chatgpt"] = 90, ["claude"] = 90 };
        var agy = Agent("agy", "--model", "gemini-4-carbon");
        var auto = Default("agy-auto");
        Assert.Null(TeamBudget.Check("agy", Resolve(agy, auto, null, null).BudgetModel, thresholds, agyReadings, groups, Now));
        foreach (var effort in new string?[] { null, "high" })
        {
            var breach = TeamBudget.Check("agy", Resolve(agy, auto, effort, "claude-opus-5-5-high").BudgetModel, thresholds, agyReadings, groups, Now);
            Assert.Equal(("gemini", "Claude and GPT models"), (breach!.Plan, breach.Pool));
        }
        Assert.Null(TeamBudget.Check("agy", Resolve(agy, auto, "high", "gemini-4-neon").BudgetModel, thresholds, agyReadings, groups, Now));

        var plans = new Dictionary<string, LimitReading>
        {
            ["chatgpt"] = new(Window(95), null, Now), ["claude"] = new(Window(20), null, Now)
        };
        var openCode = Agent("opencode", "--model", "anthropic/claude-opus-5-5");
        var openCodeAuto = Default("opencode-auto");
        foreach (var (model, plan) in new[] { ("openai/gpt-6-3", "chatgpt"), ("anthropic/claude-opus-5-5", "claude") })
            foreach (var effort in new string?[] { null, "high" })
            {
                var resolved = Resolve(openCode, openCodeAuto, effort, model);
                Assert.Equal(model, resolved.BudgetModel);
                var provider = TeamBudget.ProviderOf(openCode, resolved.BudgetModel, null);
                Assert.Equal(plan, TeamBudget.PlanOf("opencode", provider));
                var breach = TeamBudget.Check("opencode", resolved.BudgetModel, thresholds, plans, null, Now, provider);
                Assert.Equal(plan == "chatgpt", breach is not null);
            }
    }

    [Fact]
    public void AModelNeverChangesConsent()
    {
        var agent = Agent("agy", "--model", "gemini-4-carbon");
        var profile = Default("agy-auto");
        var choice = new SpawnChoice(profile, agent, "high");
        var consent = new TeamConsent(TeamTiers.Auto, [choice], []);
        var conversation = new TeamConversation("session");
        conversation.Approve(consent, "session", allowRest: false);
        foreach (var model in new string?[] { null, "gemini-4-neon", "claude-opus-5-5-high", "claude-opus-5-5" })
        {
            var resolved = Resolve(agent, profile, "high", model);
            Assert.Equal("gemini-4-carbon", resolved.ConsentModel);
            Assert.True(consent.Covers(profile, agent, resolved.ConsentModel));
            Assert.True(conversation.StillAllows(consent, profile, agent, resolved.ConsentModel));
            // Once per conversation: no question for a new model. Every time: the start's own question, as for any start.
            Assert.Equal(SpawnQuestion.None, conversation.QuestionFor(profile, agent, resolved.ConsentModel, "session", askEverySpawn: false));
            Assert.Equal(SpawnQuestion.Start, conversation.QuestionFor(profile, agent, resolved.ConsentModel, "session", askEverySpawn: true));
        }
        // A different model in Settings is still a different launch.
        var changed = Agent("agy", "--model", "gemini-4-neon");
        Assert.False(consent.Covers(profile, changed, Resolve(changed, profile, "high", "gemini-4-carbon").ConsentModel));
        // OpenCode's model and variant from spawn leave consent as the Settings model left it.
        var openCode = Agent("opencode", "--model", "openai/gpt-6-3");
        var openCodeProfile = Default("opencode-auto");
        var openCodeChoice = new SpawnChoice(openCodeProfile, openCode);
        Assert.Equal(openCodeChoice.Preview!.ConsentModel, Resolve(openCode, openCodeProfile, "max", "anthropic/claude-opus-5-5").ConsentModel);
    }

    [Fact]
    public void TeamCommsShowsTheModelAskedFor()
    {
        var resolved = Resolve(Agent("claude"), Default("claude-ask"), "low", "claude-opus-5-5");
        var log = new TeamCommsLog();
        log.Add("lead", CommsKind.Task, "child", "Role", "Task", model: resolved.ModelLabel, detail: resolved.Label);
        var entry = Assert.Single(log.Of("lead"));
        Assert.Equal(" · task · model claude-opus-5-5 · effort low requested", entry.TaskCaption);
        Assert.Equal("claude-opus-5-5", entry.Model);
        var modelOnly = Resolve(Agent("claude"), Default("claude-ask"), null, "claude-opus-5-5");
        log.Add("lead2", CommsKind.Task, "child", "Role", "Task", model: modelOnly.ModelLabel, detail: modelOnly.Label);
        Assert.Equal(" · task · model claude-opus-5-5", Assert.Single(log.Of("lead2")).TaskCaption);
    }

    // ---- Round 1 review ----

    [Theory]
    [InlineData(TeamTiers.AutoEdit)]
    [InlineData(TeamTiers.Auto)]
    public void TheNamedProfilesPinHoldsUnderAnyCeiling(string tier)
    {
        var agent = Agent("agy");
        var named = Default("agy-opus");
        // Every profile switched on: a ceiling puts only a profile agents may start in the named one's place.
        var starts = TeamTiers.Resolve(named, tier, [.. TeamProfiles.Defaults().Select(item => item with { AllowSpawn = true })], "agy")!;
        Assert.Equal(tier == TeamTiers.AutoEdit ? "agy-accept-edits" : "agy-opus", starts.Id);
        var refusal = Assert.Throws<TeamRefusal>(() => SpawnEffort.ForStart(agent, named, starts, "high", "gemini-4-neon"));
        Assert.StartsWith("Profile agy-opus pins the model claude-opus-5-5-high.", refusal.Message);
        // The pin itself starts on whatever profile the ceiling resolves to, resolved against that profile.
        var same = SpawnEffort.ForStart(agent, named, starts, null, "claude-opus-5-5-high");
        Assert.Contains("'--model' 'claude-opus-5-5-high'", Script(agent, starts, same));
        Assert.Contains(string.Join(" ", starts.Arguments.Take(2).Select(word => "'" + word + "'")), Script(agent, starts, same));
        // An unpinned named profile is then checked against the starting profile's own pin.
        Assert.Throws<TeamRefusal>(() => SpawnEffort.ForStart(agent, Default("agy-auto"), named, null, "gemini-4-neon"));
        // The question's preview for that start shows the refusal rather than a launch.
        var (shown, problem) = new SpawnChoice(starts, agent, "high").ShownFor(named, "gemini-4-neon");
        Assert.Null(shown);
        Assert.StartsWith("Profile agy-opus pins", problem);
    }

    [Theory]
    [InlineData("claude-opus-5-5-high")]
    [InlineData("claude-opus-5-5")]
    public void AMatchingPinIsTheOneModelOnLaunchAndResume(string model)
    {
        var agent = Agent("agy", "--model", "gemini-4-carbon");
        var profile = Default("agy-opus");
        var resolved = Resolve(agent, profile, null, model);
        foreach (var resume in new[] { false, true })
        {
            var script = Script(agent, profile, resolved, resume);
            Assert.Contains("'--model' 'claude-opus-5-5-high'", script);
            Assert.Equal(1, Count(script, "'--model'"));
            Assert.DoesNotContain("gemini-4-carbon", script);
        }
        Assert.Equal("claude-opus-5-5-high", resolved.Model);
        Assert.Equal("claude-opus-5-5-high", resolved.LaunchModel);
        Assert.Contains("Overrode the model in Settings → Agents.", resolved.ModelReport()!["note"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("codex", "gpt-pinned-high", "-c", "model=\"gpt-pinned-high\"")]
    [InlineData("codex", "gpt-pinned-high", "--config=model=gpt-pinned-high")]
    [InlineData("grok", "grok-pinned", "-mgrok-pinned")]
    [InlineData("claude", "claude-sonnet-5-5", "-mclaude-sonnet-5-5")]
    public void EverySpellingOfAPinIsReportedAndLaunched(string tool, string pin, params string[] args)
    {
        var agent = Agent(tool);
        var profile = Custom(tool, args);
        Assert.Equal(pin, SpawnEffort.PinOf(tool, args));
        Assert.Equal(pin, Resolve(agent, profile, null, null).Model);
        var resolved = Resolve(agent, profile, null, pin);
        Assert.Equal(pin, resolved.Model);
        Assert.Equal(pin, resolved.ModelReport()!["applied"]!.GetValue<string>());
        Assert.Equal(pin, resolved.ModelLabel);
        if (tool != "grok")
        {
            var script = Script(agent, profile, resolved);
            Assert.Contains("'--model' '" + pin + "'", script);
            Assert.Equal(1, Count(script, "'--model'"));
            Assert.DoesNotContain("model=", script);
        }
        Assert.Throws<TeamRefusal>(() => Resolve(agent, profile, null, "other-model"));
    }

    [Fact]
    public void TheQuestionShowsTheModelAndEffortTheChildGets()
    {
        var agent = Agent("claude", "--model", "claude-opus-4-6");
        var profile = Default("claude-ask");
        var choice = new SpawnChoice(profile, agent, "xhigh");
        Assert.Equal("xhigh → high requested", choice.Preview!.Display);
        var (shown, problem) = choice.ShownFor(profile, "claude-opus-5-5");
        Assert.Null(problem);
        Assert.Equal("claude-opus-5-5", shown!.LaunchModel);
        Assert.Equal("xhigh requested", shown.Display);
        // Consent compares the same model either way.
        Assert.Equal(choice.Preview.ConsentModel, shown.ConsentModel);
        Assert.Same(choice.Preview, choice.ShownFor(profile, null).Shown);
    }

    [Fact]
    public void GrokChecksItsOptionsAfterTheModelIsReplaced()
    {
        var agent = Agent("grok", "-mgrok-old");
        var profile = Default("grok-default");
        var script = Script(agent, profile, Resolve(agent, profile, null, "grok-5"));
        Assert.Contains("'--model' 'grok-5'", script);
        Assert.DoesNotContain("grok-old", script);
        // Unreplaced, the attached spelling Grok does not take is still refused, with or without an effort.
        Assert.Throws<ArgumentException>(() => Script(agent, profile, Resolve(agent, profile, "low", null)));
        Assert.Throws<ArgumentException>(() => AgentLaunchBuilder.Build("pwsh", agent, Path.GetTempPath(), follower: true, extraArguments: profile.Arguments,
            newSessionId: "0b7e1a52-9c4f-4d8e-a1b2-3c4d5e6f7a8b", firstPrompt: "Read the brief."));
        // Any other unknown option is refused after the replacement as before.
        var unknown = Agent("grok", "-mgrok-old", "--unknown-flag");
        Assert.Throws<ArgumentException>(() => Script(unknown, profile, Resolve(unknown, profile, null, "grok-5")));
    }

    [Fact]
    public void OpenCodePinsLoseOnlyTheirVariant()
    {
        Assert.Equal("provider/model-high", SpawnModel.Base("opencode", "provider/model-high#medium"));
        Assert.True(SpawnModel.SameAsPin("opencode", "provider/model-high#medium", "provider/model-high"));
        Assert.False(SpawnModel.SameAsPin("opencode", "provider/model-high#medium", "provider/model"));
        Assert.False(SpawnModel.SameAsPin("opencode", "provider/model-high", "provider/model"));
        Assert.Equal("claude-opus-5-5", SpawnModel.Base("agy", "claude-opus-5-5-high"));
        Assert.Equal("gpt-6", SpawnModel.Base("codex", "gpt-6-none"));
        Assert.NotNull(Resolve(Agent("opencode"), Custom("opencode", "-m", "provider/model-high#medium"), "low", "provider/model-high"));
        Assert.Throws<TeamRefusal>(() => Resolve(Agent("opencode"), Custom("opencode", "-m", "provider/model-high#medium"), "low", "provider/model"));
    }

    [Fact]
    public void ALongModelIdIsKeptWholeAsTheVerifiedModel()
    {
        var model = "openrouter/" + new string('m', 149) + "#xhigh";
        var child = new ChildTurns(TurnSignal.StopHook, () => Now);
        child.Begin();
        child.StopHookFired(Now);
        Assert.True(child.TryConfirm(child.Current!.Id, "done", model));
        Assert.Equal(model, child.Model);
        Assert.True(model.Length > 160 && model.Length <= SpawnModel.MaxVerified);
    }

    [Fact]
    public void CodexKeepsItsPlanModeEffortOnAModelOnlySpawn()
    {
        var agent = Agent("codex", "-c", "plan_mode_reasoning_effort=low", "--config=model_reasoning_effort=high", "-c", "model=gpt-old");
        var profile = Default("codex-ask");
        var script = Script(agent, profile, Resolve(agent, profile, null, "gpt-6-3-astra"));
        Assert.Contains("'-c' 'plan_mode_reasoning_effort=low' '--config=model_reasoning_effort=high'", script);
        Assert.Contains("'--model' 'gpt-6-3-astra'", script);
        Assert.DoesNotContain("gpt-old", script);
        var ignored = new List<string>();
        Assert.Contains("plan_mode_reasoning_effort=low", TeamLaunch.FollowerArguments("codex", ["-c", "plan_mode_reasoning_effort=low"], ignored, null));
        Assert.Empty(ignored);
    }

    [Fact]
    public void ThePinRefusalNamesAStartableProfileFromSettings()
    {
        var named = Default("agy-opus");
        var gemini = new TeamProfile("agy-gemini", "Antigravity · Gemini · Auto", "agy", ["--mode", "auto"], "Auto", true);
        var other = new TeamProfile("agy-other", "Other agent", "agy-2", ["--mode", "auto"], "Auto", true);
        IEnumerable<TeamProfile> Profiles(bool startable) =>
            [.. TeamProfiles.Defaults().Select(item => item with { AllowSpawn = item.Id == "agy-accept-edits" }), gemini with { AllowSpawn = startable }, other];
        string Refused(IEnumerable<TeamProfile> profiles) =>
            Assert.Throws<TeamRefusal>(() => SpawnEffort.ForStart(Agent("agy"), named, named, null, "gemini-4-neon", profiles)).Message;
        // The same permission mode first, among profiles agents may start for the same agent.
        Assert.Contains("such as agy-gemini.", Refused(Profiles(true)));
        Assert.Contains("such as agy-accept-edits.", Refused(Profiles(false)));
        // None startable: a built-in of the agent.
        Assert.Contains("such as agy-auto.", Refused(TeamProfiles.Defaults().Select(item => item with { AllowSpawn = false })));
        Assert.Contains("such as agy-auto.", Refused([]));
    }

    // ---- Round 2 review ----

    [Theory]
    [InlineData("codex", "gpt-pinned", "-c", "model=\"gpt-pinned\"")]
    [InlineData("codex", "gpt-pinned", "--config=model=gpt-pinned")]
    [InlineData("grok", "grok-pinned", "-mgrok-pinned")]
    [InlineData("claude", "claude-sonnet-5-5", "--model", "claude-sonnet-5-5")]
    public void LsReportsEveryPinSpelling(string tool, string pin, params string[] args)
    {
        var profile = Custom(tool, args);
        Assert.Equal(pin, TeamProfiles.ModelOf(profile));
        Assert.Equal(pin, TeamProfiles.ModelOf(profile with { Agent = "custom-agent" }, tool));
        Assert.Equal(pin, Resolve(Agent(tool), profile, null, null).Model);
    }

    [Fact]
    public void LsReportsTheDefaultsModels()
    {
        foreach (var profile in TeamProfiles.Defaults())
            Assert.Equal(profile.Id == "agy-opus" ? "claude-opus-5-5-high" : null, TeamProfiles.ModelOf(profile));
        // Grok's --mode is no model, and Claude Code's is no pin.
        Assert.Null(TeamProfiles.ModelOf(Custom("grok", "--mode", "x")));
        Assert.Null(SpawnEffort.PinOf("claude", ["--mode", "a/b"]));
    }
}
