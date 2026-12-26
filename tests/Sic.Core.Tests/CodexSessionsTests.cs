using System.Text.Json;
using Sic.Core.Agents;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

public sealed class CodexSessionsTests : IDisposable
{
    private readonly string _root = Path.Combine(Environment.GetEnvironmentVariable("TMPDIR") ?? Path.GetTempPath(), "sic-codex-sessions-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _day;
    private readonly AgentDefinition _agent;
    private readonly string _folder;
    private readonly DateTimeOffset _launchedAt = DateTimeOffset.UtcNow.AddMinutes(-5);

    public CodexSessionsTests()
    {
        _agent = new AgentDefinition("codex", "Codex", "codex", [], _root);
        _day = Path.Combine(_root, "sessions", DateTime.UtcNow.ToString("yyyy"), DateTime.UtcNow.ToString("MM"), DateTime.UtcNow.ToString("dd"));
        Directory.CreateDirectory(_day);
        _folder = Path.Combine(_root, "Project");
        Directory.CreateDirectory(_folder);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string WriteRollout(string id, string? cwd, DateTimeOffset started, string? firstLine = null)
    {
        var path = Path.Combine(_day, "rollout-" + started.ToLocalTime().ToString("yyyy-MM-ddTHH-mm-ss") + "-" + id + ".jsonl");
        var header = firstLine ?? JsonSerializer.Serialize(new { timestamp = started.ToString("O"), type = "session_meta", payload = new { id, cwd, timestamp = started.ToString("O"), originator = "codex-tui" } });
        File.WriteAllText(path, header + "\n" + JsonSerializer.Serialize(new { type = "event_msg", payload = new { type = "task_started" } }) + "\n");
        return path;
    }

    [Fact]
    public void FindCreated_ReturnsOnlyTheSessionStartedInTheFolderSinceTheLaunch()
    {
        const string created = "01a0e8ef-ffe0-7ed3-a55a-ffe329f0634c";
        var path = WriteRollout(created, _folder.ToLowerInvariant() + Path.DirectorySeparatorChar, _launchedAt.AddSeconds(3));
        WriteRollout("01a0e568-fa5b-7ad3-ab67-d4a3384b0fba", _folder, _launchedAt.AddMinutes(-30));
        WriteRollout("01a0e64d-a94c-7653-83e6-9ed3cf261845", Path.Combine(_root, "Elsewhere"), _launchedAt.AddSeconds(4));
        WriteRollout("01a0c9eb-1a26-70e3-a72e-730e7f39eef8", null, _launchedAt.AddSeconds(5));
        WriteRollout("01a0cdff-9069-7e23-b367-6db64eb83eee", _folder, _launchedAt.AddSeconds(6), firstLine: "{\"type\":");
        WriteRollout("01a0aaaa-9069-7e23-b367-6db64eb83eee", _folder, _launchedAt.AddSeconds(7), firstLine: JsonSerializer.Serialize(new { type = "session_meta", payload = new { id = "--last", cwd = _folder } }));
        var found = Assert.Single(CodexSessions.FindCreated(_agent, _folder, _launchedAt));
        Assert.Equal(created, found.SessionId);
        Assert.Equal(Path.GetFullPath(path), found.Path);
        Assert.Equal(_launchedAt.AddSeconds(3), found.StartedAt);
    }

    [Fact]
    public void FindCreated_ReportsEveryCandidateAndHonorsExclusions()
    {
        const string first = "01a0e8ef-ffe0-7ed3-a55a-ffe329f0634c", second = "01a0e568-fa5b-7ad3-ab67-d4a3384b0fba";
        WriteRollout(first, _folder, _launchedAt.AddSeconds(1));
        WriteRollout(second, _folder, _launchedAt.AddSeconds(2));
        Assert.Equal(2, CodexSessions.FindCreated(_agent, _folder, _launchedAt).Count);
        var remaining = Assert.Single(CodexSessions.FindCreated(_agent, _folder, _launchedAt, new HashSet<string>([first], StringComparer.OrdinalIgnoreCase)));
        Assert.Equal(second, remaining.SessionId);
        Assert.Empty(CodexSessions.FindCreated(_agent, _folder, _launchedAt, new HashSet<string>([first, second], StringComparer.OrdinalIgnoreCase)));
    }

    [Fact]
    public void FindCreated_IsEmptyWithoutASessionsHomeAndNeverChangesASource()
    {
        Assert.Empty(CodexSessions.FindCreated(new AgentDefinition("codex", "Codex", "codex", [], Path.Combine(_root, "missing")), _folder, _launchedAt));
        var path = WriteRollout("01a0e8ef-ffe0-7ed3-a55a-ffe329f0634c", _folder, _launchedAt.AddSeconds(1));
        var original = File.ReadAllBytes(path);
        Assert.Single(CodexSessions.FindCreated(_agent, _folder, _launchedAt));
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    /// <summary>A first turn's record of its tools, as Codex 0.179 writes it: each MCP server's instructions cut to their first words.</summary>
    private static string WorldState(string? sicTermRules)
    {
        var tools = new Dictionary<string, string> { ["mcp__codex_apps__automations"] = "Use automations when the user asks you to do something later." };
        if (sicTermRules is not null) tools["mcp__sicterm"] = sicTermRules[..Math.Min(250, sicTermRules.Length)];
        return JsonSerializer.Serialize(new { timestamp = DateTimeOffset.UtcNow.ToString("O"), type = "world_state", payload = new { full = true, state = new { agents_md = new { }, tools } } });
    }

    [Fact]
    public void LeadEvidence_ReadsThisLaunchsMarkInTheRecordedRules()
    {
        var mark = TeamSkill.NewMark();
        var marked = TeamSkill.Marked(TeamSkill.Text, mark);
        Assert.StartsWith("SicTerm team rules [" + mark + "]. ", marked);
        Assert.Equal(TeamSkill.Text, TeamSkill.Marked(TeamSkill.Text, null));
        Assert.NotEqual(mark, TeamSkill.NewMark());
        Assert.Equal(SessionEvidence.Ours, CodexSessions.EvidenceOf(marked[..250], mark));
        Assert.Equal(SessionEvidence.NotOurs, CodexSessions.EvidenceOf(TeamSkill.Marked(TeamSkill.Text, TeamSkill.NewMark()), mark));
        // A record without SicTerm's server, and rules with no mark at all (a SicTerm that gave none), cannot tell.
        Assert.Equal(SessionEvidence.Unknown, CodexSessions.EvidenceOf(null, mark));
        Assert.Equal(SessionEvidence.Unknown, CodexSessions.EvidenceOf(TeamSkill.Text, mark));
        // A pane with no mark knows only that another lead's session is not its own.
        Assert.Equal(SessionEvidence.NotOurs, CodexSessions.EvidenceOf(marked, null));
        Assert.Equal(SessionEvidence.Unknown, CodexSessions.EvidenceOf(null, null));
        // A rollout before its first turn's record, or none at all, cannot tell.
        var path = WriteRollout("01a0e8ef-ffe0-7ed3-a55a-ffe329f0634c", _folder, _launchedAt.AddSeconds(1));
        Assert.Equal(SessionEvidence.Unknown, CodexSessions.LeadEvidenceOf(path, mark));
        Assert.Equal(SessionEvidence.Unknown, CodexSessions.LeadEvidenceOf(Path.Combine(_day, "missing.jsonl"), mark));
        File.AppendAllText(path, WorldState(marked) + "\n");
        Assert.Equal(SessionEvidence.Ours, CodexSessions.LeadEvidenceOf(path, mark));
    }

    [Fact]
    public void LeadSession_TwoLeadsInOneFolder_EachIsBoundToItsOwnSession()
    {
        const string mine = "01a0e8ef-ffe0-7ed3-a55a-ffe329f0634c", theirs = "01a0e568-fa5b-7ad3-ab67-d4a3384b0fba", later = "01a0e64d-a94c-7653-83e6-9ed3cf261845";
        var myMark = TeamSkill.NewMark();
        var theirMark = TeamSkill.NewMark();
        var none = new HashSet<string>();
        var pane = new SavedPane("pane", "codex", "", _folder, _root, null);
        var other = new SavedPane("other", "codex", "", _folder, _root, null);
        var minePath = WriteRollout(mine, _folder, _launchedAt.AddSeconds(2));
        // The newer session in the folder is the other pane's: by folder and time alone, this pane's would be guessed wrong.
        var theirsPath = WriteRollout(theirs, _folder, _launchedAt.AddSeconds(4));
        // Before either records its first turn, neither can tell, and the pane's session is unknown.
        Assert.Null(LeadSession.Current(pane, "codex", _root, _launchedAt, null, none, myMark));
        File.AppendAllText(minePath, WorldState(TeamSkill.Marked(TeamSkill.Text, myMark)) + "\n");
        File.AppendAllText(theirsPath, WorldState(TeamSkill.Marked(TeamSkill.Text, theirMark)) + "\n");
        Assert.Equal(mine, LeadSession.Current(pane, "codex", _root, _launchedAt, null, none, myMark));
        Assert.Equal(theirs, LeadSession.Current(other, "codex", _root, _launchedAt, null, none, theirMark));
        // Without a mark, two new sessions in the folder are never guessed between.
        Assert.Null(LeadSession.Current(pane, "codex", _root, _launchedAt, null, none));
        // A newer session that cannot tell yet may be this pane's latest (begun with /new): unknown until it records its first turn.
        var laterPath = WriteRollout(later, _folder, _launchedAt.AddSeconds(6));
        Assert.Null(LeadSession.Current(pane, "codex", _root, _launchedAt, null, none, myMark));
        File.AppendAllText(laterPath, WorldState(TeamSkill.Marked(TeamSkill.Text, myMark)) + "\n");
        Assert.Equal(later, LeadSession.Current(pane, "codex", _root, _launchedAt, null, none, myMark));
        Assert.Equal(theirs, LeadSession.Current(other, "codex", _root, _launchedAt, null, none, theirMark));
    }

    [Fact]
    public void ALeadWithoutSubAgents_ThatGoesOnToAnotherConversation_LeavesItsTasksBehind()
    {
        const string first = "01a0e8ef-ffe0-7ed3-a55a-ffe329f0634c", renewed = "01a0e64d-a94c-7653-83e6-9ed3cf261845";
        var mark = TeamSkill.NewMark();
        void Begins(string id, double seconds) => File.AppendAllText(WriteRollout(id, _folder, _launchedAt.AddSeconds(seconds)), WorldState(TeamSkill.Marked(TeamSkill.Text, mark)) + "\n");
        Begins(first, 2);
        var pane = new SavedPane("pane", "codex", "", _folder, _root, first);
        // As a lead's call looks: after the line the user submitted last, and only for what is certain.
        string? Now(DateTimeOffset submitted) => LeadSession.Current(pane, "codex", _root, _launchedAt, null, new HashSet<string>(), mark, submitted, certain: true);
        var tasks = new LeadTaskList([new("t1", "Old")], 1) { Session = first };
        Assert.Same(tasks, tasks.InConversation(Now(_launchedAt.AddSeconds(1))));
        // The user submitted /new, of which nothing is written yet: not known to be another.
        Assert.Null(Now(DateTimeOffset.UtcNow.AddMinutes(1)));
        Begins(renewed, 6);
        Assert.True(tasks.InConversation(Now(_launchedAt.AddSeconds(5))) is { Tasks.Count: 0, LastId: 1, Session: renewed });
    }

    [Fact]
    public void LeadSession_ANewSessionWhoseRecordLacksSicTermsServerIsUnknown_NotTheOldOne()
    {
        // A confirmed lead runs /new: the new rollout's first turn lists tools without SicTerm's server. It may be this pane's,
        // so the answer is unknown, never the conversation the pane was in.
        const string first = "01a0e8ef-ffe0-7ed3-a55a-ffe329f0634c", renewed = "01a0e64d-a94c-7653-83e6-9ed3cf261845";
        var mark = TeamSkill.NewMark();
        var none = new HashSet<string>();
        var firstPath = WriteRollout(first, _folder, _launchedAt.AddSeconds(2));
        File.AppendAllText(firstPath, WorldState(TeamSkill.Marked(TeamSkill.Text, mark)) + "\n");
        var pane = new SavedPane("pane", "codex", "", _folder, _root, first);
        Assert.Equal(first, LeadSession.Current(pane, "codex", _root, _launchedAt, null, none, mark));
        var renewedPath = WriteRollout(renewed, _folder, _launchedAt.AddSeconds(6));
        File.AppendAllText(renewedPath, WorldState(null) + "\n");
        Assert.Equal(SessionEvidence.Unknown, CodexSessions.LeadEvidenceOf(renewedPath, mark));
        Assert.Null(LeadSession.Current(pane, "codex", _root, _launchedAt, null, none, mark));
    }

    [Fact]
    public void WhichConversationACodexSubAgentIsIn_AfterALineOfTheUsers_IsItsOwnAnotherOrNotKnown()
    {
        const string own = "01a0e8ef-ffe0-7ed3-a55a-ffe329f0634c", next = "01a0e568-fa5b-7ad3-ab67-d4a3384b0fba";
        var ownPath = WriteRollout(own, _folder, _launchedAt.AddDays(-1));
        var pane = new SavedPane("pane", "codex", "", _folder, _root, own);
        var submitted = _launchedAt.AddMinutes(1);
        string? After(params string[] others) => LeadSession.AfterSubmit(pane, own, _launchedAt, submitted, new HashSet<string>(others, StringComparer.OrdinalIgnoreCase));
        void Writes(string path, DateTimeOffset at) => File.AppendAllText(path, JsonSerializer.Serialize(new { timestamp = at.ToString("O"), type = "event_msg", payload = new { type = "user_message" } }) + "\n");
        // Nothing was written anywhere yet: a command of its own, a line it has not taken up, or an older conversation picked up again. That is not known, and not the same.
        Assert.Null(After());
        var nextPath = WriteRollout(next, _folder, submitted.AddSeconds(1));
        Writes(nextPath, submitted.AddSeconds(2));
        Assert.Equal(next, After());
        Assert.Null(After(next));
        Assert.Null(LeadSession.AfterSubmit(pane with { Host = Sic.Core.Hosts.HostTarget.Wsl("Ubuntu") }, own, _launchedAt, submitted, new HashSet<string>()));
        // Its own was written to since: the other is of a Codex that runs elsewhere.
        Writes(ownPath, submitted.AddSeconds(3));
        Assert.Equal(own, After());
    }

    [Fact]
    public void AnyOtherSubAgent_IsInItsConversationStill_OnlyWhereTheUsersLineIs()
    {
        var submitted = _launchedAt.AddMinutes(1);
        TranscriptMessage Said(string role, double seconds) => new(role, "x", submitted.AddSeconds(seconds), null);
        string? After(params TranscriptMessage[] messages) => LeadSession.AfterSubmit(messages, "own", submitted);
        Assert.Null(After());
        Assert.Null(After(Said("user", -20), Said("assistant", -10)));
        // Words of the turn before, that came later than the line.
        Assert.Null(After(Said("user", -20), Said("assistant", 1)));
        Assert.Null(After(new TranscriptMessage("user", "x", null, null)));
        Assert.Equal("own", After(Said("user", -20), Said("user", 1)));
        // A long turn since: the line itself is further back than was read.
        Assert.Equal("own", After(Said("assistant", 30), Said("assistant", 40)));
    }

    [Fact]
    public void AHistoryInADistribution_IsNotLookedAtForAJoin()
    {
        const string home = @"\\wsl.localhost\SicTerm-none\home\me\.codex";
        const string own = "01a0e8ef-ffe0-7ed3-a55a-ffe329f0634c";
        var none = new HashSet<string>();
        Assert.False(Sic.Core.Hosts.WindowsFolders.MayLook(home));
        // An OpenCode database is named without a look, so that it is not named here shows that the folder is refused, and not merely empty.
        Assert.NotNull(TranscriptTail.OfSession("opencode", _root, "ses_0123456789abABCDEFGHIJKLMN"));
        Assert.Null(TranscriptTail.OfSession("opencode", home, "ses_0123456789abABCDEFGHIJKLMN"));
        Assert.Null(TranscriptTail.OfSession("opencode", @"\\wsl$\SicTerm-none\home\me", "ses_0123456789abABCDEFGHIJKLMN"));
        var pane = new SavedPane("pane", "codex", "", _folder, home, own);
        Assert.Null(LeadSession.AfterSubmit(pane, own, _launchedAt, _launchedAt.AddMinutes(1), none));
        Assert.Null(LeadSession.Current(pane, "codex", _root, _launchedAt, null, none, certain: true));
    }
}
