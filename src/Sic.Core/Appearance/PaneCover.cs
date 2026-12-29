namespace Sic.Core.Appearance;

/// <summary>
/// The solid cover over a pane while the zoom moves it (<see cref="PaneZoom"/>): whether it shows, and which fade may take it
/// away. A fade can end late, from its storyboard or from the timer behind it, after another zoom has covered the pane again;
/// each fade has a number, and only the latest one's end counts, so none uncovers a pane in motion and none leaves one covered.
/// </summary>
public sealed class PaneCover
{
    private int _fade;

    /// <summary>How long the cover takes to fade once the pane is in its place.</summary>
    public static TimeSpan FadeTime { get; } = TimeSpan.FromMilliseconds(60);

    /// <summary>The longest a cover stays once its fade has begun, for a fade that never reports its end (a window hidden meanwhile).</summary>
    public static TimeSpan FadeLimit { get; } = FadeTime + TimeSpan.FromMilliseconds(250);

    /// <summary>Whether the cover is over the pane, opaque or fading.</summary>
    public bool Shown { get; private set; }

    /// <summary>Whether the cover is on its way out.</summary>
    public bool Fading { get; private set; }

    /// <summary>Covers the pane, whatever fade was under way.</summary>
    public void Show() { _fade++; Shown = true; Fading = false; }

    /// <summary>Begins to fade the cover, and gives the fade's number; null with no cover, or with one fading already.</summary>
    public int? Fade()
    {
        if (!Shown || Fading) return null;
        Fading = true;
        return ++_fade;
    }

    /// <summary>The fade <paramref name="fade"/> has ended: true when the cover is to go, false when it was covered again or cleared since.</summary>
    public bool End(int fade)
    {
        if (!Fading || fade != _fade) return false;
        Clear();
        return true;
    }

    /// <summary>Takes the cover away at once.</summary>
    public void Clear() { _fade++; Shown = Fading = false; }
}
