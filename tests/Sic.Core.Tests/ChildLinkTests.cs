using System.Text.Json;
using Sic.Core.Agents;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>Which conversation a sub-agent's pane goes on with, when its agent names its session itself and the first link was a guess.</summary>
public sealed class ChildLinkTests : IDisposable
{
    private const string Own = SavedTeamTests.Session, Other = "21234567-89ab-4def-8123-456789abcdef", Marker = "m4n5pq";
    private readonly string _folder = Directory.CreateTempSubdirectory("sic-child-link-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>A pane as the layout's file gives it back: linked to one session, its record naming another or none.</summary>
    private static SavedPane Pane(string? linked, string? named, string tool = "codex")
    {
        var agent = new AgentDefinition(tool, tool, tool, [], @"C:\h\" + tool);
        var record = SavedTeamTests.Record(agent, TeamProfiles.Defaults().First(item => item.Agent == tool), @"C:\work\repo");
        var pane = new SavedPane(SavedTeamTests.Pane, tool, "Builder", @"C:\work\repo", agent.HistoryDirectory, linked) { Team = record with { Child = record.Child with { SessionId = named } } };
        return JsonSerializer.Deserialize<SavedPane>(JsonSerializer.Serialize(pane))!;
    }

    private static readonly ChildSearch Its = new(ChildFound.One, Own), Nothing = new(ChildFound.Nothing), Several = new(ChildFound.Several);

    private static (string?, string?) Settled(SavedPane pane, ChildSearch search = default, params string[] held)
    {
        var settled = ChildLink.ForResume(pane, search, held.Contains);
        Assert.Equal(pane.Team!.Start, settled.Team!.Start);
        return (settled.SessionId, settled.Team.Child.SessionId);
    }

    private static void Refused(string why, SavedPane pane, ChildSearch search = default, params string[] held)
    {
        var refusal = Assert.Throws<TeamRefusal>(() => ChildLink.ForResume(pane, search, held.Contains));
        Assert.Equal("Builder was not resumed: " + why, refusal.Message);
    }

    [Fact]
    public void AGuess_GivesWayToTheSessionThatHoldsTheFirstRequest()
    {
        Assert.True(ChildLink.MustSearch(Pane(Other, null)));
        Assert.Equal((Own, Own), Settled(Pane(Other, null), Its));
        Assert.Equal((Own, Own), Settled(Pane(Own, null), Its));
        // Linked to none: two in one folder, say.
        Assert.Equal((Own, Own), Settled(Pane(null, null), Its));
        Assert.False(ChildLink.MustSearch(Pane(null, Own)));
        Assert.Equal((Own, Own), Settled(Pane(null, Own)));
    }

    /// <summary>What is said to a sub-agent goes with the conversation it is in: also with one that its pane is not linked to, since another has it.</summary>
    [Theory]
    // Linked, and read there or proved to be there.
    [InlineData(Own, null, Own, false, Own)]
    [InlineData(Own, null, null, true, Own)]
    [InlineData(Own, null, null, false, null)]
    [InlineData(Other, null, Own, true, null)]
    // Known, and linked to none.
    [InlineData(null, Own, Own, false, Own)]
    [InlineData(null, Own, null, false, Own)]
    [InlineData(null, null, Own, false, null)]
    // The user linked it to another, and its replies are read from the one before still.
    [InlineData(Other, Other, Own, true, null)]
    [InlineData(null, Other, Own, false, null)]
    public void TheSessionASubAgentIsIn_IsTheLinkedOneOrTheOneKnown(string? linked, string? known, string? read, bool proved, string? expected) =>
        Assert.Equal(expected, ChildLink.CertainSession("codex", linked, known, read is null ? null : new(@"C:\h\codex\sessions\rollout-2026-12-31T09-30-00-" + read + ".jsonl"), session => proved && session == linked));

    [Fact]
    public void WhatCannotBeTold_IsRefused_AndNotResumedAsAGuess()
    {
        const string untold = "its conversation could not be told from another's.", taken = "its conversation is open in another pane.";
        Refused(untold, Pane(Other, null), Several);
        Refused(untold, Pane(null, null), Several);
        Refused(taken, Pane(Other, null), Its, Own);
        Refused(taken, Pane(null, null), Its, Own);
        Refused(taken, Pane(null, Own), default, Own);
        // Also one that names its conversation already, however it came to it: resumed as its own, or linked to another's by hand.
        Refused(taken, Pane(Own, Own), default, Own);
        Refused(taken, Pane(Other, Own), default, Other);
        Refused(taken, Pane(Own, Own, "claude"), default, Own);
        Assert.Equal((Own, Own), Settled(Pane(Own, Own), default, Other));
    }

    [Theory]
    [InlineData("codex")]
    [InlineData("agy")]
    public void OnlyALookThatRanToItsEnd_LetsOneThatNeverSavedASessionBeginAgain(string tool)
    {
        const string unread = "its agent's history could not be read, so its conversation is not known.", none = "no conversation that begins with its first request was found.";
        var never = Pane(null, null, tool) with { Unsaved = true };
        Assert.Equal((null, null), Settled(never, Nothing));
        // A look that failed, or was not made, says nothing, whatever the pane has.
        Refused(unread, never);
        Refused(unread, Pane(Other, null, tool));
        // A link by the folder and the time that no request confirms stays a guess, also one of a session that began again; and one that had a session does not begin again.
        Refused(none, Pane(Other, null, tool), Nothing);
        Refused(none, Pane(Other, null, tool) with { Unsaved = true }, Nothing);
        Refused(none, Pane(null, null, tool), Nothing);
    }

    [Theory]
    [InlineData("codex")]
    [InlineData("agy")]
    public void OneThatBeganAgain_AndCouldNotBeLinked_IsNotBegunAThirdTime(string tool)
    {
        const string none = "no conversation that begins with its first request was found.";
        var never = Pane(null, null, tool) with { Unsaved = true };
        Assert.Equal((null, null), Settled(never, Nothing));
        // Two sessions began in the folder, so it stays without a link, and SicTerm starts once more.
        var began = JsonSerializer.Deserialize<SavedPane>(JsonSerializer.Serialize(ChildLink.BeganAgain(never, Since)))!;
        // Its record says from when to when that session ran.
        Assert.Equal(new(Since), began.Team!.Again);
        Assert.Equal(new(Since, Since.AddHours(1)), began.Team.AgainUntil(Since.AddHours(1)).AgainUntil(Since.AddHours(2)).Again);
        Refused(none, began, Nothing);
        Assert.True(FreshStart.Offered(began, historyMissing: false));
        // Link says which is its own.
        var linked = began with { SessionId = Own, Team = began.Team!.Naming(Own) };
        Assert.False(ChildLink.MustSearch(linked));
        Assert.Equal((Own, Own), Settled(linked));
        // One whose session SicTerm names begins again under the same id, as often as it saved nothing; and an ordinary pane is as it was.
        var named = Pane(Own, Own, "claude") with { Unsaved = true };
        Assert.Same(named, ChildLink.BeganAgain(named, Since));
        var ordinary = never with { Team = null };
        Assert.Same(ordinary, ChildLink.BeganAgain(ordinary, Since));
    }

    [Fact]
    public void SeveralSessionsBegunInAFolder_AreNoErrorForASubAgent_ItsFirstRequestTells()
    {
        foreach (var tool in new[] { "codex", "agy" })
        {
            Assert.True(ChildLink.IsFoundByRequest(Pane(null, null, tool)));
            Assert.False(ChildLink.IsFoundByRequest(Pane(null, null, tool) with { Team = null }));
        }
        Assert.False(ChildLink.IsFoundByRequest(Pane(Own, Own, "claude")));
    }

    [Fact]
    public void AGuessThatWasRemoved_CanStillBeResumed_WhichLooksForItsOwn()
    {
        Assert.True(ChildLink.MayResume(Pane(Other, null), removed: true));
        Assert.False(ChildLink.MayResume(Pane(Own, Own), removed: true));
        Assert.False(ChildLink.MayResume(Pane(Own, Own, "claude"), removed: true));
        Assert.True(ChildLink.MayResume(Pane(Own, Own), removed: false));
    }

    [Fact]
    public void AKnownConversationWhoseHistoryIsMissing_IsNotReplacedByAnother()
    {
        foreach (var verdict in new[] { ResumeVerdict.SourceMissing, ResumeVerdict.SessionMissing })
        {
            Assert.False(FreshStart.Replaces(Pane(Own, Own) with { Unsaved = true }, verdict));
            // So its pane has another way on, and does not say that it begins again.
            Assert.True(FreshStart.Offered(Pane(Own, Own) with { Unsaved = true }, historyMissing: true));
            Assert.False(FreshStart.BeginsAgain(Pane(Own, Own) with { Unsaved = true }));
            // Claude Code takes the id SicTerm gives it, and writes nothing before the first message.
            Assert.True(FreshStart.Replaces(Pane(Own, Own, "claude") with { Unsaved = true }, verdict));
            Assert.True(FreshStart.Replaces(Pane(Own, Own) with { Unsaved = true, Team = null }, verdict));
        }
        Assert.True(FreshStart.Replaces(Pane(null, null) with { Unsaved = true }, null));
    }

    [Fact]
    public void AConversationItWentOnToOnPurpose_IsKept_AndAnOrdinaryPaneIsLeftAlone()
    {
        Assert.False(ChildLink.MustSearch(Pane(Other, Own)));
        Assert.Equal((Other, Own), Settled(Pane(Other, Own), default, Own));
        var ordinary = Pane(Other, Own) with { Team = null };
        Assert.Same(ordinary, ChildLink.ForResume(ordinary, Its, _ => true));
        Assert.False(ChildLink.MustSearch(ordinary));
        // One whose session SicTerm names has it in its record from its start.
        Assert.False(ChildLink.MustSearch(Pane(Own, null, "claude")));
    }

    [Fact]
    public void ARecordNamesAGuessOnlyOnceItIsCertain()
    {
        Assert.True(ChildLink.IsGuess(Pane(Other, null)));
        Assert.False(ChildLink.IsGuess(Pane(Other, Own)));
        Assert.False(ChildLink.IsGuess(Pane(null, null)));
        Assert.False(ChildLink.IsGuess(Pane(Other, null) with { Team = null }));
        var record = Pane(Other, null).Team!;
        Assert.Equal(Other, record.Naming(Other).Child.SessionId);
        Assert.Equal(Own, record.Naming(Own).Naming(Other).Child.SessionId);
    }

    private const string BriefFolder = "agent-0123456789abcdef0123456789abcdef";
    private const string Third = "31234567-89ab-4def-8123-456789abcdef";
    private static readonly DateTimeOffset Since = DateTimeOffset.Now.AddMinutes(-1);

    /// <summary>What a sub-agent is given first.</summary>
    private static string Request(string nonce = Marker, string folder = BriefFolder) =>
        TaskFiles.Pointer(@"C:\Users\x\AppData\Local\Temp\SicTerm\team-briefs\" + folder + @"\builder-review-" + nonce + ".md", "Claude Code (lead)", "Builder", "Review");

    private static string Line(string type, object payload) => JsonSerializer.Serialize(new { timestamp = "2026-12-22T09:00:00Z", type, payload });
    private static string Typed(string text) => Line("event_msg", new { type = "user_message", message = text });
    private static readonly string Began = Line("event_msg", new { type = "task_started" }), Ended = Line("event_msg", new { type = "task_complete", last_agent_message = "Done." });

    private string Rollout(string session, DateTimeOffset day, params string[] lines)
    {
        var folder = Path.Combine(_folder, "sessions", day.LocalDateTime.ToString("yyyy"), day.LocalDateTime.ToString("MM"), day.LocalDateTime.ToString("dd"));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "rollout-2026-12-22T09-00-00-" + session + ".jsonl");
        File.WriteAllText(path, string.Join("\n", lines) + "\n");
        return path;
    }

    private (ChildFound, string?) Found(string tool = "codex", string nonce = Marker, DateTimeOffset? since = null) =>
        TranscriptTail.FindChildSession(tool, _folder, BriefFolder, nonce, since ?? Since) is var found ? (found.Found, found.Session) : default;

    [Fact]
    public void OfTwoCodexSessionsBegunInOneFolder_EachPaneFindsItsOwn()
    {
        var path = Rollout(Own, Since, Began, Typed(Request()));
        Rollout(Other, Since, Began, Typed(Request("z9y8x7")));
        // Each was linked to the other's by the folder and the time.
        var its = TranscriptTail.FindChildSession("codex", _folder, BriefFolder, Marker, Since);
        // The same request says it of that very session, wherever its rollout was last.
        Assert.Equal((true, Marker), TranscriptTail.FirstMarker("codex", _folder, its.Session!));
        Assert.Equal((true, Marker), TranscriptTail.FirstMarker("codex", _folder, its.Session!, its.Source!.Path));
        Assert.Equal((false, null), TranscriptTail.FirstMarker("codex", _folder, "91234567-89ab-4def-8123-456789abcdef"));
        // One begun again in its pane, which a follow-up came to first, has no first request.
        const string Again = "a1234567-89ab-4def-8123-456789abcdef";
        Rollout(Again, Since, Began, Typed(TaskFiles.Pointer(@"C:\briefs\builder-followup-m4n5p6.md", "Claude Code (lead)", "Builder", "Go on", followUp: true)));
        Assert.Equal((true, null), TranscriptTail.FirstMarker("codex", _folder, Again));
        Assert.Equal((ChildFound.One, Own, path), (its.Found, its.Session, its.Source!.Path));
        Assert.Equal((Own, Own), Settled(Pane(Other, null), its));
        Assert.Equal((Other, Other), Settled(Pane(Own, null), TranscriptTail.FindChildSession("codex", _folder, BriefFolder, "z9y8x7", Since)));
        Assert.Equal((ChildFound.Nothing, null), Found(nonce: "a1b2c3"));
        Assert.Equal((ChildFound.Nothing, null), Found(since: DateTimeOffset.Now.AddMinutes(5)));
        Rollout(Third, Since, Began, Typed(Request()));
        Assert.Equal((ChildFound.Several, null), Found());
    }

    [Fact]
    public void OnlyTheFirstRequestItself_TellsASession_AndNotOneThatQuotesOrRepeatsIt()
    {
        Rollout(Other, Since, Began, Typed("What did this mean? " + Request()));
        Rollout(Third, Since, Began, Typed("Look at the briefs."), Line("response_item", new { type = "function_call_output", call_id = "c1", output = Request() }), Ended, Began, Typed(Request()));
        // Another's folder, and the typed line of a later request, which names no brief.
        Rollout("41234567-89ab-4def-8123-456789abcdef", Since, Began, Typed(Request(folder: "agent-ffffffffffffffffffffffffffffffff")));
        Rollout("51234567-89ab-4def-8123-456789abcdef", Since, Began, Typed("[From Claude Code (lead) #" + Marker + "] Review."));
        Assert.Equal((ChildFound.Nothing, null), Found());
        // However much Codex writes before it.
        Rollout(Own, Since, Line("session_meta", new { id = Own, instructions = new string('x', 700_000) }), Began, Typed(Request()));
        Assert.Equal((ChildFound.One, Own), Found());
    }

    [Fact]
    public void ALookThatCouldNotReadASession_IsNotOneThatFoundNothing()
    {
        Assert.Equal((ChildFound.Nothing, null), Found());
        var path = Rollout(Other, Since, Began, Typed("Something else."));
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) Assert.Equal((ChildFound.Unread, null), Found());
        Assert.Equal((ChildFound.Nothing, null), Found());
        // Its own that is found stands, whatever else could not be read.
        Rollout(Own, Since, Began, Typed(Request()));
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) Assert.Equal((ChildFound.One, Own), Found());
        File.Delete(Rollout(Own, Since));
        // A first request cut off as it was written.
        File.WriteAllText(path, Began + "\n" + Typed(Request())[..^20]);
        Assert.Equal((ChildFound.Unread, null), Found());
        // A history that is not there.
        Assert.Equal(ChildFound.Unread, TranscriptTail.FindChildSession("codex", Path.Combine(_folder, "none"), BriefFolder, Marker, Since).Found);
    }

    [Fact]
    public void ACodexSessionBegunRightAfterMidnight_OrArchived_IsFoundDaysLater()
    {
        var start = new DateTimeOffset(DateTime.Today.AddDays(-5).AddSeconds(-2));
        var path = Rollout(Own, start.AddSeconds(4), Began, Typed(Request()));
        Assert.Equal((ChildFound.One, Own), Found(since: start));
        var archive = Directory.CreateDirectory(Path.Combine(_folder, "archived_sessions")).FullName;
        File.Move(path, Path.Combine(archive, Path.GetFileName(path)));
        Assert.Equal((ChildFound.One, Own), Found(since: start));
    }

    [Fact]
    public void AnAntigravityConversation_IsFoundByItsFirstRequest()
    {
        void Conversation(string id, params string[] said)
        {
            var path = TranscriptTail.AgyTranscript(_folder, id);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, string.Concat(said.Select(text => JsonSerializer.Serialize(new { source = "USER_EXPLICIT", content = "<USER_REQUEST>\n" + text + "\n</USER_REQUEST>" }) + "\n")));
        }
        Assert.Equal((ChildFound.Nothing, null), Found("agy"));
        Conversation(Other, "Something else.", Request());
        Conversation(Third, "Quoted: " + Request());
        Assert.Equal((ChildFound.Nothing, null), Found("agy"));
        Conversation(Own, Request(), "And then this.");
        Assert.Equal((ChildFound.One, Own), Found("agy"));
        using (new FileStream(TranscriptTail.AgyTranscript(_folder, Own), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) Assert.Equal((ChildFound.Unread, null), Found("agy"));
    }
}
