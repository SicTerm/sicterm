using Sic.Core.Limits;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>The user's instructions from Settings → SicTeams reach a lead at its start and in ls, and both a lead and a sub-agent again after a change or a compaction.</summary>
public sealed class RulesDeliveryTests
{
    private const string Session = "s1";

    private static ContextReading Reading(long? tokens, string session = Session, double? percent = null) => new(session, percent, 200_000, tokens, null, DateTimeOffset.UtcNow);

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
