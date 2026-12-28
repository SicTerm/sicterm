using System.Text.Json;
using Sic.Core.Agents;
using Sic.Core.Shell;
using Sic.Core.State;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>The two-step Get set up guide and the compact Settings → SicTeams page: when the guide opens, its words, and the page's short labels.</summary>
public sealed class SetupGuideTests
{
    [Fact]
    public void Due_OnAFreshInstallUntilOpened()
    {
        var fresh = new AppPreferences();
        Assert.Equal(0, fresh.SetupGuideSeen);
        SetupGuide.Adopt(fresh);
        Assert.True(SetupGuide.Due(fresh.SetupGuideSeen));
        Assert.False(SetupGuide.Due(SetupGuide.Version));
    }

    [Fact]
    public void Adopt_MarksAnUpgradeSeenSoItIsNeverOpenedOnItsOwn()
    {
        // A settings file from before the guide, whose welcome had been shown: no SetupGuideSeen key at all.
        var read = JsonSerializer.Deserialize<AppPreferences>("""{"WelcomeSeen":1}""")!;
        Assert.Equal(0, read.SetupGuideSeen);
        SetupGuide.Adopt(read);
        Assert.Equal(SetupGuide.Version, read.SetupGuideSeen);
        Assert.False(SetupGuide.Due(read.SetupGuideSeen));
    }

    [Fact]
    public void Adopt_LeavesAFreshFileDueAndAKeptNumberAlone()
    {
        var fresh = JsonSerializer.Deserialize<AppPreferences>("{}")!;
        SetupGuide.Adopt(fresh);
        Assert.True(SetupGuide.Due(fresh.SetupGuideSeen));
        var seen = new AppPreferences { WelcomeSeen = 1, SetupGuideSeen = SetupGuide.Version };
        SetupGuide.Adopt(seen);
        Assert.Equal(SetupGuide.Version, seen.SetupGuideSeen);
    }

    [Theory]
    // An upgrade with SicTeams off: the one notice is due.
    [InlineData(1, 0, false, SetupGuide.Version, true)]
    // SicTeams already on: nothing to say.
    [InlineData(1, 0, true, SetupGuide.Version, false)]
    // A fresh install, which gets the guide itself.
    [InlineData(0, 0, false, 0, false)]
    // The guide already seen, or this upgrade already adopted.
    [InlineData(1, SetupGuide.Version, false, SetupGuide.Version, false)]
    public void Adopt_MakesTheSicTeamsNoticeDueOnAnUpgradeWithSicTeamsOff(int welcomeSeen, int guideSeen, bool teams, int expectedSeen, bool due)
    {
        var preferences = new AppPreferences { WelcomeSeen = welcomeSeen, SetupGuideSeen = guideSeen, AllowAgentTeams = teams };
        SetupGuide.Adopt(preferences);
        Assert.Equal(expectedSeen, preferences.SetupGuideSeen);
        Assert.Equal(due, preferences.SicTeamsNoticeDue);
    }

    [Fact]
    public void Adopt_LeavesANoticeStillDueFromAnEarlierLaunch()
    {
        var preferences = new AppPreferences { WelcomeSeen = 1, SetupGuideSeen = SetupGuide.Version, SicTeamsNoticeDue = true };
        SetupGuide.Adopt(preferences);
        Assert.True(preferences.SicTeamsNoticeDue);
    }

    [Fact]
    public void Guide_IsSeenOnlyOnceItIsFinishedSkippedOrClosed()
    {
        foreach (var result in Enum.GetValues<SetupGuideResult>())
        {
            var preferences = new AppPreferences { WelcomeSeen = 1 };
            Assert.True(SetupGuide.Begin(preferences));
            Assert.False(SetupGuide.Begin(preferences));
            Assert.Equal((0, true), (preferences.SetupGuideSeen, preferences.SetupGuideUnfinished));
            var gaveWay = result is SetupGuideResult.InstallStarted or SetupGuideResult.SettingsOpened;
            Assert.Equal(gaveWay, SetupGuide.GaveWay(result));
            Assert.Equal(!gaveWay, SetupGuide.End(preferences, result));
            Assert.Equal(gaveWay ? (0, true) : (SetupGuide.Version, false), (preferences.SetupGuideSeen, preferences.SetupGuideUnfinished));
        }
        // Opened again from Settings once it was seen, only an install in it leaves it unfinished.
        var seen = new AppPreferences { SetupGuideSeen = SetupGuide.Version };
        Assert.False(SetupGuide.Begin(seen));
        Assert.False(SetupGuide.End(seen, SetupGuideResult.Closed));
        Assert.True(SetupGuide.End(seen, SetupGuideResult.InstallStarted));
        Assert.True(seen.SetupGuideUnfinished);
        Assert.True(SetupGuide.End(seen, SetupGuideResult.Finished));
        Assert.Equal((SetupGuide.Version, false), (seen.SetupGuideSeen, seen.SetupGuideUnfinished));
    }

    [Fact]
    public void Guide_InterruptedByAnInstall_IsStillUnfinishedAtTheNextLaunch()
    {
        var preferences = new AppPreferences { WelcomeSeen = 1 };
        SetupGuide.Begin(preferences);
        SetupGuide.End(preferences, SetupGuideResult.InstallStarted);
        var next = JsonSerializer.Deserialize<AppPreferences>(JsonSerializer.Serialize(preferences))!;
        // The welcome was shown and the guide not seen, as in an upgrade, which it is not.
        SetupGuide.Adopt(next);
        Assert.Equal((0, true, false), (next.SetupGuideSeen, next.SetupGuideUnfinished, next.SicTeamsNoticeDue));
        Assert.Equal(1, SetupGuide.ContinueStep(SetupGap.Both));
        Assert.Equal(1, SetupGuide.ContinueStep(SetupGap.Agent));
        // PowerShell alone is no reason to go back: step 2 is what is left.
        Assert.Equal(2, SetupGuide.ContinueStep(SetupGap.PowerShell));
        Assert.Equal(2, SetupGuide.ContinueStep(SetupGap.None));
        SetupGuide.End(next, SetupGuideResult.Finished);
        Assert.DoesNotContain(nameof(AppPreferences.SetupGuideUnfinished), JsonSerializer.Serialize(next));
    }

    [Fact]
    public void SetupGuideSeen_IsKeptInTheSettingsFile()
    {
        var read = JsonSerializer.Deserialize<AppPreferences>(JsonSerializer.Serialize(new AppPreferences { SetupGuideSeen = SetupGuide.Version }))!;
        Assert.Equal(SetupGuide.Version, read.SetupGuideSeen);
    }

    [Fact]
    public void LeadAgents_AreTheBuiltInsThatCanLead()
    {
        Assert.Equal(["agy", "claude", "codex", "opencode"], SetupGuide.LeadAgents);
        Assert.All(SetupGuide.LeadAgents, id => Assert.True(AgentAdapters.Of(id).CanLead));
        Assert.False(AgentAdapters.Of("grok").CanLead);
        // Every lead agent has a row in step 1.
        Assert.All(SetupGuide.LeadAgents, id => Assert.NotNull(SetupCatalog.Item(id)));
    }

    [Theory]
    // Detection pending or failed: not checked, never claimed missing.
    [InlineData("claude", null, true, AgyPluginState.Absent, "Not checked", false)]
    [InlineData("agy", null, true, AgyPluginState.Installed, "Not checked", false)]
    [InlineData("claude", false, true, AgyPluginState.Absent, "Not installed", false)]
    [InlineData("agy", false, true, AgyPluginState.Installed, "Not installed", false)]
    // Installed but switched off in Settings → Agents: SicTerm starts no pane of it, whatever the plugin.
    [InlineData("claude", true, false, AgyPluginState.Absent, "Off in Settings → Agents", false)]
    [InlineData("agy", true, false, AgyPluginState.Installed, "Off in Settings → Agents", false)]
    [InlineData("claude", true, true, AgyPluginState.Absent, "Ready", true)]
    [InlineData("codex", true, true, AgyPluginState.Absent, "Ready", true)]
    [InlineData("opencode", true, true, AgyPluginState.Absent, "Ready", true)]
    [InlineData("agy", true, true, AgyPluginState.Installed, "Ready", true)]
    [InlineData("agy", true, true, AgyPluginState.Absent, "Plugin not installed", false)]
    // An older plugin still leads, without the newest rules.
    [InlineData("agy", true, true, AgyPluginState.Outdated, "Update available", true)]
    [InlineData("agy", true, true, AgyPluginState.Disabled, "Disabled", false)]
    [InlineData("agy", true, true, AgyPluginState.Elsewhere, "Plugin for another copy", false)]
    public void LeadStatus_IsReadyOrSaysWhatIsMissing(string id, bool? detected, bool on, AgyPluginState plugin, string status, bool ready)
    {
        Assert.Equal(status, SetupGuide.LeadStatus(id, detected, on, plugin));
        Assert.Equal(ready, SetupGuide.LeadReady(id, detected, on, plugin));
    }

    [Theory]
    [InlineData(SetupGuideResult.Finished, 0, true, true)]
    [InlineData(SetupGuideResult.Skipped, 0, true, true)]
    [InlineData(SetupGuideResult.Closed, 0, true, true)]
    // An install's tab just opened: Add folders would cover it.
    [InlineData(SetupGuideResult.InstallStarted, 0, true, false)]
    // And it would cover the Settings that step 1's row for WSL2 opened.
    [InlineData(SetupGuideResult.SettingsOpened, 0, true, false)]
    [InlineData(SetupGuideResult.Finished, 2, true, false)]
    [InlineData(SetupGuideResult.Finished, 0, false, false)]
    public void OffersFolders_NeverOverAnInstallTab(SetupGuideResult guide, int folders, bool agentFound, bool expected)
        => Assert.Equal(expected, SetupGuide.OffersFolders(guide, folders, agentFound));

    [Theory]
    [InlineData(AgyPluginState.Absent, "Install plugin")]
    [InlineData(AgyPluginState.Outdated, "Update plugin")]
    [InlineData(AgyPluginState.Elsewhere, "Install for this copy")]
    [InlineData(AgyPluginState.Installed, null)]
    [InlineData(AgyPluginState.Disabled, null)]
    public void PluginAction_IsTheOneClickForItsState(AgyPluginState plugin, string? action) => Assert.Equal(action, SetupGuide.PluginAction(plugin));

    [Fact]
    public void Wording_StatesFactsAndNeverAddressesTheReader()
    {
        var words = new[]
        {
            SetupGuide.StepOneTitle, SetupGuide.StepOneIntro, SetupGuide.StepTwoTitle, SetupGuide.StepTwoIntro, SetupGuide.HistoryNote, SetupGuide.TeammatesNote, SetupGuide.LeadOff, SetupGuide.NameHeader,
            SetupGuide.EnableHeader, SetupGuide.EnableOffNote, SetupGuide.NextButton, SetupGuide.OpenButton, SetupGuide.StepLabel(1), SetupGuide.StepLabel(2),
            SetupGuide.ContinueButton, SetupGuide.ContinueTitle, SetupGuide.ContinueMessage(1), SetupGuide.ContinueMessage(2)
        }.Concat(TeamTiers.Choices.Select(TeamTiers.Caption)).Append(TeamTiers.Details)
            .Concat(SpawnPrompts.Choices.Select(SpawnPrompts.Caption)).Concat(SpawnPrompts.Choices.Select(SpawnPrompts.Label)).Append(SpawnPrompts.Details);
        Assert.All(words, text => Assert.DoesNotMatch(@"\b[Yy]ou(r)?\b", text));
        // The intro is the two sentences the step opens with.
        Assert.Equal(2, SetupGuide.StepTwoIntro.Split(". ").Length);
        // Consent may be once per conversation, or Direct's alone, so the intro never claims a question before a sub-agent.
        Assert.DoesNotContain("each sub-agent", SetupGuide.StepTwoIntro);
        Assert.DoesNotContain("every sub-agent", SetupGuide.StepTwoIntro);
        Assert.DoesNotContain("approval", SetupGuide.StepTwoIntro);
        Assert.Contains("only after Direct is switched on", SetupGuide.StepTwoIntro);
        Assert.Contains("sic search and sic show", SetupGuide.HistoryNote);
        // A pane in a distribution is given that one's conversations alone (TeamHostScope).
        Assert.Contains("WSL panes only see their own distribution", SetupGuide.HistoryNote);
        Assert.Equal("Step 2 of 2", SetupGuide.StepLabel(2));
        Assert.Equal("Name · optional", SetupGuide.NameHeader);
    }

    [Fact]
    public void ModeCaption_IsOneLineForTheModePickedAlone()
    {
        var captions = TeamTiers.Choices.Select(TeamTiers.Caption).Concat(SpawnPrompts.Choices.Select(SpawnPrompts.Caption)).ToList();
        Assert.Equal(captions.Count, captions.Distinct().Count());
        Assert.All(captions, caption =>
        {
            Assert.DoesNotContain('\n', caption);
            // One line in Settings at its default width (about 45 characters of 12-pixel text).
            Assert.InRange(caption.Length, 20, 42);
        });
        // Each line names the ceiling its mode is, as the consent question does.
        Assert.All(TeamTiers.Choices, tier => Assert.StartsWith(TeamTiers.ShortLabel(tier) + " ceiling: ", TeamTiers.Caption(tier)));
        // The whole account stays, for the (i) beside it.
        Assert.All(TeamTiers.Choices, tier => Assert.Contains("\n\n" + TeamTiers.ShortLabel(tier) + "\n", TeamTiers.Details));
        Assert.All(SpawnPrompts.Choices, word => Assert.Contains(SpawnPrompts.Label(word) + "\n", SpawnPrompts.Details));
        // The welcome film shows Settings with the same line.
        Assert.Contains("'Ask<div class=\"s\">" + TeamTiers.Caption(TeamTiers.Ask) + "</div>", File.ReadAllText(RigExclusionTests.Repo("src", "Sic.App", "Assets", "welcome", "welcome.html")));
        // No mode promises to turn a profile on or off.
        Assert.Contains("leaves the Sub-agent profiles switches as they are", TeamTiers.Details);
    }

    [Fact]
    public void Names_AreTheSameFourWhereverALevelIsShown()
    {
        Assert.Equal(["Read-only", "Ask", "Auto-edit", "Auto"], TeamTiers.Choices.Select(TeamTiers.ShortLabel));
        // Neither the app, its README nor the welcome film has a mode's name from 0.9.81 or earlier.
        var shown = Directory.EnumerateFiles(RigExclusionTests.Repo("src", "Sic.App"), "*.cs").Append(RigExclusionTests.Repo("src", "Sic.App", "Assets", "welcome", "welcome.html")).Append(RigExclusionTests.Repo("README.md"));
        foreach (var file in shown)
        {
            var text = File.ReadAllText(file);
            Assert.All(new[] { "Safe (Ask)", "Safe Auto", "(walk away)", "Grok · Default", "OpenCode · Default" }, old => Assert.False(text.Contains(old, StringComparison.Ordinal), Path.GetFileName(file) + " has " + old));
        }
    }

    [Theory]
    [InlineData("claude-ask", "Claude Code", "Ask")]
    [InlineData("claude-auto-edit", "Claude Code", "Auto-edit")]
    [InlineData("codex-read-only", "Codex", "Read-only")]
    [InlineData("agy-plan", "Antigravity", "Plan (Auto)")]
    [InlineData("grok-default", "Grok", "Ask")]
    [InlineData("opencode-default", "OpenCode", "Configured (Auto)")]
    [InlineData("agy-opus", "Antigravity", "Opus 5.5 · Auto")]
    // A name that is not the agent's keeps the whole label.
    [InlineData("claude-ask", "Codex", "Claude Code · Ask")]
    [InlineData("claude-ask", "", "Claude Code · Ask")]
    public void ShortLabel_DropsTheAgentsNameInFront(string id, string agentName, string expected)
        => Assert.Equal(expected, TeamProfiles.ShortLabel(TeamProfiles.Defaults().Single(profile => profile.Id == id), agentName));

    [Fact]
    public void ShortLabel_KeepsALabelThatIsOnlyTheName()
    {
        var bare = new TeamProfile("mine", "Claude Code", "claude", [], "", false);
        Assert.Equal("Claude Code", TeamProfiles.ShortLabel(bare, "Claude Code"));
    }

    [Fact]
    public void ShortLabel_KeepsTheModelOfAProfileOfTheUsersOwn()
    {
        var mine = new TeamProfile("claude-fast", "Claude Code · Fast", "claude", ["--model", "claude-haiku-5-5"], "Ask", false);
        Assert.Equal("Fast · Ask · claude-haiku-5-5", TeamProfiles.ShortLabel(mine, "Claude Code"));
    }

    [Fact]
    public void Grouped_IsPresentedsOrderOneGroupPerAgent()
    {
        var defaults = TeamProfiles.Defaults();
        var groups = TeamProfiles.Grouped(defaults);
        Assert.Equal(["agy", "claude", "codex", "grok", "opencode"], groups.Select(group => group.Agent));
        Assert.Equal(TeamProfiles.Presented(defaults).Select(profile => profile.Id), groups.SelectMany(group => group.Profiles).Select(profile => profile.Id));
        Assert.Equal(defaults.Count, groups.Sum(group => group.Profiles.Count));
        Assert.All(groups, group => Assert.All(group.Profiles, profile => Assert.Equal(group.Agent, profile.Agent)));
    }
}
