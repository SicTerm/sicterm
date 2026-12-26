using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sic.Core.Agents;
using Sic.Core.Appearance;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.Limits;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>Settings → Terminal background: which agent goes light and how it is told, what keeps one dark, and that dark is as it was.</summary>
public sealed class LightTerminalTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sic-light-").FullName;
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private AgentDefinition Agent(string tool, params string[] arguments) =>
        new(tool, tool, tool, arguments, tool == "agy" ? BuiltInAgents.AgyHome(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) : Path.Combine(_root, tool));

    private static LightLaunch? Light(AgentDefinition agent, string? directory = null, params (string Name, string Value)[] variables) =>
        LightLaunch.For(agent, directory, name => variables.FirstOrDefault(item => item.Name == name).Value, out _);

    private static string Script(TerminalLaunchRequest request) => Encoding.Unicode.GetString(Convert.FromBase64String(request.Arguments[^1]));

    private static TerminalLaunchRequest Build(AgentDefinition agent, LightLaunch? light) =>
        AgentLaunchBuilder.Build("pwsh", agent, Path.GetTempPath(), newSessionId: agent.ToolId == "grok" ? "11111111-2222-3333-4444-555555555555" : null, light: light);

    private void Saved(string file, string json)
    {
        file = Path.Combine(_root, file);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, json);
    }

    [Fact]
    public void EachAgentIsToldInItsOwnWay()
    {
        Assert.Equal(new KeyValuePair<string, string>("theme", "light"), Light(Agent("claude"))!.Setting);
        Assert.Equal(new KeyValuePair<string, string>("colorScheme", "light"), Light(Agent("agy"))!.Setting);
        // Codex goes by the terminal's answer about its background.
        var codex = Light(Agent("codex"))!;
        Assert.Null(codex.Setting);
        Assert.Empty(codex.Variables);
        Assert.Equal([new("GROK_THEME", "grokday")], Light(Agent("grok"))!.Variables);
        Assert.Equal([new("OPENCODE_CLI_CONFIG_CONTENT", """{"theme":{"name":"opencode","mode":"light"}}""")], Light(Agent("opencode"))!.Variables);
    }

    /// <summary>A launch as SicTerm composes it: the settings it has for the agent, kept in a file, and the options and the light launch that come of them.</summary>
    private (string[]? Arguments, LightLaunch? Light) Composed(AgentDefinition agent, LightLaunch? light, string? settings) => LightLaunch.Compose(light, settings, json =>
    {
        if (json is null) return null;
        Saved("passed.json", json);
        return ["--settings", Path.Combine(_root, "passed.json")];
    });

    [Theory]
    [InlineData("claude", false)]
    [InlineData("claude", true)]
    [InlineData("agy", false)]
    public void OneSettingsDocumentIsPassed_WithTheThemeAndAllOfSicTermsOwn(string tool, bool child)
    {
        var agent = Agent(tool);
        var line = new JsonObject { ["type"] = "command", ["command"] = "mine", ["padding"] = 2 };
        var own = tool == "agy" ? AgyStatusLine.SettingsJson("sic", line) : ClaudeStatusLine.SettingsJson("sic", line);
        if (child) own = TeamLaunch.ClaudeChildSettings(own, "sic hook stop", "sic hook stop-failure");
        var (arguments, light) = Composed(agent, Light(agent), own);
        Assert.NotNull(light);
        var request = AgentLaunchBuilder.Build("pwsh", agent, _root, extraArguments: arguments, light: light);
        Assert.Single(Script(request).Split("'--settings'").Skip(1));
        Assert.Contains("'--settings' '" + Path.Combine(_root, "passed.json") + "'", Script(request));
        var passed = JsonNode.Parse(File.ReadAllText(Path.Combine(_root, "passed.json")))!.AsObject();
        Assert.Equal("light", (string?)passed[tool == "agy" ? "colorScheme" : "theme"]);
        passed.Remove(tool == "agy" ? "colorScheme" : "theme");
        Assert.Equal(own, passed.ToJsonString());
        // Dark: SicTerm's own, untouched.
        Composed(agent, null, own);
        Assert.Equal(own, File.ReadAllText(Path.Combine(_root, "passed.json")));
        // With usage limits off there is none of SicTerm's own.
        Assert.NotNull(Composed(agent, Light(agent), null).Light);
        Assert.Equal(tool == "agy" ? """{"colorScheme":"light"}""" : """{"theme":"light"}""", File.ReadAllText(Path.Combine(_root, "passed.json")));
        Assert.Null(Composed(agent, null, null).Arguments);
    }

    [Fact]
    public void ATheme_ThatCannotBePassed_LeavesTheTerminalDark_AndOnlyThen()
    {
        Assert.Equal((null, null), LightLaunch.Compose(Light(Agent("claude")), """{"statusLine":{}}""", _ => null));
        Assert.NotNull(LightLaunch.Compose(Light(Agent("codex")), null, _ => null).Light);
        // Settings no theme can be added to are passed as they are.
        var (arguments, light) = Composed(Agent("claude"), Light(Agent("claude")), """{"a":1,"a":2}""");
        Assert.Null(light);
        Assert.Equal("--settings", arguments![0]);
        Assert.Equal("""{"a":1,"a":2}""", File.ReadAllText(Path.Combine(_root, "passed.json")));
    }

    [Theory]
    [InlineData("""{"theme":"dark"}""", "light")]
    [InlineData("""{"theme":"auto"}""", "light")]
    [InlineData("""{"theme":"light"}""", "light")]
    [InlineData("""{"theme":"dark-daltonized"}""", "light-daltonized")]
    [InlineData("""{"theme":"light-daltonized"}""", "light-daltonized")]
    [InlineData("""{"theme":"dark-ansi"}""", "light-ansi")]
    [InlineData("""{"theme":"custom:day"}""", "custom:day")]
    [InlineData("""{"theme":"custom:night"}""", null)]
    [InlineData("""{"theme":"custom:plain"}""", null)]
    [InlineData("""{"theme":"custom:missing"}""", null)]
    [InlineData("""{"theme":"custom:plugin:day"}""", null)]
    [InlineData("""{"theme":"custom:../themes/day"}""", null)]
    [InlineData("""{"theme":7}""", "light")]
    [InlineData("{}", "light")]
    public void ClaudeCodesSavedThemeKeepsItsKind_AndACustomDarkOneKeepsTheTerminalDark(string settings, string? theme)
    {
        Saved("claude/settings.json", settings);
        Saved("claude/themes/day.json", """{"base":"light-ansi"}""");
        Saved("claude/themes/night.json", """{"base":"dark"}""");
        Saved("claude/themes/plain.json", """{"name":"No base: dark"}""");
        Assert.Equal(theme, Light(Agent("claude"))?.Setting?.Value);
    }

    [Fact]
    public void ClaudeCodesThemeIsTheProjectsBeforeTheUsers_AndTheOldPlacesWhereNoSettingsFileHasOne()
    {
        var project = Path.Combine(_root, "project");
        Saved("claude/.claude.json", """{"theme":"dark-ansi"}""");
        Assert.Equal("light-ansi", Light(Agent("claude"), project)!.Setting!.Value.Value);
        Saved("claude/settings.json", """{"theme":"dark"}""");
        Assert.Equal("light", Light(Agent("claude"), project)!.Setting!.Value.Value);
        Saved("project/.claude/settings.local.json", """{"theme":"dark-daltonized"}""");
        Assert.Equal("light-daltonized", Light(Agent("claude"), project)!.Setting!.Value.Value);
        Assert.Equal("light", Light(Agent("claude"))!.Setting!.Value.Value);
    }

    [Theory]
    [InlineData("claude/settings.json", "{ broken")]
    [InlineData("claude/settings.json", """{"theme":"dark","theme":"light"}""")]
    [InlineData("claude/settings.json", """{"statusLine":{"command":"a","command":"b"}}""")]
    [InlineData("claude/settings.json", "[]")]
    [InlineData("claude/settings.json", "null")]
    [InlineData("claude/.claude.json", """{"projects":{"a":1,"a":2}}""")]
    [InlineData("claude/.claude.json", null)]
    [InlineData("claude/settings.json", null)]
    [InlineData("project/.claude/settings.json", "{ broken")]
    public void SettingsThatCannotBeReadForSure_LeaveTheTerminalDark_AndNothingThrows(string file, string? content)
    {
        Saved(file, content ?? "{}");
        if (content is null) using (var large = File.OpenWrite(Path.Combine(_root, file))) large.SetLength(file.EndsWith("settings.json", StringComparison.Ordinal) ? AgentFiles.MostText + 1 : LightLaunch.MostState + 1);
        Assert.Null(LightLaunch.For(Agent("claude"), Path.Combine(_root, "project"), _ => null, out var reason));
        Assert.Equal("its settings could not be read", reason);
    }

    [Fact]
    public void AFileBeingWritten_IsReadOnceItIsDone()
    {
        Saved("claude/settings.json", """{"theme":"dark-ansi"}""");
        using var held = new FileStream(Path.Combine(_root, "claude", "settings.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        Assert.Equal("light-ansi", Light(Agent("claude"))!.Setting!.Value.Value);
    }

    [Theory]
    [InlineData("claude", "--settings mine.json", "its arguments give --settings")]
    [InlineData("claude", "--settings=mine.json", "its arguments give --settings")]
    [InlineData("agy", "--settings mine.json", "its arguments give --settings")]
    [InlineData("codex", "-c tui.theme=dracula", "its arguments set a theme")]
    [InlineData("codex", "-ctui.theme=dracula", "its arguments set a theme")]
    [InlineData("codex", "--config=tui.theme=\"dracula\"", "its arguments set a theme")]
    [InlineData("codex", "-c tui={theme=\"dracula\"}", "its arguments set a theme")]
    [InlineData("codex", "-c model=x -m y", null)]
    [InlineData("claude", "--model opus", null)]
    public void TheUsersOwnArgumentsWin(string tool, string arguments, string? reason)
    {
        var light = LightLaunch.For(Agent(tool, arguments.Split(' ')), null, _ => null, out var why);
        Assert.Equal(reason, why);
        Assert.Equal(reason is null, light is not null);
    }

    [Theory]
    [InlineData("grok", "GROK_THEME", "tokyonight", false)]
    [InlineData("grok", "GROK_THEME", "auto", false)]
    [InlineData("grok", "LC_GROK_THEME", "groknight", false)]
    [InlineData("grok", "GROK_THEME", "GrokDay", true)]
    [InlineData("grok", "GROK_THEME", "", true)]
    [InlineData("opencode", "OPENCODE_CLI_CONFIG_CONTENT", """{"theme":{"name":"tokyonight"}}""", false)]
    [InlineData("opencode", "OPENCODE_CLI_CONFIG_CONTENT", """{"theme":"tokyonight"}""", false)]
    [InlineData("opencode", "OPENCODE_CLI_CONFIG_CONTENT", "{ broken", false)]
    [InlineData("opencode", "OPENCODE_CLI_CONFIG_CONTENT", "[]", false)]
    [InlineData("opencode", "OPENCODE_CLI_CONFIG_CONTENT", """{"tabs":1,"tabs":2}""", false)]
    [InlineData("opencode", "OPENCODE_CLI_CONFIG_CONTENT", """{"tabs":{"mode":1,"mode":2}}""", false)]
    public void TheUsersOwnVariablesWin(string tool, string name, string value, bool goesLight) =>
        Assert.Equal(goesLight, Light(Agent(tool), null, (name, value)) is not null);

    [Fact]
    public void OpenCodesOwnSettingsInTheVariableAreKept_AndSicTermsReadAsItsOwn()
    {
        var merged = Light(Agent("opencode"), null, (LightLaunch.OpenCodeVariable, """{"tabs":{"mode":"off"}}"""))!.Variables[LightLaunch.OpenCodeVariable];
        Assert.Equal("""{"tabs":{"mode":"off"},"theme":{"name":"opencode","mode":"light"}}""", merged);
        // A SicTerm started from a light pane inherits what that pane was given.
        Assert.Equal(merged, Light(Agent("opencode"), null, (LightLaunch.OpenCodeVariable, merged))!.Variables[LightLaunch.OpenCodeVariable]);
    }

    [Fact]
    public void OpenCodeSettingsTooLargeForAVariable_LeaveItsTerminalDark()
    {
        static string Own(int length) => "{\"a\":\"" + new string('x', length - 8) + "\"}";
        Assert.NotNull(Light(Agent("opencode"), null, (LightLaunch.OpenCodeVariable, Own(LightLaunch.MostVariable - 100))));
        // One that takes no theme more, and one that is too large before it.
        foreach (var length in new[] { LightLaunch.MostVariable, LightLaunch.MostVariable + 1, 200_000 })
            Assert.Null(Light(Agent("opencode"), null, (LightLaunch.OpenCodeVariable, Own(length))));
    }

    private const string Private = "made-up-7f3d9a";
    private const string PrivateSettings = "{\"server\":{\"key\":\"" + Private + "\"}}";

    /// <summary>The user's own OpenCode settings go on in the environment and nowhere else: any program can read a command line.</summary>
    [Fact]
    public void WhatTheUserKeepsInOpenCodesSettings_IsInNoArgumentAndNoScript()
    {
        var light = Light(Agent("opencode"), null, (LightLaunch.OpenCodeVariable, PrivateSettings))!;
        foreach (var request in new[] { Build(Agent("opencode"), light), AgentLaunchBuilder.Build("pwsh", Agent("opencode"), _root, newSessionId: "ses_d5905504bfff7g716trXAlAtyV", firstPrompt: "Read the task.", follower: true, light: light, startWord: Path.Combine(_root, "word.json")) })
        {
            Assert.Contains(Private, request.Environment![LightLaunch.OpenCodeVariable]);
            Assert.DoesNotContain(Private, Script(request));
            Assert.DoesNotContain(LightLaunch.OpenCodeVariable, Script(request));
            Assert.All(request.Arguments, argument => Assert.DoesNotContain(Private, argument));
            Assert.DoesNotContain(Private, light + request.ToString());
        }
    }

    /// <summary>In a distribution they do not even leave it: SicTerm hears that they are there, and the terminal is dark.</summary>
    [Fact]
    public async Task WhatTheUserKeepsInOpenCodesSettingsThere_StaysThere()
    {
        await using var far = await FarHost.StartAsync(Ubuntu);
        far.Machine.Login[LightLaunch.OpenCodeVariable] = PrivateSettings;
        Assert.Equal((false, "the variable OPENCODE_CLI_CONFIG_CONTENT is set"), await HostLight.AskAsync(far, Far("opencode"), "/home/me/repo"));
        // The whole answer, as it goes over the bridge.
        async Task<string> Said(string tool) => Encoding.UTF8.GetString(BridgeProtocol.Serialize(await UsageRequests.AnswerAsync(new(UsageRequest.Light, HostHistory.Named(Far(tool)), Folder: "/home/me/repo"), far.Machine, new HostFiles(far.Root),
            (_, _, _, _, _) => throw new InvalidOperationException("Nothing is run for it."), CancellationToken.None)));
        far.Write("/home/me/.claude/settings.json", "{\"theme\":\"dark-ansi\",\"env\":{\"KEY\":\"" + Private + "\"}}");
        foreach (var tool in new[] { "claude", "agy", "grok", "opencode" })
            Assert.Subset(new HashSet<string> { "at", "light", "dark" }, JsonNode.Parse(await Said(tool))!.AsObject().Select(pair => pair.Key).ToHashSet());
        Assert.DoesNotContain(Private, await Said("opencode") + await Said("claude"));
        Assert.DoesNotContain("ansi", await Said("claude"));
    }

    [Theory]
    [InlineData("opencode")]
    [InlineData("grok")]
    public void ALightLaunchThere_BeginsItsLoginShellWithSicTermsOwnVariable_AndSetsNothingAfterTheProfile(string tool)
    {
        var plan = LinuxLaunchPlan.Create(Far(tool), Distribution, "/home/me/repo", newSessionId: tool == "grok" ? "11111111-2222-3333-4444-555555555555" : null);
        var (name, value) = LightLaunch.OwnVariables(tool)!.Single();
        Assert.False(UnixEnvironment.ForPane(WslLaunch.Descriptor(plan), Bridges.Socket).ContainsKey(name));
        Assert.Equal(value, UnixEnvironment.ForPane(WslLaunch.Descriptor(plan with { Light = true }), Bridges.Socket)[name]);
        // What the start script sets once the profile has run.
        Assert.False((plan with { Light = true }).Environment.ContainsKey(name));
    }

    /// <summary>A variable WSLENV hands on since the bridge began is not among those the host answers for, and is there at the launch.</summary>
    [Fact]
    public async Task OpenCodesSettingsThatTheHostDidNotSee_KeepTheTerminalDark_AndAreNeverReplaced()
    {
        await using var far = await FarHost.StartAsync(Ubuntu);
        var plan = LinuxLaunchPlan.Create(Far("opencode"), Distribution, "/home/me/repo");
        foreach (var inherited in new[] { LightLaunch.OpenCodeVariable, "DEBUG/u:" + LightLaunch.OpenCodeVariable + "/u", LightLaunch.OpenCodeVariable + "/up:DEBUG" })
        {
            Assert.Equal((false, "WSLENV names the variable OPENCODE_CLI_CONFIG_CONTENT"), await HostLight.AskAsync(far, Ubuntu, plan, inherited));
            Assert.False((await HostLight.AskAsync(far, Far("opencode"), null, inherited)).Light);
            Assert.True((await HostLight.AskAsync(far, Far("claude"), null, inherited)).Light);
        }
        // Not seen by either: light, and the launch finds the user's all the same.
        Assert.Equal((true, null), await HostLight.AskAsync(far, Ubuntu, plan, "DEBUG/u:" + LightLaunch.OpenCodeVariable + "_2/u"));
        var launch = WslLaunch.Descriptor(plan with { Light = true });
        string[] Started(string block)
        {
            var own = Encoding.UTF8.GetBytes(block);
            return [.. UnixEnvironment.Compose(own, [], UnixEnvironment.ForPane(launch, Bridges.Socket, own)).Select(Encoding.UTF8.GetString).Where(entry => entry.StartsWith(LightLaunch.OpenCodeVariable + "=", StringComparison.Ordinal))];
        }
        Assert.Equal([LightLaunch.OpenCodeVariable + "=" + PrivateSettings], Started("A=1\0" + LightLaunch.OpenCodeVariable + "=" + PrivateSettings + "\0B=2\0"));
        var light = LightLaunch.OpenCodeVariable + "=" + LightLaunch.OwnVariables("opencode")![LightLaunch.OpenCodeVariable];
        foreach (var without in new[] { "", "A=1\0B=2\0", LightLaunch.OpenCodeVariable + "=\0", LightLaunch.OpenCodeVariable + "_2=x\0" }) Assert.Equal([light], Started(without));
    }

    /// <summary>The host takes its time to answer, and somebody begins another conversation in the folder meanwhile: it is not the new pane's.</summary>
    [Fact]
    public async Task AConversationBegunWhileTheHostIsAskedAboutTheTheme_IsNotTheNewPanes()
    {
        const string Other = "11234567-89ab-4def-8123-456789abcdef", Own = "21234567-89ab-4def-8123-456789abcdef";
        await using var far = await FarHost.StartAsync(Ubuntu);
        var agy = Far("agy");
        var lines = "";
        void Begin(string id)
        {
            far.Write(agy.HistoryDirectory + "/brain/" + id + "/.system_generated/logs/transcript.jsonl", "");
            lines += JsonSerializer.Serialize(new { display = "Hello", timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), workspace = "/home/me/repo", conversationId = id }) + "\n";
            far.Write(agy.HistoryDirectory + "/history.jsonl", lines);
        }
        far.Machine.WhileStateIsLookedAt = () => { Begin(Other); Thread.Sleep(300); };
        var asked = DateTimeOffset.UtcNow;
        await HostLight.AskAsync(far, Ubuntu, LinuxLaunchPlan.Create(agy, Distribution, "/home/me/repo"));
        // The start's own callback, which comes after the answer.
        var launchedAt = DateTimeOffset.UtcNow;
        async Task<string[]> Found(DateTimeOffset since)
        {
            var (found, complete) = await new HostHistory(far).FindCreatedAsync(agy, "/home/me/repo", CreationClaim.SearchFrom("agy", since));
            Assert.True(complete);
            return [.. found.Select(conversation => conversation.SessionId)];
        }
        Assert.Equal([Other], await Found(asked.AddMilliseconds(-100)));
        Assert.Empty(await Found(launchedAt));
        // Windows keeps a folder's time a little less finely than the clock.
        await Task.Delay(100);
        Begin(Own);
        Assert.Equal([Own], await Found(launchedAt));
    }

    [Theory]
    [InlineData(@"\\wsl.localhost\SicTerm-Not-There\home\me\repo")]
    [InlineData(@"\\wsl$\SicTerm-Not-There\home\me\repo")]
    public void AProjectInADistribution_IsNotLookedAtForAnAgentHere_SoItsTerminalStaysDark(string project)
    {
        Saved("claude/settings.json", """{"theme":"light"}""");
        Assert.NotNull(Light(Agent("claude")));
        // Not looked at is not missing: a dark theme of the project's own could be there.
        Assert.Throws<IOException>(() => AgentFiles.WholeOrMissing(Path.Combine(project, ".claude", "settings.json"), AgentFiles.MostText));
        Assert.Null(AgentFiles.WholeOrMissing(Path.Combine(_root, "none.json"), AgentFiles.MostText));
        Assert.Null(LightLaunch.For(Agent("claude"), project, _ => null, out var reason));
        Assert.Equal("its settings could not be read", reason);
        // The others have no settings in the project that count.
        foreach (var tool in new[] { "codex", "grok", "opencode", "agy" }) Assert.NotNull(Light(Agent(tool), project));
    }

    [Fact]
    public void AnAgentThatCannotBeToldStaysDark()
    {
        Assert.Null(Light(new("other", "Other", "other", [], _root, Tool: "other")));
        Assert.NotNull(LightLaunch.InArguments(Agent("claude", "--settings", "mine.json")));
        Assert.Null(LightLaunch.InArguments(Agent("claude")));
    }

    // ---- in a distribution ----

    private static readonly HostTarget Ubuntu = HostTarget.Wsl("Ubuntu");
    private static readonly SavedWslHost Distribution = new("Ubuntu", 1000, "/home/me", "0.9.80", new string('a', 64), Enabled: true, RuntimeFolder: "/run/user/1000", Drives: "/mnt");

    private static AgentDefinition Far(string tool, params string[] arguments) =>
        new("w" + tool, tool, "/usr/bin/" + tool, arguments, LinuxAgentProbe.HistoryHome(tool, "/home/me", new Dictionary<string, string>()), true, Tool: tool, Host: Ubuntu);

    [Fact]
    public async Task AnAgentThere_GoesByItsSettingsAndVariablesThere()
    {
        await using var far = await FarHost.StartAsync(Ubuntu);
        async Task<(bool Light, string? Dark)> Ask(string tool, string? folder = "/home/me/repo") => await HostLight.AskAsync(far, Far(tool), folder);
        foreach (var tool in new[] { "claude", "codex", "grok", "opencode", "agy" }) Assert.Equal((true, null), await Ask(tool));
        far.Write("/home/me/repo/.claude/settings.local.json", """{"theme":"custom:night"}""");
        far.Write("/home/me/.claude/themes/night.json", """{"base":"dark"}""");
        Assert.Equal((false, "its custom theme has a dark base"), await Ask("claude"));
        // One project's theme is not said of the agent.
        Assert.Equal((true, null), await Ask("claude", folder: null));
        far.Write("/home/me/repo/.claude/settings.local.json", """{"theme":1,"theme":2}""");
        Assert.Equal((false, "its settings could not be read"), await Ask("claude"));
        far.Machine.Login["GROK_THEME"] = "tokyonight";
        Assert.Equal((false, "the variable GROK_THEME sets a theme"), await Ask("grok"));
        // What a light pane of SicTerm's was given, inherited.
        far.Machine.Login[LightLaunch.OpenCodeVariable] = LightLaunch.OwnVariables("opencode")![LightLaunch.OpenCodeVariable];
        Assert.Equal((true, null), await Ask("opencode"));
    }

    [Fact]
    public async Task WhereNoSettingsCanBeWritten_OnlyTheAgentsToldByThemStayDark()
    {
        await using var far = await FarHost.StartAsync(Ubuntu);
        far.Machine.StateRefused = "Read-only file system";
        foreach (var tool in new[] { "claude", "agy" }) Assert.Equal((false, "its settings could not be written"), await HostLight.AskAsync(far, Far(tool), "/home/me"));
        foreach (var tool in new[] { "codex", "grok", "opencode" }) Assert.Equal((true, null), await HostLight.AskAsync(far, Far(tool), "/home/me"));
        // The look itself: a file written and taken away again.
        var side = new FakeSide(Path.Combine(_root, "user"));
        Assert.Null(HostWork.StateProblem(side, "limits"));
        Assert.Empty(Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories));
        side.Refuses = "It is another user's.";
        Assert.NotNull(HostWork.StateProblem(side, "limits"));
    }

    /// <summary>Of a sub-agent, the options it is started with decide, on both hosts: a theme among the agent's own is not one a Codex sub-agent keeps, and one in its profile is.</summary>
    [Fact]
    public async Task TheLaunchAsItWillBeDecides_NotTheAgentAsItIsInSettings()
    {
        string[] theme = ["-c", "tui.theme=dracula"], limits = ["-s", "read-only", "-a", "on-request"];
        LightLaunch? Here(string[] own, string[]? profile) => LightLaunch.For(Agent("codex", own), null, _ => null, out _, profile: profile);
        Assert.Null(Here(theme, null));
        Assert.NotNull(Here(theme, limits));
        Assert.Null(Here([], [.. limits, .. theme]));
        await using var far = await FarHost.StartAsync(Ubuntu);
        async Task<bool> There(string[] own, string[]? profile) => (await HostLight.AskAsync(far, Ubuntu, LinuxLaunchPlan.Create(Far("codex", own), Distribution, "/home/me", extraArguments: profile, follower: profile is not null))).Light;
        Assert.False(await There(theme, null));
        Assert.True(await There(theme, limits));
        Assert.False(await There([], [.. limits, .. theme]));
        // The history home the pane has, not the one Settings has now.
        far.Write("/home/me/other/settings.json", """{"theme":"custom:none"}""");
        var plan = LinuxLaunchPlan.Create(Far("claude"), Distribution, "/home/me");
        Assert.True((await HostLight.AskAsync(far, Ubuntu, plan)).Light);
        Assert.False((await HostLight.AskAsync(far, Ubuntu, plan with { HistoryDirectory = "/home/me/other" })).Light);
    }

    [Fact]
    public async Task OneThatCannotBeAsked_StaysDark_AndCodexNeedsNoAsking()
    {
        await using var far = await FarHost.StartAsync(Ubuntu);
        far.Machine.LoginFails = true;
        foreach (var tool in new[] { "grok", "opencode" }) Assert.Equal((false, "its settings could not be read"), await HostLight.AskAsync(far, Far(tool), "/home/me"));
        Assert.True((await HostLight.AskAsync(far, Far("claude"), "/home/me")).Light);
        far.Live = false;
        Assert.Equal((false, "its settings could not be read"), await HostLight.AskAsync(far, Far("claude"), "/home/me"));
        Assert.True((await HostLight.AskAsync(far, Far("codex"), "/home/me")).Light);
        // The user's own options are known here.
        Assert.Equal((false, "its arguments set a theme"), await HostLight.AskAsync(far, Far("codex", "-c", "tui.theme=dracula"), "/home/me"));
        Assert.Equal((false, "its arguments give --settings"), await HostLight.AskAsync(far, Far("agy", "--settings", "x.json"), "/home/me"));
    }

    [Fact]
    public async Task ALoginShellThatTakesLong_LeavesTheTerminalDarkInAFewSeconds()
    {
        await using var far = await FarHost.StartAsync(Ubuntu);
        far.Machine.LoginTakes = TimeSpan.FromMinutes(1);
        Assert.InRange(HostLight.Limit, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5));
        var asked = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal((false, "its settings could not be read"), await HostLight.AskAsync(far, Far("grok"), "/home/me"));
        Assert.True(asked.Elapsed < TimeSpan.FromSeconds(20), asked.Elapsed.ToString());
    }

    [Theory]
    [InlineData("claude", "theme")]
    [InlineData("agy", "colorScheme")]
    [InlineData("codex", null)]
    [InlineData("grok", null)]
    [InlineData("opencode", null)]
    public void WhatIsStartedThere_HasTheThemeInOneSettingsDocument_AndIsOtherwiseTheSame(string tool, string? key)
    {
        LinuxLaunchPlan Plan(bool usage) => LinuxLaunchPlan.Create(Far(tool), Distribution, "/home/me", newSessionId: tool == "grok" ? "11111111-2222-3333-4444-555555555555" : null, statusLinePane: usage ? "p1" : null);
        var side = new FakeSide(Path.Combine(_root, "user"));
        IReadOnlyList<string> Started(LinuxLaunchPlan plan) => LinuxRun.Arguments(plan, side, "/sic").Arguments!;
        JsonObject Passed(LinuxLaunchPlan plan)
        {
            var words = Started(plan);
            Assert.Single(words, "--settings");
            Assert.Equal(plan.Arguments, words.Skip(2));
            return JsonNode.Parse(File.ReadAllText(side.File(words[1])))!.AsObject();
        }
        Assert.Null((Plan(false) with { Light = true }).Problem());
        Assert.Equal(Plan(false).Arguments, Started(Plan(false)));
        if (key is null) { Assert.Equal(Plan(true).Arguments, Started(Plan(true) with { Light = true })); return; }
        Assert.Equal("{\"" + key + "\":\"light\"}", Passed(Plan(false) with { Light = true }).ToJsonString());
        var (dark, light) = (Passed(Plan(true)), Passed(Plan(true) with { Light = true }));
        Assert.Equal("light", (string?)light[key]);
        light.Remove(key);
        Assert.Equal(dark.ToJsonString(), light.ToJsonString());
    }

    [Fact]
    public void ASubAgentThere_IsStartedWithItsHooksStatusLineAndThemeInOneDocument_OrNotAtAll()
    {
        var briefs = "/home/me/.local/state/sicterm/briefs/" + new string('b', 32) + "/in";
        var plan = LinuxLaunchPlan.Create(Far("claude"), Distribution, "/home/me", newSessionId: "11111111-2222-3333-4444-555555555555", statusLinePane: "p1", briefs: briefs, follower: true) with { Light = true };
        var side = new FakeSide(Path.Combine(_root, "user"));
        var words = LinuxRun.Arguments(plan, side, "/sic").Arguments!;
        Assert.Single(words, "--settings");
        var settings = JsonNode.Parse(File.ReadAllText(side.File(words[words.ToList().IndexOf("--settings") + 1])))!.AsObject();
        Assert.Equal(["hooks", "statusLine", "theme"], settings.Select(pair => pair.Key).Order(StringComparer.Ordinal));
        Assert.Equal("light", (string?)settings["theme"]);
        side.Refuses = "It is another user's.";
        var (none, problem) = LinuxRun.Arguments(plan, side, "/sic");
        Assert.Null(none);
        Assert.StartsWith("The settings that report the end of the sub-agent's turns could not be written.", problem);
        // A session of the user's own starts all the same.
        Assert.Equal(plan.Arguments, LinuxRun.Arguments(plan with { Briefs = null }, side, "/sic").Arguments);
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("grok")]
    [InlineData("opencode")]
    [InlineData("agy")]
    public void ALightLaunchIsTheDarkOnePlusWhatTellsTheAgent(string tool)
    {
        var agent = Agent(tool);
        var light = Light(agent)!;
        var (dark, lit) = (Build(agent, null), Build(agent, light));
        Assert.False(dark.Light);
        Assert.True(lit.Light);
        // The variables are in the environment alone, so a PowerShell profile that sets one has the last word.
        Assert.Equal(dark.Arguments, lit.Arguments);
        Assert.Equal(light.Variables.Count, lit.Environment!.Count - dark.Environment!.Count);
        foreach (var (name, value) in dark.Environment) Assert.Equal(value, lit.Environment[name]);
        foreach (var (name, value) in light.Variables) { Assert.Equal(value, lit.Environment[name]); Assert.DoesNotContain(name, Script(dark)); }
    }

    [Fact]
    public void ARequestsPaletteIsItsOwn_AndDarkWithoutAsking()
    {
        var request = new TerminalLaunchRequest("pwsh", [], _root);
        Assert.Same(ThemeCatalog.Terminal, request.Palette);
        Assert.Same(ThemeCatalog.LightTerminal, (request with { Light = true }).Palette);
        Assert.Equal(("011726", "E3EBF0"), (ThemeCatalog.Terminal.Background, ThemeCatalog.Terminal.Foreground));
    }

    [Theory]
    [InlineData(false, "011726")]
    [InlineData(true, "FFFFFF")]
    public void AProgramIsToldThePalettesOwnBackground(bool light, string background)
    {
        var answers = new List<string>();
        var watch = new OutputWatch(new TerminalLaunchRequest("pwsh", [], _root, Light: light).Palette) { Answer = answers.Add };
        watch.Add("\u001b]11;?\u001b\\"u8);
        var parts = background.ToLowerInvariant().Chunk(2).Select(part => new string(part) + new string(part));
        Assert.Equal(["\u001b]11;rgb:" + string.Join('/', parts) + "\u001b\\"], answers);
    }

    [Fact]
    public void EveryLightColorReadsAsTextOnTheBackground_AndTheTextOnTheSelection()
    {
        var palette = ThemeCatalog.LightTerminal;
        var (_, _, _, _, black, red, green, yellow, blue, magenta, cyan, white, brightBlack, brightRed, brightGreen, brightYellow, brightBlue, brightMagenta, brightCyan, brightWhite) = palette;
        foreach (var color in new[] { palette.Foreground, palette.Cursor, ThemeCatalog.LightTerminalAccent, black, red, green, yellow, blue, magenta, cyan, white, brightBlack, brightRed, brightGreen, brightYellow, brightBlue, brightMagenta, brightCyan, brightWhite })
            Assert.True(LimitColors.Contrast(color, palette.Background) >= 4.5, color);
        Assert.True(LimitColors.Contrast(palette.Foreground, palette.Selection) >= 4.5);
    }

    [Theory]
    [InlineData("4ADE80")]
    [InlineData("FFFFFF")]
    [InlineData("FDE047")]
    [InlineData("0F6CBD")]
    public void TheBorderShowsOnALightTerminal(string color)
    {
        foreach (var needs in new[] { ContrastNeeds.Usual, ContrastNeeds.High })
            Assert.True(LimitColors.Contrast(PaneBorder.OnLight(color, needs), ThemeCatalog.LightTerminal.Background) >= needs.Mark, color);
    }

    [Fact]
    public void TheLineUnderAHeaderIsBlendedOnlyWhereLightMeetsDark()
    {
        var (dark, light) = (ThemeCatalog.Terminal.Background, ThemeCatalog.LightTerminal.Background);
        Assert.NotEqual("ABCDEF", PanelColors.HeaderSeam("F5F5F5", dark, "ABCDEF"));
        Assert.Equal("ABCDEF", PanelColors.HeaderSeam("202020", dark, "ABCDEF"));
        Assert.Equal("ABCDEF", PanelColors.HeaderSeam("F5F5F5", light, "ABCDEF"));
        Assert.NotEqual("ABCDEF", PanelColors.HeaderSeam("202020", light, "ABCDEF"));
    }

    [Theory]
    [InlineData("{}", "dark")]
    [InlineData("""{"TerminalBackground":"light"}""", "light")]
    [InlineData("""{"TerminalBackground":" Light "}""", "light")]
    [InlineData("""{"TerminalBackground":"sepia"}""", "dark")]
    [InlineData("""{"TerminalBackground":null}""", "dark")]
    public void SettingsFromBeforeAndUnknownWordsAreDark(string saved, string background) =>
        Assert.Equal(background, TerminalBackground.Normalize(JsonSerializer.Deserialize<AppPreferences>(saved)!.TerminalBackground));
}
