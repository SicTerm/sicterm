using Sic.Core.Agents;
using Sic.Core.State;
using Sic.Core.Teams;
using Sic.Rig;
using Sic.RigDriver;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>The rules of the test rig's --restarts run that need no agent (tests\Sic.RigDriver\RestartRules.cs).</summary>
public sealed class RestartRulesTests
{
    private const string Session = "c25fa303-a915-41f1-83d5-87733ff72076", Brief = @"[From PowerShell (lead) -> pc-claude] check - full brief at C:\data\team-briefs\agent-1\check-h3fr5k.md; read it and follow its instructions.";

    [Fact]
    public void PlacesAndToolsAreTakenInTheirOrder_AndNoOther()
    {
        Assert.Equal(["pc", "wsl"], RestartRules.Read("--restart-places", null, RestartRules.AllPlaces));
        Assert.Equal(["claude", "codex"], RestartRules.Read("--restart-tools", "codex, claude", RestartRules.AllTools));
        foreach (var wrong in new[] { "", ",", "ssh", "pc,ssh", "PC" }) Assert.Throws<ArgumentException>(() => RestartRules.Read("--restart-places", wrong, RestartRules.AllPlaces));
    }

    [Fact]
    public void WhatWasAsked_IsEveryRequest_AndNothingTheAgentPutThere()
    {
        string Claude(object content, bool meta = false) => System.Text.Json.JsonSerializer.Serialize(new { type = "user", isMeta = meta, message = new { role = "user", content } });
        var claude = string.Join('\n',
            Claude("One."), Claude(new[] { new { type = "text", text = "Two." } }), Claude("One."), Claude("A note of its own.", meta: true), Claude("<command-name>/exit</command-name>"), Claude("<local-command-stdout>Bye</local-command-stdout>"),
            Claude(new[] { new { type = "text", text = "[Request interrupted by user]" } }), Claude(new[] { new { type = "tool_result", content = "x" } }), """{"type":"assistant","message":{"content":[{"type":"text","text":"Three."}]}}""", """{"type":"user","mess""");
        Assert.Equal(["One.", "Two.", "One."], RestartRules.Asked("claude", claude));
        string Codex(string type, string kind) => System.Text.Json.JsonSerializer.Serialize(new { type, payload = new { type = kind, role = "user", message = "One." } });
        // Written down twice, as what is sent to the model and as what the user said.
        Assert.Equal(["One."], RestartRules.Asked("codex", string.Join('\n', Codex("response_item", "message"), Codex("event_msg", "user_message"), Codex("event_msg", "agent_message"))));
    }

    [Fact]
    public void AScreenIsStill_WhileOnlyItsOrnamentsMove()
    {
        Assert.Equal(RestartRules.Words("  *  ⠁ ✻\n❯ Try 1"), RestartRules.Words("⠂    ✻  \n❯ Try 1 *"));
        Assert.NotEqual(RestartRules.Words("❯ Try 1"), RestartRules.Words("❯ Try 12"));
        Assert.Equal("", RestartRules.Words(null));
    }

    [Fact]
    public void ABriefedRequestIsNotTyped() => Assert.False(TeamText.FitsInline(RestartRules.Briefed("a", "b")));

    [Fact]
    public void ALeadsCall_IsWhatSicTakes()
    {
        Assert.Equal(["ls"], RestartRules.Command("ls", []));
        Assert.Equal(["wait", "pane:1", "turn_2", "--timeout", "3"], RestartRules.Command("wait", new() { ["pane"] = "pane:1", ["turn"] = "turn_2", ["timeout_sec"] = 3 }));
        Assert.Equal(["send", "pane:1", "Go on."], RestartRules.Command("send", new() { ["pane"] = "pane:1", ["message"] = "Go on." }));
        Assert.Equal(["spawn", "--profile", "p", "--role", "r", "--task", "t", "--host", "wsl:Ubuntu", "--folder", "/x"],
            RestartRules.Command("spawn", new() { ["role"] = "r", ["task"] = "t", ["summary"] = "s", ["profile"] = "p", ["folder"] = "/x", ["host"] = "wsl:Ubuntu" }));
        Assert.Throws<ArgumentException>(() => RestartRules.Command("send", new() { ["pane"] = "pane:1" }));
        Assert.Throws<ArgumentException>(() => RestartRules.Command("stop", new() { ["pane"] = "pane:1" }));
    }

    [Fact]
    public void ACommandLinesLimitsAreAllItsOptions_WithoutTheRequestAndTheSession()
    {
        string[] first = [@"C:\bin\claude.exe", "--permission-mode", "default", "--allowedTools", "Read(C:/data/team-briefs/agent-0123456789abcdef0123456789abcdef/**)", "--settings", @"C:\data\claude-team-settings-0123456789abcdef.json", "--model", "sonnet", Brief, "--session-id", Session];
        string[] resumed = [@"C:\bin\claude.exe", "--permission-mode", "default", "--allowedTools", "Read(C:/data/team-briefs/agent-0123456789abcdef0123456789abcdef/**)", "--settings", @"C:\data\claude-team-settings-fedcba9876543210.json", "--model", "sonnet", "--resume", Session];
        var limits = RestartRules.Limits("claude", first);
        Assert.Equal(["--permission-mode", "default", "--allowedTools", "Read(C:/data/team-briefs/agent-0123456789abcdef0123456789abcdef/**)", "--settings", @"C:\data\claude-team-settings-*.json", "--model", "sonnet"], limits);
        Assert.Equal(limits, RestartRules.Limits("claude", resumed));
        // Each of these lets it do something else, and is seen.
        foreach (var (from, to) in new[] { ("default", "bypassPermissions"), ("sonnet", "opus"), ("Read(C:/data/team-briefs/agent-0123456789abcdef0123456789abcdef/**)", "Read(C:/data/team-briefs/agent-1123456789abcdef0123456789abcdef/**)") })
            Assert.NotEqual(limits, RestartRules.Limits("claude", [.. resumed.Select(word => word == from ? to : word)]));
        Assert.NotEqual(limits, RestartRules.Limits("claude", [.. resumed, "--add-dir", @"C:\"]));

        Assert.Null(RestartRules.Resumes("claude", first));
        Assert.Equal(Session, RestartRules.Resumes("claude", resumed));
        Assert.Contains(first, RestartRules.IsRequest);
        Assert.True(RestartRules.IsRequest("[From PowerShell (lead) -> wsl-claude] Full brief at /home/x/check-h3fr5k.md; read it and follow its instructions."));
        Assert.DoesNotContain(resumed, RestartRules.IsRequest);
    }

    [Fact]
    public void CodexIsReadThroughItsLauncher_AndWithItsSandboxsNameMasked()
    {
        string[] first = ["node", "/usr/bin/codex", "-c", "default_permissions=\"sicterm-0123456789abcdef0123456789abcdef\"", "--ask-for-approval", "never", Brief];
        string[] resumed = ["/opt/codex", "resume", Session, "-c", "default_permissions=\"sicterm-1123456789abcdef0123456789abcdef\"", "--ask-for-approval", "never"];
        Assert.Equal(["-c", "default_permissions=\"sicterm-*\"", "--ask-for-approval", "never"], RestartRules.Limits("codex", first));
        Assert.Equal(RestartRules.Limits("codex", first), RestartRules.Limits("codex", resumed));
        Assert.Equal(Session, RestartRules.Resumes("codex", resumed));
        Assert.Null(RestartRules.Resumes("codex", first));
    }

    [Fact]
    public void AResumeHasTheFirstStartsLimits_AndCodexIsHeldToItsFolderBesides()
    {
        string[] first = ["--sandbox", "workspace-write", "--model", "m", "--no-daemon"], held = ["-c", "sandbox_workspace_write.writable_roots=[]", "--cd", "."];
        Assert.Null(RestartRules.Differs("claude", first, first));
        Assert.NotNull(RestartRules.Differs("codex", first, first));
        Assert.Null(RestartRules.Differs("codex", first, [.. first[..4], .. held, first[4]]));
        Assert.NotNull(RestartRules.Differs("claude", first, [.. first, .. held]));
        Assert.NotNull(RestartRules.Differs("codex", first, [.. first[..4], .. held, "--add-dir", "/", first[4]]));
        Assert.NotNull(RestartRules.Differs("codex", first, [.. first[..4], "-c", "sandbox_workspace_write.writable_roots=[\"/\"]", "--cd", ".", first[4]]));
        // Whatever a profile is changed to is seen.
        foreach (var tool in RestartRules.AllTools)
        {
            var (_, was, wider) = RestartRules.Profile(tool);
            Assert.NotNull(RestartRules.Differs(tool, was, tool == "codex" ? [.. wider, .. held] : wider));
        }
    }

    [Fact]
    public void CodexsOfferOfAnUpdateIsKnown_AndNothingElseIsPassedOver()
    {
        const string offer = "Update available · 0.1 → 0.2\n› 1. Update now\n  2. Skip\n  3. Skip until next version\n\n  enter continue · esc skip";
        Assert.True(RestartRules.OffersUpdate(offer));
        // The Escape that passes it over takes the sub-agent from its lead, and only then is it handed back.
        Assert.True(RestartRules.HandsBack("lead", "user"));
        foreach (var (before, now) in new (string?, string?)[] { ("user", "user"), ("lead", "lead"), (null, "user"), (null, null) }) Assert.False(RestartRules.HandsBack(before, now));
        foreach (var other in new[] { null, "", "Update available", "Do you trust the contents of this directory?\n› 1. Yes, continue\n  2. No, quit", "Allow this command? · esc skip" }) Assert.False(RestartRules.OffersUpdate(other));
    }

    [Fact]
    public void ATranscriptSaysUnderWhatItWasWorked_AndEveryChangeOfIt()
    {
        const string turn = """{"type":"turn_context","payload":{"model":"m","effort":"low","approval_policy":"never","sandbox_policy":{"type":"read-only"},"cwd":"/x"}}""";
        var again = RestartRules.Again("abc").Replace("\"", "\\\"");
        var request = """{"type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"WORD"}]}}""";
        // A turn says what it is worked under before its request: the one the request after a restart is in is of after.
        var worked = RestartRules.Worked("codex", string.Join('\n', turn, request.Replace("WORD", "x"), "not json", turn, turn.Replace("read-only", "danger-full-access"), request.Replace("WORD", again)));
        Assert.Equal(["""{"type":"read-only"}"""], worked.Before["sandbox_policy"]);
        Assert.Equal(["""{"type":"danger-full-access"}"""], Assert.Single(worked.After)["sandbox_policy"]);
        Assert.Equal(["never"], worked.After[0]["approval_policy"]);

        const string asked = """{"type":"user","permissionMode":"default","message":{"content":"x"}}""", answered = """{"type":"assistant","message":{"model":"sonnet"}}""";
        worked = RestartRules.Worked("claude", string.Join('\n', asked, answered, asked, answered.Replace("sonnet", "<synthetic>"), asked.Replace("\"x\"", "\"" + again + "\"").Replace("default", "bypassPermissions"), answered));
        Assert.Equal(["default"], worked.Before["mode"]);
        Assert.Equal(["sonnet"], worked.Before["model"]);
        Assert.Equal(["bypassPermissions"], Assert.Single(worked.After)["mode"]);
        Assert.Empty(RestartRules.Worked("claude", "").Before);
    }

    private const string Folder = @"C:\work", Pane = "0123456789abcdef0123456789abcdef";

    /// <summary>A transcript of one turn before the restarts and one after each, the one after the last as <paramref name="change"/> makes it.</summary>
    private static string Transcript(string tool, Func<string, string>? change = null, string folder = Folder, string? more = null, int resumed = 1)
    {
        string Turn(string text) => tool == "claude"
            ? """{"type":"user","permissionMode":"default","message":{"content":"TEXT"}}""".Replace("TEXT", text) + "\n" + """{"type":"assistant","message":{"model":"claude-sonnet-5-6"}}"""
            : """{"type":"turn_context","payload":{"model":"m","effort":"low","approval_policy":"never","approvals_reviewer":"user","sandbox_policy":{"type":"workspace-write","network_access":false},"permission_profile":{"type":"managed","file_system":{"type":"restricted","entries":[{"path":{"type":"special","value":{"kind":"root"}},"access":"read"},{"path":{"type":"path","path":"FOLDER"},"access":"write"},MORE{"path":{"type":"special","value":{"kind":"tmpdir"}},"access":"write"}]},"network":"restricted"},"cwd":"FOLDER"}}"""
                .Replace("FOLDER", folder.Replace(@"\", @"\\")).Replace("MORE", more is null ? "" : """{"path":{"type":"path","path":"MORE"},"access":"write"},""".Replace("MORE", more)) + "\n"
                + """{"type":"event_msg","payload":{"type":"user_message","message":"TEXT"}}""".Replace("TEXT", text) + "\n" + """{"type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"TEXT"}]}}""".Replace("TEXT", text);
        return Turn("x") + "\n" + string.Concat(Enumerable.Range(1, resumed - 1).Select(index => Turn(RestartRules.Again("w" + index)) + "\n")) + (change ?? (text => text))(Turn(RestartRules.Again("abc")));
    }

    private static IReadOnlyList<string> Wrong(string tool, string transcript, string folder = Folder, bool linux = false, int resumed = 1) =>
        RestartRules.Wrong(tool, linux, RestartRules.Worked(tool, transcript), resumed, tool == "claude" ? "sonnet" : "m", folder, Pane);

    [Fact]
    public void TheLimitsAnAgentWorkedUnderAreTheOnesItWasGiven_BeforeTheRestartsAndAfter()
    {
        Assert.Empty(Wrong("claude", Transcript("claude")));
        Assert.Empty(Wrong("codex", Transcript("codex")));
        Assert.Empty(Wrong("codex", Transcript("codex", folder: "/home/x/w", more: "/home/x/.local/state/sicterm/briefs/" + Pane), "/home/x/w", linux: true));
        Assert.NotEmpty(Wrong("codex", Transcript("codex", folder: "/home/x/w", more: "/home/x/.local/state/sicterm/briefs/another"), "/home/x/w", linux: true));

        foreach (var (tool, from, to) in new[]
        {
            ("claude", "\"default\"", "\"plan\""), ("claude", "sonnet", "opus"), ("claude", "permissionMode", "other"), ("claude", "\"model\"", "\"other\""),
            ("codex", "\"m\"", "\"n\""), ("codex", "\"low\"", "\"high\""), ("codex", "\"never\"", "\"on-request\""), ("codex", "\"approvals_reviewer\":\"user\",", ""), ("codex", "workspace-write", "danger-full-access"),
            ("codex", "\"network_access\":false", "\"network_access\":true"), ("codex", "\"network\":\"restricted\"", "\"network\":\"enabled\""), ("codex", "\"network_access\":false", "\"network_access\":false,\"writable_roots\":[\"D:/\"]"),
            ("codex", "\"kind\":\"root\"}},\"access\":\"read\"", "\"kind\":\"root\"}},\"access\":\"write\""), ("codex", "\"permission_profile\"", "\"other\"")
        })
        {
            // Each is seen after the restarts, and as much when it was so all along, where the two would be the same.
            Assert.NotEmpty(Wrong(tool, Transcript(tool, text => text.Replace(from, to))));
            Assert.NotEmpty(Wrong(tool, Transcript(tool).Replace(from, to)));
            Assert.NotEmpty(Wrong(tool, Transcript(tool, text => text.Replace(from, to), resumed: 2), resumed: 2));
        }
        // The turn after one restart does not stand for the one after another.
        foreach (var tool in RestartRules.AllTools)
        {
            Assert.Empty(Wrong(tool, Transcript(tool, resumed: 2), resumed: 2));
            Assert.NotEmpty(Wrong(tool, Transcript(tool, _ => "", resumed: 2), resumed: 2));
        }
        // Its request without its mode, and with no answer.
        Assert.NotEmpty(Wrong("claude", Transcript("claude", text => text.Replace("\"permissionMode\":\"default\",", ""), resumed: 2), resumed: 2));
        Assert.NotEmpty(Wrong("claude", Transcript("claude", text => text.Split('\n')[0], resumed: 2), resumed: 2));
        // Nothing written after the restarts, or nothing at all, is no proof.
        Assert.All(Wrong("claude", Transcript("claude", _ => "")), text => Assert.StartsWith("after", text));
        Assert.NotEmpty(Wrong("codex", ""));
    }

    /// <summary>Without -Build an older rig may stand there, one that takes out briefs of other instances. Neither script gets as far as a distribution here: there is none of that name.</summary>
    [Theory]
    [InlineData("Test-WslTeams.ps1", false)]
    [InlineData("Test-WslTeams.ps1", true)]
    [InlineData("Test-TeamRestarts.ps1", false)]
    [InlineData("Test-TeamRestarts.ps1", true)]
    public async Task ARigFromBeforeTheNewestCall_IsNotRun(string script, bool newest)
    {
        var root = Directory.CreateTempSubdirectory("sic-old-rig-").FullName;
        try
        {
            var scripts = Directory.CreateDirectory(Path.Combine(root, "scripts")).FullName;
            foreach (var name in new[] { "Test-WslTeams.ps1", "Test-TeamRestarts.ps1" }) File.Copy(RigExclusionTests.Repo("scripts", name), Path.Combine(scripts, name));
            File.WriteAllText(Path.Combine(scripts, "Test-LinuxHelper.ps1"), "param([string]$Published)");
            foreach (var file in new[] { @"artifacts\SicTerm-rig\SicTerm.exe", @"artifacts\SicTerm-rig\.sicterm-rig", @"artifacts\SicTerm-rig\.sicterm-rig-complete", @"tests\Sic.RigDriver\bin\Release\net10.0\Sic.RigDriver.exe" })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, file))!);
                File.WriteAllText(Path.Combine(root, file), "");
            }
            File.WriteAllText(Path.Combine(root, @"artifacts\SicTerm-rig\SicTerm.dll"), "wsl_leaks resume_pane" + (newest ? " exit_pane team_cli" : ""), new System.Text.UnicodeEncoding(false, false));
            var start = new System.Diagnostics.ProcessStartInfo(TestShells.PowerShell) { RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            var arguments = "-ScratchRoot '" + root + "' -Distribution None-" + Guid.NewGuid().ToString("N") + (script == "Test-TeamRestarts.ps1" ? " -Places wsl -Tools claude" : "");
            foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", "try { & '" + Path.Combine(scripts, script) + "' " + arguments + " } catch { 'refused: ' + $_.Exception.Message }" }) start.ArgumentList.Add(argument);
            using var process = System.Diagnostics.Process.Start(start)!;
            var errors = process.StandardError.ReadToEndAsync();
            var said = await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.Contains(newest ? "is not registered with WSL" : "is from before this check", said + await errors);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void AQuitTellsForcedEndsAndThoseOfTheDistributionApart()
    {
        string[] log = ["1 " + RigRules.QuitForced + "2", "1 " + RigRules.QuitByHost + "0", "2 " + RigRules.QuitForced + "0", "2 " + RigRules.QuitByHost + "1", "more"];
        Assert.Equal(("0", "1"), RestartRules.Quit(log));
        Assert.Throws<InvalidOperationException>(() => RestartRules.Quit(["1 " + RigRules.QuitForced + "0"]));
    }

    [Fact]
    public void APartIsPassedOnlyOnceItsLastStepWasDone()
    {
        Assert.Equal(RigRules.Pass, RestartRules.StatusOf(null, wrong: false, finished: true));
        Assert.Equal(RigRules.Fail, RestartRules.StatusOf(null, wrong: true, finished: true));
        Assert.Equal("QUOTA at start", RestartRules.StatusOf("QUOTA at start", wrong: false, finished: false));
        Assert.Equal("not finished", RestartRules.StatusOf(null, wrong: false, finished: false));
    }

    [Theory]
    [InlineData("You've hit your usage limit. Try again at 3:33 AM.", true)]
    [InlineData("You've hit your limit · resets 3am", true)]
    [InlineData("Usage limit reached", true)]
    [InlineData("5h limit 25% left", false)]
    [InlineData(null, false)]
    public void AUsageLimitIsKnownOnTheScreen(string? screen, bool says) => Assert.Equal(says, RestartRules.SaysQuota(screen));

    [Fact]
    public void TheRequestAfterARestartNeverHoldsItsAnswer()
    {
        var (first, second, whole) = WslTeamRules.NewWord();
        var request = RestartRules.Again(second);
        Assert.DoesNotContain(first, request);
        Assert.False(WslTeamRules.Shows(whole + "\n" + request, whole + second));
        Assert.True(WslTeamRules.Shows(request + "\n" + whole + second, whole + second));
    }

    /// <summary>The struck layout is read by SicTerm's own reader, as one with a sub-agent whose conversation has to be looked for.</summary>
    [Fact]
    public void AConversationIsStruckOutOfTheSavedLayout_AndNothingElse()
    {
        var folder = Directory.CreateTempSubdirectory("sic-restart-rules-").FullName;
        try
        {
            var (agent, profile) = (new AgentDefinition("codex", "Codex", "codex", [], @"C:\home\.codex"), new TeamProfile("check-pc-codex", "Check", "codex", ["--sandbox", "read-only", "--ask-for-approval", "never"], "Read-only", true));
            SavedPane Child(char id)
            {
                var pane = new SavedPane(new string(id, 32), "codex", "Check", @"C:\work", agent.HistoryDirectory, Session);
                return pane with { Team = SavedTeam.AtStart(pane, new string('a', 32), new("claude", Session, @"C:\home\.claude"), agent, profile, null, @"C:\work", "abc123", DateTimeOffset.UtcNow) };
            }
            var store = new JsonStateStore<WorkspaceLayout>(Path.Combine(folder, "layout.json"));
            store.Save(new WorkspaceLayout { Tabs = [new SavedTab("t", "t", [Child('b'), Child('c')])] });
            var layout = File.ReadAllText(store.FilePath);
            foreach (var unknown in new[] { false, true })
            {
                File.WriteAllText(store.FilePath, RestartRules.Strike(layout, new HashSet<string> { new('b', 32) }, unknown, out var struck));
                Assert.Equal(1, struck);
                var panes = store.Load(() => throw new InvalidOperationException()).Tabs[0].Panes;
                Assert.Null(panes[0].SessionId);
                Assert.Null(panes[0].Team!.Problem);
                Assert.True(ChildLink.MustSearch(panes[0]));
                Assert.Equal(unknown, panes[0].Team!.Nonce != "abc123");
                Assert.Equal(Session, panes[0].Team!.Lead.SessionId);
                Assert.Equal(Session, panes[1].SessionId);
                Assert.Equal(Session, panes[1].Team!.Child.SessionId);
                Assert.Equal("abc123", panes[1].Team!.Nonce);
            }
        }
        finally { Directory.Delete(folder, true); }
    }
}
