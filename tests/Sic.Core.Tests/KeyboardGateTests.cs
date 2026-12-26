using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

public sealed class KeyboardGateTests
{
    private static KeyboardPane Pane(string id, long lastActive, string? lead = null, bool chosen = false) => new(id, lead, lastActive, chosen);

    [Fact]
    public void APaneThatIsNoSubAgentHasTheKeyboardMeantForIt()
    {
        KeyboardPane[] tab = [Pane("lead", 1), Pane("plain", 2), Pane("child", 3, "lead", chosen: true)];
        Assert.Equal(("lead", false), KeyboardGate.For(tab, "lead"));
        Assert.Equal(("plain", false), KeyboardGate.For(tab, "plain"));
    }

    [Fact]
    public void ASubAgentHasItOnlyWhenTheUserChoseIt()
    {
        KeyboardPane[] Tab(bool chosen) => [Pane("lead", 1), Pane("plain", 2), Pane("child", 3, "lead", chosen)];
        Assert.Equal(("child", false), KeyboardGate.For(Tab(chosen: true), "child"));
        Assert.Equal(("lead", false), KeyboardGate.For(Tab(chosen: false), "child"));
    }

    [Fact]
    public void WithItsLeadInAnotherTabItGoesToThePaneFocusedLastThatIsNoSubAgent()
    {
        KeyboardPane[] tab = [Pane("early", 1), Pane("late", 2), Pane("sibling", 4, "away"), Pane("child", 5, "away")];
        Assert.Equal(("late", false), KeyboardGate.For(tab, "child"));
    }

    [Fact]
    public void ATabOfSubAgentsAloneHoldsIt()
    {
        // One chosen earlier is not given what was meant for another.
        KeyboardPane[] tab = [Pane("first", 1, "away", chosen: true), Pane("second", 2, "away")];
        Assert.Equal(("second", true), KeyboardGate.For(tab, "second"));
    }

    [Fact]
    public void AnotherSubAgentIsNoLeadToGiveItTo()
    {
        KeyboardPane[] tab = [Pane("middle", 1, "away"), Pane("child", 2, "middle")];
        Assert.Equal(("child", true), KeyboardGate.For(tab, "child"));
    }

    [Fact]
    public void AsASubAgentGoesItGoesToItsLeadAndNeverToTheNextSubAgent()
    {
        KeyboardPane[] beside = [Pane("lead", 1), Pane("plain", 2), Pane("sibling", 3, "lead"), Pane("child", 4, "lead", chosen: true)];
        Assert.Equal(("lead", false), KeyboardGate.After(beside, "child"));
        KeyboardPane[] apart = [Pane("first", 1, "away"), Pane("sibling", 2, "away"), Pane("child", 3, "away", chosen: true)];
        Assert.Equal(("sibling", true), KeyboardGate.After(apart, "child"));
        Assert.Null(KeyboardGate.After([Pane("child", 1, "away")], "child"));
    }

    [Fact]
    public void AsAnyOtherPaneGoesItGoesToTheOneFocusedBeforeUnlessThatIsASubAgent()
    {
        KeyboardPane[] plain = [Pane("first", 2), Pane("second", 1), Pane("third", 3)];
        Assert.Equal(("first", false), KeyboardGate.After(plain, "third"));
        KeyboardPane[] team = [Pane("lead", 1), Pane("child", 2, "lead"), Pane("plain", 3)];
        Assert.Equal(("lead", false), KeyboardGate.After(team, "plain"));
        Assert.Equal(("child", true), KeyboardGate.After([Pane("lead", 2), Pane("child", 1, "lead")], "lead"));
    }
}
