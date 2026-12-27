using System.Text.Json;
using System.Text.Json.Nodes;
using Sic.Core.Limits;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>The user's instructions from Settings → SicTeams reach a lead at its start and in ls, and both a lead and a sub-agent again after a change or a compaction.</summary>
public sealed class RulesDeliveryTests
{
    private const string Session = "s1";

    private DateTimeOffset _now = new(2026, 12, 27, 9, 0, 0, TimeSpan.Zero);

    /// <summary>What the agent says a second after whatever came before.</summary>
    private ContextReading Reading(long? tokens, string session = Session, double? percent = null)
    {
        _now += TimeSpan.FromSeconds(1);
        return new(session, percent, 200_000, tokens, null, _now) { UsedAt = _now };
    }

    // ---- what an agent gets at its start ----

    [Fact]
    public void Start_HasTheEssentialsAndTheUsersInstructions_WithinWhatClaudeCodeReads()
    {
        var custom = "Run the reviewer on Codex. " + new string('x', 900) + " LAST";
        var start = TeamSkill.Start(new TeamVoice("Chris", CustomLeadInstructions: custom), TeamSkill.NewMark());
        var read = start[..TeamSkill.StartLimit];
        Assert.Contains(TeamSkill.LeadPosture, start[..2048]);
        Assert.Contains(TeamSkill.ReportRule, read);
        Assert.Contains("Never try to get around a permission prompt or a refusal from SicTerm.", read);
        Assert.Contains(TeamSkill.LeadHeading + "\n" + custom, read);
        Assert.DoesNotContain(TeamSkill.GoesOnInLs, start);
        // The long part follows, whole.
        Assert.EndsWith(TeamSkill.Protocol, start);
        Assert.True(start.Length > TeamSkill.StartLimit);
    }

    [Fact]
    public void Start_CutsLongInstructionsWithinTheLimit_AndSaysTheyGoOnInLs()
    {
        foreach (var word in new[] { "word ", "😀", "line\n" })
        {
            var custom = string.Concat(Enumerable.Repeat(word, TeamSkill.MaxCustom / word.Length));
            var voice = new TeamVoice(CustomLeadInstructions: custom);
            foreach (var mark in new[] { null, TeamSkill.NewMark() })
            {
                var start = TeamSkill.Start(voice, mark);
                var end = start.IndexOf(TeamSkill.GoesOnInLs, StringComparison.Ordinal) + TeamSkill.GoesOnInLs.Length;
                Assert.InRange(end, TeamSkill.StartLimit - 40, TeamSkill.StartLimit);
                Assert.False(char.IsHighSurrogate(start[start.IndexOf("\n[Cut here.", StringComparison.Ordinal) - 1]));
            }
            // ls has them whole, before the long rules.
            var whole = TeamSkill.LsRules(true, voice)!;
            Assert.Contains(TeamSkill.LeadHeading + "\n" + custom.Trim(), whole);
            Assert.DoesNotContain(TeamSkill.GoesOnInLs, whole);
            Assert.True(whole.IndexOf(TeamSkill.LeadHeading, StringComparison.Ordinal) < whole.IndexOf(TeamSkill.Protocol, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Start_TheFirst512Characters_StandAlone()
    {
        // What Codex promises to read.
        var start = TeamSkill.Start(TeamVoice.Default, TeamSkill.NewMark())[..512];
        Assert.Contains("Call ls before starting any task that will change files, before spawning, and when an answer has a rules_note", start);
        Assert.Contains("the user's own instructions whole", start);
    }

    [Fact]
    public void Headings_SayWhatTheUsersInstructionsNeverOverride()
    {
        foreach (var gate in new[] { "permission prompts", "the user's consent", "Direct", "the usage limits and budgets", "a report is never an approval" }) Assert.Contains(gate, TeamSkill.LeadHeading);
        Assert.Contains("never override a permission prompt, a limit of this session or the scope of the task", TeamSkill.TeammateHeading);
        Assert.Contains(TeamSkill.TeammateHeading + "\nCite lines.", TaskFiles.Guidelines(new TeamVoice(CustomTeammateInstructions: "Cite lines."), "x"));
    }

    [Fact]
    public void OnlyALead_IsGivenThem()
    {
        var voice = new TeamVoice(CustomLeadInstructions: "Prefer Codex.");
        Assert.Equal(TeamSkill.Text, TeamSkill.RulesFor(new TeamCaller("c", "claude", IsChild: true, DirectOn: false), voice, null, start: true));
        var lead = new TeamCaller("l", "claude", IsChild: false, DirectOn: false);
        Assert.Equal(TeamSkill.Start(voice), TeamSkill.RulesFor(lead, voice, null, start: true));
        Assert.Equal(TeamSkill.Build(voice), TeamSkill.RulesFor(lead, voice, null));
    }

    // ---- when they are due again ----

    [Fact]
    public void ALead_IsToldToCallLs_UntilItDid_AndAgainOnlyAfterAChangeOrInAnotherConversation()
    {
        var rules = new RulesDelivery();
        Assert.Equal(RulesDue.NotGiven, rules.Due("v1", Session));
        rules.Given("v1", Session);
        Assert.Equal(RulesDue.None, rules.Due("v1", Session));
        Assert.Equal(RulesDue.Changed, rules.Due("v2", Session));
        Assert.Equal(RulesDue.NotGiven, rules.Due("v1", "s2"));
        rules.Given("v2", Session);
        Assert.Equal(RulesDue.None, rules.Due("v2", Session));
        // Kept with the pane, a restart asks for nothing.
        Assert.Equal(RulesDue.None, new RulesDelivery(rules.Saved).Due("v2", Session));
        Assert.Null(RulesDelivery.LeadNote(RulesDue.None));
        foreach (var due in new[] { RulesDue.NotGiven, RulesDue.Changed, RulesDue.Compacted })
        {
            var note = RulesDelivery.LeadNote(due)!;
            Assert.Contains("Call ls and follow them", note);
            Assert.True(note.Length < 150, note);
        }
    }

    [Fact]
    public void AConversationNamedLater_IsTheOneTheyWereGivenIn()
    {
        var rules = new RulesDelivery();
        rules.Given("v1", null);
        Assert.Equal(RulesDue.None, rules.Due("v1", null));
        Assert.Equal(RulesDue.None, rules.Due("v1", Session));
        Assert.Equal(RulesDue.NotGiven, rules.Due("v1", "s2"));
    }

    [Fact]
    public void ACompaction_IsSeenInTheContextReadings_OnceForEach()
    {
        var rules = new RulesDelivery();
        rules.Given("v1", Session);
        foreach (var tokens in new long?[] { 60_000, 150_000, null, 110_000, 160_000 }) rules.Read(Reading(tokens));
        Assert.Equal(RulesDue.None, rules.Due("v1", Session));
        rules.Read(Reading(30_000));
        Assert.Equal(RulesDue.Compacted, rules.Due("v1", Session));
        rules.Read(Reading(50_000));
        Assert.Equal(RulesDue.Compacted, rules.Due("v1", Session));
        rules.Given("v1", Session);
        rules.Read(Reading(55_000));
        Assert.Equal(RulesDue.None, rules.Due("v1", Session));
        // By the share alone, for an agent that reports only that; another conversation's reading is no fall of this one's.
        var share = new RulesDelivery();
        share.Given("v1", Session);
        share.Read(Reading(null, percent: 80));
        share.Read(Reading(null, "s2", percent: 5));
        Assert.Equal(RulesDue.None, share.Due("v1", Session));
        share.Read(Reading(null, "s2", percent: 60));
        share.Read(Reading(null, "s2", percent: 10));
        Assert.Equal(RulesDue.Compacted, share.Due("v1", Session));
    }

    [Fact]
    public void Tokens_AreNeverComparedWithAShare()
    {
        var rules = new RulesDelivery();
        rules.Given("v1", Session);
        rules.Read(Reading(150_000));
        // The share alone, of the same window, is no fall from the tokens, nor are the tokens a rise from it.
        rules.Read(Reading(null, percent: 75));
        rules.Read(Reading(150_000));
        Assert.Equal(RulesDue.None, rules.Due("v1", Session));
        rules.Read(Reading(40_000, percent: 75));
        Assert.Equal(RulesDue.Compacted, rules.Due("v1", Session));
    }

    [Fact]
    public void ACompaction_BeforeTheNextReading_IsSeenAgainstTheOneTheRulesWereGivenAt()
    {
        var rules = new RulesDelivery();
        rules.Given("v1", Session);
        rules.Read(Reading(60_000));
        rules.Read(Reading(150_000));
        rules.Given("v1", Session);
        rules.Read(Reading(30_000));
        Assert.Equal(RulesDue.Compacted, rules.Due("v1", Session));
        // Given after it, the newest reading counts, not the most there ever was.
        rules.Given("v1", Session);
        rules.Read(Reading(31_000));
        Assert.Equal(RulesDue.None, rules.Due("v1", Session));
    }

    // ---- when ls leaves them out ----

    /// <summary>One whose lead was given v1, with the answer written out, while its window held 60,000 tokens, and has 61,000 in use since.</summary>
    private RulesDelivery Written(string? session = Session, string? profiles = "p1")
    {
        var rules = new RulesDelivery();
        rules.Read(Reading(60_000));
        Assert.True(rules.Accept(rules.Offer("v1", session, _now, profiles)));
        rules.Read(Reading(61_000));
        return rules;
    }

    [Fact]
    public void Ls_GivesThemFirst_AndLeavesThemOutWhileNothingChanged()
    {
        var rules = new RulesDelivery();
        rules.Read(Reading(60_000));
        Assert.False(rules.TryLeaveOut("v1", Session, _now, "p1"));
        Assert.True(rules.Accept(rules.Offer("v1", Session, _now, "p1")));
        foreach (var tokens in new long[] { 64_000, 90_000, 88_000, 140_000 })
        {
            rules.Read(Reading(tokens));
            Assert.True(rules.TryLeaveOut("v1", Session, _now, "p1"), tokens.ToString());
        }
        Assert.Equal(0, rules.Compactions);
    }

    [Fact]
    public void Ls_GivesThemAgain_AfterAChangeOfTheRulesOrTheProfiles()
    {
        var rules = Written();
        Assert.False(rules.TryLeaveOut("v2", Session, _now, "p1"));
        Assert.False(rules.TryLeaveOut("v1", Session, _now, "p2"));
        Assert.True(rules.Accept(rules.Offer("v2", Session, _now, "p2")));
        rules.Read(Reading(65_000));
        Assert.False(rules.TryLeaveOut("v1", Session, _now, "p2"));
        Assert.True(rules.TryLeaveOut("v2", Session, _now, "p2"));
    }

    [Fact]
    public void Ls_GivesThemAgain_AfterACompaction_UntilTheyAreWrittenOutOnceMore()
    {
        var rules = Written();
        foreach (var tokens in new long[] { 150_000, 30_000, 200_000 }) rules.Read(Reading(tokens));
        Assert.False(rules.TryLeaveOut("v1", Session, _now, "p1"));
        var id = rules.Offer("v1", Session, _now, "p1");
        Assert.False(rules.TryLeaveOut("v1", Session, _now, "p1"));
        Assert.True(rules.Accept(id));
        rules.Read(Reading(201_000));
        Assert.True(rules.TryLeaveOut("v1", Session, _now, "p1"));
    }

    [Theory]
    // Old tool output pruned from a window of 200,000, by the tokens, by the share alone, and by a share that falls while the tokens say little.
    [InlineData(100_000L, 50.0, 94_000L, 47.0, false)]
    [InlineData(100_000L, null, 97_000L, null, false)]
    [InlineData(null, 50.0, null, 48.0, false)]
    [InlineData(100_000L, 50.0, 98_500L, 48.0, false)]
    // Rounding, and what goes from one message to the next.
    [InlineData(100_000L, 50.0, 98_500L, 49.0, true)]
    [InlineData(null, 50.0, null, 49.0, true)]
    public void Ls_GivesThemAgain_WhereOldToolOutputMayHaveBeenDropped_WithoutCallingItACompaction(long? before, double? share, long? after, double? shareAfter, bool leftOut)
    {
        var rules = new RulesDelivery();
        rules.Read(Reading(before, percent: share));
        Assert.True(rules.Accept(rules.Offer("v1", Session, _now)));
        rules.Read(Reading(after, percent: shareAfter));
        Assert.Equal(leftOut, rules.TryLeaveOut("v1", Session, _now));
        Assert.Equal((RulesDue.None, 0), (rules.Due("v1", Session), rules.Compactions));
        // Growing again does not bring them back.
        rules.Read(Reading(before * 3 / 2, percent: share * 3 / 2));
        Assert.Equal(leftOut, rules.TryLeaveOut("v1", Session, _now));
    }

    [Fact]
    public void Ls_GivesThem_WithoutLiveReadings()
    {
        // None at all, as with usage limits hidden, and none yet as they were given: what came before the first is not known.
        var rules = new RulesDelivery();
        Assert.True(rules.Accept(rules.Offer("v1", Session, _now)));
        Assert.False(rules.TryLeaveOut("v1", Session, _now));
        rules.Read(Reading(60_000));
        Assert.False(rules.TryLeaveOut("v1", Session, _now));
        // A gap in them, by no reading, by one with nothing in use, or by one that shows an older word again: a compaction may have fallen in it.
        foreach (var gap in new ContextReading?[] { null, Reading(null), Reading(0), Reading(61_000) with { UsedAt = null } })
        {
            rules = Written();
            rules.Read(gap);
            Assert.False(rules.TryLeaveOut("v1", Session, _now, "p1"));
            rules.Read(Reading(70_000));
            Assert.False(rules.TryLeaveOut("v1", Session, _now, "p1"));
        }
        // Another measure, or another conversation's, compares with nothing.
        rules = Written();
        rules.Read(Reading(null, percent: 40));
        Assert.False(rules.TryLeaveOut("v1", Session, _now, "p1"));
        rules = Written();
        rules.Read(Reading(70_000, "s2"));
        Assert.False(rules.TryLeaveOut("v1", Session, _now, "p1"));
    }

    [Fact]
    public void Ls_GivesThem_WhereReportingStopped_ThoughTheLastReadingIsReadAgainAndAgain()
    {
        var rules = Written();
        var stuck = Reading(90_000);
        rules.Read(stuck);
        Assert.True(rules.TryLeaveOut("v1", Session, _now, "p1"));
        // The file is read on, with nothing new in it: what became of the conversation since that ls is not known, from the next ls on.
        _now += TimeSpan.FromSeconds(20);
        rules.Read(stuck);
        Assert.True(rules.WantsNewer(_now));
        Assert.False(rules.TryLeaveOut("v1", Session, _now, "p1"));
        // Nor by the same use drawn again with a new time.
        rules.Read(stuck with { ReadAt = _now, UsedAt = _now });
        Assert.False(rules.TryLeaveOut("v1", Session, _now, "p1"));
        rules.Read(Reading(91_000));
        Assert.False(rules.WantsNewer(_now));
        Assert.True(rules.TryLeaveOut("v1", Session, _now, "p1"));
    }

    [Fact]
    public void Ls_GivesThem_WhenTheNewestReadingIsOld_OrOfAnotherClock()
    {
        var rules = Written();
        var said = _now;
        Assert.False(rules.TryLeaveOut("v1", Session, said + RulesDelivery.Fresh + TimeSpan.FromSeconds(1), "p1"));
        Assert.False(rules.TryLeaveOut("v1", Session, said - TimeSpan.FromSeconds(1), "p1"));
        Assert.True(rules.TryLeaveOut("v1", Session, said + RulesDelivery.Fresh, "p1"));
        // Given while the newest was old already, there is nothing to compare the next with: a fall in between would not show.
        rules = new();
        rules.Read(Reading(60_000));
        _now += RulesDelivery.Fresh + TimeSpan.FromMinutes(1);
        Assert.True(rules.Accept(rules.Offer("v1", Session, _now)));
        rules.Read(Reading(61_000));
        Assert.False(rules.TryLeaveOut("v1", Session, _now));
    }

    [Fact]
    public void Ls_GivesThem_WhereTheConversationIsAnother_OrNotCertain()
    {
        var rules = Written();
        Assert.False(rules.TryLeaveOut("v1", null, _now, "p1"));
        Assert.False(rules.TryLeaveOut("v1", "s2", _now, "p1"));
        Assert.True(rules.TryLeaveOut("v1", Session.ToUpperInvariant(), _now, "p1"));
        // Given to a caller that was not certain, they may have gone to another conversation than the one the pane is linked to and read for.
        foreach (var linked in new[] { Session, null })
        {
            rules = new();
            rules.Read(Reading(60_000));
            Assert.True(rules.Accept(rules.Offer("v1", null, _now, linked: linked)));
            rules.Read(Reading(61_000));
            Assert.False(rules.TryLeaveOut("v1", Session, _now));
            // For the note they count, as they did.
            Assert.Equal(RulesDue.None, rules.Due("v1", Session));
        }
    }

    [Fact]
    public void Ls_GivesThem_AfterARestart_ThoughNoNoteAsksForIt()
    {
        var again = new RulesDelivery(Written().Saved);
        again.Read(Reading(62_000));
        Assert.Equal(RulesDue.None, again.Due("v1", Session));
        Assert.False(again.TryLeaveOut("v1", Session, _now, "p1"));
    }

    [Fact]
    public void AnAnswerNotKnownToBeWrittenOut_GivesNothing()
    {
        var rules = new RulesDelivery();
        rules.Read(Reading(60_000));
        var lost = rules.Offer("v1", Session, _now);
        rules.Read(Reading(61_000));
        Assert.Equal((RulesDue.NotGiven, false), (rules.Due("v1", Session), rules.TryLeaveOut("v1", Session, _now)));
        // Only the last one counts, and once.
        var last = rules.Offer("v1", Session, _now);
        Assert.False(rules.Accept(lost));
        Assert.True(rules.Accept(last));
        Assert.False(rules.Accept(last));
        rules.Read(Reading(62_000));
        Assert.True(rules.TryLeaveOut("v1", Session, _now));
        // One that a compaction came after may be gone with it.
        var before = rules.Offer("v1", Session, _now);
        rules.Read(Reading(20_000));
        Assert.False(rules.Accept(before));
        Assert.False(rules.TryLeaveOut("v1", Session, _now));
        // A caller that sends no receipt back is given them for the note alone.
        rules.Given("v1", Session);
        rules.Read(Reading(21_000));
        Assert.Equal((RulesDue.None, false), (rules.Due("v1", Session), rules.TryLeaveOut("v1", Session, _now)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WholeRulesThatNeverArrived_AreGivenAgain_ThoughOthersArrivedBefore(bool stale)
    {
        var rules = Written();
        // Asked for whole, or given whole because the newest reading was old; and that answer was not written out.
        if (stale)
        {
            _now += RulesDelivery.Fresh + TimeSpan.FromMinutes(1);
            Assert.False(rules.TryLeaveOut("v1", Session, _now, "p1"));
        }
        rules.Offer("v1", Session, _now, "p1");
        rules.Read(Reading(70_000));
        Assert.False(rules.TryLeaveOut("v1", Session, _now, "p1"));
        // The next one is, and brings it back.
        Assert.True(rules.Accept(rules.Offer("v1", Session, _now, "p1")));
        rules.Read(Reading(71_000));
        Assert.True(rules.TryLeaveOut("v1", Session, _now, "p1"));
    }

    [Fact]
    public async Task TheNewestReading_IsWaitedFor_AndNoLongerThanItsTime()
    {
        // One that comes with a later look.
        var looks = 0;
        Assert.True(await RulesDelivery.SeeNowAsync(_ => { looks++; return Task.CompletedTask; }, () => looks < 2, TimeProvider.System, default));
        Assert.Equal(2, looks);
        // None, whether the looks end or one of them never does, as a file that is slow to read.
        foreach (var look in new Func<CancellationToken, Task>[] { _ => Task.CompletedTask, _ => new TaskCompletionSource().Task })
        {
            var time = new ManualTime();
            var seeing = RulesDelivery.SeeNowAsync(look, () => true, time, default);
            Assert.False(seeing.IsCompleted);
            time.Advance(RulesDelivery.MostWait);
            Assert.False(await seeing.WaitAsync(TimeSpan.FromSeconds(20)));
        }
        // A cancelled call does not wait on, nor pass for one whose time was over.
        using var cancelled = new CancellationTokenSource();
        var waiting = RulesDelivery.SeeNowAsync(_ => new TaskCompletionSource().Task, () => true, new ManualTime(), cancelled.Token);
        Assert.False(waiting.IsCompleted);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(20)));
    }

    [Theory]
    [InlineData("gap")]
    [InlineData("measure")]
    [InlineData("conversation")]
    [InlineData("untimed")]
    [InlineData("dropped")]
    [InlineData("none")]
    public void AReceiptAfterABreakInTheReadings_GivesThem_ButDoesNotHideTheBreak(string how)
    {
        var rules = new RulesDelivery();
        rules.Read(Reading(60_000));
        var id = rules.Offer("v1", Session, _now);
        foreach (var reading in how switch
        {
            "gap" => new[] { null, Reading(70_000) },
            "measure" => [Reading(null, percent: 35), Reading(70_000)],
            "conversation" => [Reading(5_000, "s2"), Reading(70_000)],
            "untimed" => [Reading(60_000) with { UsedAt = null }, Reading(70_000)],
            "dropped" => [Reading(55_000), Reading(70_000)],
            _ => new[] { Reading(70_000) }
        }) rules.Read(reading);
        Assert.True(rules.Accept(id));
        rules.Read(Reading(71_000));
        Assert.Equal((RulesDue.None, how == "none"), (rules.Due("v1", Session), rules.TryLeaveOut("v1", Session, _now)));
    }

    [Fact]
    public void Ls_LeavesOutThePostureAndRulesAlone_AndSaysHowToHaveThem()
    {
        static JsonObject Answer() => (JsonObject)JsonNode.Parse("""
            {"pane":"local:p1","host":"local","direct":true,"may_direct":true,"why_not":null,"posture":null,"lead_mark":"sic-abc","auto_wake":{"available":true},"parallel":"1 sub-agent is running.",
             "tasks":{"open":[]},"children":[{"pane":"local:p2","state":"quota"}],"hosts":[{"host":"wsl:Ubuntu"}],
             "profiles":[{"id":"codex","permission_mode":"Ask","agents_may_start":true,"quota":{"pool":"codex"}}],"not_joined":[]}
            """)!;
        var whole = RulesDelivery.PutIn(Answer(), "Lead.", "Rules.", leftOut: false);
        Assert.Equal(("Lead.", "Rules."), ((string?)whole["posture"], (string?)whole["rules"]));
        Assert.False(whole.ContainsKey("rules_state") || whole.ContainsKey("rules_hint"));
        Assert.Equal("rules", whole.Last().Key);
        var left = RulesDelivery.PutIn(Answer(), "Lead.", "Rules.", leftOut: true);
        Assert.True(left.ContainsKey("posture") && left.ContainsKey("rules") && left["posture"] is null && left["rules"] is null);
        Assert.Equal(RulesDelivery.Unchanged, (string?)left["rules_state"]);
        Assert.Contains("full: true", (string?)left["rules_hint"]);
        // A rules_note has a lead call ls, which would go round in a circle.
        Assert.False(left.ContainsKey("rules_note"));
        foreach (var (field, value) in Answer().Where(field => field.Key != "posture")) Assert.True(left.ContainsKey(field) && JsonNode.DeepEquals(value, left[field]), field);
        // A pane that does not direct has neither, and nothing says that some still apply.
        var off = RulesDelivery.PutIn(Answer(), null, null, leftOut: true);
        Assert.True(off["posture"] is null && off["rules"] is null && off.ContainsKey("rules") && !off.ContainsKey("rules_state") && !off.ContainsKey("rules_hint"));
        // Far shorter, which is what it is for.
        Assert.True(RulesDelivery.UnchangedHint.Length * 20 < TeamSkill.LeadPosture.Length + TeamSkill.Text.Length);
    }

    [Theory]
    [InlineData("{}", false)]
    [InlineData("""{"full":false}""", false)]
    [InlineData("""{"full":null}""", false)]
    [InlineData("""{"full":true}""", true)]
    [InlineData("""{"full":"true"}""", true)]
    public void Full_AsksForAll(string parameters, bool all) => Assert.Equal(all, RulesDelivery.AsksForAll((JsonObject)JsonNode.Parse(parameters)!));

    [Fact]
    public void Ls_TakesFull_AsAnOptionalBoolean()
    {
        var ls = TeamMcpServer.Tools().OfType<JsonObject>().Single(tool => (string?)tool["name"] == TeamProtocol.List);
        Assert.Equal("boolean", (string?)ls["inputSchema"]!["properties"]!["full"]!["type"]);
        Assert.Empty(ls["inputSchema"]!["required"]!.AsArray());
        Assert.Contains("rules_state: unchanged", (string?)ls["description"]);
    }

    // ---- how many compactions there were ----

    [Fact]
    public void Compactions_AreCounted_OnceEach_InTheirOwnConversation()
    {
        var rules = Written();
        foreach (var (tokens, count) in new (long?, int)[] { (150_000, 0), (30_000, 1), (31_000, 1), (150_000, 1), (120_000, 1), (null, 1), (40_000, 2), (160_000, 2), (20_000, 3) })
        {
            rules.Read(Reading(tokens));
            Assert.Equal(count, rules.Compactions);
        }
        // Kept with the pane, through ls and a restart.
        rules.Given("v2", Session);
        Assert.Equal(3, rules.Saved!.Compactions);
        var again = new RulesDelivery(rules.Saved);
        again.Read(Reading(150_000));
        Assert.Equal(3, again.Compactions);
        again.Read(Reading(30_000));
        Assert.Equal((4, 4), (again.Compactions, again.Saved!.Compactions));
        // Another conversation begins at none.
        again.Read(Reading(20_000, "s2"));
        Assert.Equal((0, 0), (again.Compactions, again.Saved!.Compactions));
        Assert.Equal(0, new RulesDelivery(new SavedRules("v1", Session, -5, Session)).Compactions);
    }

    [Fact]
    public void Compactions_AreOfTheConversationOfTheReadings_WhicheverTheRulesWereGivenIn()
    {
        var rules = Written();
        foreach (var tokens in new long[] { 150_000, 30_000, 150_000, 30_000, 150_000, 30_000 }) rules.Read(Reading(tokens));
        Assert.Equal((3, 3, Session), (rules.Compactions, rules.Saved!.Compactions, rules.Saved.CompactedIn));
        // Rules given in the next one do not take them along, nor does a restart: its first word says whose the readings are, with the model alone in it.
        rules.Given("v1", "s2");
        var again = new RulesDelivery(rules.Saved);
        foreach (var known in new[] { rules, again })
        {
            Assert.Equal(3, known.Compactions);
            known.Read(new ContextReading("s2", null, null, null, "Model", _now));
            Assert.Equal((0, 0, null), (known.Compactions, known.Saved!.Compactions, known.Saved.CompactedIn));
        }
        // One of a conversation that was given none is its own too, and is not kept as the other's.
        rules = Written();
        foreach (var tokens in new long[] { 150_000, 30_000 }) rules.Read(Reading(tokens, "s3"));
        Assert.Equal((Session, 1, "s3"), (rules.Saved!.Session, rules.Saved.Compactions, rules.Saved.CompactedIn));
        again = new RulesDelivery(rules.Saved);
        again.Read(Reading(150_000));
        Assert.Equal(0, again.Compactions);
        // A count that names no conversation is nobody's.
        Assert.Equal(0, new RulesDelivery(new SavedRules("v1", Session, 3)).Compactions);
    }

    [Fact]
    public void SavedCompactions_AreWrittenOnlyWhenThereAreAny()
    {
        Assert.DoesNotContain("Compact", JsonSerializer.Serialize(new SavedRules("v1", Session)));
        Assert.Equal(new SavedRules("v1", Session, 3, "s2"), JsonSerializer.Deserialize<SavedRules>(JsonSerializer.Serialize(new SavedRules("v1", Session, 3, "s2"))));
        Assert.Equal(new SavedRules("v1", Session), JsonSerializer.Deserialize<SavedRules>("""{"Version":"v1","Session":"s1"}"""));
    }

    [Fact]
    public void TheHeader_SaysSoFromTheThirdOn_AsAnEstimate()
    {
        Assert.Null(RulesDelivery.HeaderNote(0));
        Assert.Null(RulesDelivery.HeaderNote(2));
        Assert.StartsWith("About 3 context resets noticed in this conversation.", RulesDelivery.HeaderNote(3));
        Assert.StartsWith("About 7 ", RulesDelivery.HeaderNote(7));
    }

    // ---- a sub-agent's, and the notes ----

    [Fact]
    public void ASubAgent_GetsThemWithTheNextMessage_OnlyWhenTheyAreDue()
    {
        Assert.Null(RulesDelivery.AfterMessage("Cite lines.", RulesDue.None));
        Assert.Equal(TeamSkill.TeammateHeading + " These were changed since they were last given here:\nCite lines.", RulesDelivery.AfterMessage("Cite lines.", RulesDue.Changed));
        Assert.EndsWith("These were given again after a compaction:\nCite lines.", RulesDelivery.AfterMessage("Cite lines.", RulesDue.Compacted));
        // One from before SicTerm kept what was given is given them once, and has a record from then on.
        Assert.EndsWith("These were not recorded as given in this conversation:\nCite lines.", RulesDelivery.AfterMessage("Cite lines.", RulesDue.NotGiven));
        // Taken out in Settings: said once, and nothing to repeat after a compaction, or to one that is not known to have had any.
        Assert.Contains("those given here earlier no longer apply", RulesDelivery.AfterMessage(" ", RulesDue.Changed));
        Assert.Null(RulesDelivery.AfterMessage(null, RulesDue.Compacted));
        Assert.Null(RulesDelivery.AfterMessage(null, RulesDue.NotGiven));
    }

    [Fact]
    public void AFollowUpOfFullLength_CarriesTheInstructionsWhole()
    {
        var custom = new string('c', TeamSkill.MaxCustom - 4) + "LAST";
        var rules = RulesDelivery.AfterMessage(custom, RulesDue.Changed)!;
        var (_, body, _) = TaskFiles.Compose("a (lead)", "Reviewer", new string('m', TeamText.MaxLength + 10), "k3m9xa", followUp: true, rules: rules);
        Assert.EndsWith("m\n\n" + rules + "\n", body);
        Assert.Contains(new string('m', TeamText.MaxLength), body);
        Assert.DoesNotContain(new string('m', TeamText.MaxLength + 1), body);
        // Without any, the file is the message alone.
        Assert.EndsWith("\n\nGo on.\n", TaskFiles.Compose("a (lead)", "Reviewer", "Go on.", "k3m9xa", followUp: true).Body);
    }

    [Fact]
    public void ALeadsNote_IsNotInAStopAtTheLimit_WhoseFieldsAreClosed_AndIsInEveryOtherAnswer()
    {
        var note = RulesDelivery.LeadNote(RulesDue.Changed);
        var stopped = TeamProtocol.WaitJson(new WaitAnswer(WaitAnswer.Quota, "turn_1") { Stop = new QuotaStop(QuotaSource.Hook, null, null) }, ChildControl.Lead);
        Assert.Equal(QuotaAnswer.Fields, TeamProtocol.WithRulesNote(stopped, note).Select(field => field.Key));
        foreach (var status in new[] { WaitAnswer.StillWorking, WaitAnswer.Done, WaitAnswer.Error })
            Assert.Equal(note, (string?)TeamProtocol.WithRulesNote(TeamProtocol.WaitJson(new WaitAnswer(status, "turn_1"), ChildControl.Lead), note)["rules_note"]);
        Assert.False(TeamProtocol.WithRulesNote([], null).ContainsKey("rules_note"));
    }

    [Fact]
    public void AVersion_IsTheSameForTheSameWords_AndShort()
    {
        Assert.Equal(RulesDelivery.VersionOf("a"), RulesDelivery.VersionOf("a"));
        Assert.NotEqual(RulesDelivery.VersionOf("a"), RulesDelivery.VersionOf("b"));
        Assert.Equal(12, RulesDelivery.VersionOf(null).Length);
    }
}
