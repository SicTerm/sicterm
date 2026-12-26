using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Sic.App;

/// <summary>What a tab's or a session row's hover card says.</summary>
/// <param name="Title">The full name, untrimmed.</param>
/// <param name="AgentId">The agent whose tile the card shows.</param>
/// <param name="AgentName">That agent's name as the window calls it, one defined under another id by its own.</param>
/// <param name="Model">The model the pane's header names, when it names one.</param>
/// <param name="Folder">The working folder, in full.</param>
/// <param name="State">What the session is doing: Working…, Needs you, Ready, Not running and so on.</param>
/// <param name="AutoTitle">For a pane renamed by hand, the title its agent gave it, which the name stands over; null otherwise.</param>
/// <param name="TeamNote">For a pane of an agent team, its part in it; null otherwise.</param>
/// <param name="MorePanes">For a tab, how many panes it has after its first.</param>
/// <param name="FirstRequest">For a pane named from its first request with the opening trimmed, or by its live title over it, the request as written; null otherwise.</param>
internal sealed record HoverFacts(string Title, string AgentId, string AgentName, string? Model, string Folder, string State, string? AutoTitle = null, string? TeamNote = null, int MorePanes = 0,
    string? FirstRequest = null);

/// <summary>
/// A tab's or a session row's tooltip as a card: the full name in bold; the agent's tile and name, with the model when known;
/// the working folder in the monospaced face; the live state; the title the agent gave a pane renamed by hand; and, for a pane
/// of an agent team, its part. Made once per tab or row and brought up to date in place.
/// The ToolTip's own colors are kept: the lines below the name are dimmed by opacity rather than painted in the window's theme.
/// </summary>
internal sealed class HoverCard
{
    private readonly Theme _theme;
    private readonly TextBlock _title, _agent, _folder, _state, _auto, _request, _team, _more;
    private readonly Border _tile;
    private string? _agentId;

    internal ToolTip Tip { get; }
    internal HoverFacts? Facts { get; private set; }

    internal HoverCard(Theme theme)
    {
        _theme = theme;
        var faded = new List<(TextBlock Line, double Opacity)>();
        TextBlock Line(double size, double opacity, bool bold = false)
        {
            var line = MakeLine(size, bold);
            faded.Add((line, opacity));
            return line;
        }
        TextBlock MakeLine(double size, bool bold) => new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, MaxWidth = 360, FontFamily = Theme.Body,
            FontWeight = bold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal
        }.Sized(size);
        _title = Line(13, 1, bold: true);
        _agent = Line(12, 0.8);
        _agent.VerticalAlignment = VerticalAlignment.Center;
        _tile = new Border { VerticalAlignment = VerticalAlignment.Center };
        var agentRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        agentRow.Children.Add(_tile); agentRow.Children.Add(_agent);
        _folder = Line(11, 0.8);
        _folder.FontFamily = Theme.Mono;
        _state = Line(12, 0.9);
        _auto = Line(11, 0.7);
        _request = Line(11, 0.7);
        _more = Line(11, 0.7);
        _team = Line(11, 0.7);
        _team.FontStyle = Windows.UI.Text.FontStyle.Italic;
        var root = new StackPanel { Spacing = 4, MaxWidth = 380 };
        foreach (var part in new FrameworkElement[] { _title, agentRow, _folder, _state, _auto, _request, _more, _team }) root.Children.Add(part);
        Tip = new ToolTip { Content = root };
        // As the theme has it by then: the card outlives a change of theme.
        void Fade() { foreach (var (line, opacity) in faded) line.Opacity = _theme.Faded(opacity); }
        Tip.Opened += (_, _) => Fade();
        Fade();
    }

    /// <summary>Shows <paramref name="facts"/>; nothing is redrawn when they are the ones shown.</summary>
    internal void Show(HoverFacts facts)
    {
        if (facts == Facts) return;
        Facts = facts;
        _title.Text = facts.Title;
        if (_agentId != facts.AgentId) { _agentId = facts.AgentId; _tile.Child = _theme.AgentTile(facts.AgentId, 14); }
        _agent.Text = facts.AgentName + (facts.Model is { Length: > 0 } model ? " · " + model : "");
        Set(_folder, Sic.Core.Teams.SeparateCopies.Label(facts.Folder) is { } copy ? copy + "\n" + facts.Folder : facts.Folder);
        Set(_state, facts.State);
        Set(_auto, facts.AutoTitle is { Length: > 0 } auto ? "Agent's title: " + auto : null);
        Set(_request, facts.FirstRequest is { Length: > 0 } request ? "First request: " + request : null);
        Set(_more, facts.MorePanes switch { 0 => null, 1 => "1 more pane", var count => count + " more panes" });
        Set(_team, facts.TeamNote);
    }

    private static void Set(TextBlock line, string? text)
    {
        line.Text = text ?? "";
        line.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }
}
