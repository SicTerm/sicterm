using Sic.Core.Appearance;
using Xunit;

namespace Sic.Core.Tests;

public sealed class SettingsSearchTests
{
    private static readonly SettingsEntry Scrollback = new(SettingsTabs.Terminal, "Scrollback lines per pane", "How many lines each pane keeps to scroll back through", "history buffer lines");
    private static readonly SettingsEntry CopyOnSelect = new(SettingsTabs.Terminal, "Copy on select", "Selected terminal text goes to the clipboard at once", "clipboard selection copy");
    private static readonly SettingsEntry CopyRules = new(SettingsTabs.Teams, "Copy the agent rules (sic --skill)", "Copy SicTeams agent instructions to clipboard", "skill rules");
    private static readonly SettingsEntry Chrome = new(SettingsTabs.Appearance, "Chrome", "Solid, Frosted or Clear: how much of the desktop shows through", "transparency acrylic");
    private static readonly SettingsEntry TerminalOpacity = new(SettingsTabs.Appearance, "Terminal opacity", "The terminals' background, under a Frosted or Clear chrome", "transparency see-through");
    private static readonly SettingsEntry SidePanel = new(SettingsTabs.Layout, "Side Panel", "The side of the window the rail and its panel are on", "sidebar rail left right");
    private static readonly SettingsEntry Density = new(SettingsTabs.Layout, "Interface density", "One line or two for each session row");
    private static readonly SettingsEntry[] All = [Scrollback, CopyOnSelect, CopyRules, Chrome, TerminalOpacity, SidePanel, Density];

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void AnEmptyQueryFindsNothing(string? query) => Assert.Empty(SettingsSearch.Match(All, query));

    [Fact]
    public void NothingMatchesAWordNoEntryHas() => Assert.Empty(SettingsSearch.Match(All, "kerning"));

    [Fact]
    public void EveryWordMustMatchSomewhere()
    {
        Assert.Equal([CopyOnSelect], SettingsSearch.Match(All, "copy select"));
        Assert.Equal([CopyOnSelect], SettingsSearch.Match(All, "  select   copy "));
        Assert.Empty(SettingsSearch.Match(All, "copy kerning"));
    }

    [Fact]
    public void MatchingIgnoresCase() => Assert.Equal([Scrollback], SettingsSearch.Match(All, "SCROLLBACK"));

    [Fact]
    public void AHeaderThatStartsWithTheWordComesBeforeOneThatHoldsIt()
    {
        // "Terminal opacity" starts with the word; "Scrollback" and "Copy on select" are under Terminal & Shell; "Chrome" says terminal nowhere.
        var hits = SettingsSearch.Match(All, "terminal");
        Assert.Equal(TerminalOpacity, hits[0]);
        Assert.Contains(Scrollback, hits);
        Assert.Contains(CopyOnSelect, hits);
        Assert.DoesNotContain(Chrome, hits);
    }

    [Fact]
    public void HeaderBeatsCategoryBeatsKeywordBeatsDescription()
    {
        var entries = new SettingsEntry[]
        {
            new(SettingsTabs.General, "Something else", "About the widget, in passing"),
            new(SettingsTabs.General, "Another", Keywords: "widget"),
            new(SettingsTabs.General, "Big widget"),
            new(SettingsTabs.General, "Widget size"),
        };
        Assert.Equal(["Widget size", "Big widget", "Another", "Something else"], SettingsSearch.Match(entries, "widget").Select(hit => hit.Header));
        // A category's label counts for more than a keyword and less than the header.
        var layout = new SettingsEntry[] { new(SettingsTabs.General, "Rows", Keywords: "layout"), new(SettingsTabs.Layout, "Rows") };
        Assert.Equal([SettingsTabs.Layout, SettingsTabs.General], SettingsSearch.Match(layout, "layout").Select(hit => hit.CategoryId));
    }

    [Fact]
    public void EqualScoresKeepTheOrderTheSettingsWereRegisteredIn()
    {
        var hits = SettingsSearch.Match(All, "transparency");
        Assert.Equal([Chrome, TerminalOpacity], hits);
    }

    [Fact]
    public void ACategoryNameFindsItsSettings()
    {
        var hits = SettingsSearch.Match(All, "layout");
        Assert.Equal([SidePanel, Density], hits);
        // "Terminal & Shell" is Terminal's label, so shell finds Terminal's settings.
        Assert.Equal([Scrollback, CopyOnSelect], SettingsSearch.Match(All, "shell"));
    }

    [Fact]
    public void KeywordsAndDescriptionsFindSettingsTheirNamesDoNot()
    {
        Assert.Equal([SidePanel], SettingsSearch.Match(All, "rail"));
        Assert.Equal([Scrollback], SettingsSearch.Match(All, "buffer"));
        Assert.Equal([Density], SettingsSearch.Match(All, "one line"));
    }
}
