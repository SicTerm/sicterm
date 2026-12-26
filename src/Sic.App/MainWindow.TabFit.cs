using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sic.Core.Agents;
using Sic.Core.Appearance;

namespace Sic.App;

/// <summary>
/// The tabs fitted to the strip (<see cref="TabFit"/>): with room for all, every name at its usual width and the selected one's
/// wider; as they fill it, the places of the unselected tabs' close buttons go first, then the selected tab's extra width, then the
/// others narrow, and only then does the strip scroll. An unselected tab's close button shows under the pointer.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>The strip's room for its tabs, as last laid out (FitTabList); 0 before.</summary>
    private double _tabRoom;
    private bool _tabFitQueued;
    /// <summary>Off the strip, to measure a name whole in the title's font.</summary>
    private readonly TextBlock _tabMeasure = new() { FontFamily = Theme.Body };
    private readonly Dictionary<(string Text, ushort Weight, double Size), double> _tabNameWidths = [];

    /// <summary>A close button's width with its margin.</summary>
    private const double TabCloseWidth = 36;
    /// <summary>Both scroll arrows with their margins, which the strip shows once it scrolls.</summary>
    private const double TabArrowsWidth = 84;
    /// <summary>All of a tab but its name and its close button, before it is laid out: its edges, the icon and the place for a status mark.</summary>
    private const double TabBesideUsual = 76;
    /// <summary>The template's own room at a tab's two ends: the selected one's beside its close button, and another's with none shown.</summary>
    private const double SelectedTabEnds = 12, TabEnds = 14;
    /// <summary>The template's own room at the list's two ends, which the tabs share the strip with. A strip that scrolls has it out of sight.</summary>
    private const double TabListEnds = 8;

    /// <summary>Fits the tabs once what is changing now has settled: several names, or the strip's width, change together.</summary>
    private void QueueTabFit()
    {
        if (_tabFitQueued) return;
        _tabFitQueued = DispatcherQueue.TryEnqueue(() => { _tabFitQueued = false; if (!_closing) FitTabs(); });
    }

    internal void FitTabs()
    {
        var hosts = StripHosts.Where(host => host.Panes.Count > 0).ToList();
        if (hosts.Count == 0) return;
        var chosen = hosts.Find(IsSelectedTab);
        var fit = TabFit.FitStrip(_tabRoom > 0 ? Math.Max(1, _tabRoom - TabListEnds) : 0, hosts.Select(host => (TabNameWidth(host), TabBeside(host))).ToList(), hosts.FindIndex(IsSelectedTab), _preferences.ExpandSelectedTab, TabCloseWidth, TextSizes.Scale, TabArrows(_tabRoom) - TabListEnds,
            chosen is null ? 0 : TabSpare(chosen), chosen is null ? 0 : TabMarks(chosen));
        foreach (var host in hosts)
        {
            host.TitleRoom = IsSelectedTab(host) ? fit.Selected : fit.Others;
            host.CloseOverName = !fit.Reserve;
            var compact = fit.Compact && IsSelectedTab(host);
            var slot = compact && host.Status.Shown == StatusMark.None ? Visibility.Collapsed : Visibility.Visible;
            if (host.Status.Visibility != slot) host.Status.Visibility = slot;
            var gap = compact ? TabGapLeast : TabGap;
            if (host.Header.ColumnSpacing != gap) host.Header.ColumnSpacing = gap;
            // No room rather than collapsed, which is for a tab with nothing to say there; what they say is on the tab's hover card or in its panes' headers.
            var marks = fit.Bare && IsSelectedTab(host) ? 0 : double.PositiveInfinity;
            if (host.TeamMark is { } mark && mark.MaxWidth != marks) mark.MaxWidth = marks;
            ShowTabClose(host);
        }
    }

    /// <summary>What the scroll arrows take of a strip with <paramref name="room"/> for its tabs once it scrolls (<see cref="TabFit.ArrowsIn"/>).</summary>
    private double TabArrows(double room) => SelectedHost is { } chosen ? TabFit.ArrowsIn(room, TabArrowsWidth, TabBeside(chosen), TabSpare(chosen)) : TabArrowsWidth;

    private bool IsSelectedTab(TabHost host) => ReferenceEquals(_tabs.SelectedItem, host.Item);

    private double TabNameWidth(TabHost host)
    {
        var key = (host.Title.Text, host.Title.FontWeight.Weight, host.Title.FontSize);
        if (_tabNameWidths.TryGetValue(key, out var known)) return known;
        (_tabMeasure.Text, _tabMeasure.FontWeight, _tabMeasure.FontSize) = (host.Title.Text, host.Title.FontWeight, host.Title.FontSize);
        _tabMeasure.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        if (_tabNameWidths.Count > 512) _tabNameWidths.Clear();
        return _tabNameWidths[key] = Math.Ceiling(_tabMeasure.DesiredSize.Width);
    }

    /// <summary>
    /// All of a tab but its name, the icon, the folder's emoji, the marks and the selected one's close button, by the room they
    /// take now: a change of theirs changes the tab's size, on which the tabs are fitted again (CreateTab).
    /// </summary>
    private double TabBeside(TabHost host)
    {
        var close = IsSelectedTab(host) ? TabCloseWidth : 0;
        if (host.Item.ActualWidth <= 0 || host.Header.DesiredSize.Width <= 0) return TabBesideUsual + close;
        // By its content: a tab of a very short name is wider than that needs.
        var given = (host.Status.Visibility == Visibility.Visible ? 0 : host.Status.Width) + (host.TeamMark is { MaxWidth: 0 } ? TabMarks(host) : 0) + TabGaps(host) * (TabGap - host.Header.ColumnSpacing);
        return Math.Max(0, host.Header.DesiredSize.Width - TitleColumn(host).ActualWidth) + given + (IsSelectedTab(host) ? SelectedTabEnds : TabEnds) + close;
    }

    /// <summary>The usual gap between the parts of a tab, and the one in a strip too narrow for the selected tab's name. A part that is not there keeps its gap.</summary>
    internal const double TabGap = 8;
    private const double TabGapLeast = 3;
    private static int TabGaps(TabHost host) => host.Header.ColumnDefinitions.Count - 1;

    /// <summary>What a tab can give its name of the room beside it: its gaps, and the place of a status mark while it has none.</summary>
    private static double TabSpare(TabHost host) => TabGaps(host) * (TabGap - TabGapLeast) + (host.Status.Shown == StatusMark.None ? host.Status.Width : 0);

    /// <summary>The width of a tab's marks, the host's name and the team's (RefreshTeamMark), shown or left out: a row measures its parts whole whatever room it has.</summary>
    private static double TabMarks(TabHost host) => host.TeamMark is not { Visibility: Visibility.Visible, Children.Count: > 0 } marks ? 0
        : marks.Children.Sum(part => part.DesiredSize.Width) + (marks.Children.Count - 1) * marks.Spacing;

    private static ColumnDefinition TitleColumn(TabHost host) => host.Header.ColumnDefinitions[Grid.GetColumn(host.Title)];

    /// <summary>
    /// A tab's close button and the room its name has: the selected tab's always shows, another's under the pointer. With no place
    /// kept for it, it takes its room from the name, so the tabs beside it stay where they are. Out of sight it takes no clicks.
    /// </summary>
    private void ShowTabClose(TabHost host)
    {
        var selected = IsSelectedTab(host);
        var shown = selected || host.Hovered;
        if (FindNamed<Button>(host.Item, "CloseButton") is { } close)
        {
            var visibility = shown || !host.CloseOverName ? Visibility.Visible : Visibility.Collapsed;
            if (close.Visibility != visibility) close.Visibility = visibility;
            var opacity = shown ? 1 : 0;
            if (close.Opacity != opacity) close.Opacity = opacity;
            if (close.IsHitTestVisible != shown) close.IsHitTestVisible = shown;
        }
        var (least, most) = TabFit.NameWidth(TabNameWidth(host), host.TitleRoom, TabCloseWidth, host.CloseOverName && !selected, shown);
        if (host.Title.MaxWidth != most) host.Title.MaxWidth = most;
        if (TitleColumn(host) is var column && column.MinWidth != least) column.MinWidth = least;
    }
}
