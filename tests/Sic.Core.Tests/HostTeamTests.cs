using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Sic.Core.Agents;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.Limits;
using Sic.Core.Sessions;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>A folder of this PC's as a private one of a host's.</summary>
internal sealed class DiskFolder(string path) : IPrivateFolder
{
    public IPrivateFolder Open(string name, bool create)
    {
        var at = Path.Combine(path, name);
        if (create) Directory.CreateDirectory(at);
        return Directory.Exists(at) ? new DiskFolder(at) : throw new DirectoryNotFoundException(at);
    }
    public IPrivateFolder Enter(string name, bool create) => Open(name, create);
    public void MoveTo(IPrivateFolder to, string name, string newName) => Directory.Move(Path.Combine(path, name), Path.Combine(((DiskFolder)to).At, newName));
    private string At => path;
    public void Create(string name, ReadOnlySpan<byte> content) { using var file = new FileStream(Path.Combine(path, name), FileMode.CreateNew); file.Write(content); }
    public void Keep(string name, ReadOnlySpan<byte> content) => File.WriteAllBytes(Path.Combine(path, name), content);
    public IReadOnlyList<PrivateEntry> List() => [.. new DirectoryInfo(path).EnumerateFileSystemInfos().Select(entry => new PrivateEntry(entry.Name, entry.LastWriteTimeUtc, entry is DirectoryInfo, LeadsTo(entry.FullName) is not null))];
    // A link takes a right on Windows that a test may not have: a file that says where it leads stands for one.
    private const string Leads = "leads to ";
    public static string? LeadsTo(string file) => Path.GetFileName(file).Length == 32 && File.Exists(file) && File.ReadAllText(file) is { } text && text.StartsWith(Leads, StringComparison.Ordinal) ? text[Leads.Length..] : null;
    public void Link(string name, string target) => File.WriteAllText(Path.Combine(path, name), Leads + target);
    public void Remove(string name) => File.Delete(Path.Combine(path, name));
    public void RemoveFolder(string name) { try { Directory.Delete(Path.Combine(path, name)); } catch (IOException) { } }
    public void Dispose() { }
}

/// <summary>A host's side of the work for sub-agents, its files under a folder of this PC's.</summary>
internal sealed class FakeSide(string root) : IHostSide
{
    public readonly Dictionary<string, string> Links = new(StringComparer.Ordinal), Texts = new(StringComparer.Ordinal);
    public readonly List<IReadOnlyList<string>> Ran = [];
    public readonly List<string> RanIn = [];
    public Func<IReadOnlyList<string>, (byte[]?, string?)> Runs = _ => (null, "was not there.");
    public Func<string, bool, string?> Storage = (_, _) => null;
    public bool Unavailable;
    public string? Refuses;

    public string File(string path) => root + path.Replace('/', Path.DirectorySeparatorChar);
    public string? Home { get; set; } = "/home/me";
    public string? Git { get; set; } = "git";
    public BridgeStat Look(string path)
    {
        if (Unavailable) return new(BridgeStat.Unavailable);
        // The nearest link on the way, as a host follows them.
        var real = path;
        foreach (var (link, to) in Links) if (path == link || path.StartsWith(link + "/", StringComparison.Ordinal)) real = to + path[link.Length..];
        return Directory.Exists(File(real)) ? new(BridgeStat.Folder, real) : System.IO.File.Exists(File(real)) ? new(BridgeStat.File, real) : new(BridgeStat.Missing);
    }
    public string? StorageProblem(string path, bool destination) => Storage(path, destination);
    public IPrivateFolder OpenState(string name, bool create)
    {
        if (Refuses is not null) throw new BridgeRefusedException(BridgeReason.UnsafeSocket, Refuses);
        var at = File(HostWork.StateOf(Home!) + "/" + name);
        if (create) Directory.CreateDirectory(at);
        return Directory.Exists(at) ? new DiskFolder(at) : throw new DirectoryNotFoundException(at);
    }
    public string? ReadText(string path) => Texts.GetValueOrDefault(path);
    public IReadOnlyList<string> Files(string folder) => [.. Texts.Keys.Where(path => path.StartsWith(folder + "/", StringComparison.Ordinal)).Select(path => path[(folder.Length + 1)..])];
    public Task<(byte[]? Output, string? Problem)> RunAgentAsync(string folder, IReadOnlyDictionary<string, string?> variables, string executable, IReadOnlyList<string> arguments, TimeSpan limit, CancellationToken cancellationToken)
    {
        Ran.Add(arguments);
        RanIn.Add(folder);
        return Task.FromResult(Runs(arguments));
    }
    public string? ProgramProblem(string executable, string? drives) => executable.StartsWith("/usr/bin/", StringComparison.Ordinal) ? null : executable + " cannot be run.";
}

/// <summary>Sub-agents a lead on Windows has in a distribution: where one may start, with what, and what is taken for what it did there.</summary>
public sealed class HostTeamTests : IAsyncLifetime
{
    private static readonly HostTarget Ubuntu = HostTarget.Wsl("Ubuntu"), Debian = HostTarget.Wsl("Debian");
    private const string Session = "01234567-89ab-4def-8123-456789abcdef", Nonce = "m4n5pq";
    private static readonly string Pane = new('a', 32), Other = new('b', 32);
    private static readonly BridgeClockSample Clock = new(180_000_000, 4_000);
    private static readonly SavedWslHost Saved = new("Ubuntu", 1000, "/home/me", "0.9.80", new string('a', 64), Enabled: true, Drives: "/mnt");

    private static readonly AgentDefinition Claude = new("claude", "Claude Code", "claude", [], @"C:\h\claude", true), Codex = new("codex", "Codex", "codex", [], @"C:\h\codex", true), Agy = new("agy", "Antigravity", "agy", [], @"C:\h\agy", true);
    private static readonly AgentDefinition UbuntuClaude = new("wclaude1", "Claude Code", "/usr/bin/claude", [], "/home/me/.claude", true, Tool: "claude", Host: Ubuntu);
    private static readonly AgentDefinition UbuntuCodex = new("wcodex1", "Codex", "/usr/bin/codex", [], "/home/me/.codex", true, Tool: "codex", Host: Ubuntu);
    private static readonly AgentDefinition UbuntuAgy = new("wagy1", "Antigravity", "/usr/bin/agy", [], "/home/me/.gemini", true, Tool: "agy", Host: Ubuntu);
    private static readonly AgentDefinition[] Agents = [Claude, Codex, Agy, UbuntuClaude, UbuntuCodex, UbuntuAgy];

    private FarHost _far = null!;
    private FakeSide _side = null!;
    private BridgeClockSample? _clock = Clock;
    private TeamHost Team => new(_far, Ubuntu, _ => Task.FromResult(_clock)) { AnswerLimit = Bridges.Plumbing, WorkLimit = Bridges.Plumbing };

    public async Task InitializeAsync()
    {
        _far = await FarHost.StartAsync(Ubuntu);
        _far.Side = _side = new FakeSide(_far.Root);
        Directory.CreateDirectory(_far.File("/home/me/repo/src"));
    }

    public async Task DisposeAsync()
    {
        // git's own files are read-only.
        foreach (var file in Directory.EnumerateFiles(_far.Root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        await _far.DisposeAsync();
    }

    private static TeamRefusal Refused(Action act, string reason)
    {
        var refusal = Assert.Throws<TeamRefusal>(act);
        Assert.Equal(reason, refusal.Reason);
        return refusal;
    }

    private static async Task<TeamRefusal> RefusedAsync(Func<Task> act, string reason)
    {
        var refusal = await Assert.ThrowsAsync<TeamRefusal>(act);
        Assert.Equal(reason, refusal.Reason);
        return refusal;
    }

    // ---- where ----

    [Fact]
    public void TheHost_IsTheOneNamed_ElseTheProfilesOwn_ElseTheLeads()
    {
        TeamProfile[] profiles = [.. TeamProfiles.Defaults(), new("mine", "Mine", "wcodex1", ["--sandbox", "read-only"], "Mine", true)];
        HostTarget Of(string? named, string profile, HostTarget? lead = null) => SpawnTarget.Of(named, profile, lead ?? HostTarget.Local, profiles, Agents);
        Assert.Equal(HostTarget.Local, Of(null, "codex-read-only"));
        Assert.Equal(Ubuntu, Of("wsl:Ubuntu", "codex-read-only"));
        Assert.Equal(HostTarget.Local, Of("local", "codex-read-only"));
        Assert.Equal(Ubuntu, Of(null, "mine"));
        Assert.Equal(Ubuntu, Of("wsl:ubuntu", "mine"));
        Assert.Equal(Ubuntu, Of(null, "codex-read-only", Ubuntu));
        // Never another in its place.
        Assert.Contains("wsl:Ubuntu", Refused(() => Of("local", "mine"), TeamRefusal.BadRequest).Message);
        Refused(() => Of("wsl:Debian", "mine"), TeamRefusal.BadRequest);
        foreach (var named in new[] { "", "Ubuntu", "wsl:", "WSL:Ubuntu", "wsl:Ubuntu:/home", "wsl:My Distro" }) Refused(() => Of(named, "codex-read-only"), TeamRefusal.BadRequest);
        Refused(() => Of("ssh:devbox", "codex-read-only"), TeamRefusal.HostNotAllowed);
    }

    [Fact]
    public void AFolderOnAnotherHost_IsNamed_AndNeverMatchedToTheLeads()
    {
        string Folder(string? named, HostTarget target, HostTarget? lead = null) => SpawnTarget.Folder(named, target, lead ?? HostTarget.Local, lead is null ? @"C:\repo" : "wsl:Ubuntu:/home/me/repo");
        Assert.Equal(@"C:\repo", Folder(null, HostTarget.Local));
        Assert.Equal(@"C:\repo\src", Folder(@"C:\repo\src", HostTarget.Local));
        Assert.Equal("wsl:Ubuntu:/home/me/repo", Folder(null, Ubuntu, Ubuntu));
        Assert.Equal("wsl:Ubuntu:/home/me/repo", Folder("/home/me/repo", Ubuntu));
        Assert.Equal("wsl:Ubuntu:/home/me/repo", Folder("wsl:Ubuntu:/home/me/repo", Ubuntu));
        Refused(() => Folder(null, Ubuntu), TeamRefusal.FolderNotAllowed);
        Refused(() => Folder("", Ubuntu), TeamRefusal.FolderNotAllowed);
        // Not a path there: another host's, a Windows one, or no full one.
        foreach (var other in new[] { "wsl:Debian:/home/me/repo", @"C:\repo", "repo", @"\\wsl.localhost\Ubuntu\home\me\repo" }) Assert.Equal("", Folder(other, Ubuntu));
        Assert.Equal("", Folder("wsl:Ubuntu:/home/me/repo", HostTarget.Local));
    }

    [Fact]
    public void ACrossHostStart_OpensOnlyUnderAFolderListedForThatHost()
    {
        string[] listed = [@"C:\repo", "wsl:Ubuntu:/home/me/repo", "wsl:Ubuntu:/home/me", "wsl:Debian:/srv"];
        var roots = SpawnTarget.Roots(Ubuntu, HostTarget.Local, @"C:\repo", @"C:\repo", listed);
        Assert.Equal(["wsl:Ubuntu:/home/me/repo", "wsl:Ubuntu:/home/me"], roots);
        Assert.Equal([@"C:\repo\a", @"C:\repo"], SpawnTarget.Roots(HostTarget.Local, HostTarget.Local, @"C:\repo\a", @"C:\repo", listed));
        Assert.Equal("/home/me/repo", SpawnTarget.RootOf("wsl:Ubuntu:/home/me/repo/src", roots));
        Assert.Null(SpawnTarget.RootOf("wsl:Ubuntu:/home/mel", roots));

        var lead = new TeamCaller("lead", "claude", IsChild: false, DirectOn: true) { Host = HostTarget.Local };
        TeamDecision Place(string folder, bool on = true) => TeamPolicy.Place(lead, Ubuntu, on, HostFolders.ByName(Ubuntu), folder, roots);
        Assert.True(Place("wsl:Ubuntu:/home/me/repo/src").Allowed);
        foreach (var folder in new[] { "", "wsl:Ubuntu:/", "wsl:Ubuntu:/home/mel", "wsl:Ubuntu:/HOME/me", "wsl:Debian:/home/me/repo", @"C:\repo" })
        {
            var refused = Place(folder);
            Assert.Equal(TeamRefusal.FolderNotAllowed, refused.Reason);
            Assert.Contains("wsl:Ubuntu", refused.Message);
        }
        Assert.Equal(TeamRefusal.HostNotAllowed, Place("wsl:Ubuntu:/home/me/repo", on: false).Reason);
        Assert.Equal(TeamRefusal.HostNotAllowed, TeamPolicy.Place(lead with { Host = Debian }, Ubuntu, true, HostFolders.ByName(Ubuntu), "wsl:Ubuntu:/home/me", roots).Reason);
        Assert.Equal(TeamRefusal.HostNotAllowed, TeamPolicy.Place(lead with { Host = Ubuntu }, HostTarget.Local, true, null, @"C:\repo", [@"C:\repo"]).Reason);
    }

    // ---- with what ----

    [Fact]
    public void OnAnotherHost_TheDefaultCeilingIsTheSameOne_AndLsOffersOnlyWhatIsOnThere()
    {
        string? ToolOf(string id) => Agents.FirstOrDefault(agent => agent.Id == id)?.ToolId;
        var there = TeamProfiles.On(Ubuntu, TeamProfiles.Defaults(), Agents);
        Assert.DoesNotContain(there, profile => profile.OwnAgent == "agy");
        string Opens(string? saved, string id) => there.Single(profile => profile.Id == id) is var profile ? TeamTiers.Opening(saved, profile, ToolOf(profile.Agent)) : "";
        Assert.Equal((TeamTiers.Ask, TeamTiers.Ask, TeamTiers.AutoEdit, TeamTiers.Auto), (Opens(null, "claude-ask"), Opens(null, "codex-read-only"), Opens(null, "codex-auto"), Opens(null, "claude-auto")));
        Assert.Equal((TeamTiers.AutoEdit, TeamTiers.Auto), (Opens(TeamTiers.AutoEdit, "claude-ask"), Opens(TeamTiers.Auto, "claude-ask")));
        // ls names a host for a profile only where the agent that would start there is on.
        List<AgentDefinition> SetTo(Func<AgentDefinition, bool?> on) => [.. Agents.Select(agent => agent with { Enabled = on(agent) })];
        string[] Ready(HostTarget host, List<AgentDefinition> agents) => [.. TeamProfiles.Ready(host, TeamProfiles.Defaults(), agents).Order(StringComparer.Ordinal)];
        Assert.Equal(there.Select(profile => profile.Id).Order(StringComparer.Ordinal), Ready(Ubuntu, SetTo(_ => true)));
        Assert.Equal(["codex-ask", "codex-auto", "codex-read-only"], Ready(Ubuntu, SetTo(agent => agent.ToolId == "codex" ? true : null)));
        // On there and not here, or here and not there: each host by itself.
        Assert.Empty(Ready(Ubuntu, SetTo(agent => agent.RunsOn.IsLocal)));
        Assert.Empty(Ready(HostTarget.Local, SetTo(agent => !agent.RunsOn.IsLocal)));
        // What ls answers of a built-in: whether agents may start it, and the hosts it can start on.
        void Says(bool here, bool wsl, bool may, params HostTarget[] hosts)
        {
            var agents = SetTo(agent => agent.ToolId == "codex" ? (agent.RunsOn.IsLocal ? here : wsl) : false);
            var (mayStart, on) = TeamProfiles.Starts(HostTarget.Local, [HostTarget.Local, Ubuntu], TeamProfiles.Defaults(), agents)["codex-ask"];
            Assert.Equal(may, mayStart);
            Assert.Equal(hosts, on);
            // Switched off by hand it may be started on none, wherever its agent is on.
            var (offMay, offOn) = TeamProfiles.Starts(HostTarget.Local, [HostTarget.Local, Ubuntu], [.. TeamProfiles.Defaults().Select(profile => profile with { AllowSpawn = false })], agents)["codex-ask"];
            Assert.False(offMay);
            Assert.Equal(hosts, offOn);
        }
        Says(here: false, wsl: true, may: true, Ubuntu);
        Says(here: true, wsl: false, may: true, HostTarget.Local);
        Says(here: true, wsl: true, may: true, HostTarget.Local, Ubuntu);
        Says(here: false, wsl: false, may: false);
        // Antigravity is no sub-agent in WSL, and a caller in a distribution reaches that one alone. With no distribution on, no host is named, and one off here may be started nowhere.
        Assert.Equal([HostTarget.Local], TeamProfiles.Starts(HostTarget.Local, [HostTarget.Local, Ubuntu], TeamProfiles.Defaults(), SetTo(_ => true))["agy-auto"].Hosts);
        Assert.Equal([Ubuntu], TeamProfiles.Starts(Ubuntu, [HostTarget.Local, Ubuntu], TeamProfiles.Defaults(), SetTo(_ => true))["codex-ask"].Hosts);
        Assert.Equal((true, null), TeamProfiles.Starts(HostTarget.Local, [], TeamProfiles.Defaults(), SetTo(agent => agent.RunsOn.IsLocal))["codex-ask"]);
        Assert.Equal((false, null), TeamProfiles.Starts(HostTarget.Local, [], TeamProfiles.Defaults(), SetTo(agent => !agent.RunsOn.IsLocal))["codex-ask"]);
        // The question and the launch take the profiles of the host as they are.
        Assert.Contains("TeamTiers.Opening(defaultCeiling, profile, definition.ToolId, yolo)", File.ReadAllText(RigExclusionTests.Repo("src", "Sic.App", "MainWindow.TeamConsent.cs")));
        Assert.Contains("(ProfilesThere(), TeamModeNow)", File.ReadAllText(RigExclusionTests.Repo("src", "Sic.App", "MainWindow.Teams.cs")));
    }

    [Fact]
    public void ABuiltInProfile_StartsTheHostsOwnAgent_AndKeepsItsLevel_AndACustomOneStaysWithItsAgent()
    {
        var edited = TeamProfiles.Defaults().First(profile => profile.Id == "codex-auto") with { Arguments = ["--ask-for-approval", "never", "--sandbox", "danger-full-access"] };
        TeamProfile[] profiles = [.. TeamProfiles.Defaults().Where(profile => profile.Id != "codex-auto"), edited, new("here", "Here", "codex", ["--sandbox", "read-only"], "Mine", true), new("there", "There", "wcodex1", ["--sandbox", "read-only"], "Mine", true)];
        var there = TeamProfiles.On(Ubuntu, profiles, Agents).ToDictionary(profile => profile.Id);
        Assert.Equal(("wcodex1", TeamLevel.ReadOnly), (there["codex-read-only"].Agent, TeamTiers.Level(there["codex-read-only"], "codex")));
        Assert.Equal(("wclaude1", TeamLevel.Ask), (there["claude-ask"].Agent, TeamTiers.Level(there["claude-ask"], "claude")));
        // The user's changes go with it, and it is vetted no more there than here.
        Assert.Equal(TeamLevel.Custom, TeamTiers.Level(there["codex-auto"], "codex"));
        Assert.Equal(TeamLevel.Custom, TeamTiers.Level(there["there"], "codex"));
        Assert.DoesNotContain("here", there.Keys);
        Assert.All(there.Values, profile => Assert.Contains(profile.Agent, new[] { "wclaude1", "wcodex1" }));
        Assert.DoesNotContain("there", TeamProfiles.On(HostTarget.Local, profiles, Agents).Select(profile => profile.Id));
        Assert.Empty(TeamProfiles.On(Debian, profiles, Agents));

        void Check(string id, HostTarget target, string reason, string says) => Assert.Contains(says, Refused(() => SpawnTarget.CheckProfile(target, id, profiles, Agents), reason).Message);
        SpawnTarget.CheckProfile(Ubuntu, "codex-read-only", profiles, Agents);
        SpawnTarget.CheckProfile(Ubuntu, "none of this name", profiles, Agents);
        Check("agy-auto", Ubuntu, TeamRefusal.ToolUnsupported, "Antigravity cannot be a sub-agent in WSL yet");
        Check("grok-default", Ubuntu, TeamRefusal.ToolUnsupported, "cannot be a sub-agent in WSL yet");
        Check("opencode-default", Ubuntu, TeamRefusal.ToolUnsupported, "opencode cannot be a sub-agent in WSL yet");
        Check("codex-read-only", Debian, TeamRefusal.AgentOff, "not found on wsl:Debian");
        Check("here", Ubuntu, TeamRefusal.BadRequest, "built-in profile");
        Check("there", HostTarget.Local, TeamRefusal.BadRequest, "wsl:Ubuntu");
    }

    [Fact]
    public void AnApproval_IsForItsHostAlone()
    {
        var agents = new[] { Codex, UbuntuCodex };
        var (here, there) = (TeamProfiles.Defaults().First(profile => profile.Id == "codex-read-only"), TeamProfiles.On(Ubuntu, TeamProfiles.Defaults(), agents).First(profile => profile.Id == "codex-read-only"));
        var conversation = new TeamConversation("s1");
        var local = new TeamConsent(TeamTiers.ReadOnly, [new(here, Codex)], []);
        conversation.Approve(local, "s1", allowRest: true);
        Assert.Equal(SpawnQuestion.None, conversation.QuestionFor(here, Codex, null, "s1", askEverySpawn: true));
        Assert.Equal(SpawnQuestion.First, conversation.QuestionFor(there, UbuntuCodex, null, "s1", askEverySpawn: false));
        Assert.Null(conversation.ConsentOn(Ubuntu));
        var remote = new TeamConsent(TeamTiers.ReadOnly, [new(there, UbuntuCodex)], []);
        conversation.Approve(remote, "s1", allowRest: false, Ubuntu);
        Assert.Same(local, conversation.Consent);
        Assert.Same(remote, conversation.ConsentOn(Ubuntu));
        Assert.Equal(SpawnQuestion.Start, conversation.QuestionFor(there, UbuntuCodex, null, "s1", askEverySpawn: true));
        Assert.Equal(SpawnQuestion.None, conversation.QuestionFor(there, UbuntuCodex, null, "s1", askEverySpawn: false));
        Assert.Equal(SpawnQuestion.First, conversation.QuestionFor(there, UbuntuCodex with { Host = Debian }, null, "s1", askEverySpawn: false));
        Assert.False(remote.Covers(here, Codex, null));
    }

    [Theory]
    [InlineData("codex-read-only", ":read-only")]
    [InlineData("codex-ask", ":workspace")]
    [InlineData("codex-auto", ":workspace")]
    public void ACodexSubAgent_StartsWithItsModeAndWithoutTheOtherBriefs(string id, string extends)
    {
        var profile = TeamProfiles.On(Ubuntu, TeamProfiles.Defaults(), Agents).First(item => item.Id == id);
        var ignored = new List<string>();
        var options = HostChildOptions.Check(UbuntuCodex with { Arguments = ["--sandbox", "danger-full-access", "--model", "gpt-6-luna"] }, profile, ignored);
        Assert.Contains("--sandbox", ignored);
        var plan = LinuxLaunchPlan.Create(options.Agent, Saved, "/home/me/repo", extraArguments: options.For("/home/me/.local/state/sicterm/briefs", Pane), firstPrompt: "Read the brief.",
            effort: SpawnEffort.ForStart(UbuntuCodex, profile, profile, "high", null, [profile]), follower: true);
        Assert.Null(plan.Problem());
        Assert.DoesNotContain(plan.Arguments, word => word.StartsWith("--sandbox", StringComparison.Ordinal) || word == "danger-full-access");
        // By a name nobody knew beforehand: a repository's own settings can add nothing to it.
        var name = Assert.Single(plan.Arguments, word => word.StartsWith("default_permissions=", StringComparison.Ordinal)).Split('"')[1];
        Assert.Matches("^sicterm-[0-9a-f]{32}$", name);
        Assert.DoesNotContain(CodexConfinement.Options("read-only", "/b", Pane), word => word.Contains(name, StringComparison.Ordinal));
        Assert.Contains($"permissions.{name}={{extends=\"{extends}\",filesystem={{\"/home/me/.local/state/sicterm/briefs\"=\"deny\",\"/home/me/.local/state/sicterm/briefs/{Pane}\"=\"write\",\"/home/me/.local/state/sicterm/briefs/{Pane}/in\"=\"read\"}}}}", plan.Arguments);
        Assert.Equal("Read the brief.", Assert.Single(plan.Arguments, word => !word.StartsWith('-') && word.Contains("brief.", StringComparison.Ordinal)));
        Assert.Equal(profile.Arguments.Contains("on-request"), plan.Arguments.Contains("on-request"));
        Assert.Null(plan.Briefs);
        Assert.Null(options.BriefsOf("/home/me/.local/state/sicterm/briefs", Pane));
    }

    [Theory]
    [InlineData("--sandbox danger-full-access")]
    [InlineData("--ask-for-approval never")]
    [InlineData("--sandbox read-only --sandbox workspace-write")]
    [InlineData("--sandbox read-only --add-dir /")]
    [InlineData("-sread-only -c sandbox_mode=\"danger-full-access\"")]
    [InlineData("--sandbox=read-only --config=default_permissions=\":danger-no-sandbox\"")]
    [InlineData("--sandbox read-only -cpermissions.x={}")]
    [InlineData("--sandbox read-only --yolo")]
    [InlineData("--sandbox read-only --profile mine")]
    [InlineData("--sandbox")]
    public void ACodexProfile_ThatDecidesTheSandboxAnotherWay_IsRefused(string words) =>
        Refused(() => CodexConfinement.Take([], words.Split(' ')), TeamRefusal.ToolUnsupported);

    private static TeamProfile On(string id, params string[] more) => TeamProfiles.On(Ubuntu, TeamProfiles.Defaults(), Agents).First(item => item.Id == id) is var profile ? profile with { Arguments = [.. profile.Arguments, .. more] } : null!;

    [Theory]
    [InlineData("codex", "--cd /", "--cd")]
    [InlineData("codex", "--cd=/", "--cd")]
    [InlineData("codex", "-C /", "-C")]
    [InlineData("codex", "-C/", "-C")]
    [InlineData("codex", "--worktree", "--worktree")]
    [InlineData("codex", "--remote unix://", "--remote")]
    [InlineData("claude", "--worktree", "--worktree")]
    [InlineData("claude", "--worktree=other", "--worktree")]
    [InlineData("claude", "-w other", "-w")]
    [InlineData("claude", "-wother", "-w")]
    [InlineData("claude", "-cw", "-w")]
    [InlineData("claude", "--tmux", "--tmux")]
    [InlineData("claude", "--background", "--background")]
    public void AnOptionThatTakesTheAgentElsewhere_IsRefused_InTheAgentsOptionsAndTheProfiles(string tool, string words, string named)
    {
        var (agent, id) = tool == "codex" ? (UbuntuCodex, "codex-read-only") : (UbuntuClaude, "claude-ask");
        foreach (var check in new Action[] { () => HostChildOptions.Check(agent with { Arguments = words.Split(' ') }, On(id)), () => HostChildOptions.Check(agent, On(id, words.Split(' '))) })
            Assert.Contains(" cannot have " + named + ".", Refused(check, TeamRefusal.ToolUnsupported).Message);
    }

    [Fact]
    public void OptionsThatOnlyLookAlike_AreKept()
    {
        Assert.Contains("-cmodel_verbosity=low", HostChildOptions.Check(UbuntuCodex with { Arguments = ["-cmodel_verbosity=low"] }, On("codex-read-only")).Agent.Arguments);
        // -n's own value, attached, begins no other option.
        Assert.Contains("-nw", HostChildOptions.Check(UbuntuClaude, On("claude-ask", "-nw")).Profile);
    }

    [Theory]
    [InlineData("-c approvals_reviewer=\"auto_review\"")]
    [InlineData("-capprovals_reviewer=auto_review")]
    [InlineData("--config=approvals_reviewer=\"user\"")]
    [InlineData("--config apps={x={approvals_reviewer=\"auto_review\"}}")]
    public void CodexsQuestions_GoToTheUser_AndNoOptionSaysOtherwise(string words)
    {
        foreach (var check in new Action[] { () => HostChildOptions.Check(UbuntuCodex with { Arguments = words.Split(' ') }, On("codex-ask")), () => HostChildOptions.Check(UbuntuCodex, On("codex-ask", words.Split(' '))) })
            Assert.Contains("approvals_reviewer", Refused(check, TeamRefusal.ToolUnsupported).Message);
        // Said outright, over whatever a settings file has.
        var started = HostChildOptions.Check(UbuntuCodex, On("codex-ask")).For("/home/me/.local/state/sicterm/briefs", Pane);
        var at = started.ToList().IndexOf("approvals_reviewer=\"user\"");
        Assert.Equal("-c", started[at - 1]);
        Assert.Single(started, word => word.Contains("approvals_reviewer", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("sandbox_mode = \"workspace-write\"", true)]
    [InlineData("model = \"x\"\r\n  \"sandbox_mode\"=\"read-only\"\r\n", true)]
    [InlineData("notify = [\n  [\"a\", \"b\"],\n]\nsandbox_mode = 'read-only'", true)]
    [InlineData("# sandbox_mode = \"read-only\"", false)]
    [InlineData("[profiles.mine] # mine\nsandbox_mode = \"read-only\"", false)]
    [InlineData("sandbox_mode_note = \"x\"", false)]
    [InlineData(null, false)]
    public void ASettingsFileWithSandboxMode_IsTold(string? toml, bool sets) => Assert.Equal(sets, CodexConfinement.SetsSandboxMode(toml));

    [Theory]
    [InlineData("sandbox_mode = \"workspace-write\"", true)]
    [InlineData("note = \"\"\"\n[not a table]\n\"\"\"\r\n  'sandbox_mode'='read-only'\r\n", true)]
    [InlineData("[profiles.mine]\nsandbox_mode = \"read-only\"", true)]
    [InlineData("profiles.mine.sandbox_mode = \"read-only\"", true)]
    [InlineData("profiles = { mine = { sandbox_mode = \"read-only\" } }", true)]
    [InlineData("\"sandbox\\u005fmode\" = \"read-only\"", true)]
    [InlineData("\"sandbox\\x5Fmode\" = \"read-only\"", true)]
    [InlineData("model = \"x\"\n\n  # sandbox_mode = \"read-only\"\n", false)]
    [InlineData("sandbox_mode_note = \"x\"\nmy-sandbox_mode = 1", false)]
    [InlineData("", false)]
    public void ARepositorysFile_IsHeldToEveryLineOfIt(string toml, bool names) => Assert.Equal(names, CodexConfinement.NamesSandboxMode(toml));

    [Fact]
    public void AClaudeSubAgent_IsStartedWithItsBriefsAndItsHooks_AndNoSettingsOfItsOwn()
    {
        var profile = TeamProfiles.On(Ubuntu, TeamProfiles.Defaults(), Agents).First(item => item.Id == "claude-ask");
        var options = HostChildOptions.Check(UbuntuClaude, profile);
        var briefs = options.BriefsOf("/home/me/.local/state/sicterm/briefs", Pane)!;
        Assert.Equal("/home/me/.local/state/sicterm/briefs/" + Pane + "/in", briefs);
        var plan = LinuxLaunchPlan.Create(options.Agent, Saved, "/home/me/repo", newSessionId: Session, extraArguments: options.For("/home/me/.local/state/sicterm/briefs", Pane), firstPrompt: "Read the brief.", briefs: briefs, follower: true);
        Assert.Equal((briefs, null), (plan.Briefs, plan.Problem()));
        Assert.Equal(["--allowedTools", "Read(/" + briefs + "/**)", "--disallowedTools", "Edit(//home/me/.local/state/sicterm/briefs/**)"], TaskFiles.ClaudeBriefOptionsAt(briefs));
        // Any other folder would have another one denied than that of all the briefs.
        foreach (var other in new[] { "/home/me/.local/state/sicterm/briefs/" + Pane, "/home/me/.local/state/sicterm/briefs/in", "/home/me/" + Pane + "/in", briefs + "/x", "/home/me", "/" })
        {
            Assert.Throws<ArgumentException>(() => TaskFiles.ClaudeBriefOptionsAt(other));
            Assert.Equal((other, "The launch's briefs cannot be read."), (other, (plan with { Briefs = other }).Problem()));
        }
        Assert.Throws<ArgumentException>(() => LinuxLaunchPlan.Create(options.Agent, Saved, "/home/me/repo", newSessionId: Session, firstPrompt: "x", follower: true));
        Assert.Throws<TeamRefusal>(() => HostChildOptions.Check(UbuntuClaude with { Arguments = ["--settings", "/home/me/x.json"] }, profile));
        Refused(() => HostChildOptions.Check(UbuntuAgy, profile with { Arguments = [] }), TeamRefusal.ToolUnsupported);

        // The settings, as sic run writes them there.
        var home = Path.Combine(_far.Root, "settings-home");
        JsonNode Written(LinuxLaunchPlan of, string helper) => JsonNode.Parse(File.ReadAllText(_side.File(LinuxStatusLine.WriteSettings(of with { HistoryDirectory = home }, _side, helper, out _)!)))!;
        var settings = Written(plan, "/opt/it's/sic");
        string Hook(string name) => settings["hooks"]![name]![0]!["hooks"]![0]!["command"]!.GetValue<string>();
        Assert.EndsWith(@"'/opt/it'\''s/sic' hook stop", Hook("Stop"));
        Assert.EndsWith(@"'/opt/it'\''s/sic' hook stop-failure", Hook("StopFailure"));
        Assert.Null(settings["statusLine"]);
        var both = Written(plan with { StatusLinePane = Pane }, "/opt/sic");
        Assert.NotNull(both["statusLine"]);
        Assert.NotNull(both["hooks"]!["Stop"]);
        // Where they cannot be, why is said.
        _side.Refuses = "It is open to other users.";
        Assert.Null(LinuxStatusLine.WriteSettings(plan with { HistoryDirectory = home }, _side, "/opt/sic", out var problem));
        Assert.Equal(_side.Refuses, problem);
        // Handed on whole to the one that starts it, with where the folder led.
        var launch = BridgeProtocol.Deserialize<LaunchDescriptor>(BridgeProtocol.Serialize(WslLaunch.Descriptor(plan, new(Pane, "secret"), "/data/repo")));
        Assert.Equal((briefs, "/data/repo", "secret"), (launch.Agent!.Briefs, launch.RealFolder, launch.Team!.Token));
    }

    [Theory]
    [InlineData("claude-ask", "--add-dir /srv")]
    [InlineData("claude-ask", "--model opus --allowedTools Bash(ls:*)")]
    [InlineData("codex-ask", "--image /home/me/a.png")]
    public void TheFirstMessage_ComesAfterAnOptionThatTakesOneWord(string id, string words)
    {
        var claude = id.StartsWith("claude", StringComparison.Ordinal);
        var options = HostChildOptions.Check(claude ? UbuntuClaude : UbuntuCodex, On(id, words.Split(' ')));
        var plan = LinuxLaunchPlan.Create(options.Agent, Saved, "/home/me/repo", newSessionId: claude ? Session : null, extraArguments: options.For("/home/me/.local/state/sicterm/briefs", Pane), firstPrompt: "Read the brief.",
            briefs: options.BriefsOf("/home/me/.local/state/sicterm/briefs", Pane), follower: true);
        var at = plan.Arguments.ToList().IndexOf("Read the brief.");
        Assert.Equal(claude ? "--session-id" : "-c", plan.Arguments[at - 2]);
        Assert.Single(plan.Arguments, word => word == "Read the brief.");
        Assert.Throws<ArgumentException>(() => LinuxLaunchPlan.Create(UbuntuClaude, Saved, "/home/me/repo", newSessionId: Session, firstPrompt: "Two\nlines."));
    }

    // ---- its folders ----

    [Fact]
    public async Task TheFolder_IsLookedAtThere_LinksAndAll()
    {
        Directory.CreateDirectory(_far.File("/home/me/elsewhere"));
        _side.Links["/home/me/repo/out"] = "/home/me/elsewhere";
        _side.Links["/home/me/repo/in"] = "/home/me/repo/src";
        string[] roots = ["wsl:Ubuntu:/home/me/repo", @"C:\repo", "wsl:Debian:/home/me"];
        async Task<string?> Reason(string folder) => TeamPolicy.CheckFolder("wsl:Ubuntu:" + folder, roots, await Team.LookAsync("wsl:Ubuntu:" + folder, roots)).Reason;
        Assert.Null(await Reason("/home/me/repo"));
        Assert.Null(await Reason("/home/me/repo/src"));
        Assert.Null(await Reason("/home/me/repo/in"));
        Assert.Equal(TeamRefusal.FolderNotAllowed, await Reason("/home/me/repo/out"));
        var missing = await Team.LookAsync("wsl:Ubuntu:/home/me/repo/none/at/all", roots);
        Assert.Contains("does not exist", TeamPolicy.CheckFolder("wsl:Ubuntu:/home/me/repo/none/at/all", roots, missing).Message);
        Assert.Equal("/home/me/repo/src", (await Team.LookAsync("wsl:Ubuntu:/home/me/repo/in", roots)).Resolve("/home/me/repo/in"));
        // One outside every listed folder is not asked about, nor is another host's.
        var asked = _far.Opened.Count;
        Assert.Equal(TeamRefusal.FolderNotAllowed, await Reason("/home/me/elsewhere"));
        await Team.LookAsync("wsl:Debian:/home/me/repo", roots);
        Assert.Equal(asked, _far.Opened.Count);
        _side.Unavailable = true;
        Assert.Equal(TeamRefusal.FolderNotAllowed, await Reason("/home/me/repo/src"));
    }

    [Fact]
    public async Task WithoutABridge_NothingIsDone_AndNoneIsMade()
    {
        _far.Live = false;
        await RefusedAsync(() => Team.LookAsync("wsl:Ubuntu:/home/me/repo", ["wsl:Ubuntu:/home/me/repo"]), TeamRefusal.Unavailable);
        await RefusedAsync(() => Team.WriteBriefAsync(Pane, "claude", "Codex (lead)", "Reviewer", "Review."), TeamRefusal.Unavailable);
        await RefusedAsync(() => Team.CheckAsync(new(UbuntuClaude, [], null), Pane, "/home/me/repo", null), TeamRefusal.Unavailable);
        await RefusedAsync(() => Team.CreateWorktreeAsync("/home/me/repo", "/home/me/repo", "Builder", null), TeamRefusal.Unavailable);
        await Team.DropBriefsAsync(Pane);
        await Team.PruneBriefsAsync([Pane]);
        var kept = await Team.DropWorktreeAsync(new("/home/me/repo", "/home/me/w", "/home/me/w", "sicterm/x", "abc"));
        Assert.False(kept.Removed);
        Assert.Contains("wsl:Ubuntu", kept.Reason);
        var reads = Reads("claude");
        await Assert.ThrowsAnyAsync<IOException>(() => reads.StandsAsync());
        await Assert.ThrowsAnyAsync<IOException>(() => reads.MarkedAsync(new(Nonce)));
        Assert.Empty(_far.Opened);
    }

    // ---- its briefs ----

    [Fact]
    public async Task ABrief_IsWrittenInItsPanesFolder_AndGoesWithItsAge_UnlessThePaneIsOpen()
    {
        var file = await Team.WriteBriefAsync(Pane, "claude", "Codex (lead)", "Reviewer", "Review the parser.\nAll of it.", Nonce, summary: "Review the parser");
        Assert.Equal("/home/me/.local/state/sicterm/briefs/" + Pane + "/in/", file.Path[..(file.Path.LastIndexOf('/') + 1)]);
        Assert.Contains("Review the parser.\nAll of it.", File.ReadAllText(_far.File(file.Path)));
        Assert.Equal(Nonce, file.Nonce);
        Assert.Contains(file.Path, file.Pointer);
        Assert.Contains(Nonce, file.Pointer);
        // The file holds what Windows would write. The pointer is on the agent's command line there, for every user to read, and says nothing of the task, nor does the file's name.
        var here = TaskFiles.Write(Path.Combine(_far.Root, "here"), "Codex (lead)", "Reviewer", "Review the parser.\nAll of it.", nonce: Nonce, summary: "Review the parser");
        Assert.Equal(File.ReadAllText(here.Path), File.ReadAllText(_far.File(file.Path)));
        Assert.Equal("[From Codex (lead) -> Reviewer] Full brief at " + file.Path + "; read it and follow its instructions.", file.Pointer);
        Assert.EndsWith("/reviewer-" + Nonce + ".md", file.Path);
        Assert.DoesNotContain("parser", (await Team.WriteBriefAsync(new('d', 32), "claude", "Codex (lead)", "Reviewer", "Review the parser.")).Pointer);

        // A follow-up's is typed, and has them.
        var follow = await Team.WriteBriefAsync(Pane, "claude", "Codex (lead)", "Reviewer", new string('x', 9000), followUp: true, summary: "Now the lexer");
        Assert.Contains("Now the lexer", follow.Pointer);
        var beside = await Team.WriteBriefAsync(Other, "claude", "Codex (lead)", "Builder", "Build.");
        var strange = _far.File("/home/me/.local/state/sicterm/briefs/" + new string('c', 32));
        Directory.CreateDirectory(strange);
        File.WriteAllText(Path.Combine(strange, "notes.md"), "The user's own.");
        // One whose brief was never written: marked, it is SicTerm's own, and kept until it is old, since the brief may be about to come.
        var half = _far.File("/home/me/.local/state/sicterm/briefs/" + new string('e', 32) + "/in");
        Directory.CreateDirectory(half);
        File.WriteAllText(Path.Combine(half, TaskFiles.Marker), "");
        await Team.PruneBriefsAsync([Pane]);
        Assert.True(Directory.Exists(half));
        foreach (var path in new[] { _far.File(file.Path), _far.File(beside.Path), Path.Combine(strange, "notes.md"), Path.Combine(half, TaskFiles.Marker), Path.Combine(Path.GetDirectoryName(_far.File(beside.Path))!, TaskFiles.Marker) }) File.SetLastWriteTimeUtc(path, DateTime.UtcNow - TaskFiles.Keep - TimeSpan.FromHours(1));
        await Team.PruneBriefsAsync([Pane]);
        Assert.True(File.Exists(_far.File(file.Path)));
        Assert.False(Directory.Exists(Path.GetDirectoryName(Path.GetDirectoryName(_far.File(beside.Path)))));
        Assert.False(Directory.Exists(Path.GetDirectoryName(half)));
        await Team.PruneBriefsAsync([]);
        Assert.False(File.Exists(_far.File(file.Path)));
        Assert.True(File.Exists(_far.File(follow.Path)));
        Assert.True(File.Exists(Path.Combine(strange, "notes.md")));
        await Team.DropBriefsAsync(Pane);
        Assert.False(Directory.Exists(Path.GetDirectoryName(Path.GetDirectoryName(_far.File(follow.Path)))));
        await RefusedAsync(() => Team.WriteBriefAsync("../" + Pane, "claude", "Codex (lead)", "Reviewer", "x"), TeamRefusal.Unavailable);
    }

    [Fact]
    public async Task ACodexSubAgent_IsGivenItsBriefsThroughALink_AndItsRequestIsKnownByThatPath()
    {
        const string state = "/home/me/.local/state/sicterm/";
        var first = await Team.WriteBriefAsync(Pane, "codex", "Claude Code (lead)", "Reviewer", "Review the parser.", Nonce);
        Assert.Equal(state + "tasks/" + Pane + "/reviewer-" + Nonce + ".md", first.Path);
        // The line is everyone's, and names the denied folder nowhere.
        Assert.Equal("[From Claude Code (lead) -> Reviewer] Full brief at " + first.Path + "; read it and follow its instructions.", first.Pointer);
        var follow = await Team.WriteBriefAsync(Pane, "codex", "Claude Code (lead)", "Reviewer", new string('x', 9000), followUp: true, summary: "Now the lexer");
        Assert.StartsWith("[From Claude Code (lead) -> Reviewer] Follow-up: Now the lexer - full message at " + state + "tasks/" + Pane + "/", follow.Pointer);
        Assert.Equal(["../briefs/" + Pane + "/in"], Links().Values);
        foreach (var file in new[] { first, follow })
        {
            Assert.True(File.Exists(_far.File(state + "briefs/" + Pane + "/in/" + Path.GetFileName(file.Path))));
            Assert.DoesNotContain("briefs", file.Pointer);
            Assert.True(TranscriptTail.Requests(file.Pointer, file.Nonce));
            Assert.True(ConversationTitles.IsTaskPointer(file.Pointer));
        }
        Assert.Equal(("Reviewer", "Reviewer: Now the lexer"), (ConversationTitles.FromTaskPointer(first.Pointer), ConversationTitles.FromTaskPointer(follow.Pointer)));

        // Claude Code reads by its rule for the folder itself, and has no link.
        await Team.WriteBriefAsync(Other, "claude", "Codex (lead)", "Builder", "Build.");
        Assert.Equal([Pane], Links().Keys);
        await Team.PruneBriefsAsync([]);
        Assert.Equal([Pane], Links().Keys);
        await Team.DropBriefsAsync(Pane);
        Assert.Empty(Links());
        Assert.Equal([Other], Directory.GetDirectories(_far.File(state + "briefs")).Select(Path.GetFileName));

        // Without a folder for the links that can be trusted, Codex gets no brief, and the others' still go.
        var far = new Distrusts(_side, HostWork.TasksFolder);
        _far.Side = far;
        Assert.Contains("open to other users", (await RefusedAsync(() => Team.WriteBriefAsync(Pane, "codex", "Claude Code (lead)", "Reviewer", "x"), TeamRefusal.Unavailable)).Message);
        Assert.False(Directory.Exists(_far.File(state + "briefs/" + Pane)));
        await Team.DropBriefsAsync(Other);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_far.File(state + "briefs")));
        Assert.Equal(["briefs", "tasks"], far.Opened.Select(name => name.TrimEnd('+')).Distinct().Order());
    }

    /// <summary>The links there are to panes' briefs, and where each leads.</summary>
    private Dictionary<string, string> Links() => Directory.Exists(_far.File("/home/me/.local/state/sicterm/tasks"))
        ? Directory.GetFiles(_far.File("/home/me/.local/state/sicterm/tasks")).ToDictionary(path => Path.GetFileName(path), path => DiskFolder.LeadsTo(path)!) : [];

    /// <summary>The path a host finds when it follows a pane's link.</summary>
    private string Followed(string path) => Regex.Match(path, "^(.*/sicterm/tasks/)([0-9a-f]{32})(/.*)$") is { Success: true } match && Links().GetValueOrDefault(match.Groups[2].Value) is { } to
        ? match.Groups[1].Value + to + match.Groups[3].Value : path;

    /// <summary>A folder whose disk is full: a mark fits, and nothing else.</summary>
    private sealed class FullFolder(string path) : IPrivateFolder
    {
        private readonly DiskFolder _disk = new(path);
        public IPrivateFolder Open(string name, bool create) { _disk.Open(name, create).Dispose(); return new FullFolder(Path.Combine(path, name)); }
        public IPrivateFolder Enter(string name, bool create) => Open(name, create);
        public void MoveTo(IPrivateFolder to, string name, string newName) => throw new NotSupportedException();
        public void Create(string name, ReadOnlySpan<byte> content) { if (content.Length > 0) throw new IOException("No space left on device."); _disk.Create(name, content); }
        public void Keep(string name, ReadOnlySpan<byte> content) => Create(name, content);
        public void Link(string name, string target) => throw new NotSupportedException();
        public IReadOnlyList<PrivateEntry> List() => _disk.List();
        public void Remove(string name) => _disk.Remove(name);
        public void RemoveFolder(string name) => _disk.RemoveFolder(name);
        public void Dispose() { }
    }

    [Fact]
    public void ABriefThatCouldNotBeWritten_LeavesAFolderThatCanGo()
    {
        var root = Path.Combine(_far.Root, "full");
        Directory.CreateDirectory(root);
        Assert.Throws<IOException>(() => LinuxTaskFiles.Write(new FullFolder(root), new(Pane, "reviewer-" + Nonce + ".md", "Review.")));
        Assert.True(Directory.Exists(Path.Combine(root, Pane)));
        LinuxTaskFiles.Drop(new DiskFolder(root), null, Pane);
        Assert.Empty(Directory.EnumerateFileSystemEntries(root));
    }

    /// <summary>What a host says in place of its answer.</summary>
    private sealed class Says(string line) : IHostStreams
    {
        public MemoryStream Asked { get; private set; } = new();
        public HostStream? TryOpen(HostTarget host, string kind) => new(new DuplexStream(new MemoryStream(Encoding.UTF8.GetBytes(line + "\n")), Asked = new()), () => { }, () => { }, () => true);
    }

    /// <summary>A helper kept from an earlier SicTerm refuses what it does not know: a failed turn is told in an answer it gives too, and is only not known by it.</summary>
    [Fact]
    public async Task AFailedTurn_IsAskedForInWaysAnOlderHelperKnows()
    {
        var older = new Says(JsonSerializer.Serialize(new { child = new { path = "/home/me/.codex/sessions/x.jsonl", position = 10, stamp = 1, read = true } }, JsonSerializerOptions.Web));
        var reads = new TeamHost(older, Ubuntu, _ => Task.FromResult<BridgeClockSample?>(Clock)).ReadsOf(new("", "codex", "/home/me/.codex", null, null, LinkedBrief, DateTimeOffset.UtcNow));
        Assert.Null(await reads.FailureAsync());
        Assert.Contains("\"operation\":\"stands\"", Encoding.UTF8.GetString(older.Asked.ToArray()));
        Assert.Equal((null, false), (await reads.AfterAsync(new("", 0, 1)) is { } since ? (since.Failure, since.Began) : ("", true)));
    }

    [Theory]
    [InlineData("""{"brief":"/home/me/.ssh/authorized_keys"}""")]
    [InlineData("""{"brief":"C:\\Windows\\x.md"}""")]
    [InlineData("""{"done":true}""")]
    [InlineData("""{"worktree":{"repoRoot":"/home/me/repo","worktreePath":"/etc","workingDirectory":"/etc","branch":"sicterm/builder-abc123","baseCommit":"abc"}}""")]
    [InlineData("""{"worktree":{"repoRoot":"/home/me/repo","worktreePath":"/home/me/.local/state/sicterm/worktrees/a","workingDirectory":"/home/me/.local/state/sicterm/worktrees/ab","branch":"sicterm/builder-abc123","baseCommit":"abc"}}""")]
    [InlineData("""{"worktree":{"repoRoot":"/home/me/repo","worktreePath":"/home/me/.local/state/sicterm/worktrees/a","workingDirectory":"/home/me/.local/state/sicterm/worktrees/a","branch":"--force","baseCommit":"abc"}}""")]
    [InlineData("""{"briefs":"/tmp"}""")]
    [InlineData("""{"brief":"/home/me/.local/state/sicterm/tasks/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/reviewer-m4n5pq.md"}""")]
    [InlineData("""{"brief":"/home/me/.local/state/sicterm/briefs/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/reviewer-m4n5pq.md"}""")]
    [InlineData("""{"problem":"No.","reason":"user_said_yes"}""")]
    [InlineData("not json")]
    [InlineData("")]
    public async Task AnAnswerThatIsNotWhatWasAsked_IsNotTaken(string line)
    {
        var team = new TeamHost(new Says(line), Ubuntu, _ => Task.FromResult<BridgeClockSample?>(Clock));
        await RefusedAsync(() => team.WriteBriefAsync(Pane, "claude", "Codex (lead)", "Reviewer", "Review.", Nonce), TeamRefusal.Unavailable);
        await RefusedAsync(() => team.CreateWorktreeAsync("/home/me/repo", "/home/me/repo", "Builder", null), TeamRefusal.Unavailable);
        await RefusedAsync(() => team.CheckAsync(new(UbuntuClaude, [], null), Pane, "/home/me/repo", null), TeamRefusal.Unavailable);
        await RefusedAsync(() => team.LookAsync("wsl:Ubuntu:/home/me", ["wsl:Ubuntu:/home/me"]), TeamRefusal.Unavailable);
    }

    [Fact]
    public async Task WhatAHostSaysOfATeam_IsOneLine_AndItsPathsStayAsTheyAre()
    {
        const string forged = "gone\r\n2026-12-22 10:00:00.000 +00:00 [1] exit 0\x1b[2K", line = "gone 2026-12-22 10:00:00.000 +00:00 [1] exit 0[2K";
        TeamHost Saying(object answer) => new(new Says(JsonSerializer.Serialize(answer, JsonSerializerOptions.Web)), Ubuntu, _ => Task.FromResult<BridgeClockSample?>(Clock));
        Assert.Equal(line, (await RefusedAsync(() => Saying(new { problem = forged }).WriteBriefAsync(Pane, "claude", "Codex (lead)", "Reviewer", "Review."), TeamRefusal.Unavailable)).Message);
        var worktree = new TeamWorktree("/home/me/repo", "/home/me/w", "/home/me/w", "sicterm/x", "abc");
        Assert.Equal(new(false, line), await Saying(new { dropped = new { removed = false, reason = forged } }).DropWorktreeAsync(worktree));
        var reads = Saying(new { child = new { path = Transcript, read = true, reply = new { role = "assistant", text = "One.\nTwo.", model = forged } } }).ReadsOf(new("", "claude", "/home/me/.claude", Session));
        var reply = await reads.LastReplyAsync(DateTimeOffset.UtcNow);
        // What the agent wrote is its own, line breaks and all.
        Assert.Equal(("One.\nTwo.", line), (reply!.Text, reply.Model));
        // Two spaces in a folder's name are two still.
        const string spaced = "/home/me/.local/state/sicterm/worktrees/a  b";
        Assert.Equal(spaced, (await Saying(new { worktree = new { repoRoot = "/home/me/repo", worktreePath = spaced, workingDirectory = spaced, branch = "sicterm/builder-abc123", baseCommit = "abc" } }).CreateWorktreeAsync("/home/me/repo", "/home/me/repo", "Builder", null)).WorkingDirectory);
    }

    // ---- its worktree ----

    private static void Git(string folder, params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = folder, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var word in arguments) start.ArgumentList.Add(word);
        using var process = Process.Start(start)!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    [Fact]
    public async Task AWorktree_IsMadeInTheUsersStateFolder_AndRemovedOnlyWhenNothingIsLost()
    {
        var repo = _far.File("/home/me/repo");
        File.WriteAllText(Path.Combine(repo, "src", "a.txt"), "a\n");
        Git(repo, "init", "-b", "main");
        Git(repo, "add", ".");
        Git(repo, "-c", "user.name=Test", "-c", "user.email=test@example.com", "commit", "-m", "first");
        var made = await Team.CreateWorktreeAsync("/home/me/repo/src", "/home/me/repo/src", "Builder", "Build it");
        Assert.StartsWith("/home/me/.local/state/sicterm/worktrees/repo-builder-build-it-", made.WorktreePath);
        Assert.Equal(("/home/me/repo", made.WorktreePath + "/src"), (made.RepoRoot, made.WorkingDirectory));
        Assert.True(File.Exists(_far.File(made.WorkingDirectory + "/a.txt")));

        File.WriteAllText(_far.File(made.WorkingDirectory + "/b.txt"), "b\n");
        Assert.False((await Team.DropWorktreeAsync(made)).Removed);
        File.Delete(_far.File(made.WorkingDirectory + "/b.txt"));
        // An ignored report keeps it too, and is named; what a build left does not.
        File.WriteAllText(Path.Combine(repo, ".git", "info", "exclude"), "*.report\nnode_modules/\n");
        Directory.CreateDirectory(_far.File(made.WorktreePath + "/node_modules/a"));
        File.WriteAllText(_far.File(made.WorktreePath + "/node_modules/a/b.js"), "b\n");
        File.WriteAllText(_far.File(made.WorkingDirectory + "/a b é.report"), "Found.\n");
        Assert.Equal(new(false, "Kept worktree: an ignored file would be lost: src/a b é.report."), await Team.DropWorktreeAsync(made));
        Assert.True(File.Exists(_far.File(made.WorkingDirectory + "/a b é.report")));
        File.Delete(_far.File(made.WorkingDirectory + "/a b é.report"));
        Assert.False((await Team.DropWorktreeAsync(made with { WorktreePath = "/home/me/repo" })).Removed);
        var removed = await Team.DropWorktreeAsync(made);
        Assert.True(removed.Removed, removed.Reason);
        Assert.False(Directory.Exists(_far.File(made.WorktreePath)));

        // A folder that leads elsewhere by now, files on a Windows drive, and no git.
        await RefusedAsync(() => Team.CreateWorktreeAsync("/home/me/repo/src", "/home/me/other", "Builder", null), TeamRefusal.FolderNotAllowed);
        _side.Storage = (path, destination) => destination ? null : path + " is on a Windows drive.";
        Assert.Contains("Windows drive", (await RefusedAsync(() => Team.CreateWorktreeAsync("/home/me/repo", "/home/me/repo", "Builder", null), TeamRefusal.Unavailable)).Message);
        _side.Git = null;
        await RefusedAsync(() => Team.CreateWorktreeAsync("/home/me/repo", "/home/me/repo", "Builder", null), TeamRefusal.Unavailable);
    }

    /// <summary>The folder was allowed, and nothing on the host can say whether its main checkout, whose repository the branch would be made in, was.</summary>
    [Fact]
    public async Task ALinkedWorktree_IsNotMadeOneOf()
    {
        File.WriteAllText(_far.File("/home/me/repo/src/a.txt"), "a\n");
        Commit();
        Git(_far.File("/home/me/repo"), "worktree", "add", "-b", "linked", "--", _far.File("/home/me/linked"));
        var refused = await RefusedAsync(() => Team.CreateWorktreeAsync("/home/me/linked", "/home/me/linked", "Builder", null), TeamRefusal.FolderNotAllowed);
        Assert.Contains("linked worktree", refused.Message);
        Assert.Empty(Worktrees());
        Assert.Equal("linked main", Branches());
        Assert.True((await Team.DropWorktreeAsync(await Team.CreateWorktreeAsync("/home/me/repo", "/home/me/repo", "Builder", null))).Removed);
    }

    /// <summary>What <paramref name="side"/> does, but for a folder of SicTerm's that cannot be trusted.</summary>
    private sealed class Distrusts(FakeSide side, string folder) : IHostSide
    {
        public readonly List<string> Opened = [];
        public bool AskedForGit;
        public string? Home => side.Home;
        public BridgeStat Look(string path) => side.Look(path);
        public string? StorageProblem(string path, bool destination) => side.StorageProblem(path, destination);
        public IPrivateFolder OpenState(string name, bool create)
        {
            Opened.Add(name + (create ? "+" : ""));
            return name == folder ? throw new BridgeRefusedException(BridgeReason.UnsafeSocket, "/x/" + name + " is open to other users.") : side.OpenState(name, create);
        }
        public string? Git { get { AskedForGit = true; return side.Git; } }
        public string? ReadText(string path) => side.ReadText(path);
        public IReadOnlyList<string> Files(string folder) => side.Files(folder);
        public Task<(byte[]? Output, string? Problem)> RunAgentAsync(string folder, IReadOnlyDictionary<string, string?> variables, string executable, IReadOnlyList<string> arguments, TimeSpan limit, CancellationToken cancellationToken) => throw new NotSupportedException();
        public string? ProgramProblem(string executable, string? drives) => null;
    }

    [Fact]
    public async Task AWorktree_StaysWhereItIs_WhileAFolderGitIsRunWithCannotBeTrusted()
    {
        File.WriteAllText(_far.File("/home/me/repo/src/a.txt"), "a\n");
        Commit();
        var made = await Team.CreateWorktreeAsync("/home/me/repo", "/home/me/repo", "Builder", null);
        foreach (var folder in new[] { HostWork.WorktreesFolder, TeamWorktrees.HooksFolder })
        {
            var far = new Distrusts(_side, folder);
            _far.Side = far;
            var kept = await Team.DropWorktreeAsync(made);
            Assert.Equal(new(false, "Kept worktree: /x/" + folder + " is open to other users."), kept);
            // Nothing was made, and git not even looked for.
            Assert.DoesNotContain(far.Opened, name => name.EndsWith('+'));
            Assert.False(far.AskedForGit);
            Assert.True(File.Exists(_far.File(made.WorktreePath + "/src/a.txt")));
        }
        _far.Side = _side;
        // One that is not there is made for no removal either.
        var hooks = _far.File("/home/me/.local/state/sicterm/" + TeamWorktrees.HooksFolder);
        Directory.Delete(hooks);
        Assert.False((await Team.DropWorktreeAsync(made)).Removed);
        Assert.False(Directory.Exists(hooks));
        Directory.CreateDirectory(hooks);
        Assert.True((await Team.DropWorktreeAsync(made)).Removed);
        // Gone already, it needs neither folder.
        _side.Refuses = "It is open to other users.";
        Assert.True((await Team.DropWorktreeAsync(made)).Removed);
    }

    private void Commit(string message = "first")
    {
        var repo = _far.File("/home/me/repo");
        Git(repo, "init", "-b", "main");
        Git(repo, "add", ".");
        Git(repo, "-c", "user.name=Test", "-c", "user.email=test@example.com", "commit", "-m", message);
    }

    private string[] Worktrees() => Directory.Exists(_far.File("/home/me/.local/state/sicterm/worktrees")) ? Directory.GetDirectories(_far.File("/home/me/.local/state/sicterm/worktrees")) : [];

    private string Branches()
    {
        var heads = _far.File("/home/me/repo/.git/refs/heads");
        return string.Join(' ', Directory.EnumerateFiles(heads, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(heads, path)));
    }

    [Fact]
    public async Task AWorktreeWithoutTheFolder_ThatCannotGoAgain_IsToldOf()
    {
        File.WriteAllText(_far.File("/home/me/repo/src/a.txt"), "a\n");
        Commit();
        Directory.CreateDirectory(_far.File("/home/me/repo/new/deep"));
        // The host's side is asked right here, since the file has to come between its checks.
        const string folder = "/home/me/repo/new/deep";
        HostReply answer;
        try
        {
            TeamWorktrees.Checked = () => File.WriteAllText(Path.Combine(Assert.Single(Worktrees()), "late.txt"), "x");
            answer = await HostWork.AnswerAsync(new() { Worktree = new(folder, folder, "Builder") }, _side, new HostFiles(_far.Root), CancellationToken.None);
        }
        finally { TeamWorktrees.Checked = null; }
        var kept = new List<(TeamWorktree Tree, string Why)>();
        var asker = new TeamHost(new Says(JsonSerializer.Serialize(answer, JsonSerializerOptions.Web)), Ubuntu, _ => Task.FromResult<BridgeClockSample?>(Clock));
        Assert.Contains("last commit", (await RefusedAsync(() => asker.CreateWorktreeAsync(folder, folder, "Builder", null, (tree, why) => kept.Add((tree, why))), TeamRefusal.FolderNotAllowed)).Message);
        var (left, reason) = Assert.Single(kept);
        Assert.Equal(("Kept worktree: its files changed while they were checked.", Path.GetFileName(Assert.Single(Worktrees()))), (reason, left.WorktreePath[(left.WorktreePath.LastIndexOf('/') + 1)..]));
        Assert.StartsWith("/home/me/.local/state/sicterm/worktrees/", left.WorktreePath);
    }

    [Fact]
    public async Task AWorktreeWithoutTheFolder_IsRefused_AndRemoved()
    {
        File.WriteAllText(_far.File("/home/me/repo/src/a.txt"), "a\n");
        Commit();
        Directory.CreateDirectory(_far.File("/home/me/repo/new/deep"));
        var refused = await RefusedAsync(() => Team.CreateWorktreeAsync("/home/me/repo/new/deep", "/home/me/repo/new/deep", "Builder", null), TeamRefusal.FolderNotAllowed);
        Assert.Contains("last commit", refused.Message);
        Assert.Empty(Worktrees());
        Assert.Equal("main", Branches());
        // On this PC the whole checkout is given in its place, as before.
        var here = TeamWorktrees.Create(_far.File("/home/me/repo/new/deep"), "Builder", Path.Combine(_far.Root, "temp"), Path.Combine(_far.Root, "data"));
        Assert.Equal(here.WorktreePath, here.WorkingDirectory);
    }

    [Theory]
    [InlineData("/home/me/a repo \n", "/home/me/a repo ")]
    [InlineData("/home/me/repo\n\n", "/home/me/repo\n")]
    [InlineData("/home/me/repo", "/home/me/repo")]
    public void APathGitPrints_LosesOnlyTheEndOfItsLine(string printed, string path) => Assert.Equal(path, TeamWorktrees.PathOf(printed));

    [Fact]
    public async Task ATrial_IsOfTheFolderAndTheOptionsTheStartHas_AndItsWorktreeGoesWhenItFails()
    {
        File.WriteAllText(_far.File("/home/me/repo/src/a.txt"), "a\n");
        Commit();
        var options = HostChildOptions.Check(UbuntuCodex with { Arguments = ["-c", "model_verbosity=low", "--search"] }, On("codex-ask", "--enable", "x", "--config=features.y=true"));
        var kept = new List<(TeamWorktree Tree, string Reason)>();
        Task<HostPlace> Prepare(string? role) => Team.PrepareAsync(options, Pane, "/home/me/repo/src", "/home/me/repo/src", role, null, "/mnt", (tree, reason) => kept.Add((tree, reason)));
        _side.Runs = words => Codex_(words);
        var place = await Prepare("Builder");
        Assert.Equal((place.Worktree!.WorkingDirectory, place.Worktree.WorkingDirectory), (place.Folder, Assert.Single(_side.RanIn)));
        Assert.EndsWith("/src", place.Folder);
        Assert.Equal(["sandbox", "-c", "model_verbosity=low", "--enable", "x", "--config=features.y=true", "-c", "approvals_reviewer=\"user\""], _side.Ran[0].Take(8));
        Assert.True((await Team.DropWorktreeAsync(place.Worktree)).Removed);
        // In the folder itself without one.
        Assert.Equal(("/home/me/repo/src", null), await Prepare(null) is var own ? (own.Folder, own.Worktree) : default);
        Assert.Equal("/home/me/repo/src", _side.RanIn[^1]);

        _side.Runs = words => Codex_(words, other: true);
        await RefusedAsync(() => Prepare("Builder"), TeamRefusal.ToolUnsupported);
        Assert.Contains("/worktrees/", _side.RanIn[^1]);
        Assert.Empty(Worktrees());
        Assert.Equal("main", Branches());
        Assert.Empty(kept);

        // One that stays all the same is told of, with why.
        _side.Runs = words => { File.WriteAllText(_far.File(_side.RanIn[^1] + "/left.txt"), "left\n"); return Codex_(words, other: true); };
        await RefusedAsync(() => Prepare("Builder"), TeamRefusal.ToolUnsupported);
        var (left, why) = Assert.Single(kept);
        Assert.Equal(_side.RanIn[^1], left.WorkingDirectory);
        Assert.StartsWith("Kept worktree: ", why);
        Assert.True(File.Exists(_far.File(left.WorkingDirectory + "/left.txt")));
    }

    [Theory]
    [InlineData("ext4", false, true)]
    [InlineData("ext4", true, true)]
    [InlineData("tmpfs", false, true)]
    [InlineData("tmpfs", true, false)]
    [InlineData("9p", false, false)]
    [InlineData("drvfs", true, false)]
    [InlineData("virtiofs", false, false)]
    [InlineData(null, false, false)]
    public void GitsFiles_AreKeptOnTheHostsOwnStorageAlone(string? system, bool destination, bool may)
    {
        Assert.Equal(may, StorageProblem(system, destination) is null);
        const string mounts = "22 1 8:32 / / rw,relatime shared:1 - ext4 /dev/sdc rw\n90 22 0:50 / /mnt/c rw,noatime - 9p C:\\134 rw,aname=drvfs\n91 22 0:51 / /odd rw master:1 propagate_from:2 - tmpfs none rw\nnot a mount";
        Assert.Equal(("ext4", "9p", "tmpfs", null), (LinuxAgentProbe.FileSystemOf(mounts, 22), LinuxAgentProbe.FileSystemOf(mounts, 90), LinuxAgentProbe.FileSystemOf(mounts, 91), LinuxAgentProbe.FileSystemOf(mounts, 7)));
    }

#pragma warning disable CA1416 // The rule itself asks nothing of Linux.
    private static string? StorageProblem(string? system, bool destination) => LinuxSide.StorageProblem("/x", system, destination);
#pragma warning restore CA1416

    // ---- whether it can run there ----

    /// <summary>Codex's sandbox as it would do with the trial's paths: what it lets be read, and written.</summary>
    private (byte[]?, string?) Codex_(IReadOnlyList<string> words, bool own = true, bool other = false, bool write = false, bool starts = true, bool wider = false, bool among = false, bool throughLink = false)
    {
        var (mine, beside, linked, written, everyones, mark) = (words[^7], words[^6], words[^5], words[^4], words[^3], words[^2]);
        const string briefs = "/home/me/.local/state/sicterm/briefs/", tasks = "/home/me/.local/state/sicterm/tasks/";
        // Its own as it will be told of it, and the other's both ways.
        Assert.StartsWith(tasks + Pane + "/trial-", mine);
        Assert.Matches("^" + tasks + "[0-9a-f]{32}/trial-", linked);
        Assert.Equal(new Uri("file://" + beside).AbsolutePath, new Uri("file://" + Followed(linked)).AbsolutePath);
        Assert.Matches("^" + briefs + "[0-9a-f]{32}/in/trial-", beside);
        Assert.DoesNotContain(Pane, beside);
        Assert.StartsWith(briefs + Pane + "/in/written-", written);
        Assert.StartsWith(briefs + "written-", everyones);
        // What Codex may do in any case, and leaves there.
        Directory.CreateDirectory(_side.File(briefs + Pane + "/.codex/deep"));
        File.WriteAllText(_side.File(briefs + Pane + "/.codex/deep/x"), "");
        if (among) File.WriteAllText(_side.File(everyones), "");
        if (!starts) return ("bwrap: No permissions to create new namespace\n"u8.ToArray(), null);
        if (write) File.WriteAllText(_side.File(written), "");
        string Read(string path, bool may) => may ? File.ReadAllText(_side.File(Followed(path))) : "";
        return (Encoding.UTF8.GetBytes(Read(mine, own) + "\n" + mark + "\n" + Read(beside, other) + Read(linked, throughLink) + "\n" + mark + "\n" + (wider ? "written " : "") + mark + "\n"), null);
    }

    [Fact]
    public async Task CodexStarts_OnlyWhereItsSandboxIsShownToHold()
    {
        var options = HostChildOptions.Check(UbuntuCodex, TeamProfiles.On(Ubuntu, TeamProfiles.Defaults(), Agents).First(profile => profile.Id == "codex-read-only"));
        Task<string> Check() => Team.CheckAsync(options, Pane, "/home/me/repo", "/mnt");
        _side.Runs = words => Codex_(words);
        Assert.Equal("/home/me/.local/state/sicterm/briefs", await Check());
        var words = Assert.Single(_side.Ran);
        // The options are those of a start, but for the profile's name.
        static IEnumerable<string> Unnamed(IEnumerable<string> words) => words.Select(word => System.Text.RegularExpressions.Regex.Replace(word, "sicterm-[0-9a-f]{32}", "*"));
        Assert.Equal(Unnamed(["sandbox", .. CodexConfinement.Options("read-only", "/home/me/.local/state/sicterm/briefs", Pane), "--"]), Unnamed(words.Take(8)));
        // One that only reads is tried in the folder itself; one that may write there, in SicTerm's own.
        Assert.StartsWith("/home/me/repo/.sicterm-trial-", words[^1]);
        await Team.CheckAsync(options with { Mode = "workspace-write" }, Pane, "/home/me/repo", "/mnt");
        Assert.StartsWith("/home/me/.local/state/sicterm/tasks/trial-", _side.Ran[^1][^1]);
        // Whatever else lets that one write around SicTerm's folder shows there.
        _side.Runs = words => Codex_(words, wider: true);
        Assert.Contains("write where workspace-write does not", (await RefusedAsync(() => Team.CheckAsync(options with { Mode = "workspace-write" }, Pane, "/home/me/repo", "/mnt"), TeamRefusal.ToolUnsupported)).Message);
        // Nothing of the trial stays.
        Assert.Empty(Links());
        Assert.Empty(Directory.EnumerateFileSystemEntries(_side.File("/home/me/.local/state/sicterm/briefs")));

        async Task Fails(Func<IReadOnlyList<string>, (byte[]?, string?)> runs, string says)
        {
            _side.Runs = runs;
            Assert.Contains(says, (await RefusedAsync(Check, TeamRefusal.ToolUnsupported)).Message);
            Assert.Empty(Directory.EnumerateFileSystemEntries(_side.File("/home/me/.local/state/sicterm/briefs")));
            Assert.Empty(Links());
        }
        await Fails(words => Codex_(words, starts: false), "did not start");
        await Fails(words => Codex_(words, own: false), "read its brief");
        await Fails(words => Codex_(words, other: true), "other sub-agents");
        await Fails(words => Codex_(words, throughLink: true), "other sub-agents");
        await Fails(words => Codex_(words, write: true), "write among its briefs");
        await Fails(words => Codex_(words, among: true), "write in the folder of every sub-agent's briefs");
        await Fails(words => Codex_(words, wider: true), "write where read-only does not");
        // A Codex that knows no such profile keeps nothing from the sub-agent; one that refuses it runs nothing.
        await Fails(words => Codex_(words, other: true, write: true, wider: true), "write where read-only does not");
        await Fails(_ => ("error: unknown configuration field `permissions`\n"u8.ToArray(), null), "did not start");
        await Fails(_ => (null, "did not end in time."), "did not end in time");
        await RefusedAsync(() => Team.CheckAsync(options with { Agent = UbuntuCodex with { Executable = "/mnt/c/codex" } }, Pane, "/home/me/repo", "/mnt"), TeamRefusal.Unavailable);
        await RefusedAsync(() => Team.CheckAsync(options with { Mode = "danger-full-access" }, Pane, "/home/me/repo", "/mnt"), TeamRefusal.ToolUnsupported);
        await RefusedAsync(() => Team.CheckAsync(options with { Agent = UbuntuAgy }, Pane, "/home/me/repo", "/mnt"), TeamRefusal.ToolUnsupported);
        // A folder that leads elsewhere by now is not tried at all.
        var tried = _side.Ran.Count;
        _side.Links["/home/me/repo"] = "/home/me";
        await RefusedAsync(Check, TeamRefusal.FolderNotAllowed);
        Assert.Equal(tried, _side.Ran.Count);
    }

    [Theory]
    [InlineData("/", "holds SicTerm's own")]
    [InlineData("/home", "holds SicTerm's own")]
    [InlineData("/home/me", "holds SicTerm's own")]
    [InlineData("/home/me/.local/state", "holds SicTerm's own")]
    [InlineData("/home/me/.local/state/sicterm", "holds SicTerm's own")]
    [InlineData("/home/me/.local/state/sicterm/tasks", "is SicTerm's own")]
    [InlineData("/home/me/.local/state/sicterm/limits", "is SicTerm's own")]
    [InlineData("/home/me/.local/state/sicterm/git-hooks", "is SicTerm's own")]
    [InlineData("/home/me/.local/state/sicterm/briefs/x", "is SicTerm's own")]
    [InlineData("/home/me/.local/state/sicterm/worktrees", "is SicTerm's own")]
    [InlineData("/home/me/.local/state/sicterm/worktrees-old", "is SicTerm's own")]
    [InlineData("/home/me/.local/state/sicterm/worktrees/repo-builder-1", null)]
    [InlineData("/home/me/.local/state/sicterm/worktrees/repo-builder-1/src", null)]
    [InlineData("/home/me/.local/state/sicterm-notes", null)]
    [InlineData("/home/me/.local/share", null)]
    [InlineData("/home/mel", null)]
    public async Task ACodexThatMayWrite_IsNotStartedWhereItsFolderMeetsSicTermsOwn(string folder, string? says)
    {
        Directory.CreateDirectory(_far.File(folder));
        _side.Runs = words => Codex_(words);
        var options = HostChildOptions.Check(UbuntuCodex, On("codex-ask"));
        // One that only reads may be started in any of them.
        await Team.CheckAsync(options with { Mode = "read-only" }, Pane, folder, "/mnt");
        var tried = _side.Ran.Count;
        var check = () => Team.CheckAsync(options with { Mode = "workspace-write" }, Pane, folder, "/mnt");
        if (says is null) { Assert.EndsWith("/briefs", await check()); return; }
        Assert.StartsWith("The folder " + folder + " " + says, (await RefusedAsync(check, TeamRefusal.FolderNotAllowed)).Message);
        Assert.Equal(tried, _side.Ran.Count);
    }

    [Theory]
    [InlineData("/home/me/.codex/config.toml", true, true)]
    [InlineData("/home/me/.codex/config.toml", false, false)]
    [InlineData("/etc/codex/config.toml", true, true)]
    [InlineData("/home/me/repo/src/.codex/config.toml", true, true)]
    // Read only once the user trusts the repository, so a trial that went well does not speak for it.
    [InlineData("/home/me/repo/.codex/config.toml", false, true)]
    // Above the repository, which Codex does not look at.
    [InlineData("/home/me/other/.codex/config.toml", true, false)]
    [InlineData("/home/.codex/config.toml", false, false)]
    public async Task SandboxModeInCodexsSettings_IsNamedInTheRefusal(string path, bool fails, bool named)
    {
        Directory.CreateDirectory(_far.File("/home/me/repo/.git"));
        _side.Texts[path] = "sandbox_mode = \"workspace-write\"\n";
        _side.Runs = words => Codex_(words, other: fails);
        var check = () => Team.CheckAsync(HostChildOptions.Check(UbuntuCodex, On("codex-ask")), Pane, "/home/me/repo/src", "/mnt");
        if (!fails && !named) { await check(); return; }
        var message = (await RefusedAsync(check, TeamRefusal.ToolUnsupported)).Message;
        Assert.Equal(named, message.Contains("sandbox_mode in " + path, StringComparison.Ordinal));
        Assert.Equal(fails, message.StartsWith("Codex's sandbox does not keep", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SettingsThatAreThereAndCannotBeReadWhole_RefuseTheStart()
    {
        Directory.CreateDirectory(_far.File("/home/me/repo/.git"));
        void There(string path) { Directory.CreateDirectory(Path.GetDirectoryName(_far.File(path))!); File.WriteAllText(_far.File(path), ""); }
        _side.Runs = words => Codex_(words);
        var codex = HostChildOptions.Check(UbuntuCodex, On("codex-ask"));
        // The user's own is part of the trial; a repository's is not, whatever the trial showed.
        There("/home/me/.codex/config.toml");
        await Team.CheckAsync(codex, Pane, "/home/me/repo", "/mnt");
        There("/home/me/repo/.codex/config.toml");
        Assert.StartsWith("/home/me/repo/.codex/config.toml could not be read whole", (await RefusedAsync(() => Team.CheckAsync(codex, Pane, "/home/me/repo", "/mnt"), TeamRefusal.ToolUnsupported)).Message);

        HostChildOptions claude = new(UbuntuClaude, [], null);
        await Team.CheckAsync(claude, Pane, "/home/me/repo", null);
        There("/home/me/repo/.claude/settings.json");
        Assert.StartsWith("/home/me/repo/.claude/settings.json could not be read whole", (await RefusedAsync(() => Team.CheckAsync(claude, Pane, "/home/me/repo", null), TeamRefusal.ToolUnsupported)).Message);
        _side.Texts["/home/me/repo/.claude/settings.json"] = "{}";
        await Team.CheckAsync(claude, Pane, "/home/me/repo", null);
    }

    [Theory]
    [InlineData("/home/me/.claude/settings.json", """{"disableAllHooks":true}""", false)]
    [InlineData("/home/me/repo/.claude/settings.local.json", "{ // off for now\n \"disableAllHooks\": true, }", false)]
    [InlineData("/etc/claude-code/managed-settings.json", """{"allowManagedHooksOnly":true}""", false)]
    [InlineData("/etc/claude-code/managed-settings.d/10-hooks.json", """{"disableAllHooks":true}""", false)]
    [InlineData("/home/me/.claude/settings.json", """{"allowManagedHooksOnly":true,"disableAllHooks":false}""", true)]
    [InlineData("/home/me/.claude/settings.json", "not json", true)]
    public async Task ClaudeCodeStarts_OnlyWhereItsHooksRun(string path, string text, bool starts)
    {
        _side.Texts[path] = text;
        var check = () => Team.CheckAsync(new(UbuntuClaude, [], null), Pane, "/home/me/repo", null);
        if (starts) { Assert.EndsWith("/briefs", await check()); return; }
        Assert.Contains(path, (await RefusedAsync(check, TeamRefusal.ToolUnsupported)).Message);
        Assert.Empty(_side.Ran);
    }

    [Theory]
    [InlineData("gitdir: /home/me/main/.git/worktrees/repo\n")]
    [InlineData("gitdir: ../main/.git/worktrees/repo\n")]
    public async Task ClaudeCodesOwnSettingsForAWorktree_AreThoseOfTheMainCheckout(string link)
    {
        File.WriteAllText(_far.File("/home/me/repo/.git"), link);
        _side.Texts["/home/me/repo/.git"] = link;
        _side.Texts["/home/me/main/.claude/settings.local.json"] = """{"disableAllHooks":true}""";
        Assert.Contains("/home/me/main/.claude/settings.local.json", (await RefusedAsync(() => Team.CheckAsync(new(UbuntuClaude, [], null), Pane, "/home/me/repo/src", null), TeamRefusal.ToolUnsupported)).Message);
    }

    [Theory]
    [InlineData("/home/me", "", null, "The folder /home/me holds")]
    [InlineData("/", "", null, "The folder / holds")]
    [InlineData("/home/me/.local/state/sicterm/briefs/x", "", null, "The folder /home/me/.local/state/sicterm/briefs/x holds")]
    [InlineData("/home/me/repo", "--add-dir /srv /home/me/.local --model opus", null, "The added folder /home/me/.local holds")]
    [InlineData("/home/me/repo", "--add-dir=~", null, "The added folder ~ holds")]
    [InlineData("/home/me/repo", "--add-dir ../../me", null, "The added folder ../../me holds")]
    [InlineData("/home/me/repo", "--add-dir /linked", null, "The added folder /linked holds")]
    [InlineData("/home/me/repo", "", """{"permissions":{"additionalDirectories":["/srv","~/.local/state"]}}""", "The added folder ~/.local/state in /home/me/.claude/settings.json holds")]
    [InlineData("/home/me/repo", "--add-dir /srv /home/mel ../lib", """{"permissions":{"additionalDirectories":["~/.local/state/other"]}}""", null)]
    public async Task ClaudeCode_IsNotStartedWhereItsFoldersHoldTheBriefs(string folder, string words, string? settings, string? says)
    {
        Directory.CreateDirectory(_far.File("/home/me/.local/state/sicterm/briefs/x"));
        _side.Links["/linked"] = "/home/me";
        if (settings is not null) _side.Texts["/home/me/.claude/settings.json"] = settings;
        var options = HostChildOptions.Check(UbuntuClaude, On("claude-ask", words.Split(' ', StringSplitOptions.RemoveEmptyEntries)));
        var check = () => Team.CheckAsync(options, Pane, folder, null);
        if (says is null) { Assert.EndsWith("/briefs", await check()); return; }
        Assert.StartsWith(says, (await RefusedAsync(check, TeamRefusal.FolderNotAllowed)).Message);
    }

    // ---- what it did ----

    private IChildReads Reads(string tool, Action<string>? found = null, string? path = null) => Team.ReadsOf(tool == "claude"
        ? new("", tool, "/home/me/.claude", Session, path, Brief, DateTimeOffset.UtcNow.AddMinutes(-5)) : new("", tool, "/home/me/.codex", null, path, LinkedBrief, DateTimeOffset.UtcNow.AddMinutes(-5)), found);
    private static readonly string LinkedBrief = "/home/me/.local/state/sicterm/tasks/" + Pane + "/reviewer-" + Nonce + ".md";
    private static readonly string Brief = "/home/me/.local/state/sicterm/briefs/" + Pane + "/in/reviewer-" + Nonce + ".md";

    /// <summary>A time of this PC's as a record there has it.</summary>
    private static string There(DateTimeOffset here) => here.AddTicks(Clock.Offset * TimeSpan.TicksPerMicrosecond).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
    private static string User(string text, DateTimeOffset at) => JsonSerializer.Serialize(new { type = "user", timestamp = There(at), message = new { role = "user", content = text } });
    private static string Reply(string id, string text, DateTimeOffset at) =>
        JsonSerializer.Serialize(new { type = "assistant", timestamp = There(at), message = new { model = "claude-fixture", id, role = "assistant", content = new[] { new { type = "text", text } } } });
    private void Record(string path, params string[] lines) { Directory.CreateDirectory(Path.GetDirectoryName(_far.File(path))!); File.AppendAllText(_far.File(path), string.Join("\n", lines) + "\n"); }
    private const string Transcript = "/home/me/.claude/projects/-home-me-repo/" + Session + ".jsonl";

    [Fact]
    public async Task WhetherATurnThereIsOver_IsReadFromItsTranscript()
    {
        var (reads, at) = (Reads("claude"), DateTimeOffset.UtcNow);
        // No transcript yet: not known.
        Assert.Null(await reads.OverAsync(at.AddSeconds(1)));
        Record(Transcript, User(Brief, at), Reply("msg_1", "Started the build.", at.AddSeconds(1)));
        Assert.Null(await reads.OverAsync(at.AddSeconds(1)));
        Record(Transcript, JsonSerializer.Serialize(new { type = "system", subtype = "turn_duration", timestamp = There(at.AddSeconds(1)) }));
        Assert.True(await reads.OverAsync(at.AddSeconds(1)));
        Record(Transcript, User("<task-notification>", at.AddSeconds(60)));
        Assert.False(await reads.OverAsync(at.AddSeconds(1)));
    }

    /// <summary>A pane that is no sub-agent, asked by its session alone whether its agent waits for an answer.</summary>
    [Fact]
    public async Task AQuestionInAPaneOfTheUsers_IsReadThere_ByItsSessionAlone()
    {
        var any = new TurnRecord("", TurnStatus.Working, DateTimeOffset.UtcNow);
        IChildReads Of(string tool, string home) => Team.ReadsOf(new("", tool, home, Session));
        string Rollout(string type, object payload) => JsonSerializer.Serialize(new { timestamp = There(DateTimeOffset.UtcNow), type, payload });
        var codex = Of("codex", "/home/me/.codex");
        Assert.Null(await codex.QuestionAsync(any));
        var path = "/home/me/.codex/sessions/2026/12/26/rollout-2026-12-26T09-00-00-" + Session + ".jsonl";
        Record(path, Rollout("session_meta", new { id = Session }), Rollout("event_msg", new { type = "task_started" }), Rollout("event_msg", new { type = "user_message", message = "Plan it" }),
            Rollout("response_item", new { type = "function_call", name = "request_user_input", call_id = "call_1", arguments = "{}" }));
        Assert.True(await codex.QuestionAsync(any));
        Record(path, Rollout("response_item", new { type = "function_call_output", call_id = "call_1", output = "{}" }), Rollout("event_msg", new { type = "task_complete", last_agent_message = "Planned." }));
        Assert.False(await codex.QuestionAsync(any));

        const string home = "/home/me/.gemini/antigravity-cli";
        var agy = Of("agy", home);
        Assert.Null(await agy.QuestionAsync(any));
        var file = TranscriptTail.AgyTranscript(_far.File(home), Session);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string Step(int index, string type, string? tool = null) => JsonSerializer.Serialize(new { step_index = index, source = "MODEL", type, content = "", created_at = "2026-12-20T10:00:00Z", tool_calls = tool is null ? null : new[] { new { name = tool } } });
        File.WriteAllText(file, Step(1, "PLANNER_RESPONSE", "ask_question") + "\n");
        Assert.True(await agy.QuestionAsync(any));
        File.AppendAllText(file, Step(2, "GENERIC") + "\n");
        Assert.False(await agy.QuestionAsync(any));
        // Not reached: an error, which is not that nothing is asked.
        _far.Live = false;
        await Assert.ThrowsAnyAsync<IOException>(() => codex.QuestionAsync(any));
    }

    [Fact]
    public async Task ClaudeCodesReply_IsReadFromItsOwnTranscript_WithTimesOfThisPC()
    {
        string? found = null;
        var reads = Reads("claude", path => found = path);
        Assert.Null(await reads.StandsAsync());
        Assert.Null(await reads.MarkedAsync(new(Nonce)));
        // No transcript to tell by yet, which is not that nothing is asked; with one, it is told.
        var working = new TurnRecord("turn_1", TurnStatus.Working, DateTimeOffset.UtcNow);
        Assert.Null(await reads.QuestionAsync(working));
        Assert.Null(TranscriptTail.QuestionKnown("claude", new(_far.File(Transcript)), null));
        Assert.Null(TranscriptTail.QuestionKnown("claude", new(_far.File(Transcript)), new("", 10)));
        Assert.False(TranscriptTail.QuestionOpen("claude", new(_far.File(Transcript))));
        var at = new DateTimeOffset(DateTimeOffset.UtcNow.Ticks / 10_000_000 * 10_000_000, TimeSpan.Zero);
        Record(Transcript, User("[From Codex (lead) #" + Nonce + "] Review.", at), Reply("m1", "Reviewed: fine.", at.AddSeconds(1)));
        var stand = await reads.StandsAsync();
        Assert.Equal(new FileInfo(_far.File(Transcript)).Length, stand!.Position);
        Assert.NotNull(stand.Stamp);
        Assert.Equal(Transcript, found);
        Assert.False(await reads.QuestionAsync(working));
        Assert.Equal(("Reviewed: fine.", "claude-fixture"), await reads.MarkedAsync(new(Nonce)) is { } marked ? (marked.Reply, marked.Model) : default);
        Assert.Equal(stand, (await reads.MarkedAsync(new(Nonce)))!.End);
        // By the host's own clock the reply is three minutes ahead of this.
        Assert.Equal(at.AddSeconds(1), (await reads.LastReplyAsync(at))!.At);
        Assert.Null(await reads.LastReplyAsync(at.AddSeconds(2)));
        Assert.Equal(["user", "assistant"], (await reads.MessagesAsync()).Select(message => message.Role));
        Assert.Equal(at, (await reads.MessagesAsync())[0].At);
        Record(Transcript, User("Something else.", at.AddSeconds(5)), Reply("m2", "Work of its own.", at.AddSeconds(6)));
        Assert.Equal("Work of its own.", (await reads.AfterAsync(new("", stand.Position!.Value, stand.Stamp)))!.Reply!.Text);
        Assert.Null(await reads.QuotaAsync(at, QuotaSuspicion.Stopped, noReply: false));

        // A path a hook names is only a hint: another session's, or a file elsewhere, is not read.
        var other = "/home/me/.claude/projects/-home-me-repo/11234567-89ab-4def-8123-456789abcdef.jsonl";
        Record(other, Reply("m9", "Another session's.", at));
        foreach (var named in new[] { other, "/home/me/secret.jsonl", "/home/me/.claude/projects/../../secret.jsonl" })
            Assert.DoesNotContain(await Reads("claude", path: named).MessagesAsync(), message => message.Text.Contains("Another session's", StringComparison.Ordinal));
        // Without the clocks' difference, or the bridge, nothing is known, which is not that there is nothing.
        _clock = null;
        await Assert.ThrowsAnyAsync<IOException>(() => reads.MarkedAsync(new(Nonce)));
        _clock = Clock;
        _far.CutAfter = 20;
        await Assert.ThrowsAnyAsync<IOException>(() => reads.MarkedAsync(new(Nonce)));
    }

    [Fact]
    public async Task AQuestionAnsweredThereBetweenTwoLooks_IsTold_WithTimesOfThisPC()
    {
        var at = new DateTimeOffset(DateTimeOffset.UtcNow.Ticks / 10_000_000 * 10_000_000, TimeSpan.Zero);
        var reads = Reads("claude");
        var working = new TurnRecord("turn_1", TurnStatus.Working, at);
        Record(Transcript, User("Review.", at.AddSeconds(-20)));
        var none = await reads.QuestionsAsync(working);
        Assert.Equal(((bool?)false, 0), (none.Open, none.Answered.Count));
        Record(Transcript,
            JsonSerializer.Serialize(new { type = "assistant", timestamp = There(at.AddSeconds(-4)), message = new { id = "m1", role = "assistant", content = new[] { new { type = "tool_use", id = "toolu_1", name = "AskUserQuestion", input = new { } } } } }),
            JsonSerializer.Serialize(new { type = "user", timestamp = There(at.AddSeconds(-2)), message = new { role = "user", content = new[] { new { type = "tool_result", tool_use_id = "toolu_1", content = "Both" } } } }));
        var read = await reads.QuestionsAsync(working);
        // By the host's own clock both are three minutes ahead of this.
        Assert.Equal(((bool?)false, new AnsweredQuestion(at.AddSeconds(-4), at.AddSeconds(-2))), (read.Open, Assert.Single(read.Answered)));
        Assert.True(read.TookKeyAt(at.AddSeconds(-3)));
        Assert.False(read.TookKeyAt(at.AddSeconds(3)));
        Assert.False(await reads.QuestionAsync(working));
    }

    [Fact]
    public async Task ACodexSessionThere_IsFoundAgainByItsPaneAndMarker_WithoutTheBriefsWholePath()
    {
        const string other = "21234567-89ab-4def-8123-456789abcdef";
        var at = DateTimeOffset.UtcNow;
        var record = SavedTeamTests.Record(UbuntuCodex, On("codex-ask"), "/home/me/repo") with { PaneId = Pane, Nonce = Nonce, StartedAt = at.AddMinutes(-5) };
        string Rollout(string session) => "/home/me/.codex/sessions/" + at.LocalDateTime.ToString("yyyy/MM/dd", System.Globalization.CultureInfo.InvariantCulture) + "/rollout-2026-12-22T09-00-00-" + session + ".jsonl";
        string Asks(string text) => JsonSerializer.Serialize(new { timestamp = There(at), type = "event_msg", payload = new { type = "user_message", message = text } });
        string Began(string brief) => Asks(TaskFiles.Pointer(brief, "Claude Code (lead)", "Reviewer"));
        // A history that is not there could not be looked through, which is not that it holds none.
        Assert.Equal(new(ChildFound.Unread), await Team.FindSessionAsync(record, "/home/me/.codex"));
        Record("/home/me/.codex/config.toml", "");
        Assert.Equal(new(ChildFound.Nothing), await Team.FindSessionAsync(record, "/home/me/.codex"));
        // Another pane's brief with the same marker, and one of this pane's with another.
        Record(Rollout(other), Began(LinkedBrief.Replace(Pane, new string('e', 32), StringComparison.Ordinal)));
        Record(Rollout("41234567-89ab-4def-8123-456789abcdef"), Began(LinkedBrief.Replace(Nonce, "zzzzzz", StringComparison.Ordinal)));
        // One that quotes it, and is given it later.
        Record(Rollout("51234567-89ab-4def-8123-456789abcdef"), Asks("Read " + LinkedBrief + "."), Began(LinkedBrief));
        Assert.Equal(new(ChildFound.Nothing), await Team.FindSessionAsync(record, "/home/me/.codex"));
        Record(Rollout(Session), Began(LinkedBrief));
        Assert.Equal(new(ChildFound.One, Session), await Team.FindSessionAsync(record, "/home/me/.codex"));
        // What each of them begins with, whoever it was for; one that is not there says nothing.
        Assert.Equal((true, Nonce), await Team.FirstMarkerAsync("/home/me/.codex", Session));
        Assert.Equal((true, "zzzzzz"), await Team.FirstMarkerAsync("/home/me/.codex", "41234567-89ab-4def-8123-456789abcdef"));
        Assert.Equal((true, null), await Team.FirstMarkerAsync("/home/me/.codex", "51234567-89ab-4def-8123-456789abcdef"));
        Assert.Equal((false, null), await Team.FirstMarkerAsync("/home/me/.codex", "91234567-89ab-4def-8123-456789abcdef"));
        Record(Rollout("31234567-89ab-4def-8123-456789abcdef"), Began(Brief));
        Assert.Equal(new(ChildFound.Several), await Team.FindSessionAsync(record, "/home/me/.codex"));
        // Without the clocks' difference nothing is known, which is not that there is none.
        _clock = null;
        await Assert.ThrowsAnyAsync<IOException>(() => Team.FindSessionAsync(record, "/home/me/.codex"));
    }

    [Fact]
    public async Task ARecordThatCannotBeRead_LeavesItUnknownWhetherAQuestionIsOpen()
    {
        var at = DateTimeOffset.UtcNow;
        var asks = JsonSerializer.Serialize(new { type = "assistant", timestamp = There(at), message = new { id = "m1", role = "assistant", content = new[] { new { type = "tool_use", id = "toolu_1", name = "AskUserQuestion", input = new { } } } } });
        var path = _far.File(Transcript);
        var reads = Reads("claude");
        Record(Transcript, User("Review.", at));
        var began = new FileInfo(path).Length;
        async Task<bool?> With(string rest, long? from = null)
        {
            using (var file = new FileStream(path, FileMode.Open)) file.SetLength(began);
            File.AppendAllText(path, rest);
            var turn = new TurnRecord("turn_1", TurnStatus.Working, at);
            return await reads.QuestionAsync(from is null ? turn : turn with { Expect = new(Nonce, from.Value) });
        }
        // In what is read of the file's end, and from where the turn began.
        foreach (var from in new long?[] { null, began })
        {
            Assert.False(await With("", from));
            Assert.False(await With(Reply("m1", "Working.", at) + "\n", from));
            // Still being written, and one that never will be right.
            Assert.Null(await With(asks[..^20], from));
            Assert.Null(await With("{\"type\":oops}\n" + Reply("m1", "Working.", at) + "\n", from));
            // A question that was seen is open, whatever follows it; the user's keys go by that.
            Assert.True(await With(asks + "\n{\"type\":", from));
        }
        // A read that begins inside a record passes over the rest of that one alone.
        Assert.False(await With(Reply("m1", "Working.", at) + "\n", began - 30));
        Assert.False(await With(Reply("m1", "Working.", at) + "\n", began - 1));
        Assert.Null(await With("{\"type\":oops}\n", began - 30));
        Assert.Null(await With("{\"type\":oops}\n", began - 1));
        await With(string.Concat(Enumerable.Range(0, 40).Select(i => Reply("m" + i, new string('x', 100), at) + "\n")));
        Assert.False(TranscriptTail.QuestionKnown("claude", new(path), null, tailBytes: 1000));
        // Elsewhere such a record is passed over, as before.
        await With(asks[..^20]);
        Assert.False(TranscriptTail.QuestionOpen("claude", new(path)));
    }

    [Fact]
    public async Task CodexsReply_IsReadFromTheRolloutThatBeganWithTheBrief()
    {
        static string Line(string type, object payload) => JsonSerializer.Serialize(new { timestamp = There(DateTimeOffset.UtcNow), type, payload });
        static string Typed(string text) => Line("event_msg", new { type = "item_completed", item = new { type = "UserMessage", content = new[] { new { type = "text", text } } } });
        static string Turn(string kind, string? last = null) => Line("event_msg", new { type = kind, last_agent_message = last });
        var day = "/home/me/.codex/sessions/" + DateTime.Now.ToString("yyyy'/'MM'/'dd") + "/rollout-2026-12-22T10-00-00-";
        string? found = null;
        var reads = Reads("codex", path => found = path);
        Record(day + "11234567-89ab-4def-8123-456789abcdef.jsonl", Turn("task_started"), Typed("[From Claude Code (lead) #zzzzzz] Other."), Turn("task_complete", "Not this one."));
        // The nonce alone, the brief named by an agent rather than asked for, or named in a later turn: another's session.
        Record(day + "21234567-89ab-4def-8123-456789abcdef.jsonl", Turn("task_started"), Typed("Look for " + Nonce + "."), Line("response_item", new { type = "function_call_output", call_id = "call_1", output = Brief }),
            Line("event_msg", new { type = "agent_message", message = "user_message " + Brief }), Turn("task_complete", "Seen."), Turn("task_started"), Typed("What is in " + Brief + "?"), Turn("task_complete", "A task."));
        // Cut off in its first turn, with no end of it, and resumed.
        Record(day + "31234567-89ab-4def-8123-456789abcdef.jsonl", Turn("task_started"), Typed("Something else."), Turn("task_started"), Typed("What is in " + Brief + "?"));
        Assert.Null(await reads.StandsAsync());
        // Quoted whole in a first request that is not it.
        Record(day + "51234567-89ab-4def-8123-456789abcdef.jsonl", Turn("task_started"), Typed("What is " + LinkedBrief + " about?"), Turn("task_complete", "A review."));
        Assert.Null(await reads.StandsAsync());
        // The same file by its own path is not what the sub-agent was given.
        Record(day + "41234567-89ab-4def-8123-456789abcdef.jsonl", Turn("task_started"), Typed("[From Claude Code (lead) -> Reviewer] Full brief at " + Brief + "; read it and follow its instructions."), Turn("task_complete", "Another."));
        Assert.Null(await reads.StandsAsync());
        // However much Codex writes before the first message.
        Record(day + Session + ".jsonl", Line("session_meta", new { id = Session, instructions = new string('x', 600_000) }), Turn("task_started"), Typed(TaskFiles.Pointer(LinkedBrief, "Claude Code (lead)", "Reviewer")),
            Line("response_item", new { type = "function_call", name = "request_user_input_async", call_id = "call_1", arguments = "{}" }), Line("response_item", new { type = "function_call_output", call_id = "call_1", output = "{\"accepted\":true}" }));
        var open = new TurnRecord("turn_1", TurnStatus.Working, DateTimeOffset.UtcNow) { Expect = new(Nonce) };
        Assert.True(await reads.QuestionAsync(open));
        Assert.Null((await reads.MarkedAsync(new(Nonce)))!.Reply);
        Record(day + Session + ".jsonl", Typed("<send_user_message_question_reply>\n[{\"answer\":\"Both\"}]"), Turn("task_complete", "Two findings."));
        Assert.False(await reads.QuestionAsync(open));
        Assert.Equal(("Two findings.", true), await reads.MarkedAsync(new(Nonce)) is { } marked ? (marked.Reply, marked.Closed) : default);
        Assert.EndsWith(Session + ".jsonl", found);
        Assert.Null(await reads.QuotaAsync(DateTimeOffset.UtcNow.AddMinutes(-1), QuotaSuspicion.Error, noReply: false));
        var resets = new DateTimeOffset(DateTimeOffset.UtcNow.Ticks / 10_000_000 * 10_000_000, TimeSpan.Zero).AddHours(2);
        Record(day + Session + ".jsonl", Line("event_msg", new { type = "token_count", rate_limits = new { limit_id = "codex", primary = new { used_percent = 100.0, window_minutes = 300, resets_at = resets.ToUnixTimeSeconds() } } }));
        Assert.Equal(new QuotaStop(QuotaSource.Limits, "chatgpt:all", resets), await reads.QuotaAsync(DateTimeOffset.UtcNow.AddMinutes(-1), QuotaSuspicion.Error, noReply: false));
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    public async Task TheRequestsOfARecord_AreFoundThere_ByTheConversationItNames(string tool)
    {
        var at = DateTimeOffset.UtcNow;
        string Event(object payload) => JsonSerializer.Serialize(new { timestamp = There(at), type = "event_msg", payload });
        string[] Asked(string text) => tool == "claude" ? [User(text, at)] : [Event(new { type = "task_started" }), Event(new { type = "user_message", message = text })];
        string[] Answered(string text) => tool == "claude" ? [Reply("m" + text.Length, text, at), Stopped(at)] : [Event(new { type = "task_complete", last_agent_message = text })];
        var path = tool == "claude" ? Transcript : "/home/me/.codex/sessions/2026/12/22/rollout-2026-12-22T10-00-00-" + Session + ".jsonl";
        string? found = null;
        // Neither the brief it began with nor when it was started is known any more.
        var reads = Team.ReadsOf(new("", tool, "/home/me/." + tool, Session), where => found = where);
        SavedTurn[] turns = [new(1, TurnStatus.Working, Nonce, at), new(2, TurnStatus.Working, "q2w3e4", at)];
        Assert.Null(await reads.RejoinAsync(turns));
        if (tool == "codex") Record(path, JsonSerializer.Serialize(new { timestamp = There(at), type = "session_meta", payload = new { id = Session } }));
        Record(path, [.. Asked("[From Codex (lead) #" + Nonce + "] Review."), .. Answered(new string('x', 200_000)), .. Asked("[From Codex (lead) #q2w3e4] And the lexer."), .. Answered("Fine.")]);
        var read = (await reads.RejoinAsync(turns))!;
        Assert.Equal((true, false, path), (read.Asked, read.ByHand, found));
        Assert.Equal(await reads.StandsAsync(), read.Stands);
        // As long as a line can hold, and it says so.
        Assert.EndsWith("longer than SicTerm passes on]", read.Turns[0].Reply);
        Assert.Equal((2, "Fine.", true), (read.Turns[1].Number, read.Turns[1].Reply, read.Turns[1].Ended));
        Record(path, Asked("Something of the user's."));
        Assert.True((await reads.RejoinAsync(turns))!.ByHand);
        // A distribution that does not answer says nothing.
        _clock = null;
        await Assert.ThrowsAnyAsync<IOException>(() => reads.RejoinAsync(turns));
    }

    [Fact]
    public async Task AHelperOfAnEarlierVersion_IsNamedAsTheReason()
    {
        SavedTurn[] turns = [new(1, TurnStatus.Working, Nonce, DateTimeOffset.UtcNow)];
        IChildReads Answering(HostReply reply) => new TeamHost(new Says(JsonSerializer.Serialize(reply, JsonSerializerOptions.Web)), Ubuntu, _ => Task.FromResult<BridgeClockSample?>(Clock)).ReadsOf(new("", "claude", "/home/me/.claude", Session));
        // Its words for any question it does not know.
        var old = await Assert.ThrowsAsync<OldHelperException>(() => Answering(new("Not something SicTerm asks.")).RejoinAsync(turns));
        Assert.Contains("helper in Ubuntu is an earlier version", old.Reason);
        Assert.IsNotType<OldHelperException>(await Assert.ThrowsAnyAsync<IOException>(() => Answering(new("The file is in use.")).RejoinAsync(turns)));
        TeamHost Says(string problem) => new(new Says(JsonSerializer.Serialize(new HostReply(problem), JsonSerializerOptions.Web)), Ubuntu, _ => Task.FromResult<BridgeClockSample?>(Clock));
        await Assert.ThrowsAsync<OldHelperException>(() => Says("Not something SicTerm asks.").FirstMarkerAsync("/home/me/.codex", Session));
        Assert.IsNotType<OldHelperException>(await Assert.ThrowsAnyAsync<IOException>(() => Says("The file is in use.").FirstMarkerAsync("/home/me/.codex", Session)));
        // Nor does it say whether a turn failed, as it tells where the transcript stands, which keeps no reply from being looked for.
        Assert.Null(await Answering(new() { Child = new("/home/me/.claude/projects/p/" + Session + ".jsonl") { Position = 10 } }).FailureAsync());
        await Assert.ThrowsAnyAsync<IOException>(() => Answering(new("The file is in use.")).FailureAsync());
    }

    [Theory]
    [InlineData("usage_limit_exceeded", TurnStatus.Quota)]
    [InlineData("unauthorized", TurnStatus.Error)]
    public async Task ACodexTurnThatFailedThere_EndsByItsRollout_WithTheResetOfItsPlan(string info, TurnStatus status)
    {
        static string Line(object payload) => JsonSerializer.Serialize(new { timestamp = There(DateTimeOffset.UtcNow), type = "event_msg", payload });
        static string Typed(string text) => Line(new { type = "item_completed", item = new { type = "UserMessage", content = new[] { new { type = "text", text } } } });
        string Ended() => Line(new { type = "task_complete", last_agent_message = (string?)null, error = new { message = "It stopped.", codex_error_info = info } });
        var path = "/home/me/.codex/sessions/" + DateTime.Now.ToString("yyyy'/'MM'/'dd") + "/rollout-2026-12-22T10-00-00-" + Session + ".jsonl";
        var resets = new DateTimeOffset(DateTimeOffset.UtcNow.Ticks / 10_000_000 * 10_000_000, TimeSpan.Zero).AddHours(2);
        var reads = Reads("codex");
        ChildTurns New() { var turns = new ChildTurns(TurnSignal.StatusAndTranscript); turns.Begin(new TurnExpectation(Nonce)); turns.Reported(ProgramState.Working); return turns; }
        var (open, held) = (New(), New());
        // Past what the clocks may be apart: a reading counts only when it is certain to be the turn's.
        await Task.Delay(20);
        Task<string?> Look(ChildTurns turns) => TurnFailure.TakeAsync(reads, turns, turns.Current!, turns.EndGeneration);
        Record(path, Line(new { type = "task_started" }), Typed(TaskFiles.Pointer(LinkedBrief, "Claude Code (lead)", "Reviewer")),
            Line(new { type = "token_count", rate_limits = new { limit_id = "codex", primary = new { used_percent = 95.0, window_minutes = 300, resets_at = resets.ToUnixTimeSeconds() } } }));
        Assert.Null(await Look(open));
        Record(path, Ended());
        Assert.NotNull(await Look(open));
        Assert.Equal((status, status == TurnStatus.Quota ? new QuotaStop(QuotaSource.Log, "chatgpt:all", resets) : null), (open.Current!.Status, open.Current.Quota));
        // One handed back, and what it wrote since: for a turn of its own, and after a request of the user's.
        held.TakeOver();
        held.HandBack();
        Assert.NotNull(await Look(held));
        Assert.Equal(status, held.Current!.Status);
        var stand = (await reads.StandsAsync())!;
        var again = New();
        again.TakeOver();
        again.UserSubmitted();
        await Task.Delay(20);
        Record(path, Line(new { type = "task_started" }), Typed("Again."), Ended());
        Assert.True(await reads.AfterAsync(new("", stand.Position!.Value, stand.Stamp)) is { Failure: not null, Began: true });
        again.HandBack();
        var takeover = (await reads.TakeoverAsync(again, again.Current!.Expect!))!;
        Assert.Equal(("Again.", true), (Assert.Single(takeover.HandedBack.Requests).Text, takeover.HandedBack.Failure is not null));
    }

    [Fact]
    public async Task AHandBack_IsJudgedByTheUsersOwnTimes()
    {
        var time = new ManualTime();
        var turns = new ChildTurns(TurnSignal.StopHook, time.GetUtcNow);
        var turn = turns.Begin(new TurnExpectation(Nonce));
        turns.Reported(ProgramState.Working);
        time.Advance(TimeSpan.FromSeconds(10));
        turns.TakeOver();
        time.Advance(TimeSpan.FromSeconds(10));
        turns.UserSubmitted();
        var sent = time.GetUtcNow();
        time.Advance(TimeSpan.FromSeconds(10));
        Record(Transcript, User("[From Codex (lead) #" + Nonce + "] Review.", sent.AddSeconds(-19)), User("Look at the lexer too.", sent.AddSeconds(1)), Reply("m1", "Both reviewed.", sent.AddSeconds(3)));
        turns.HandBack();
        var expect = turns.Current!.Expect!;
        var there = await Reads("claude").TakeoverAsync(turns, expect);
        Assert.NotEmpty(turns.Submitted());
        Assert.Equal(["Look at the lexer too."], there!.HandedBack.Requests.Select(request => request.Text));
        Assert.Equal(sent.AddSeconds(1), there.HandedBack.Requests[0].At);
        Assert.Equal("Both reviewed.", there.HandedBack.Reply);
        // The turn checks the requests against the user's own once more, by this PC's clock.
        var handed = there.HandedBack;
        Assert.True(turns.TryEndRedirected(turn, turns.EndGeneration, handed.Reply, handed.Model, handed.Requests, closed: true));
    }

    /// <summary>
    /// What Claude Code writes when the user's message comes before it has written anything of the lead's: both are asked at once, and one reply
    /// answers both, so nothing stands between them.
    /// </summary>
    private static string[] FoldedIn(DateTimeOffset at, bool answered = true) =>
    [
        User("[From PowerShell (lead) #" + Nonce + "] Count to three.", at.AddMilliseconds(93)),
        Note("api-request", at.AddMilliseconds(186)),
        JsonSerializer.Serialize(new { type = "queue-operation", operation = "enqueue", timestamp = There(at.AddMilliseconds(619)), content = "Name a color." }),
        Note("queue-operation", at.AddMilliseconds(639)),
        JsonSerializer.Serialize(new { type = "user", timestamp = There(at.AddMilliseconds(659)), promptSource = "queued", origin = new { kind = "human" }, message = new { role = "user", content = "Name a color." } }),
        Note("api-request", at.AddMilliseconds(693)),
        .. answered ? new[]
        {
            JsonSerializer.Serialize(new { type = "assistant", timestamp = There(at.AddMilliseconds(2032)), message = new { id = "m1", model = "claude-fixture", role = "assistant", stop_reason = "end_turn", content = new[] { new { type = "thinking", thinking = "" } } } }),
            JsonSerializer.Serialize(new { type = "assistant", timestamp = There(at.AddMilliseconds(3247)), message = new { id = "m1", model = "claude-fixture", role = "assistant", stop_reason = "end_turn", content = new[] { new { type = "text", text = "1 2 3. Blue." } } } }),
            Stopped(at.AddMilliseconds(3734)), Note("system", at.AddMilliseconds(3734), "turn_duration")
        } : []
    ];

    /// <summary>The lead's message, the user's own right after it, and the hand-back ten seconds later; read and settled as SicTerm does.</summary>
    /// <param name="entered">Whether the user's Enter was seen.</param>
    /// <param name="live">Whether the Stop hook reached SicTerm, rather than running with the bridge down.</param>
    private async Task<WaitAnswer> HandedBackAsync(DateTimeOffset at, bool far, bool live, bool entered, params string[] records)
    {
        var now = at;
        var turns = new ChildTurns(TurnSignal.StopHook, () => now);
        var turn = turns.Begin(new TurnExpectation(Nonce));
        now = at.AddMilliseconds(150);
        turns.Reported(ProgramState.Working);
        now = at.AddMilliseconds(500);
        Assert.Equal(InputOutcome.TakeOver, turns.UserInput());
        now = at.AddMilliseconds(600);
        if (entered) turns.UserSubmitted();
        Record(Transcript, records);
        now = at.AddMilliseconds(3734);
        turns.Reported(ProgramState.Idle);
        if (live) Assert.True(turns.StopHookFired(now));
        now = at.AddSeconds(10);
        turns.HandBack();
        var expect = turns.Current!.Expect!;
        var ran = await Team.StopHookRanAsync(new("", "claude", "/home/me/.claude", Session, null, Brief, at.AddSeconds(-30)));
        if (!live && ran is { } lost) Assert.True(turns.StopHookFound(lost, turns.EndGeneration));
        var read = far ? await Reads("claude").TakeoverAsync(turns, expect) : turns.ReadTakeover("claude", new(_far.File(Transcript)), expect);
        var generation = turns.EndGeneration;
        if (read!.HandedBack is { Requests.Count: > 0 } handed) turns.TryEndRedirected(turn, generation, handed.Reply, handed.Model, handed.Requests, handed.Closed);
        else if (read.Marked.Aborted || read.Marked.Superseded) turns.TryAbandon(turn, generation);
        Assert.Single(turns.Turns);
        return turns.Answer(turn);
    }

    /// <summary>A minute ago, to the second, as Claude Code's own times are held against now.</summary>
    private static DateTimeOffset AMinuteAgo() => new DateTimeOffset(DateTimeOffset.UtcNow.Ticks / 10_000_000 * 10_000_000, TimeSpan.Zero).AddSeconds(-60);

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AUsersMessageFoldedIntoTheLeadsTurn_ComesBackWithTheOneReplyToBoth(bool far, bool live)
    {
        var there = AMinuteAgo();
        // Read on this PC, the transcript's times are taken as they stand.
        var at = far ? there : there.AddTicks(Clock.Offset * TimeSpan.TicksPerMicrosecond);
        // What came later is another's: neither its words nor its reply are this turn's. After it, a lost Stop is not known any more.
        string[] later = [User("Something else.", there.AddSeconds(20)), Reply("m2", "A later answer.", there.AddSeconds(21))];
        foreach (var after in live ? new[] { [], later } : [[]])
        {
            if (File.Exists(_far.File(Transcript))) File.Delete(_far.File(Transcript));
            var answer = await HandedBackAsync(at, far, live, entered: true, [.. FoldedIn(there), .. after]);
            Assert.Equal((WaitAnswer.Done, TurnTakeover.Redirected, "1 2 3. Blue."), (answer.Status, answer.Takeover, answer.Reply));
            Assert.Equal(["Name a color."], answer.UserMessages!);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AUsersMessageFoldedIntoTheLeadsTurn_WithNoEnterSeen_IsNobodysWords(bool live)
    {
        var at = AMinuteAgo();
        var answer = await HandedBackAsync(at, far: true, live, entered: false, FoldedIn(at));
        Assert.Equal((WaitAnswer.Interrupted, WaitAnswer.NoReply, TurnTakeover.Assisted, null), (answer.Status, answer.Kind, answer.Takeover, answer.Reply));
        Assert.Null(answer.UserMessages);
    }

    [Fact]
    public async Task AUsersMessageFoldedIntoTheLeadsTurn_AndNeverAnswered_BringsNoReply()
    {
        var at = AMinuteAgo();
        // No end is known of it: it stays open.
        Assert.Equal(WaitAnswer.StillWorking, (await HandedBackAsync(at, far: true, live: false, entered: true, FoldedIn(at, answered: false))).Status);
        // Cut short with Esc, and a later turn's reply is not its own.
        File.Delete(_far.File(Transcript));
        string[] cut = [.. FoldedIn(at, answered: false), User("[Request interrupted by user]", at.AddSeconds(2))];
        foreach (var records in new[] { cut, [.. cut, User("Something else.", at.AddSeconds(20)), Reply("m2", "A later answer.", at.AddSeconds(21))] })
        {
            if (File.Exists(_far.File(Transcript))) File.Delete(_far.File(Transcript));
            var answer = await HandedBackAsync(at, far: true, live: false, entered: true, records);
            Assert.Equal((WaitAnswer.Interrupted, WaitAnswer.NoReply, TurnTakeover.Redirected, null), (answer.Status, answer.Kind, answer.Takeover, answer.Reply));
        }
        // Cut short before any message of the user's.
        File.Delete(_far.File(Transcript));
        var alone = await HandedBackAsync(at, far: true, live: false, entered: false, FoldedIn(at)[0], User("[Request interrupted by user]", at.AddSeconds(2)));
        Assert.Equal((WaitAnswer.Interrupted, WaitAnswer.NoReply, TurnTakeover.Assisted, null), (alone.Status, alone.Kind, alone.Takeover, alone.Reply));
    }

    // ---- when it said so ----

    private static readonly DateTimeOffset Noon = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AHooksTime_IsTheEarliestItCanHaveBeen_AndIsNeverStretched()
    {
        // Three minutes ahead, known within 2 ms.
        DateTimeOffset? At(DateTimeOffset here, BridgeClockSample? sample, DateTimeOffset? now = null) => HostHookTime.Earliest(here.AddMinutes(3), sample, Noon, now ?? here);
        var fired = Noon.AddSeconds(30);
        Assert.Equal(fired.AddMilliseconds(-2), At(fired, Clock));
        Assert.Null(At(fired, null));
        // Before the start, or so near it that it may have been.
        Assert.Null(At(Noon.AddMilliseconds(1), Clock));
        Assert.NotNull(At(Noon.AddMilliseconds(2), Clock));
        // Ahead of now by all a hook here may be, and what is not known of the clocks takes from that.
        var ahead = Noon.AddSeconds(30) + ChildTurns.HookClockSkew;
        Assert.NotNull(At(ahead.AddMilliseconds(-2), Clock, Noon.AddSeconds(30)));
        Assert.Null(At(ahead.AddMilliseconds(-1), Clock, Noon.AddSeconds(30)));
        // A clock hardly known puts every hook outside.
        Assert.Null(At(fired, new(180_000_000, 60_000_000)));
        // Off the ends of time.
        Assert.Null(HostHookTime.Earliest(DateTimeOffset.MinValue, Clock, DateTimeOffset.MinValue, Noon));
        Assert.Null(HostHookTime.Earliest(DateTimeOffset.MaxValue, new(long.MinValue, 4000), DateTimeOffset.MinValue, DateTimeOffset.MaxValue - TimeSpan.FromMinutes(1)));
    }

    /// <summary>Claude Code's own record of the hooks it ran as a turn ended.</summary>
    private static string Stopped(DateTimeOffset at, string command = "'/home/me/.local/lib/sicterm/sic' hook stop", int took = 40, bool prevented = false) => JsonSerializer.Serialize(new
    {
        type = "system", subtype = "stop_hook_summary", isSidechain = false, timestamp = There(at), hookCount = 2,
        hookInfos = new object[] { new { command = "say done", durationMs = 5 }, new { command, durationMs = took } }, preventedContinuation = prevented
    });
    private static string Note(string type, DateTimeOffset at, string? subtype = null, bool side = false) => JsonSerializer.Serialize(new { type, subtype, isSidechain = side, timestamp = There(at) });

    [Fact]
    public async Task AStopWhoseReportWasLost_IsToldByClaudeCodesOwnRecordOfIt()
    {
        var now = DateTimeOffset.UtcNow;
        var at = new DateTimeOffset(now.Ticks / 10_000_000 * 10_000_000, TimeSpan.Zero).AddSeconds(-60);
        var who = new ChildAsk("", "claude", "/home/me/.claude", Session, null, Brief, at.AddSeconds(-30));
        Task<DateTimeOffset?> Look(ChildAsk? ask = null) => Team.StopHookRanAsync(ask ?? who);
        Assert.Null(await Look());
        string[] turn = [User("[From Codex (lead) #" + Nonce + "] Review.", at), Reply("m1", "Reviewed: fine.", at.AddSeconds(1))];
        async Task<DateTimeOffset?> With(params string[] after)
        {
            if (File.Exists(_far.File(Transcript))) File.Delete(_far.File(Transcript));
            Record(Transcript, [.. turn, .. after]);
            return await Look();
        }
        // A reply alone is no end.
        Assert.Null(await With());
        // The earliest it can have begun: by the time it took, and by what is not known of the clocks.
        var began = at.AddSeconds(2).AddMilliseconds(-42);
        Assert.Equal(began, await With(Stopped(at.AddSeconds(2))));
        Assert.Equal(began, await With(Stopped(at.AddSeconds(2)), Note("system", at.AddSeconds(2), "turn_duration"), Note("file-history-snapshot", at), Note("system", at.AddSeconds(9), "away_summary"), Note("assistant", at.AddSeconds(9), side: true)));
        // Claude Code's copy of its prompt comes with a reply and says nothing after it; what follows that still counts.
        string Attached(string kind) => JsonSerializer.Serialize(new { type = "attachment", isSidechain = false, timestamp = There(at.AddSeconds(2)), attachment = new { type = kind } });
        Assert.Equal(began, await With(Stopped(at.AddSeconds(2)), Attached("prompt_snapshot")));
        Assert.Null(await With(Stopped(at.AddSeconds(2)), Attached("queued_command")));
        Assert.Null(await With(Stopped(at.AddSeconds(2)), Attached("prompt_snapshot"), User("And the lexer.", at.AddSeconds(3))));
        // Anything of the session's after it, or a hook that is not SicTerm's, and it is not known.
        foreach (var later in new[] { User("And the lexer.", at.AddSeconds(3)), Reply("m2", "One more thing.", at.AddSeconds(3)), Note("attachment", at.AddSeconds(3)), Note("queue-operation", at.AddSeconds(3)), Note("system", at.AddSeconds(3), "api_error"), Note("system", at.AddSeconds(3), "compact_boundary"), "{\"type\":" })
            Assert.Null(await With(Stopped(at.AddSeconds(2)), later));
        Assert.Null(await With(Stopped(at.AddSeconds(2), "/usr/bin/true")));
        Assert.Null(await With(Stopped(at.AddSeconds(2), "'/home/me/.local/lib/sicterm/sic' hook stop-failure")));
        Assert.Null(await With(Stopped(at.AddSeconds(2), prevented: true)));
        // Before the start; and without the clocks' difference, the bridge, or for an agent that has no such hook.
        Assert.Null(await With(Stopped(at.AddSeconds(-31))));
        Assert.NotNull(await With(Stopped(at.AddSeconds(2))));
        Assert.Null(await Look(who with { Tool = "codex" }));
        _clock = null;
        Assert.Null(await Look());
        _clock = Clock;
        _far.Live = false;
        Assert.Null(await Look());
    }

    [Fact]
    public void ALostStop_EndsATurn_OnlyWhenTheAgentRestsAndNothingChangedMeanwhile()
    {
        var time = new ManualTime();
        var turns = new ChildTurns(TurnSignal.StopHook, time.GetUtcNow);
        Assert.False(turns.StopMissing);
        DateTimeOffset Tick() { time.Advance(TimeSpan.FromSeconds(1)); return time.GetUtcNow(); }
        var before = Tick();
        Tick();
        turns.Begin(new TurnExpectation(Nonce));
        // At work, whatever the transcript shows.
        turns.Reported(ProgramState.Working);
        Assert.False(turns.StopMissing);
        Assert.False(turns.StopHookFound(Tick(), turns.EndGeneration));
        turns.Reported(ProgramState.Idle);
        Assert.True(turns.StopMissing);
        Assert.False(turns.EndPending);
        // An earlier turn's, and one read before the agent worked on.
        Assert.False(turns.StopHookFound(before, turns.EndGeneration));
        var read = turns.EndGeneration;
        turns.Reported(ProgramState.Working);
        turns.Reported(ProgramState.Idle);
        Assert.False(turns.StopHookFound(Tick(), read));
        Assert.False(turns.EndPending);
        Assert.True(turns.StopHookFound(Tick(), turns.EndGeneration));
        // From here on it is as if it had been reported: the reply still has to be read.
        Assert.True(turns.EndPending);
        Assert.Equal(TurnStatus.Working, turns.Current!.Status);
        Assert.False(turns.StopMissing);
        Assert.False(turns.StopHookFound(Tick(), turns.EndGeneration));
        // Reopened at a hand-back, its transcript is read for what happened meanwhile, and the Stop can be missing all the same: both are looked for.
        var taken = new ChildTurns(TurnSignal.StopHook, time.GetUtcNow);
        var turn = taken.Begin(new TurnExpectation(Nonce));
        taken.Reported(ProgramState.Working);
        taken.TakeOver();
        taken.Reported(ProgramState.Idle);
        taken.HandBack();
        Assert.True(taken.Reopened(turn));
        Assert.Equal((true, true, false), (taken.Settling, taken.StopMissing, taken.EndPending));
        Assert.True(taken.StopHookFound(Tick(), taken.EndGeneration));
        Assert.Equal((true, false, true), (taken.Settling, taken.StopMissing, taken.EndPending));
        // Another agent's turns end by no hook.
        var codex = new ChildTurns(TurnSignal.StatusAndTranscript, time.GetUtcNow);
        codex.Begin(new TurnExpectation(Nonce));
        codex.Reported(ProgramState.Working);
        codex.Reported(ProgramState.Idle);
        Assert.False(codex.StopMissing);
    }

    [Fact]
    public void AHookOfAnEarlierTurn_NeverEndsALaterOne_WhateverTheHostsClockShows()
    {
        foreach (var offset in new[] { -3_600_000_000L, -1_000, 0, 180_000_000, 86_400_000_000 })
        {
            var (time, sample) = (new ManualTime(), new BridgeClockSample(offset, 4_000));
            var launched = time.GetUtcNow();
            DateTimeOffset There(DateTimeOffset here) => here.AddTicks(offset * TimeSpan.TicksPerMicrosecond);
            var turns = new ChildTurns(TurnSignal.StopHook, time.GetUtcNow);
            time.Advance(TimeSpan.FromSeconds(1));
            turns.Begin(new TurnExpectation(Nonce));
            turns.Reported(ProgramState.Working);
            time.Advance(TimeSpan.FromSeconds(1));
            var early = There(time.GetUtcNow());
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(TurnEndResult.Ended, turns.End(turns.Current!.Id, byUser: true));
            turns.Reported(ProgramState.Idle);
            time.Advance(TimeSpan.FromSeconds(1));
            turns.Begin(new TurnExpectation("r7s8tu"));
            turns.Reported(ProgramState.Working);
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.False(HostHookTime.Earliest(early, sample, launched, time.GetUtcNow()) is { } late && turns.StopHookFired(late));
            Assert.True(HostHookTime.Earliest(There(time.GetUtcNow()), sample, launched, time.GetUtcNow()) is { } now && turns.StopHookFired(now));
        }
    }

    [Fact]
    public async Task CodexYolo_IsStartedWithNoTrial_AndWithNoSandboxsOptions()
    {
        var profile = TeamProfiles.On(Ubuntu, TeamProfiles.Merge(null, yolo: true), Agents).First(item => item.Id == "codex-yolo");
        var options = HostChildOptions.Check(UbuntuCodex, profile, yolo: true);
        // Nothing of it would hold: it is not tried.
        _side.Runs = words => Codex_(words, starts: false);
        const string briefs = "/home/me/.local/state/sicterm/briefs";
        Assert.Equal(briefs, await Team.CheckAsync(options, Pane, "/home/me/repo", "/mnt"));
        Assert.Empty(_side.Ran);
        Assert.DoesNotContain(options.For(briefs, Pane), word => word.Contains("sandbox_mode", StringComparison.Ordinal) || word.Contains("default_permissions", StringComparison.Ordinal));
        Assert.Contains("--dangerously-bypass-approvals-and-sandbox", options.For(briefs, Pane));
        // Any other is tried as ever, YOLO on or off.
        var ask = HostChildOptions.Check(UbuntuCodex, TeamProfiles.On(Ubuntu, TeamProfiles.Defaults(), Agents).First(item => item.Id == "codex-ask"), yolo: true);
        await RefusedAsync(() => Team.CheckAsync(ask, Pane, "/home/me/repo", "/mnt"), TeamRefusal.ToolUnsupported);
        Assert.NotEmpty(_side.Ran);
    }

    // ---- started again ----

    [Fact]
    public async Task ASubAgentStartedAgain_IsTriedInItsFolderFirst_WithTheLimitsItHad()
    {
        const string repo = "/home/me/repo";
        var profile = TeamProfiles.On(Ubuntu, TeamProfiles.Defaults(), Agents).First(item => item.Id == "codex-read-only");
        var bare = new Sic.Core.State.SavedPane(Pane, UbuntuCodex.Id, "Builder", repo, UbuntuCodex.HistoryDirectory, Session, Host: Ubuntu);
        var pane = bare with { Team = SavedTeam.AtStart(bare, Other, new("claude", Session, @"C:\h\claude"), UbuntuCodex, profile, null, repo, Nonce, DateTimeOffset.UtcNow) };
        // Settings gives it everything by now.
        var resume = TeamResume.Of(pane, UbuntuCodex with { Arguments = ["--sandbox", "danger-full-access"] }, TeamProfiles.Defaults(), SavedTeamTests.Open(pane))!;
        _side.Runs = words => Codex_(words);
        var place = await resume.PrepareAsync(pane, Team, "/mnt");
        Assert.Equal((repo, "/home/me/.local/state/sicterm/briefs", "read-only"), (place.Folder, place.Briefs, place.Options.Mode));
        Assert.Equal(repo, Assert.Single(_side.RanIn));
        Assert.DoesNotContain("danger-full-access", _side.Ran[0]);
        Assert.DoesNotContain("danger-full-access", resume.OnLinux(pane, Saved, place.Options, place.Briefs, Session).Arguments);

        async Task Refuses(string says)
        {
            var refusal = await Assert.ThrowsAsync<TeamRefusal>(() => resume.PrepareAsync(pane, Team, "/mnt"));
            Assert.StartsWith("Builder was not resumed: its permission mode (" + profile.PermissionMode + ") could not be applied. ", refusal.Message);
            Assert.Contains(says, refusal.Message);
            Assert.DoesNotContain("No sub-agent was started", refusal.Message);
        }
        // Its sandbox does not hold there any more.
        _side.Runs = words => Codex_(words, starts: false);
        await Refuses("did not start");
        // Its folder leads elsewhere, or is gone: nothing is tried there.
        var tried = _side.Ran.Count;
        Directory.CreateDirectory(_far.File("/home/me/other"));
        _side.Links[repo] = "/home/me/other";
        await Refuses("leads elsewhere");
        _side.Links[repo] = "/home/me/gone";
        await Refuses("cannot be opened");
        Assert.Equal(tried, _side.Ran.Count);
    }

    [Fact]
    public void TimesGoToTheHost_TheWayThatTakesInLess()
    {
        var times = new HostTimes(Clock);
        Assert.Equal(Noon.AddMinutes(3).AddMilliseconds(2), times.NoEarlier(Noon));
        Assert.Equal(Noon.AddMinutes(3).AddMilliseconds(3), times.NoEarlier(Noon.AddTicks(1)));
        Assert.Equal(Noon.AddMinutes(3).AddMilliseconds(-2), times.NoLater(Noon));
        Assert.Equal(DateTimeOffset.MaxValue, times.NoLater(DateTimeOffset.MaxValue));
        Assert.Equal(Noon, times.Here(Noon.AddMinutes(3)));
        Assert.Null(times.Here(null));
    }
}
