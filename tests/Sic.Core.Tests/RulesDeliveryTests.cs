using System.Text.Json;
using System.Text.Json.Nodes;
using Sic.Core.Limits;
using Sic.Core.Teams;
using Xunit;
using Xunit.Abstractions;

namespace Sic.Core.Tests;

/// <summary>The user's instructions from Settings → SicTeams reach a lead at its start and in ls, and both a lead and a sub-agent again after a change or a compaction.</summary>
public sealed class RulesDeliveryTests(ITestOutputHelper output)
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

    /// <summary>
    /// A status line's reading is read as it is put in the place of the one before, and may be held for that moment. Taken for none, it broke the readings: a lead was given all its rules with its
    /// next ls, and after another such moment with the one after that, though nothing had been dropped. One that stays unreadable is none, and has them given.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReadingThatIsHeldForAMoment_IsReadAllTheSame_AndOneThatStaysHeldHasThemGiven(bool letGo)
    {
        var (data, session) = (Directory.CreateTempSubdirectory("sic-rules-").FullName, Guid.NewGuid().ToString());
        try
        {
            void Says(int tokens)
            {
                _now += TimeSpan.FromSeconds(1);
                ClaudeStatusLine.Handle("{\"session_id\":\"" + session + "\",\"context_window\":{\"context_window_size\":1000000,\"current_usage\":{\"input_tokens\":" + tokens + "}}}", data, _now, (_, _) => null);
            }
            var rules = new RulesDelivery();
            Says(120_000);
            rules.Read(ClaudeStatusLine.ReadContext(data, session));
            Assert.True(rules.Accept(rules.Offer("v1", session, _now)));
            Says(130_000);
            using (var held = new FileStream(ClaudeStatusLine.ContextFile(data, session)!, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var read = Task.Run(() => ClaudeStatusLine.ReadContext(data, session));
                // Some while into its tries, which a busy PC only makes longer.
                if (letGo) { await Task.Delay(30); held.Dispose(); }
                rules.Read(await read);
            }
            Assert.Equal(letGo, rules.TryLeaveOut("v1", session, _now));
            // Nor does one good reading after it mend what was not seen.
            Says(140_000);
            rules.Read(ClaudeStatusLine.ReadContext(data, session));
            Assert.Equal(letGo, rules.TryLeaveOut("v1", session, _now));
            Assert.Null(ClaudeStatusLine.ReadContext(data, Guid.NewGuid().ToString()));
        }
        finally { Directory.Delete(data, recursive: true); }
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

    // ---- the profiles and models beside them ----

    private const string Codex = """{"codex":[{"id":"gpt-6.2-sol","name":"GPT-6.2 Sol"}]}""";

    /// <summary>ls's answer before the rules are put in: one profile, on <paramref name="hosts"/> and with a <paramref name="quota"/> if given, and <paramref name="models"/>, null for none found.</summary>
    private static JsonObject Listing(string? models = Codex, string? quota = null, string hosts = "local", string mode = "Ask")
    {
        var profile = new JsonObject { ["id"] = "codex-ask", ["name"] = "Codex (ask)", ["agent"] = "codex", ["permission_mode"] = mode, ["model"] = "the agent's default", ["agents_may_start"] = true, ["hosts"] = new JsonArray(hosts) };
        if (quota is not null) profile["quota"] = new JsonObject { ["pool"] = "codex", ["state"] = "reached", ["resets_at"] = quota };
        var answer = new JsonObject { ["pane"] = "local:p1", ["direct"] = true, ["posture"] = null, ["children"] = new JsonArray(new JsonObject { ["pane"] = "local:p2", ["state"] = "idle" }), ["profiles"] = new JsonArray(profile) };
        if (models is not null) answer["models"] = JsonNode.Parse(models);
        return answer;
    }

    /// <summary>One ls after the response that calls it, its receipt sent back unless the answer was <paramref name="lost"/>.</summary>
    private JsonObject Ls(RulesDelivery rules, JsonObject listing, bool lost = false, bool all = false, string? caller = Session, string text = "Rules.")
    {
        rules.Read(Reading(_used += 500, caller ?? Session));
        var answer = rules.Tell(listing, "Lead.", text, caller, _now, all);
        if (WaitReceipt.Take(answer) is { } receipt && !lost) Assert.True(rules.Accept((string)receipt["rules"]!));
        return answer;
    }

    private long _used = 60_000;

    /// <summary>What an answer has of the rules, the profiles and the models: whole, unchanged, none, or neither of those as it should be.</summary>
    private static string Has(JsonObject answer)
    {
        string List(string field) => (answer.ContainsKey(field), (string?)answer[field + "_state"]) switch
        {
            (true, null) => answer[field] is JsonObject { Count: 0 } ? "empty" : "whole", (false, "unchanged") => "unchanged", (false, null) => "none", _ => "both"
        };
        var rules = (string?)answer["rules_state"] is not { } state ? (string?)answer["rules"] is not null && (string?)answer["posture"] is not null ? "whole" : "bad"
            : answer["rules"] is null && answer["posture"] is null && (string?)answer["rules_hint"] == RulesDelivery.UnchangedHint ? state : "bad";
        return rules + " " + List("profiles") + " " + List("models");
    }

    [Fact]
    public void Lists_AreLeftOutOfARepeat_AndGivenAgainWhenAskedForAll()
    {
        var rules = new RulesDelivery();
        Assert.Equal("whole whole whole", Has(Ls(rules, Listing())));
        var repeat = Ls(rules, Listing());
        Assert.Equal("unchanged unchanged unchanged", Has(repeat));
        // What is live stays, and nothing is left to acknowledge.
        Assert.True(repeat.ContainsKey("children") && (bool)repeat["direct"]!);
        rules.Read(Reading(_used += 500));
        Assert.False(rules.Tell(Listing(), "Lead.", "Rules.", Session, _now).ContainsKey(WaitReceipt.Field));
        Assert.Equal("whole whole whole", Has(Ls(rules, Listing(), all: true)));
        Assert.Equal("unchanged unchanged unchanged", Has(Ls(rules, Listing())));
        foreach (var word in new[] { "posture", "rules", "profiles", "models", "full: true" }) Assert.Contains(word, RulesDelivery.UnchangedHint);
    }

    [Fact]
    public void EachList_IsGivenAgainByItself_WhenItChanged()
    {
        var rules = new RulesDelivery();
        Ls(rules, Listing());
        // A limit reached, another reset, and the limit gone; and another host.
        foreach (var changed in new Func<JsonObject>[] { () => Listing(quota: "2026-12-27T12:00:00Z"), () => Listing(quota: "2026-12-27T14:00:00Z"), () => Listing(), () => Listing(hosts: "wsl:Ubuntu") })
        {
            var answer = Ls(rules, changed());
            Assert.Equal("unchanged whole unchanged", Has(answer));
            Assert.True(JsonNode.DeepEquals(changed()["profiles"], answer["profiles"]));
            Assert.Equal("unchanged unchanged unchanged", Has(Ls(rules, changed())));
        }
        const string more = """{"codex":[{"id":"gpt-6.2-sol"},{"id":"new"}]}""";
        Assert.Equal("unchanged unchanged whole", Has(Ls(rules, Listing(more, hosts: "wsl:Ubuntu"))));
        Assert.Equal("unchanged unchanged unchanged", Has(Ls(rules, Listing(more, hosts: "wsl:Ubuntu"))));
        Assert.Equal("unchanged whole whole", Has(Ls(rules, Listing())));
        // What Settings has of a profile, or other rules, give everything again.
        Assert.Equal("whole whole whole", Has(Ls(rules, Listing(mode: "Auto"))));
        Assert.Equal("whole whole whole", Has(Ls(rules, Listing(mode: "Auto"), text: "Other rules.")));
        Assert.Equal("unchanged unchanged unchanged", Has(Ls(rules, Listing(mode: "Auto"), text: "Other rules.")));
    }

    [Fact]
    public void ModelsThatAreGone_AreToldByAnEmptyList_AndNoneFromTheStartByNothing()
    {
        var rules = new RulesDelivery();
        Assert.Equal("whole whole none", Has(Ls(rules, Listing(null))));
        Assert.Equal("unchanged unchanged none", Has(Ls(rules, Listing(null))));
        Assert.Equal("unchanged unchanged whole", Has(Ls(rules, Listing())));
        // Told until it arrived, then no more, and again with everything.
        Assert.Equal("unchanged unchanged empty", Has(Ls(rules, Listing(null), lost: true)));
        Assert.Equal("unchanged unchanged empty", Has(Ls(rules, Listing(null))));
        Assert.Equal("unchanged unchanged unchanged", Has(Ls(rules, Listing(null))));
        Assert.Equal("whole whole empty", Has(Ls(rules, Listing(null), all: true)));
        Assert.Equal("unchanged unchanged whole", Has(Ls(rules, Listing())));
        // Gone as the rules changed too.
        Assert.Equal("whole whole empty", Has(Ls(rules, Listing(null), text: "Other rules.")));
        // Another conversation was never told of any.
        Assert.Equal("whole whole none", Has(Ls(rules, Listing(null), caller: "s2")));
    }

    [Fact]
    public void AChangedList_CountsOnceItArrived_AndLeavesTheRulesAsTheyWereGiven()
    {
        var rules = new RulesDelivery();
        Ls(rules, Listing());
        var saved = rules.Saved;
        const string reset = "2026-12-27T12:00:00Z";
        Assert.Equal("unchanged whole unchanged", Has(Ls(rules, Listing(quota: reset), lost: true)));
        // Not known to have arrived: it is given again, and so is the one before it, since either may be the last the agent has.
        Assert.Equal("unchanged whole unchanged", Has(Ls(rules, Listing(quota: reset), lost: true)));
        Assert.Equal("unchanged whole unchanged", Has(Ls(rules, Listing())));
        // Those two may still be on their way, and arrive after it, until their time is over.
        Assert.Equal("unchanged whole unchanged", Has(Ls(rules, Listing())));
        _now += RulesDelivery.OnItsWay;
        Assert.Equal("unchanged whole unchanged", Has(Ls(rules, Listing())));
        Assert.Equal("unchanged unchanged unchanged", Has(Ls(rules, Listing())));
        Assert.Same(saved, rules.Saved);
        // Only the last receipt counts, and once.
        string Offered(JsonObject listing) { rules.Read(Reading(_used += 500)); return (string)rules.Tell(listing, "Lead.", "Rules.", Session, _now)[WaitReceipt.Field]!["rules"]!; }
        var (first, second) = (Offered(Listing(quota: reset)), Offered(Listing(null, quota: reset)));
        Assert.Equal((false, true, false), (rules.Accept(first), rules.Accept(second), rules.Accept(second)));
        Assert.Equal("unchanged unchanged unchanged", Has(Ls(rules, Listing(null, quota: reset))));
    }

    [Fact]
    public void AChangedList_DoesNotMoveWhatTheReadingsAreComparedWith()
    {
        var rules = new RulesDelivery();
        rules.Read(Reading(100_000));
        rules.Accept((string)rules.Tell(Listing(), "Lead.", "Rules.", Session, _now)[WaitReceipt.Field]!["rules"]!);
        // Two small falls, with a list given between them: together they are one that may have taken the rules along.
        rules.Read(Reading(98_000));
        var list = rules.Tell(Listing(hosts: "wsl:Ubuntu"), "Lead.", "Rules.", Session, _now);
        Assert.Equal("unchanged whole unchanged", Has(list));
        Assert.True(rules.Accept((string)list[WaitReceipt.Field]!["rules"]!));
        rules.Read(Reading(96_500));
        Assert.Equal("whole whole whole", Has(rules.Tell(Listing(hosts: "wsl:Ubuntu"), "Lead.", "Rules.", Session, _now)));
    }

    [Theory]
    [InlineData("gap")]
    [InlineData("dropped")]
    [InlineData("compacted")]
    public void AReceiptOfAListAfterABreak_CountsNothing_AndAllIsGivenAgain(string how)
    {
        var rules = new RulesDelivery();
        Ls(rules, Listing());
        rules.Read(Reading(_used += 500));
        var id = (string)rules.Tell(Listing(hosts: "wsl:Ubuntu"), "Lead.", "Rules.", Session, _now)[WaitReceipt.Field]!["rules"]!;
        rules.Read(how switch { "gap" => null, "dropped" => Reading(_used -= 4_000), _ => Reading(_used = 20_000) });
        Assert.False(rules.Accept(id));
        Assert.Equal(how == "compacted" ? RulesDue.Compacted : RulesDue.None, rules.Due(RulesDelivery.VersionOf("Rules."), Session));
        Assert.Equal("whole whole whole", Has(Ls(rules, Listing(hosts: "wsl:Ubuntu"))));
        Assert.Equal("unchanged unchanged unchanged", Has(Ls(rules, Listing(hosts: "wsl:Ubuntu"))));
    }

    [Fact]
    public void Lists_AreGiven_AfterARestart_InAnotherConversation_AndToACallerThatIsNotCertain()
    {
        var rules = new RulesDelivery();
        Ls(rules, Listing());
        var again = new RulesDelivery(rules.Saved);
        Assert.Equal("whole whole whole", Has(Ls(again, Listing())));
        Assert.Equal("unchanged unchanged unchanged", Has(Ls(again, Listing())));
        Assert.Equal("whole whole whole", Has(Ls(again, Listing(), caller: "s2")));
        Assert.Equal("whole whole whole", Has(Ls(rules, Listing(), caller: null)));
        Assert.Equal("whole whole whole", Has(Ls(rules, Listing())));
        // One that sends no receipt, as in a shell, says nothing of what the agent has: the next has all.
        rules.Given(RulesDelivery.VersionOf("Rules."), Session);
        Assert.Equal("whole whole whole", Has(Ls(rules, Listing())));
    }

    [Fact]
    public void Lists_GivenWithoutAReceipt_AsWhileDirectIsOff_AreForgotten_AndTheRulesAreNot()
    {
        var rules = new RulesDelivery();
        Ls(rules, Listing());
        rules.Listed(Listing(), null, Session, _now);
        Assert.Equal("unchanged whole whole", Has(Ls(rules, Listing())));
        Assert.Equal("unchanged unchanged unchanged", Has(Ls(rules, Listing())));
        // What went to another conversation says nothing of this one.
        rules.Listed(Listing(hosts: "wsl:Ubuntu"), null, "s2", _now);
        Assert.Equal("unchanged unchanged unchanged", Has(Ls(rules, Listing())));
        // Nor does a receipt still on its way bring back what was given before.
        rules.Read(Reading(_used += 500));
        var id = (string)rules.Tell(Listing(hosts: "wsl:Ubuntu"), "Lead.", "Rules.", Session, _now)[WaitReceipt.Field]!["rules"]!;
        rules.Listed(Listing(), null, Session, _now);
        Assert.True(rules.Accept(id));
        Assert.Equal("unchanged whole whole", Has(Ls(rules, Listing(hosts: "wsl:Ubuntu"))));
        // Nor is it known which of the two arrives last, until the one without a receipt has had its time.
        Assert.Equal("unchanged whole unchanged", Has(Ls(rules, Listing(hosts: "wsl:Ubuntu"))));
        _now += RulesDelivery.OnItsWay;
        Ls(rules, Listing(hosts: "wsl:Ubuntu"));
        Assert.Equal("unchanged unchanged unchanged", Has(Ls(rules, Listing(hosts: "wsl:Ubuntu"))));
    }

    private const string Reset = "2026-12-27T12:00:00Z";

    /// <summary>ls's answer to a call that overlaps others: the id of its receipt, which comes back when the test says so.</summary>
    private string Overlapping(RulesDelivery rules, JsonObject listing, string text = "Rules.", bool all = false)
    {
        rules.Read(Reading(_used += 500));
        return (string)rules.Tell(listing, "Lead.", text, Session, _now, all)[WaitReceipt.Field]!["rules"]!;
    }

    [Theory]
    // The older answer written out last: its receipt comes after the newer one's, comes only once its time is over, or is lost.
    [InlineData("last", false)]
    [InlineData("late", false)]
    [InlineData("lost", false)]
    // Its receipt comes first, though the newer was on its way too.
    [InlineData("first", false)]
    // And where both have everything.
    [InlineData("last", true)]
    [InlineData("late", true)]
    [InlineData("lost", true)]
    [InlineData("first", true)]
    public void OfTwoAnswersOnTheirWay_TheOlderMayArriveLast_SoWhatTheyDifferInIsGivenAgain(string older, bool all)
    {
        var rules = new RulesDelivery();
        Ls(rules, Listing(hosts: "wsl:Ubuntu"));
        var a = Overlapping(rules, Listing(), all: all);
        // The limit was reached meanwhile. One that is late was offered long before, and is taken for lost until its receipt comes.
        if (older == "late") _now += RulesDelivery.OnItsWay;
        var b = Overlapping(rules, Listing(quota: Reset), all: all);
        if (older == "first") Assert.False(rules.Accept(a));
        Assert.True(rules.Accept(b));
        if (older is "last" or "late") Assert.False(rules.Accept(a));
        var next = Ls(rules, Listing(quota: Reset));
        Assert.Equal("unchanged whole unchanged", Has(next));
        Assert.Equal(Reset, (string?)next["profiles"]![0]!["quota"]!["resets_at"]);
        if (older == "lost") { _now += RulesDelivery.OnItsWay; Ls(rules, Listing(quota: Reset)); }
        Assert.Equal("unchanged unchanged unchanged", Has(Ls(rules, Listing(quota: Reset))));
    }

    [Fact]
    public void OfTwoAnswersOnTheirWay_WithOtherRules_NeitherIsCountedOn_AndWithTheSame_TheOrderIsNoMatter()
    {
        foreach (var late in new[] { false, true })
        {
            var rules = new RulesDelivery();
            rules.Read(Reading(_used));
            var a = Overlapping(rules, Listing(), "Old rules.");
            if (late) _now += RulesDelivery.OnItsWay;
            var b = Overlapping(rules, Listing());
            Assert.Equal((true, false), (rules.Accept(b), rules.Accept(a)));
            Assert.Equal("whole whole whole", Has(Ls(rules, Listing())));
            Assert.Equal("unchanged unchanged unchanged", Has(Ls(rules, Listing())));
            // The same in both.
            (a, b) = (Overlapping(rules, Listing(), all: true), Overlapping(rules, Listing(), all: true));
            Assert.Equal((true, false), (rules.Accept(b), rules.Accept(a)));
            Assert.Equal("unchanged unchanged unchanged", Has(Ls(rules, Listing())));
        }
    }

    [Fact]
    public void ModelsThatAreGone_AreToldToEveryConversationThatHadThem()
    {
        var rules = new RulesDelivery();
        Ls(rules, Listing());
        Ls(rules, Listing(), caller: "s2");
        // Back in the first, by itself and with everything asked for; one that never had any is not told.
        Assert.Equal("whole whole empty", Has(Ls(rules, Listing(null))));
        Assert.Equal("whole whole empty", Has(Ls(rules, Listing(null), all: true)));
        Assert.Equal("whole whole empty", Has(Ls(rules, Listing(null), caller: "S2")));
        Assert.Equal("whole whole none", Has(Ls(rules, Listing(null), caller: "s3")));
        // Listed while Direct was off, or in a shell.
        rules.Listed(Listing(), null, "s4", _now);
        rules.Listed(Listing(null), null, "s5", _now);
        Assert.Equal("whole whole empty", Has(Ls(rules, Listing(null), caller: "s4")));
        Assert.Equal("whole whole none", Has(Ls(rules, Listing(null), caller: "s5")));
    }

    [Fact]
    public void ModelsThatAreGone_AreTold_WhereItIsNotKnownWhoHadThem()
    {
        // To a caller that was not certain, before or now.
        var rules = new RulesDelivery();
        rules.Listed(Listing(), null, null, _now);
        Assert.Equal("whole whole empty", Has(Ls(rules, Listing(null))));
        rules = new();
        Ls(rules, Listing());
        Assert.Equal("whole whole empty", Has(Ls(rules, Listing(null), caller: null)));
        // More conversations than are kept: the first is told still, and so is any other.
        rules = new();
        for (var i = 0; i <= RulesDelivery.MostKept; i++) rules.Listed(Listing(), null, "c" + i, _now);
        foreach (var caller in new[] { "c0", "c" + RulesDelivery.MostKept, "new" }) Assert.Equal("whole whole empty", Has(Ls(rules, Listing(null), caller: caller)));
    }

    [Fact]
    public void ModelsThatAreGone_AreTold_AfterARestart_ToAnyConversationThePaneMayHaveHad()
    {
        // Only the last conversation is saved, and the one before it had them too.
        var rules = new RulesDelivery();
        Ls(rules, Listing());
        Ls(rules, Listing(), caller: "s2");
        Assert.Equal("s2", rules.Saved!.Session);
        foreach (var caller in new[] { Session, "s2", null }) Assert.Equal("whole whole empty", Has(Ls(new RulesDelivery(rules.Saved), Listing(null), caller: caller)));
        // Listed while Direct was off alone, nothing was saved: that the pane was resumed says it.
        rules = new();
        rules.Listed(Listing(), null, Session, _now);
        Assert.Null(rules.Saved);
        rules = new(rules.Saved, resumed: true);
        Assert.Equal("whole whole empty", Has(Ls(rules, Listing(null))));
        Assert.Equal("unchanged unchanged unchanged", Has(Ls(rules, Listing(null))));
        // A new pane was told of none.
        Assert.Equal("whole whole none", Has(Ls(new RulesDelivery(), Listing(null))));
    }

    [Fact]
    public void ModelsThatAreGone_AreTold_WhileDirectIsOff_AlsoAfterARestart()
    {
        // As ls answers without a receipt: the models it says there are, null when it says nothing of them.
        string? Off(RulesDelivery rules, string? models, string? caller = Session)
        {
            var answer = Listing(models);
            rules.Listed(answer, null, caller, _now);
            answer = RulesDelivery.PutIn(answer, null, null, leftOut: false);
            Assert.True(answer.ContainsKey("rules") && answer["rules"] is null && answer.ContainsKey("profiles") && !answer.ContainsKey("models_state"));
            return answer["models"]?.ToJsonString();
        }
        // Off all along: nothing is saved, and the pane is known to be resumed.
        var rules = new RulesDelivery();
        Assert.Equal(Codex, Off(rules, Codex));
        Assert.Equal("{}", Off(rules, null));
        Assert.Null(rules.Saved);
        rules = new(rules.Saved, resumed: true);
        foreach (var caller in new[] { Session, "s2", null }) Assert.Equal("{}", Off(rules, null, caller));
        // On before the restart, and off after it.
        rules = new();
        Ls(rules, Listing());
        Assert.Equal("{}", Off(new(rules.Saved), null));
        // A new pane was told of none, and models there are stay as they are.
        rules = new();
        Assert.Null(Off(rules, null));
        Assert.Null(Off(rules, null, caller: null));
        Assert.Equal(Codex, Off(new(null, resumed: true), Codex));
    }

    [Theory]
    [InlineData(RulesDelivery.MostKept - 2)]
    [InlineData(RulesDelivery.MostKept - 1)]
    [InlineData(RulesDelivery.MostKept)]
    [InlineData(RulesDelivery.MostKept + 20)]
    public void AReceiptThatComesAfterMoreAnswersThanAreKept_HasWhatItMayContradictGivenAgain(int between)
    {
        var rules = new RulesDelivery();
        Ls(rules, Listing());
        var old = Overlapping(rules, Listing(), all: true);
        for (var i = 0; i < between; i++) Overlapping(rules, Listing(quota: Reset), all: true);
        // All of them had their time, and the new list is counted on until the oldest answer turns out to have been written out last.
        _now += RulesDelivery.OnItsWay;
        Ls(rules, Listing(quota: Reset));
        Assert.Equal("unchanged unchanged unchanged", Has(Ls(rules, Listing(quota: Reset))));
        Assert.False(rules.Accept(old));
        Assert.Equal(Reset, (string?)Ls(rules, Listing(quota: Reset))["profiles"]?[0]!["quota"]!["resets_at"]);
        Assert.Equal("unchanged unchanged unchanged", Has(Ls(rules, Listing(quota: Reset))));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(RulesDelivery.MostKept + 20)]
    public void AnAnswerStillOnItsWay_IsReckonedWith_ThoughMoreCameAfterItThanAreKept(int after)
    {
        var rules = new RulesDelivery();
        Ls(rules, Listing());
        rules.Read(Reading(_used += 500));
        // All at one moment; the receipt of the first is lost, and it may be written out after the last.
        string Offered(JsonObject listing) => (string)rules.Tell(listing, "Lead.", "Rules.", Session, _now, all: true)[WaitReceipt.Field]!["rules"]!;
        Offered(Listing());
        var last = "";
        for (var i = 0; i < after; i++) last = Offered(Listing(quota: Reset));
        Assert.True(rules.Accept(last));
        Assert.True(Ls(rules, Listing(quota: Reset)).ContainsKey("profiles"));
        _now += RulesDelivery.OnItsWay;
        Ls(rules, Listing(quota: Reset));
        Assert.Equal("unchanged unchanged unchanged", Has(Ls(rules, Listing(quota: Reset))));
    }

    [Fact]
    public void ProfilesVersion_GoesByWhatSettingsHas_NotByHostsOrLimits()
    {
        var version = RulesDelivery.ProfilesVersion(Listing());
        Assert.Equal(version, RulesDelivery.ProfilesVersion(Listing(quota: "2026-12-27T12:00:00Z", hosts: "wsl:Ubuntu")));
        Assert.NotEqual(version, RulesDelivery.ProfilesVersion(Listing(mode: "Auto")));
    }

    [Fact]
    public void ARepeat_IsFarSmaller_ThanTheFirst_AndThanOneWithItsLists()
    {
        // The built-in profiles, eight models for each agent and two sub-agents, written as an agent's tool call has them.
        static JsonObject Full()
        {
            var profiles = TeamProfiles.Presented(TeamProfiles.Defaults());
            return new JsonObject
            {
                ["pane"] = "local:p1", ["host"] = "local", ["direct"] = true, ["may_direct"] = true, ["why_not"] = null, ["posture"] = null, ["auto_wake"] = new JsonObject { ["available"] = true },
                ["tasks"] = new JsonObject { ["open"] = new JsonArray() },
                ["children"] = new JsonArray([.. Enumerable.Range(2, 2).Select(i => (JsonNode)new JsonObject
                {
                    ["pane"] = "local:p" + i, ["host"] = "local", ["role"] = "Reviewer", ["profile"] = "codex-ask", ["agent"] = "codex", ["state"] = "working", ["control"] = "lead", ["model"] = "gpt-6.2-sol",
                    ["model_verified"] = true, ["turns"] = 1, ["folder"] = @"D:\Repos\thing", ["pending_turns"] = new JsonArray(new JsonObject { ["turn"] = "t1", ["status"] = "still_working", ["origin"] = "lead" })
                })]),
                ["profiles"] = new JsonArray([.. profiles.Select(profile => (JsonNode)new JsonObject
                {
                    ["id"] = profile.Id, ["name"] = profile.Name, ["agent"] = profile.Agent, ["permission_mode"] = profile.PermissionMode, ["model"] = "the agent's default", ["agents_may_start"] = true, ["hosts"] = new JsonArray("local")
                })]),
                ["models"] = new JsonObject(profiles.Select(profile => profile.Agent).Distinct().Select(agent => KeyValuePair.Create(agent,
                    (JsonNode?)new JsonArray([.. Enumerable.Range(1, 8).Select(i => (JsonNode)new JsonObject { ["id"] = agent + "-model-" + i, ["name"] = "Model " + i })]))))
            };
        }
        static int Size(JsonObject answer) => answer.ToJsonString(new JsonSerializerOptions { WriteIndented = true }).Length;
        var (rules, text) = (new RulesDelivery(), TeamSkill.Build(TeamVoice.Default));
        var first = Size(Ls(rules, Full(), text: text));
        var repeat = Size(Ls(rules, Full(), text: text));
        // What a repeat was while only the posture and the rules were left out.
        var listed = Size(RulesDelivery.PutIn(Full(), "Lead.", text, leftOut: true));
        output.WriteLine($"first {first}, repeat with its lists {listed}, repeat {repeat}: {1 - (double)repeat / listed:P0} less than with them, {1 - (double)repeat / first:P0} less than the first");
        Assert.True(repeat < first * 0.15, $"{repeat} of {first}");
        Assert.True(repeat < listed * 0.3, $"{repeat} of {listed}");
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
        foreach (var field in new[] { "rules", "profiles", "models" })
        {
            Assert.Contains(field + "_state: unchanged", (string?)ls["description"]);
            Assert.Contains(field, (string?)ls["inputSchema"]!["properties"]!["full"]!["description"]);
            // The rules say so too, for a lead whose client shows no more of a tool than its name.
            Assert.Contains(field + "_state", TeamSkill.Text);
        }
        Assert.Contains("call ls with full: true", TeamSkill.Text);
        // Antigravity's plugin does not repeat it: another word there would have every installed one called outdated.
        Assert.DoesNotContain("_state", AgyPlugin.Rules);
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
