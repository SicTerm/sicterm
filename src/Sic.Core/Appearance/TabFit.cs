namespace Sic.Core.Appearance;

/// <summary>
/// How wide the tabs' names are on the strip, by the room there is. Each name takes what it needs, up to
/// <see cref="Usual"/>, and the selected one up to <see cref="Expanded"/> with Settings → Layout → Expand selected tab on. When they
/// do not all fit, the selected one gives up its extra room first, then the others narrow together down to <see cref="Least"/>, then
/// the selected one to <see cref="SelectedLeast"/>, and only then does the strip scroll, with the selected one at its usual width again,
/// or shorter in a strip narrower than that, so its close button is in sight.
/// </summary>
public static class TabFit
{
    public const double Usual = 200, Expanded = 360;
    /// <summary>The least a name is narrowed to, about seven letters, and the least the selected one is.</summary>
    public const double Least = 56, SelectedLeast = 96;

    /// <summary>The names' greatest widths.</summary>
    /// <param name="Reserve">Whether there is room to keep a place for the other tabs' close buttons, which show under the pointer; without it the name gives way to the button.</param>
    /// <param name="Compact">Whether the selected tab gives its name what it can spare beside it.</param>
    /// <param name="Bare">Whether the selected tab leaves out its marks too: with them its close button would be out of sight.</param>
    public readonly record struct Widths(double Selected, double Others, bool Reserve = false, bool Compact = false, bool Bare = false);

    /// <summary>
    /// The strip as a whole: with room for every name at its usual width, and for the selected one's more, the other tabs keep a
    /// place for their close buttons too (<paramref name="close"/>), so nothing moves under the pointer. That place is the first to go.
    /// </summary>
    public static Widths FitStrip(double room, IReadOnlyList<(double Name, double Beside)> tabs, int selected, bool expand, double close, double scale = 1, double arrows = 0, double spare = 0, double marks = 0)
    {
        ArgumentNullException.ThrowIfNull(tabs);
        double usual = Usual * scale, full = (expand ? Expanded : Usual) * scale;
        var whole = tabs.Select((tab, index) => tab.Beside + (index == selected ? Math.Min(tab.Name, full) : Math.Min(tab.Name, usual) + close)).Sum();
        if (room <= 0 || whole <= room) return new Widths(full, usual, Reserve: true);
        return Fit(room, tabs.Select((tab, index) => index == selected ? tab : (Math.Max(tab.Name, close + NameBesideClose), tab.Beside)).ToList(), selected, expand, scale, arrows, spare, marks);
    }

    /// <summary>
    /// What the scroll arrows take of a strip that scrolls: <paramref name="arrows"/>, or nothing in one too narrow for them and the selected
    /// tab's icon and close button, <paramref name="beside"/> less <paramref name="spare"/>. The arrows then stay away.
    /// </summary>
    public static double ArrowsIn(double room, double arrows, double beside, double spare) => room - arrows >= beside - spare ? arrows : 0;

    /// <summary>What a name keeps beside a close button shown over it.</summary>
    public const double NameBesideClose = 16;

    /// <summary>
    /// The least and the greatest width of a tab's name. Where no place is kept for the close button (<paramref name="over"/>), a name
    /// has at least the button's width and a little more, and gives the button its part while it shows: the tab is as wide either way.
    /// </summary>
    /// <param name="room">The most the strip has for the name.</param>
    public static (double Least, double Most) NameWidth(double name, double room, double close, bool over, bool closeShown)
    {
        if (!over) return (0, room);
        var width = Math.Min(room, Math.Max(name, close + NameBesideClose));
        return closeShown ? (Math.Max(0, width - close), Math.Max(0, width - close)) : (width, width);
    }

    /// <param name="room">What the tabs have to share.</param>
    /// <param name="tabs">Each tab's whole name's width, and the width of all beside it: its icon, its marks, its margins, and the selected one's close button.</param>
    /// <param name="selected">The selected tab's index, or -1.</param>
    /// <param name="scale">The interface's text size, as a share of the usual.</param>
    /// <param name="arrows">What the scroll arrows take of the room once the strip scrolls.</param>
    /// <param name="spare">What of the room beside its name the selected tab can do without: its wide gaps, and the place of a status mark it does not have.</param>
    /// <param name="marks">What of that room its marks take, the host's name and the team's: the last to go before its close button would.</param>
    public static Widths Fit(double room, IReadOnlyList<(double Name, double Beside)> tabs, int selected, bool expand, double scale = 1, double arrows = 0, double spare = 0, double marks = 0)
    {
        ArgumentNullException.ThrowIfNull(tabs);
        double usual = Usual * scale, least = Least * scale;
        var full = (expand ? Expanded : Usual) * scale;
        double Needed(double chosen, double others) => tabs.Select((tab, index) => tab.Beside + Math.Min(tab.Name, index == selected ? chosen : others)).Sum();
        if (room <= 0 || Needed(full, usual) <= room) return new Widths(full, usual);
        if (Needed(usual, usual) <= room) return new Widths(Largest(usual, full, at => Needed(at, usual) <= room), usual);
        if (Needed(usual, least) <= room) return new Widths(usual, Largest(least, usual, at => Needed(usual, at) <= room));
        if (Needed(SelectedLeast * scale, least) <= room) return new Widths(Largest(SelectedLeast * scale, usual, at => Needed(at, least) <= room), least);
        // The strip scrolls whatever is cut when even this does not fit; the selected tab then keeps its usual width, or what a strip narrower than it alone has, be it none.
        var alone = selected >= 0 && selected < tabs.Count ? room - arrows - tabs[selected].Beside : usual;
        var compact = spare > 0 && alone < least;
        if (compact) alone += spare;
        var bare = marks > 0 && alone < 0;
        if (bare) alone += marks;
        return new Widths(Math.Clamp(alone, 0, usual), least, Compact: compact, Bare: bare);
    }

    /// <summary>The largest whole width from <paramref name="low"/> to <paramref name="high"/> that fits, or <paramref name="low"/>.</summary>
    private static double Largest(double low, double high, Func<double, bool> fits)
    {
        for (var at = Math.Floor(high); at > low; at--) if (fits(at)) return at;
        return low;
    }
}
