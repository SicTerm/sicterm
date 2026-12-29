using Sic.Core.Appearance;
using Xunit;

namespace Sic.Core.Tests;

public sealed class PaneCoverTests
{
    [Fact]
    public void ACoverStaysUntilItsFadeEnds()
    {
        var cover = new PaneCover();
        Assert.False(cover.Shown);
        cover.Show();
        Assert.True(cover is { Shown: true, Fading: false });
        var fade = cover.Fade();
        Assert.NotNull(fade);
        Assert.True(cover is { Shown: true, Fading: true });
        Assert.True(cover.End(fade.Value));
        Assert.True(cover is { Shown: false, Fading: false });
    }

    [Fact]
    public void AFadeEndsOnceWhetherItsStoryboardOrItsTimerSaysSoFirst()
    {
        var cover = new PaneCover();
        cover.Show();
        var fade = cover.Fade()!.Value;
        Assert.True(cover.End(fade));
        Assert.False(cover.End(fade));
    }

    [Fact]
    public void AFadeCutShortByAnotherZoomDoesNotUncoverThePane()
    {
        var cover = new PaneCover();
        cover.Show();
        var first = cover.Fade()!.Value;
        cover.Show();
        Assert.False(cover.End(first));
        Assert.True(cover is { Shown: true, Fading: false });
        // Nor once the next fade has begun: the first one's late timer is not the second's end.
        var second = cover.Fade()!.Value;
        Assert.False(cover.End(first));
        Assert.True(cover.Shown);
        Assert.True(cover.End(second));
    }

    [Fact]
    public void ACoverFadesOnceHoweverOftenItIsAsked()
    {
        var cover = new PaneCover();
        Assert.Null(cover.Fade());
        cover.Show();
        var fade = cover.Fade();
        Assert.Null(cover.Fade());
        Assert.True(cover.End(fade!.Value));
    }

    [Fact]
    public void AClearedCoverIsGoneAtOnceAndItsFadeEndsNothingLater()
    {
        var cover = new PaneCover();
        cover.Show();
        var fade = cover.Fade()!.Value;
        cover.Clear();
        Assert.False(cover.Shown);
        cover.Show();
        Assert.False(cover.End(fade));
        Assert.True(cover.Shown);
    }

    [Fact]
    public void AFadeThatNeverReportsItsEndIsBounded() => Assert.InRange(PaneCover.FadeLimit, PaneCover.FadeTime, TimeSpan.FromSeconds(1));
}
