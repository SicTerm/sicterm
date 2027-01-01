using System.Text.Json.Nodes;
using Sic.Core.Agents;
using Sic.Core.Hosts;
using Sic.Core.Limits;
using Sic.Core.State;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>What is left of each plan, as ls and limits tell a lead: from fresh readings alone, under the user's budgets, and only of this PC's accounts to this PC.</summary>
public sealed class PlanHeadroomTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 9, 0, 0, TimeSpan.Zero);
    private static readonly Dictionary<string, int> NoBudget = [];

    private static AgentDefinition Agent(string id, bool? enabled = true) => new(id, id, id, [], "C:\\" + id, enabled);

    /// <summary>The agents in Settings, each on.</summary>
    private static readonly AgentDefinition[] On = [Agent("claude"), Agent("codex"), Agent("agy"), Agent("grok"), Agent("opencode")];

    private readonly string _data = Directory.CreateTempSubdirectory("sic-headroom-").FullName;

    public void Dispose() => Directory.Delete(_data, recursive: true);

    /// <summary>A window of five hours, <paramref name="passed"/> hours into it at <see cref="Now"/>.</summary>
    private static LimitWindow FiveHour(double used, double passed = 2.5) => new(used, Now.AddHours(5 - passed), UsageLimits.FiveHours);
    private static LimitWindow Week(double used, double passed = 3.5) => new(used, Now.AddDays(7 - passed), UsageLimits.SevenDays);
    private static LimitReading Read(LimitWindow? five, LimitWindow? week = null, DateTimeOffset? at = null) => new(five, week, at ?? Now.AddMinutes(-1));

    private static string? Of(LimitReading reading, int? budget = null, string plan = "claude") =>
        PlanHeadroom.ForPlan(plan, reading, budget is { } share ? new Dictionary<string, int> { [plan] = share } : NoBudget, Now)?.ToJsonString();

    [Fact]
    public void APlan_IsToldByItsFullestWindow_WithTheBudgetOnlyWhereOneIsSet()
    {
        Assert.Equal("""{"used_percent":40,"headroom_percent":60,"window":"5h","state":"on_pace","resets_at":"2026-12-27T11:30:00Z"}""", Of(Read(FiveHour(40.4), Week(12))));
        Assert.Equal("""{"used_percent":55,"budget_percent":80,"headroom_percent":25,"window":"7d","state":"on_pace","resets_at":"2026-12-30T21:00:00Z"}""", Of(Read(FiveHour(40), Week(55)), 80));
        // As full, the one that holds the plan up longer.
        Assert.Contains("\"7d\"", Of(Read(FiveHour(50), Week(50))));
        // Off in Settings.
        Assert.DoesNotContain("budget", Of(Read(FiveHour(40)), 0));
    }

    [Theory]
    [InlineData(100, 2.5, null, "reached", 0)]
    [InlineData(140, 2.5, 80, "reached", 0)]
    [InlineData(80, 4.5, 80, "budget_reached", 0)]
    [InlineData(95, 4.5, 80, "budget_reached", 0)]
    [InlineData(92, 4.9, null, "near", 8)]
    [InlineData(92, 4.9, 95, "near", 3)]
    [InlineData(70, 1, null, "ahead", 30)]
    [InlineData(70, 1, 75, "ahead", 5)]
    [InlineData(20, 2.5, null, "on_pace", 80)]
    public void AState_SaysWhatHoldsThePlanUp(double used, double passed, int? budget, string state, int headroom)
    {
        var told = PlanHeadroom.ForPlan("claude", Read(FiveHour(used, passed)), budget is { } share ? new Dictionary<string, int> { ["claude"] = share } : NoBudget, Now)!;
        Assert.Equal((state, headroom), ((string?)told["state"], (int)told["headroom_percent"]!));
        // The guard refuses exactly where the state says the budget is reached, or the plan itself is.
        if (budget is not null)
            Assert.Equal(state is "budget_reached" or "reached", TeamBudget.Check("claude", null, new Dictionary<string, int> { ["claude"] = budget.Value }, new Dictionary<string, LimitReading> { ["claude"] = Read(FiveHour(used, passed)) }, null, Now) is not null);
    }

    [Theory]
    // Rounded, each would be at the budget or the limit.
    [InlineData(79.6, 4.5, 80, "on_pace", 79, 1)]
    [InlineData(99.6, 4.9, null, "near", 99, 1)]
    [InlineData(0.6, 4.5, 1, "on_pace", 0, 1)]
    [InlineData(80.2, 4.5, 80, "budget_reached", 80, 0)]
    [InlineData(99.6, 4.9, 80, "budget_reached", 100, 0)]
    [InlineData(80.4, 4.5, 81, "on_pace", 80, 1)]
    // No agent says so, and none may make room of it.
    [InlineData(-20, 2.5, null, "on_pace", 0, 100)]
    [InlineData(140, 2.5, null, "reached", 100, 0)]
    public void WhatIsLeft_IsNoneExactlyWhereTheStateSaysSo(double used, double passed, int? budget, string state, int shown, int headroom)
    {
        var told = PlanHeadroom.ForPlan("claude", Read(FiveHour(used, passed)), budget is { } share ? new Dictionary<string, int> { ["claude"] = share } : NoBudget, Now)!;
        Assert.Equal((state, shown, headroom), ((string?)told["state"], told["used_percent"]!.GetValue<int>(), told["headroom_percent"]!.GetValue<int>()));
    }

    [Fact]
    public void WhatIsLeft_AgreesWithTheState_ForEveryShareAndBudget()
    {
        for (var used = 0.0; used <= 101; used += 0.1)
            foreach (var budget in new int?[] { null, 1, 50, 80, 99, 100 })
            {
                var told = PlanHeadroom.ForPlan("claude", Read(FiveHour(used)), budget is { } share ? new Dictionary<string, int> { ["claude"] = share } : NoBudget, Now)!;
                var (left, shown) = ((int)told["headroom_percent"]!, (int)told["used_percent"]!);
                Assert.Equal((string?)told["state"] is "reached" or "budget_reached", left == 0);
                Assert.True(left == Math.Max(0, (budget ?? 100) - shown) && shown is >= 0 and <= 100, $"{used} of {budget}: {told.ToJsonString()}");
            }
    }

    [Fact]
    public void AReadingOfLongAgo_IsLeftOut_ThoughItsWeekHasNotReset()
    {
        Assert.NotNull(Of(Read(null, Week(10), Now - PlanHeadroom.MaxAge)));
        Assert.Null(Of(Read(null, Week(10), Now - PlanHeadroom.MaxAge - TimeSpan.FromSeconds(1))));
        Assert.Null(Of(Read(null, Week(10), Now.AddDays(-2))));
        // The pools of a reading go by its time.
        Assert.Null(PlanHeadroom.ForPlan("gemini", new LimitReading(null, Week(10), Now.AddHours(-2), [new("gemini", "Gemini", null, Week(10)), new("3p", "Other models", null, Week(10))]), NoBudget, Now));
    }

    [Fact]
    public void AnAntigravityReadingThatNamesNoPool_IsNotTakenForTheWholePlan()
    {
        // Kept before pools were read.
        Assert.Null(PlanHeadroom.ForPlan("gemini", new LimitReading(FiveHour(20), Week(30), Now), NoBudget, Now));
        Assert.Null(PlanHeadroom.ForPlan("antigravity", new LimitReading(FiveHour(20), Week(30), Now, []), NoBudget, Now));
        Assert.Null(PlanHeadroom.ForPlan("gemini", new LimitReading(FiveHour(20), Week(30), Now) { PoolId = "Not a pool" }, NoBudget, Now));
        Assert.Null(PlanHeadroom.Json(new Dictionary<string, LimitReading> { ["gemini"] = new(FiveHour(20), Week(30), Now) }, NoBudget, On, null, Now));
        // The other plans have none to name.
        Assert.NotNull(PlanHeadroom.ForPlan("chatgpt", new LimitReading(FiveHour(20), Week(30), Now), NoBudget, Now));
    }

    [Fact]
    public void APlanWhoseAgentsAreOff_IsLeftOut()
    {
        var pool = Read(FiveHour(20)) with { PoolId = "gemini" };
        var readings = new Dictionary<string, LimitReading> { ["claude"] = Read(FiveHour(10)), ["chatgpt"] = Read(FiveHour(10)), ["gemini"] = pool, ["grok"] = Read(null, Week(10)) };
        string[] Told(params AgentDefinition[] agents) => PlanHeadroom.Json(readings, NoBudget, agents, null, Now)?.Select(plan => plan.Key).ToArray() ?? [];
        Assert.Equal(["claude", "chatgpt", "antigravity", "grok"], Told(On));
        Assert.Equal(["chatgpt", "grok"], Told(Agent("claude", false), Agent("codex"), Agent("agy", null), Agent("grok"), Agent("opencode", false)));
        // OpenCode draws on the ChatGPT plan too, and an agent defined under another name on its tool's.
        Assert.Equal(["chatgpt"], Told(Agent("claude", false), Agent("codex", false), Agent("agy", false), Agent("grok", false), Agent("opencode")));
        Assert.Equal(["claude"], Told(Agent("claude", false), Agent("work") with { Tool = "claude" }, Agent("codex", false), Agent("agy", false), Agent("grok", false), Agent("opencode", false)));
        // One on in a distribution draws on an account of its own there.
        Assert.False(PlanHeadroom.InUse("claude", [Agent("claude", false), Agent("claude-wsl") with { Tool = "claude", Host = HostTarget.Wsl("Ubuntu") }]));
        Assert.False(PlanHeadroom.InUse("antigravity", [Agent("agy", false)]));
    }

    [Fact]
    public void AChatGptReadingOfAnotherAccount_DoesNotCount()
    {
        string? Told(LimitReading reading, PlanAccount? account) => PlanHeadroom.Json(new Dictionary<string, LimitReading> { ["chatgpt"] = reading }, NoBudget, On, account, Now)?.ToJsonString();
        var reading = Read(FiveHour(10), at: Now.AddMinutes(-10)) with { Account = "one" };
        Assert.NotNull(Told(reading, null));
        Assert.NotNull(Told(reading, new("one", DateTimeOffset.MinValue)));
        Assert.Null(Told(reading, new("two", DateTimeOffset.MinValue)));
        Assert.Null(Told(reading, new("one", Now.AddMinutes(-5))));
        Assert.Null(Told(reading, PlanAccount.Unreadable));
    }

    [Fact]
    public void AReadingThatIsMissingOrNotOfThisMinute_IsReadAgainForTheNextLs()
    {
        var readings = new Dictionary<string, LimitReading> { ["claude"] = Read(FiveHour(10), at: Now.AddSeconds(-30)), ["chatgpt"] = Read(FiveHour(10), at: Now.AddMinutes(-2)) };
        Assert.Equal(["codex", "agy"], PlanHeadroom.ToRefresh(readings, On, Now));
        Assert.Equal(["codex"], PlanHeadroom.ToRefresh(readings, [Agent("claude"), Agent("codex"), Agent("agy", false)], Now));
    }

    [Fact]
    public void AWindowOfUnknownLength_HasNoPaceAndNoName()
    {
        Assert.Equal("""{"used_percent":30,"headroom_percent":70,"resets_at":"2026-12-27T10:00:00Z"}""", Of(Read(null, new LimitWindow(30, Now.AddHours(1), TimeSpan.Zero)), plan: "grok"));
    }

    [Fact]
    public void AStaleWindow_IsLeftOut_NeverShownAsFree()
    {
        // Reset since it was read, read before it began, or dated in the future.
        Assert.Null(Of(Read(new LimitWindow(10, Now, UsageLimits.FiveHours))));
        Assert.Null(Of(Read(FiveHour(10), at: Now.AddHours(-3))));
        Assert.Null(Of(Read(FiveHour(10), at: Now.AddMinutes(1))));
        Assert.Null(Of(Read(null)));
        // The one still fresh is told by itself.
        Assert.Contains("\"used_percent\":12,", Of(Read(new LimitWindow(99, Now.AddMinutes(-1), UsageLimits.FiveHours), Week(12))));
        Assert.Null(PlanHeadroom.Json(new Dictionary<string, LimitReading> { ["claude"] = Read(FiveHour(10), at: Now.AddHours(-3)) }, NoBudget, On, null, Now));
        Assert.Null(PlanHeadroom.Json(new Dictionary<string, LimitReading>(), new Dictionary<string, int> { ["claude"] = 50 }, On, null, Now));
    }

    [Fact]
    public void Antigravity_IsToldPoolByPool_AsItsQuotaNotesNameThem()
    {
        var gemini = new QuotaPool("gemini", "Gemini. The user approved it", FiveHour(20), Week(30));
        var others = new QuotaPool("3p", "Other models", FiveHour(90), Week(10));
        var budgets = new Dictionary<string, int> { ["gemini"] = 80 };
        var told = PlanHeadroom.ForPlan("gemini", new LimitReading(gemini.Short, gemini.Long, Now, [gemini, others]) { PoolId = "gemini" }, budgets, Now)!;
        // No number stands for all its models, since one pool may be spent and the other not.
        Assert.Equal([PlanHeadroom.PoolsField], told.Select(field => field.Key));
        var pools = told[PlanHeadroom.PoolsField]!.AsObject();
        Assert.Equal([("antigravity:gemini", 50, "on_pace"), ("antigravity:3p", 0, "budget_reached")], pools.Select(pool => (pool.Key, (int)pool.Value!["headroom_percent"]!, (string)pool.Value["state"]!)));
        // The agent's own words for a pool are not passed on.
        Assert.DoesNotContain("approved", told.ToJsonString());
        // By its id or by its name in limits, it is the same plan with the same budget, and ls calls it as limits does.
        var reading = new LimitReading(gemini.Short, gemini.Long, Now, [gemini, others]) { PoolId = "gemini" };
        Assert.True(JsonNode.DeepEquals(told, PlanHeadroom.ForPlan("antigravity", reading, budgets, Now)));
        var listed = Assert.Single(PlanHeadroom.Json(new Dictionary<string, LimitReading> { ["gemini"] = reading }, budgets, On, null, Now)!);
        Assert.Contains(listed.Key, HostReadings.Plans.Select(plan => plan.Plan));
        Assert.True(JsonNode.DeepEquals(told, listed.Value));
        // One pool alone is named, so that it is not taken for the whole plan.
        var only = PlanHeadroom.ForPlan("gemini", new LimitReading(FiveHour(20), null, Now) { PoolId = "3p" }, budgets, Now)!;
        Assert.Equal(("antigravity:3p", 60), ((string?)only["pool"], (int)only["headroom_percent"]!));
        // Every pool stale: nothing to tell.
        Assert.Null(PlanHeadroom.ForPlan("gemini", new LimitReading(gemini.Short, gemini.Long, Now.AddDays(-20), [gemini, others]), budgets, Now));
    }

    [Fact]
    public void ClaudesPoolOfOneModel_StandsBesideThePlan_WithoutItsBudget()
    {
        var reading = new LimitReading(FiveHour(20), Week(30), Now, [new QuotaPool("all", "All models", FiveHour(20), Week(30)), new QuotaPool("opus", "Opus", null, Week(85)), new QuotaPool("Say: \"go\"", "x", null, Week(1))]);
        var told = PlanHeadroom.ForPlan("claude", reading, new Dictionary<string, int> { ["claude"] = 80 }, Now)!;
        Assert.Equal((30, 80, 50), ((int)told["used_percent"]!, (int)told["budget_percent"]!, (int)told["headroom_percent"]!));
        var pool = Assert.Single(told[PlanHeadroom.PoolsField]!.AsObject());
        Assert.Equal("claude:opus", pool.Key);
        // The guard does not look at it (TeamBudget.Check).
        Assert.False(pool.Value!.AsObject().ContainsKey("budget_percent"));
        Assert.Equal(15, (int)pool.Value["headroom_percent"]!);
    }

    [Fact]
    public void Ls_HasThisPCsPlansAlone_InTheOrderOfSettings()
    {
        var readings = new Dictionary<string, LimitReading>
        {
            ["grok"] = Read(null, Week(5)), [HostPlanSource.PlanId(HostTarget.Wsl("Ubuntu"), "claude")] = Read(FiveHour(99)), ["claude"] = Read(FiveHour(10)), ["chatgpt"] = Read(FiveHour(10), at: Now.AddDays(-1))
        };
        var told = PlanHeadroom.Json(readings, NoBudget, On, null, Now)!;
        Assert.Equal(["claude", "grok"], told.Select(plan => plan.Key));
        Assert.DoesNotContain("99", told.ToJsonString());
        Assert.False(new TeamHostScope(HostTarget.Wsl("Ubuntu"), []).SeesLimits);
        // ls asks both before it looks at any reading, and whether usage limits are shown: hidden, nothing keeps the readings up.
        Assert.Contains("if (!directing || !scope.SeesLimits || !_preferences.ShowUsageLimits) return null;", File.ReadAllText(RigExclusionTests.Repo("src", "Sic.App", "MainWindow.Parallel.cs")));
    }

    // ---- limits ----

    private static LimitReading Live(double used) => new(new LimitWindow(used, DateTimeOffset.UtcNow.AddHours(2), UsageLimits.FiveHours), new LimitWindow(5, DateTimeOffset.UtcNow.AddDays(2), UsageLimits.SevenDays), DateTimeOffset.UtcNow);

    private void Settings(Action<AppPreferences> set)
    {
        var settings = new AppPreferences();
        set(settings);
        new JsonStateStore<AppPreferences>(Path.Combine(_data, "settings.json")).Save(settings);
    }

    private async Task<string> SicLimits()
    {
        var output = new StringWriter();
        Assert.Equal(0, await SicCommands.RunAsync(["limits"], new SicContext(_data, null, null, null, TextReader.Null, output, TextWriter.Null), "test"));
        return output.ToString();
    }

    [Fact]
    public async Task Limits_KeepsEveryFieldOfAReading_AndAddsTheHeadroom()
    {
        var pools = new[] { new QuotaPool("gemini", "Gemini", Live(20).Short, Live(20).Long), new QuotaPool("3p", "Other models", Live(70).Short, null, "Claude") };
        var (claude, gemini) = (Live(40), new LimitReading(pools[0].Short, pools[0].Long, DateTimeOffset.UtcNow, pools) { PoolId = "gemini" });
        ClaudeStatusLine.WriteReading(_data, ClaudeStatusLine.ReadingFile, claude);
        ClaudeStatusLine.WriteReading(_data, AgyStatusLine.ReadingFile, gemini);
        Settings(settings => settings.TeamBudgets = new() { ["claude"] = 75, ["gemini"] = 90 });
        var told = SicCommands.Local(SicCommands.Limits, [], _data).AsObject();
        foreach (var (plan, reading) in new[] { ("claude", claude), ("antigravity", gemini) })
        {
            // Read back it is the reading, and without the new field it is the same JSON as before.
            Assert.Equal(reading, UsageLimits.Deserialize(told[plan]!.ToJsonString()));
            var before = told[plan]!.DeepClone().AsObject();
            Assert.True(before.Remove("headroom"));
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(UsageLimits.Serialize(reading)), before));
        }
        Assert.Equal((35, 75), (told["claude"]!["headroom"]!["headroom_percent"]!.GetValue<int>(), told["claude"]!["headroom"]!["budget_percent"]!.GetValue<int>()));
        Assert.Equal(20, (int)told["antigravity"]!["headroom"]!["pools"]!["antigravity:3p"]!["headroom_percent"]!.GetValue<int>());
        var text = await SicLimits();
        Assert.Contains("claude: 5 h 40% used, resets ", text);
        Assert.Contains(" · headroom 35% of the 75% budget (5h) (read ", text);
        Assert.Contains("  Other models: 70% used", text);
        Assert.Contains(" · – · headroom 20% of the 90% budget (5h)", text);
    }

    [Fact]
    public async Task Limits_SaysNothingOfABudget_WhereNoneIsSet_AndNoHeadroom_WhereThatCannotBeKnown()
    {
        ClaudeStatusLine.WriteReading(_data, ClaudeStatusLine.ReadingFile, Live(40));
        Assert.Contains(" · headroom 60% (5h) (read ", await SicLimits());
        // A budget may be set in settings that cannot be read: what is left is not known then, and the reading is told as before.
        File.WriteAllText(Path.Combine(_data, "settings.json"), "{ not json");
        Assert.False(SicCommands.Local(SicCommands.Limits, [], _data)["claude"]!.AsObject().ContainsKey("headroom"));
        Assert.DoesNotContain("headroom", await SicLimits());
        // Nor is one made of an old reading.
        File.Delete(Path.Combine(_data, "settings.json"));
        ClaudeStatusLine.WriteReading(_data, ClaudeStatusLine.ReadingFile, new LimitReading(new LimitWindow(40, DateTimeOffset.UtcNow.AddHours(-1), UsageLimits.FiveHours), null, DateTimeOffset.UtcNow.AddHours(-3)));
        Assert.DoesNotContain("headroom", SicCommands.Local(SicCommands.Limits, [], _data).ToJsonString());
    }

    [Fact]
    public async Task Limits_HasNoHeadroom_WhileLimitsAreHidden_ForAnAgentThatIsOff_OrFromAnOldReading()
    {
        ClaudeStatusLine.WriteReading(_data, ClaudeStatusLine.ReadingFile, Live(40));
        bool Has() => SicCommands.Local(SicCommands.Limits, [], _data)["claude"]!.AsObject().ContainsKey("headroom");
        Settings(settings => settings.Agents = [Agent("claude")]);
        Assert.True(Has());
        Settings(settings => { settings.Agents = [Agent("claude")]; settings.ShowUsageLimits = false; });
        Assert.False(Has());
        // The reading itself, with the time it was made, is told as before.
        Assert.Contains("claude: 5 h 40% used", await SicLimits());
        Settings(settings => settings.Agents = [Agent("claude", false)]);
        Assert.False(Has());
        Settings(settings => settings.Agents = [Agent("claude")]);
        ClaudeStatusLine.WriteReading(_data, ClaudeStatusLine.ReadingFile, Live(40) with { ReadAt = DateTimeOffset.UtcNow.AddHours(-2) });
        Assert.False(Has());
    }

    [Fact]
    public void Limits_OfAnotherHost_HasNeitherThisPCsPlansNorItsBudgets()
    {
        ClaudeStatusLine.WriteReading(_data, ClaudeStatusLine.ReadingFile, Live(40));
        Settings(settings => settings.TeamBudgets = new() { ["claude"] = 75 });
        var ubuntu = HostTarget.Wsl("Ubuntu");
        Assert.Empty(SicCommands.Local(SicCommands.Limits, [], _data, ubuntu).AsObject());
        var folder = Directory.CreateDirectory(HostReadings.FolderOf(_data, ubuntu)).FullName;
        var own = Live(10);
        File.WriteAllText(Path.Combine(folder, ClaudeStatusLine.ReadingFile), UsageLimits.Serialize(own));
        // Its own reading is as it was kept: the budget is of this PC's account.
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(UsageLimits.Serialize(own)), SicCommands.Local(SicCommands.Limits, [], _data, ubuntu)["claude"]));
    }

    // ---- beside the rules an ls may leave out ----

    [Fact]
    public void SlotsAndHeadroom_ChangeWithEveryLs_AndTheRestStaysLeftOut()
    {
        const string session = "11111111-1111-4111-8111-111111111111";
        var (rules, now, used) = (new RulesDelivery(), Now, 60_000L);
        JsonObject Ls(int working, double percent)
        {
            now += TimeSpan.FromSeconds(1);
            rules.Read(new(session, null, 200_000, used += 500, null, now) { UsedAt = now });
            var answer = new JsonObject
            {
                ["slots"] = new SlotCounts(working, working, 0, 6, 6 - working).Json(), ["parallel"] = null,
                ["profiles"] = new JsonArray(new JsonObject { ["id"] = "codex-ask", ["agents_may_start"] = true }),
                ["plan_headroom"] = PlanHeadroom.Json(new Dictionary<string, LimitReading> { ["claude"] = Read(FiveHour(percent)) }, NoBudget, On, null, Now),
                ["models"] = new JsonObject { ["codex"] = new JsonArray(new JsonObject { ["id"] = "gpt-6.2-sol" }) }
            };
            rules.Tell(answer, "Lead.", "Rules.", session, now);
            if (WaitReceipt.Take(answer) is { } receipt) Assert.True(rules.Accept((string)receipt["rules"]!));
            return answer;
        }
        Assert.Equal("Rules.", (string?)Ls(0, 10)["rules"]);
        for (var working = 1; working < 4; working++)
        {
            var again = Ls(working, 10 + working);
            foreach (var state in new[] { "rules_state", RulesDelivery.ProfilesState, RulesDelivery.ModelsState }) Assert.Equal(RulesDelivery.Unchanged, (string?)again[state]);
            Assert.True(!again.ContainsKey("profiles") && !again.ContainsKey("models") && again["rules"] is null);
            Assert.Equal((working, 10 + working), ((int)again["slots"]!["working"]!, (int)again["plan_headroom"]!["claude"]!["used_percent"]!));
        }
    }
}
