using System.Text.Json;
using Sic.Core.Limits;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>Antigravity's status line JSON as agy 1.5.30 sent it on December 13, 2026, its email replaced.</summary>
public sealed class AgyStatusLineTests : IDisposable
{
    private const string Conversation = "0a8c2462-b22b-46ad-aa88-d3ca871ba680";
    private const string Email = "someone@example.com";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sic-agy-statusline-tests-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 23, 27, 31, TimeSpan.Zero);

    public AgyStatusLineTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static string Payload(string conversation = Conversation, string model = "Gemini 4 Hydrogen (Low)", string? project = null) => JsonSerializer.Serialize(new Dictionary<string, object?>
    {
        ["cwd"] = @"C:\work\agytest", ["session_id"] = conversation, ["conversation_id"] = conversation,
        ["conversation_title"] = "Single Word Reply Constraint",
        ["model"] = new { id = model, display_name = model, effort = "low" },
        ["workspace"] = new { current_dir = @"C:\work\agytest\sub", project_dir = project ?? @"C:\work\agytest" },
        ["context_window"] = new
        {
            total_input_tokens = 15765, total_output_tokens = 17, context_window_size = 1048576, used_percentage = 3.0791015625, remaining_percentage = 96.9208984375,
            current_usage = new { input_tokens = 10963, output_tokens = 17, cache_creation_input_tokens = 0, cache_read_input_tokens = 0 }
        },
        ["product"] = "antigravity",
        ["quota"] = new Dictionary<string, object>
        {
            ["3p-5h"] = new { remaining_fraction = 1 },
            ["3p-weekly"] = new { remaining_fraction = 1 },
            ["gemini-5h"] = new { remaining_fraction = 0.5089943, reset_time = "2026-12-14T03:02:12Z", reset_in_seconds = 12880 },
            ["gemini-weekly"] = new { remaining_fraction = 0.865384, reset_time = "2026-12-20T22:02:12Z", reset_in_seconds = 599680 }
        },
        ["agent_state"] = "idle", ["plan_tier"] = "Google AI Pro", ["email"] = Email, ["terminal_width"] = 140
    });

    [Fact]
    public void EveryPoolIsKeptAndTheModelsOwnIsShown()
    {
        var reading = UsageLimits.FromAgyStatusLine(Payload(), Now)!;
        Assert.Equal(new LimitWindow(100 * (1 - 0.5089943), DateTimeOffset.Parse("2026-12-14T03:02:12Z"), TimeSpan.FromHours(5)), reading.Short);
        Assert.Equal(TimeSpan.FromDays(7), reading.Long!.Length);
        Assert.Equal(["gemini", "3p"], reading.Pools!.Select(pool => pool.Id));
        Assert.Equal(["Gemini", "Other models"], reading.Pools!.Select(pool => pool.DisplayName));
        // A window not yet in use: nothing used, and a whole window to go.
        Assert.Equal(new LimitWindow(0, Now.AddHours(5), TimeSpan.FromHours(5)), reading.Pools![1].Short);
        // Another maker's model shows the pool named in none of its words: the first, in agy's order.
        Assert.Equal("3p", UsageLimits.FromAgyStatusLine(Payload(model: "Claude Opus 5.5 (Thinking)"), Now)!.Pools![0].Id);
    }

    [Theory]
    [InlineData("""{"quota":{}}""")]
    [InlineData("""{"quota":{"gemini-5h":{"reset_time":"2026-12-14T03:02:12Z"}}}""")]
    [InlineData("""{"quota":{"gemini-fortnightly":{"remaining_fraction":0.5}}}""")]
    [InlineData("""{"agent_state":"authenticating"}""")]
    [InlineData("not json")]
    public void NoWindowNoReading(string json) => Assert.Null(UsageLimits.FromAgyStatusLine(json, Now));

    [Theory]
    [InlineData("5h", 5 * 60)]
    [InlineData("30m", 30)]
    [InlineData("7d", 7 * 24 * 60)]
    [InlineData("weekly", 7 * 24 * 60)]
    [InlineData("daily", 24 * 60)]
    public void WindowNamesAreRead(string name, int minutes) => Assert.Equal(TimeSpan.FromMinutes(minutes), UsageLimits.WindowLength(name));

    [Fact]
    public void TheContextWindowIsAgysOwnShare()
    {
        var context = ContextWindow.FromAgyStatusLine(Payload(), Now)!;
        Assert.Equal(Conversation, context.SessionId);
        Assert.Equal(3.0791015625, context.UsedPercent);
        Assert.Equal(1048576, context.WindowTokens);
        Assert.Equal(10963, context.UsedTokens);
        Assert.Equal("Gemini 4 Hydrogen (Low)", context.Model);
        Assert.Equal("Gemini 4 Hydrogen (Low)", ContextWindow.Label(context));
        // The effort beside the name is the one in it, and is said once; a name without one has it after it.
        static ContextReading Of(string model) => ContextWindow.FromAgyStatusLine("{\"conversation_id\":\"" + Conversation + "\",\"model\":" + model + "}", Now)!;
        Assert.Equal("Gemini Neon (High)", ContextWindow.Label(Of("""{"display_name":"Gemini Neon (High)","effort":"high"}""")));
        Assert.Equal("Gemini Neon (High)", ContextWindow.Label(Of("""{"display_name":"Gemini Neon","effort":"high"}""")));
        Assert.Equal("Gemini Neon", ContextWindow.Label(Of("""{"display_name":"Gemini Neon","effort":null}""")));
        // Before the first prompt agy has no conversation yet.
        Assert.Null(ContextWindow.FromAgyStatusLine(Payload(conversation: ""), Now));
    }

    [Fact]
    public void TheHelperKeepsTheReadingsNeverTheEmailAndRunsTheUsersLineWhereAgyStarted()
    {
        var data = Path.Combine(_root, "data");
        var home = Path.Combine(_root, "agy-home");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "settings.json"), """{ "statusLine": { "type": "command", "command": "my-line.cmd", "padding": 1 }, "theme": "dark" }""");
        var calls = new List<(string Command, string? Folder)>();
        var printed = AgyStatusLine.Handle(Payload(), data, Now, home, (command, _, folder) => { calls.Add((command, folder)); return "user line"; }, ("pane1", 42));
        Assert.Equal("user line", printed);
        Assert.Equal([("my-line.cmd", @"C:\work\agytest")], calls);
        var quota = File.ReadAllText(Path.Combine(ClaudeStatusLine.LimitsFolder(data), AgyStatusLine.ReadingFile));
        var context = File.ReadAllText(ClaudeStatusLine.ContextFile(data, Conversation)!);
        Assert.DoesNotContain(Email, quota + context);
        Assert.DoesNotContain("Google AI Pro", quota + context);
        Assert.Equal(2, AgyStatusLine.Read(data)!.Pools!.Count);
        Assert.Equal(("pane1", 42), (ContextWindow.Deserialize(context)!.Pane, ContextWindow.Deserialize(context)!.AgentProcess));
        Assert.Null(ClaudeStatusLine.Read(data));
        // SicTerm's own line in the user's settings is not run again.
        File.WriteAllText(Path.Combine(home, "settings.json"), """{ "statusLine": { "type": "command", "command": "C:/Apps/SicTerm/SicTermStatusLine.exe --agent antigravity" } }""");
        Assert.Equal("", AgyStatusLine.Handle(Payload(), data, Now, home, (_, _, _) => "should not run"));
        Assert.Null(AgyStatusLine.UserStatusLine(Path.Combine(_root, "no-home")));
    }

    [Fact]
    public void TheSettingsNameTheHelperForAntigravityAndKeepTheUsersFields()
    {
        var command = AgyStatusLine.Command(@"C:\Apps\SicTerm\SicTermStatusLine.exe", null);
        Assert.Equal("C:/Apps/SicTerm/SicTermStatusLine.exe --agent antigravity", command);
        var json = AgyStatusLine.SettingsJson(command, new System.Text.Json.Nodes.JsonObject { ["type"] = "command", ["command"] = "mine.cmd", ["padding"] = 2 });
        Assert.Equal("""{"statusLine":{"type":"command","command":"C:/Apps/SicTerm/SicTermStatusLine.exe --agent antigravity","padding":2}}""", json);
        Assert.StartsWith("agy-settings-", Path.GetFileName(AgyStatusLine.WriteSettings(_root, json)));
    }

    [Fact]
    public void TheHelperTellsAgysJsonByItsArgument()
    {
        var data = Path.Combine(_root, "run");
        using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Payload()));
        using var output = new MemoryStream();
        Assert.Equal(0, ClaudeStatusLine.Run(["--data-dir", data, "--agent", "antigravity"], input, output, Path.Combine(_root, "default")));
        Assert.NotNull(AgyStatusLine.Read(data));
        Assert.False(Directory.Exists(Path.Combine(_root, "default")));
    }

    [Fact]
    public void TheTranscriptGivesTheModelAndTheTokensWithoutAShare()
    {
        var path = Path.Combine(_root, "transcript.jsonl");
        File.WriteAllLines(path,
        [
            """{"step_index":0,"type":"USER_INPUT","content":"<USER_REQUEST>hi</USER_REQUEST>"}""",
            """{"step_index":1,"type":"PLANNER_RESPONSE","created_at":"2026-10-16T14:39:02Z","model":"gemini-4-hydrogen-low","input_tokens":2302,"cache_read_tokens":8762,"output_tokens":28,"content":"BRAVO"}""",
            """{"step_index":2,"type":"GENERIC","content":"Command exited with code 0."}"""
        ]);
        var reading = AgyContext.Read(Conversation, path, Now)!;
        Assert.Null(reading.UsedPercent);
        Assert.Equal(11064, reading.UsedTokens);
        Assert.Equal(new DateTimeOffset(2026, 10, 16, 14, 39, 2, TimeSpan.Zero), reading.UsedAt);
        Assert.Equal("gemini-4-hydrogen-low", reading.Model);
        Assert.Null(AgyContext.Read(Conversation, Path.Combine(_root, "missing.jsonl"), Now));
    }

    /// <summary>What agy usage --json printed on December 13, 2026, cut to its groups and their buckets.</summary>
    private const string Usage = """{"conversation_id":"","status":"SUCCESS","response":"Gemini Models\tWeekly Limit Remaining\t83%\n","command":{"name":"usage","data":{"description":"Within each group, models share a weekly limit and a 5-hour limit.","groups":[{"name":"Gemini Models","description":"Models within this group: Gemini 4 Neon, Gemini 4 Carbon, Gemini 4 Hydrogen, Orchestrator (Neon), Orchestrator (Carbon), Orchestrator (Argon)","buckets":[{"id":"gemini-weekly","name":"Weekly Limit Remaining","window":"weekly","remaining_fraction":0.8252689838409424,"reset_time":"2026-12-20T22:02:12Z"},{"id":"gemini-5h","name":"Five Hour Limit Remaining","window":"5h","remaining_fraction":0.32712265849113464,"reset_time":"2026-12-14T03:02:12Z"}]},{"name":"Claude and GPT models","description":"Models within this group: Claude Opus 5.5, Claude Sonnet 5.5","buckets":[{"id":"3p-weekly","name":"Weekly Limit Remaining","window":"weekly","remaining_fraction":0.9955522418022156},{"id":"3p-5h","name":"Five Hour Limit Remaining","window":"5h","remaining_fraction":0.9911044239997864}]}]}}}""";

    [Fact]
    public void UsageNamesEachPoolAndListsItsModels()
    {
        var groups = AgyStatusLine.ParseUsage(Usage, Now)!;
        Assert.Equal(Now, groups.ReadAt);
        Assert.Equal(["Gemini Models", "Claude and GPT models"], groups.Groups.Select(group => group.Name));
        Assert.Equal(["gemini"], groups.Groups[0].Pools);
        Assert.Equal(["3p"], groups.Groups[1].Pools);
        Assert.Equal("Claude Opus 5.5, Claude Sonnet 5.5", groups.Groups[1].Models);
        Assert.Equal(6, groups.Groups[0].ModelNames.Count());
        Assert.Null(AgyStatusLine.ParseUsage("""{"status":"SUCCESS","response":"text only"}""", Now));
        Assert.Null(AgyStatusLine.ParseUsage("not json", Now));
        // A group without buckets names nothing; one whose description lists no models keeps its name alone.
        var odd = AgyStatusLine.ParseUsage("""{"command":{"data":{"groups":[{"name":"Empty"},{"name":"Plain","description":"Something else","buckets":[{"id":"plain-5h"}]}]}}}""", Now)!;
        Assert.Equal(new AgyQuotaGroup("Plain", "", ["plain"]).Name, Assert.Single(odd.Groups).Name);
        Assert.Equal("", odd.Groups[0].Models);
        Assert.Equal("gemini", AgyQuotaGroups.PoolOfBucket("gemini-weekly"));
        Assert.Null(AgyQuotaGroups.PoolOfBucket("gemini"));
    }

    [Fact]
    public void TheGroupsNameThePoolsAndPickTheOneTheModelDrawsOn()
    {
        var groups = AgyStatusLine.ParseUsage(Usage, Now)!;
        var gemini = UsageLimits.FromAgyStatusLine(Payload(), Now, groups)!;
        Assert.Equal(["Gemini Models", "Claude and GPT models"], gemini.Pools!.Select(pool => pool.DisplayName));
        Assert.Equal("Claude Opus 5.5, Claude Sonnet 5.5", gemini.Pools![1].Models);
        Assert.Equal(gemini.Pools![0].Short, gemini.Short);
        // A Claude model draws on the other group, which the bar then shows, though its name holds no pool's key.
        var claude = UsageLimits.FromAgyStatusLine(Payload(model: "Claude Opus 5.5 (Thinking)"), Now, groups)!;
        Assert.Equal("3p", claude.Pools![0].Id);
        Assert.Equal("Claude and GPT models", claude.Pools![0].DisplayName);
        // Without the groups: the keys' own names, Other models for 3p.
        var plain = UsageLimits.FromAgyStatusLine(Payload(), Now)!;
        Assert.Equal(["Gemini", "Other models"], plain.Pools!.Select(pool => pool.DisplayName));
        Assert.Null(plain.Pools![1].Models);
    }

    [Fact]
    public void TheGroupsAreKeptBesideTheReadingAndAskedForAgainWhenOldOrShort()
    {
        var data = Path.Combine(_root, "data");
        var groups = AgyStatusLine.ParseUsage(Usage, Now)!;
        Assert.True(AgyStatusLine.GroupsWanted(null, null, Now));
        // Kept before any reading: the file has no reading.
        AgyStatusLine.WriteGroups(data, groups);
        Assert.Null(AgyStatusLine.Read(data));
        Assert.Equal(groups.Groups.Select(group => group.Name), AgyStatusLine.ReadGroups(data)!.Groups.Select(group => group.Name));
        // The helper keeps them as it writes the reading, which is named by them.
        AgyStatusLine.Handle(Payload(), data, Now, Path.Combine(_root, "home"), (_, _, _) => null);
        var read = AgyStatusLine.Read(data)!;
        Assert.Equal(["Gemini Models", "Claude and GPT models"], read.Pools!.Select(pool => pool.DisplayName));
        Assert.Equal(Now, AgyStatusLine.ReadGroups(data)!.ReadAt);
        Assert.DoesNotContain(Email, File.ReadAllText(Path.Combine(ClaudeStatusLine.LimitsFolder(data), AgyStatusLine.ReadingFile)));
        // Writing the groups again keeps the reading.
        AgyStatusLine.WriteGroups(data, groups with { ReadAt = Now.AddHours(1) });
        Assert.Equal(read.Short, AgyStatusLine.Read(data)!.Short);
        Assert.False(AgyStatusLine.GroupsWanted(AgyStatusLine.ReadGroups(data), read, Now.AddHours(2)));
        Assert.True(AgyStatusLine.GroupsWanted(AgyStatusLine.ReadGroups(data), read, Now.AddDays(1).AddHours(2)));
        // A pool no group names asks again.
        var gemini = groups with { Groups = [groups.Groups[0]] };
        Assert.True(AgyStatusLine.GroupsWanted(gemini, read, Now));
        Assert.Equal(["Gemini Models", "Other models"], gemini.Name(UsageLimits.FromAgyStatusLine(Payload(), Now)!).Pools!.Select(pool => pool.DisplayName));
    }
}
