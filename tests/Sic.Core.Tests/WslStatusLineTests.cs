using System.Text.Json.Nodes;
using Sic.Core.Agents;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.Limits;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>The status lines of the agents on a Linux host: the readings come to SicTerm, and everything of the user's stays there.</summary>
public sealed class WslStatusLineTests : IDisposable
{
    private static readonly HostTarget Ubuntu = HostTarget.Wsl("Ubuntu"), Ubuntu24 = HostTarget.Wsl("Ubuntu-24.04");
    private const string Session = "01234567-89ab-4def-8123-456789abcdef";
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-01T10:00:00Z");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "sic-wsl-line-" + Guid.NewGuid().ToString("N"));
    public WslStatusLineTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, true);

    private static string Input(string session = Session, int used = 31, int context = 40) => """
        {"session_id":"__SESSION__","model":{"id":"claude-test","display_name":"Test"},"workspace":{"current_dir":"/home/me/repo","project_dir":"/home/me/repo"},"account":"SECRET-ACCOUNT",
        "context_window":{"used_percentage":__CONTEXT__,"context_window_size":200000},"rate_limits":{"five_hour":{"used_percentage":__USED__,"resets_at":1796900000},"seven_day":{"used_percentage":22,"resets_at":1797300000}}}
        """.Replace("__SESSION__", session).Replace("__CONTEXT__", context.ToString()).Replace("__USED__", used.ToString());

    private const string InPane = "p1";
    /// <summary>What the bridge says of a status line under the pane's agent, 400.</summary>
    private static readonly BridgeOpen UnderAgent = new(BridgeKind.StatusLine, 1000, 420, Above: [410, 400, 300], Agent: 400);

    private string Settings(string? command)
    {
        var home = Path.Combine(_root, "home");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "settings.json"), command is null ? "{}" : new JsonObject { ["statusLine"] = new JsonObject { ["type"] = "command", ["command"] = command, ["padding"] = 2 } }.ToJsonString());
        return home;
    }

    [Fact]
    public async Task TheReadings_GoOverTheBridge_AndTheUsersCommandRunsHere()
    {
        var sent = new List<StatusLineReport>();
        var ran = new List<(string Command, string Input)>();
        var printed = await LinuxStatusLine.HandleAsync(Input(), "claude", InPane, Now, Settings("my-line.sh --colour"), (report, _) => { sent.Add(report); return Task.CompletedTask; },
            (command, input, _) => { ran.Add((command, input)); return "mine\n"; });
        Assert.Equal("mine\n", printed);
        Assert.Equal(("my-line.sh --colour", Input()), Assert.Single(ran));
        // What is told is the readings: not the input, the account, the folder or the user's command.
        var (near, far) = Bridges.Duplex();
        await LinuxStatusLine.SendAsync(near, Assert.Single(sent), CancellationToken.None);
        near.Dispose();
        var wire = System.Text.Encoding.UTF8.GetString(await Bridges.ReadToEndAsync(far));
        Assert.Contains(BridgeKind.StatusLine, wire);
        Assert.Contains(Session, wire);
        foreach (var kept in new[] { "my-line", "SECRET-ACCOUNT", "/home/me", "workspace" }) Assert.DoesNotContain(kept, wire);
        var command = LinuxStatusLine.UserCommand("my-line.sh --colour", null);
        Assert.Equal(("/bin/sh", "-c", "my-line.sh --colour"), (command.FileName, command.ArgumentList[0], command.ArgumentList[1]));
    }

    [Fact]
    public async Task ABridgeThatFails_OrIsNotThere_LeavesTheUsersLine()
    {
        Task<string> Line(Func<StatusLineReport, CancellationToken, Task> publish, string? pane = InPane) =>
            LinuxStatusLine.HandleAsync(Input(), "claude", pane, Now, Settings("mine"), publish, (_, _, _) => "mine").WaitAsync(Bridges.Plumbing);
        Assert.Equal("mine", await Line((_, _) => throw new IOException("gone")));
        Assert.Equal("mine", await Line((_, _) => new TaskCompletionSource().Task));
        // Outside a pane there is nobody to tell.
        Assert.Equal("mine", await Line((_, _) => { Assert.Fail("Told."); return Task.CompletedTask; }, null));
        // Without a line of the user's, nothing is printed; and SicTerm's own is not run by itself.
        foreach (var own in new[] { null, "'/home/me/.local/share/sicterm/0.9.80/sic' statusline", "/opt/sic statusline --agent antigravity", @"C:\x\SicTermStatusLine.exe" })
            Assert.Equal("", await LinuxStatusLine.HandleAsync(Input(), "claude", InPane, Now, Settings(own), (_, _) => Task.CompletedTask, (_, _, _) => "ran"));
        Assert.Equal("ran", await LinuxStatusLine.HandleAsync(Input(), "claude", InPane, Now, Settings("basic statusline"), (_, _) => Task.CompletedTask, (_, _, _) => "ran"));
    }

    [Fact]
    public async Task AReading_IsKeptByHostAndSession()
    {
        var readings = new HostReadings(_root);
        async Task<HostReading?> Take(HostTarget host, string input)
        {
            var (near, far) = Bridges.Duplex();
            await BridgeLines.WriteAsync(near, LinuxStatusLine.Report(input, "claude", InPane, Now)!, CancellationToken.None);
            near.Dispose();
            return await readings.ServeAsync(far, UnderAgent, host, _ => 400, CancellationToken.None).WaitAsync(Bridges.Plumbing);
        }
        // The same session on two distributions, as after one was made from the other.
        var kept = await Take(Ubuntu, Input(used: 31, context: 40));
        Assert.True(kept!.IsPaneAgent);
        Assert.Equal((Session, "p1", (int?)null), (kept.Context!.SessionId, kept.Context.Pane, kept.Context.AgentProcess));
        await Take(Ubuntu24, Input(used: 77, context: 80));
        Assert.Equal((40, 80), ((int)readings.ReadContext(Ubuntu, "claude", Session)!.UsedPercent!, (int)readings.ReadContext(Ubuntu24, "claude", Session)!.UsedPercent!));
        Assert.NotEqual(HostReadings.FolderOf(_root, Ubuntu), HostReadings.FolderOf(_root, Ubuntu24));
        Assert.NotNull(readings.ReadLimits(Ubuntu, ClaudeStatusLine.ReadingFile));
        // This PC's own are as they were: none.
        Assert.False(File.Exists(Path.Combine(ClaudeStatusLine.LimitsFolder(_root), ClaudeStatusLine.ReadingFile)));
        Assert.Throws<ArgumentException>(() => HostReadings.FolderOf(_root, HostTarget.Local));
        Assert.Null(HostReadings.ContextFile(_root, Ubuntu, "claude", "../../x"));

        // limits says each host its own, and Windows' to neither.
        ClaudeStatusLine.Handle(Input(used: 99), _root, Now, (_, _) => null);
        int Used(HostTarget? caller) => (int)UsageLimits.Deserialize(SicCommands.Local("limits", [], _root, caller)["claude"]!.ToJsonString())!.Short!.UsedPercent;
        Assert.Equal((99, 31, 77), (Used(null), Used(Ubuntu), Used(Ubuntu24)));
        Assert.Empty(SicCommands.Local("limits", [], _root, HostTarget.Wsl("Debian")).AsObject());
    }

    /// <summary>The effort goes the same way from a distribution's Claude Code as from this PC's: one parser, and one label.</summary>
    [Fact]
    public void ClaudeCodesEffort_IsTheSameHereAndThere()
    {
        var input = Input().Replace("\"model\":", "\"effort\":{\"level\":\"high\"},\"model\":");
        var there = new HostReadings(_root).Keep(Ubuntu, LinuxStatusLine.Report(input, "claude", InPane, Now)!, UnderAgent, _ => 400)!.Context!;
        ClaudeStatusLine.Handle(input, _root, Now, (_, _) => null);
        var here = ClaudeStatusLine.ReadContext(_root, Session)!;
        Assert.Equal(("high", "Test (High)"), (there.Effort, ContextWindow.Label(there)));
        Assert.Equal((there.Model, there.Effort, ContextWindow.Describe(there)), (here.Model, here.Effort, ContextWindow.Describe(here)));
        Assert.Equal("Test (High)", ContextWindow.Label(new HostReadings(_root).ReadContext(Ubuntu, "claude", Session)!));
    }

    /// <summary>What a distribution's status line names is one line without control characters, shown and kept; this PC's own is as its agent wrote it.</summary>
    [Theory]
    [InlineData("claude", ClaudeStatusLine.ReadingFile)]
    [InlineData("agy", AgyStatusLine.ReadingFile)]
    public void TheNamesInAReport_AreOneLine(string tool, string file)
    {
        const string forged = "Pro\r\n2026-12-22 [1] exit 0\x1b[2K", line = "Pro 2026-12-22 [1] exit 0[2K";
        var readings = new HostReadings(_root);
        var window = new LimitWindow(7, Now.AddHours(2), UsageLimits.FiveHours);
        var limits = UsageLimits.Serialize(new(window, null, Now, [new("a\n1", forged, window, null, forged), new("b", null!, window, null), null!]) { PoolId = "a\n1" });
        var report = LinuxStatusLine.Report(Input(), "claude", InPane, Now)! with { Tool = tool, Limits = limits, Context = ContextWindow.Serialize(new(Session, 40, 100, 40, forged, Now)) };
        var said = readings.Keep(Ubuntu, report, UnderAgent, _ => 400)!;
        foreach (var context in new[] { said.Context, readings.ReadContext(Ubuntu, tool, Session) }) Assert.Equal((40d, line), (context!.UsedPercent, context.Model));
        foreach (var plan in new[] { said.Limits, readings.ReadLimits(Ubuntu, file) })
        {
            // The ids are what a pool is known by, and stay.
            Assert.Equal([("a\n1", line, line), ("b", "b", null)], plan!.Pools!.Select(pool => (pool.Id, pool.DisplayName, pool.Models)));
            Assert.Equal("a\n1", plan.PoolId);
        }
        ClaudeStatusLine.Handle(Input().Replace("\"Test\"", "\"Pro  Test\"").Replace("claude-test", "claude  test"), _root, Now, (_, _) => null);
        Assert.Contains("  ", ClaudeStatusLine.ReadContext(_root, Session)!.Model);
    }

    [Fact]
    public void AReport_IsBelievedOnlyFromUnderThePaneItNames()
    {
        var readings = new HostReadings(_root);
        var report = LinuxStatusLine.Report(Input(), "claude", InPane, Now)!;
        Assert.Null(readings.Keep(Ubuntu, report, UnderAgent, _ => null));
        Assert.Null(readings.Keep(Ubuntu, report, UnderAgent, _ => 555));
        Assert.Null(readings.Keep(Ubuntu, report with { Pane = "../p1" }, UnderAgent, _ => 400));
        Assert.Null(readings.Keep(Ubuntu, report with { Tool = "codex" }, UnderAgent, _ => 400));
        Assert.Null(readings.Keep(Ubuntu, report with { Limits = "{", Context = null, Session = null }, UnderAgent, _ => 400));
        // A bridge that could not tell what it runs under has it believed of no pane.
        Assert.Null(readings.Keep(Ubuntu, report, UnderAgent with { Above = null }, _ => 400));
        Assert.Null(readings.Keep(Ubuntu, report, UnderAgent with { Above = [] }, _ => 400));
        // An agent started by hand under another in the pane is told apart from the pane's own.
        Assert.False(readings.Keep(Ubuntu, report, UnderAgent with { Agent = 410 }, _ => 400)!.IsPaneAgent);
        // One that was overtaken is late; one long before the last is a clock set back.
        Assert.Null(readings.Keep(Ubuntu, report with { At = Now.AddSeconds(-5) }, UnderAgent, _ => 400));
        Assert.NotNull(readings.Keep(Ubuntu, report with { At = Now.AddHours(-5) }, UnderAgent, _ => 400));
    }

    [Fact]
    public async Task WhatAStatusLineRunsUnder_IsTheBridgesWord_NotItsOwn()
    {
        var processes = new Dictionary<int, (int, string?)> { [500] = (450, "sic"), [450] = (400, "sh"), [400] = (300, "claude"), [300] = (1, "bash"), [900] = (1, "sic") };
        (int, string?)? Of(int id) => processes.TryGetValue(id, out var entry) ? entry : null;
        var opened = LinuxBridge.OpenFor(BridgeKind.StatusLine, 1000, 500, Of);
        Assert.Equal((1000u, 500, 400), (opened.Uid!.Value, opened.Pid!.Value, opened.Agent!.Value));
        Assert.Equal([450, 400, 300], opened.Above);
        // It goes with the stream's opening, which the bridge alone writes; other kinds have none of it.
        Assert.Equal(opened.Above, BridgeProtocol.Deserialize<BridgeOpen>(BridgeProtocol.Serialize(opened)).Above);
        Assert.Equal(new BridgeOpen(BridgeKind.Team, 1000, 500), LinuxBridge.OpenFor(BridgeKind.Team, 1000, 500, Of));

        // A process outside the pane that says it is in it, in the words a report once had for that.
        async Task<HostReading?> SayAsync(BridgeOpen by)
        {
            var (near, far) = Bridges.Duplex();
            var said = JsonNode.Parse(BridgeLines.LineOf(LinuxStatusLine.Report(Input(), "claude", InPane, Now)!))!.AsObject();
            (said["ancestors"], said["above"], said["process"], said["agent"], said["pid"]) = (new JsonArray(400), new JsonArray(400), 400, 400, 500);
            await near.WriteAsync(System.Text.Encoding.UTF8.GetBytes(said.ToJsonString() + "\n"));
            near.Dispose();
            return await new HostReadings(_root).ServeAsync(far, by, Ubuntu, _ => 400, CancellationToken.None).WaitAsync(Bridges.Plumbing);
        }
        Assert.Null(await SayAsync(LinuxBridge.OpenFor(BridgeKind.StatusLine, 1000, 900, Of)));
        // Gone before it could be looked at.
        Assert.Null(await SayAsync(LinuxBridge.OpenFor(BridgeKind.StatusLine, 1000, 901, Of)));
        Assert.True((await SayAsync(opened))!.IsPaneAgent);
    }

    [Fact]
    public void TheAgent_IsTheNearestProcessThatIsNoShell()
    {
        var processes = new Dictionary<int, (int, string?)> { [500] = (450, "sic"), [450] = (400, "sh"), [400] = (300, "claude"), [300] = (1, "bash") };
        var (ancestors, agent) = LinuxStatusLine.Ancestors(500, id => processes.TryGetValue(id, out var entry) ? entry : null);
        Assert.Equal([450, 400, 300], ancestors);
        Assert.Equal(400, agent);
        Assert.Equal(("p1", "p1", null), (LinuxStatusLine.PaneId("p1"), LinuxStatusLine.PaneId("wsl:Ubuntu:p1"), LinuxStatusLine.PaneId("a/b")));
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("agy")]
    public void TheSettings_NameTheHelper_AndKeepTheUsersOwnFields(string tool)
    {
        var history = Settings("mine");
        var plan = new LinuxLaunchPlan("w1", tool, "/usr/bin/" + tool, [], "/home/me", history, new Dictionary<string, string?>(), "p1");
        var side = new FakeSide(Path.Combine(_root, "user"));
        var file = LinuxStatusLine.WriteSettings(plan, side, "/home/me/it's/sic", out _)!;
        Assert.Matches("^/home/me/.local/state/sicterm/limits/" + tool + @"-settings-[0-9a-f]{16}\.json$", file);
        var line = JsonNode.Parse(File.ReadAllText(side.File(file)))!["statusLine"]!;
        Assert.EndsWith("""'/home/me/it'\''s/sic' statusline""" + (tool == "agy" ? " --agent antigravity" : ""), line["command"]!.GetValue<string>());
        Assert.True(ClaudeStatusLine.IsSicsOwn(line["command"]!.GetValue<string>()));
        if (tool == "claude") Assert.Equal(2, line["padding"]!.GetValue<int>());
        Assert.Null(LinuxStatusLine.WriteSettings(plan with { ToolId = "codex" }, side, "/sic", out _));
    }
}
