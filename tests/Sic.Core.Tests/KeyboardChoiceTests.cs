using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

public sealed class KeyboardChoiceTests
{
    [Fact]
    public void APaneLeftWhileChosenIsRememberedSoAfterAnotherTakesTheChoice()
    {
        var choice = new KeyboardChoice { Chosen = true };
        choice.Leave();
        choice.Chosen = false;
        Assert.True(choice.WhenLeft);
        // Shown since without being chosen, and left again.
        choice.Leave();
        Assert.False(choice.WhenLeft);
    }

    /// <summary>A sub-agent the user typed in, left by a press on another pane's header: the gate gives it back the keyboard it had. One they had not chosen stays their lead's.</summary>
    [Theory]
    [InlineData(true, "child")]
    [InlineData(false, "lead")]
    public void TheKeyboardGoesBackToASubAgentThatWasTheUsersAsTheyLeftIt(bool chosen, string to)
    {
        var choice = new KeyboardChoice { Chosen = chosen };
        choice.Leave();
        choice.Chosen = false;
        choice.Return();
        Assert.Equal(chosen, choice.Chosen);
        KeyboardPane[] tab = [new("lead", null, 1, false), new("child", "lead", 2, choice.Chosen)];
        Assert.Equal((to, false), KeyboardGate.For(tab, "child"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARestartInTheBackgroundEndsWhatTheUserHadChosen(bool stillChosen)
    {
        // Left for another tab the choice stands; left for another pane of its tab it does not. Neither survives the start.
        var choice = new KeyboardChoice { Chosen = true };
        choice.Leave();
        choice.Chosen = stillChosen;
        choice.Start(asked: false);
        Assert.False(choice.Chosen);
        Assert.False(choice.WhenLeft);
        // So the gate gives the keyboard to its lead.
        KeyboardPane[] tab = [new("lead", null, 1, false), new("child", "lead", 2, choice.Chosen || choice.WhenLeft)];
        Assert.Equal(("lead", false), KeyboardGate.For(tab, "child"));
    }

    [Fact]
    public void AStartTheUserAskedForKeepsTheChoiceAndIsRememberedOnlyOnceLeftAgain()
    {
        var choice = new KeyboardChoice { Chosen = true };
        choice.Leave();
        choice.Start(asked: true);
        Assert.True(choice.Chosen);
        Assert.False(choice.WhenLeft);
        choice.Leave();
        Assert.True(choice.WhenLeft);
    }
}
