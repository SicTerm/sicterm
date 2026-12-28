using Sic.Core.Sessions.Runtime;
using Xunit;

namespace Sic.Core.Tests;

public sealed class PaneLayersTests
{
    private sealed class Layer(string name, List<string> told) : IPaneLayer
    {
        public bool Covered { get; private set; }

        public void Cover(bool covered)
        {
            if (Covered != covered) told.Add((covered ? "cover " : "uncover ") + name);
            Covered = covered;
        }
    }

    private readonly List<string> _told = [];
    private readonly PaneLayers _layers = new();
    private readonly Layer _terminal, _app;

    public PaneLayersTests() => (_terminal, _app) = (new("terminal", _told), new("app", _told));

    [Theory]
    [InlineData(false, false, ViewMode.Terminal, PaneLayer.Page, ViewMode.Terminal)]
    [InlineData(false, false, ViewMode.App, PaneLayer.Page, ViewMode.Terminal)]
    [InlineData(false, true, ViewMode.App, PaneLayer.Page, ViewMode.App)]
    [InlineData(true, false, ViewMode.Terminal, PaneLayer.Terminal, ViewMode.Terminal)]
    [InlineData(true, false, ViewMode.App, PaneLayer.Terminal, ViewMode.Terminal)]
    [InlineData(true, true, ViewMode.Terminal, PaneLayer.Terminal, ViewMode.Terminal)]
    [InlineData(true, true, ViewMode.App, PaneLayer.App, ViewMode.App)]
    [InlineData(true, true, (ViewMode)7, PaneLayer.Terminal, ViewMode.Terminal)]
    public void TheAppViewIsUppermostOnlyOverATerminalAndWhenThereIsOne(bool terminal, bool app, ViewMode wanted, PaneLayer top, ViewMode mode)
    {
        if (terminal) _layers.Mount(_terminal);
        if (app) _layers.Offer(_app);
        _layers.Show(wanted);
        Assert.Equal((top, mode), (_layers.Top, _layers.Mode));
        if (terminal) Assert.Equal(top != PaneLayer.Terminal, _terminal.Covered);
        if (app) Assert.Equal(top != PaneLayer.App, _app.Covered);
    }

    /// <summary>The keyboard is moved while both take it, so that it never falls to something else in the window.</summary>
    [Fact]
    public void TheNewViewTakesInputBeforeTheOldOneStops()
    {
        _layers.Mount(_terminal);
        _layers.Offer(_app);
        _told.Clear();
        Assert.True(_layers.Show(ViewMode.App, () => _told.Add("keyboard")));
        Assert.True(_layers.Show(ViewMode.Terminal, () => _told.Add("keyboard")));
        Assert.Equal(["uncover app", "keyboard", "cover terminal", "uncover terminal", "keyboard", "cover app"], _told);
    }

    [Fact]
    public void WhatChangesNothingMovesNothing()
    {
        _layers.Mount(_terminal);
        // No app view to show yet; it is remembered that one is wanted.
        Assert.False(_layers.Show(ViewMode.App, () => _told.Add("keyboard")));
        Assert.Equal(ViewMode.App, _layers.Wanted);
        Assert.Empty(_told);
        _layers.Offer(_app);
        Assert.Equal(["cover terminal"], _told);
        Assert.False(_layers.Show(ViewMode.App, () => _told.Add("keyboard")));
        Assert.Equal(["cover terminal"], _told);
    }

    [Fact]
    public void ARestartUnderTheAppViewCoversTheNewTerminalToo()
    {
        _layers.Mount(_terminal);
        _layers.Offer(_app);
        _layers.Show(ViewMode.App);
        var next = new Layer("next", _told);
        _layers.Mount(next);
        Assert.True(next.Covered);
        Assert.Equal(PaneLayer.App, _layers.Top);
        // Its terminal gone, the pane shows its page, and the app view again with the next.
        _layers.Mount(null);
        Assert.Equal((PaneLayer.Page, true), (_layers.Top, _app.Covered));
        _layers.Mount(_terminal);
        Assert.Equal((PaneLayer.App, false), (_layers.Top, _app.Covered));
    }

    [Fact]
    public void WithItsAppViewGoneTheTerminalTakesInputAgain()
    {
        _layers.Mount(_terminal);
        _layers.Offer(_app);
        _layers.Show(ViewMode.App);
        _layers.Offer(null);
        Assert.Equal((PaneLayer.Terminal, false), (_layers.Top, _terminal.Covered));
        Assert.True(_app.Covered);
    }

    /// <summary>An app view that comes or goes while one is wanted changes the uppermost view as <see cref="PaneLayers.Show"/> does, and the keyboard goes along the same way.</summary>
    [Fact]
    public void AnAppViewThatComesOrGoesWhileOneIsWantedMovesTheKeyboardToo()
    {
        _layers.Mount(_terminal);
        _layers.Show(ViewMode.App);
        _app.Cover(true);
        _told.Clear();
        Assert.True(_layers.Offer(_app, () => _told.Add("keyboard")));
        Assert.Equal(["uncover app", "keyboard", "cover terminal"], _told);
        _told.Clear();
        Assert.True(_layers.Offer(null, () => _told.Add("keyboard")));
        Assert.Equal(["uncover terminal", "keyboard", "cover app"], _told);
        // None is wanted: it comes covered, and the keyboard stays.
        _layers.Show(ViewMode.Terminal);
        _told.Clear();
        Assert.False(_layers.Offer(_app, () => _told.Add("keyboard")));
        Assert.Empty(_told);
    }
}
