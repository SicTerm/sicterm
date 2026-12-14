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
            """{"step_index":1,"type":"PLANNER_RESPONSE","model":"gemini-4-hydrogen-low","input_tokens":2302,"cache_read_tokens":8762,"output_tokens":28,"content":"BRAVO"}""",
            """{"step_index":2,"type":"GENERIC","content":"Command exited with code 0."}"""
        ]);
        var reading = AgyContext.Read(Conversation, path, Now)!;
        Assert.Null(reading.UsedPercent);
        Assert.Equal(11064, reading.UsedTokens);
        Assert.Equal("gemini-4-hydrogen-low", reading.Model);
        Assert.Null(AgyContext.Read(Conversation, Path.Combine(_root, "missing.jsonl"), Now));
    }
}
