using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Sic.App.Controls;
using Sic.Core.Agents;

namespace Sic.App;

/// <summary>
/// The bar at the foot of an app view: what the agent is doing, and the way to the terminal, where it is answered. Nothing is written to the agent from here.
/// </summary>
internal sealed class AppComposer
{
    private readonly Theme _theme;
    private readonly StatusMarkView _mark = new(16, 7, 12);
    private readonly TextBlock _words;
    private readonly Border _banner;

    internal AppComposer(Theme theme, Action toTerminal)
    {
        _theme = theme;
        _words = theme.BodyText("", 13);
        // Said as it changes, since the terminal that shows it lies covered.
        AutomationProperties.SetLiveSetting(_words, AutomationLiveSetting.Polite);
        var said = new Grid { ColumnSpacing = 8 };
        said.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        said.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(_words, 1);
        said.Children.Add(_mark); said.Children.Add(_words);
        _banner = new Border { Child = said, Padding = new Thickness(8, 4, 10, 5), CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1), BorderBrush = theme.Transparent, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        ToTerminal = Theme.IconTextButton("\uE756", "Switch to Terminal", "Show this session's terminal, to type to the agent");
        ToTerminal.Click += (_, _) => toTerminal();
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(ToTerminal, 1);
        row.Children.Add(_banner); row.Children.Add(ToTerminal);
        Root = new Border { Child = row, Padding = new Thickness(12, 8, 12, 8), BorderBrush = theme.Stroke, BorderThickness = new Thickness(0, 1, 0, 0) };
    }

    internal Border Root { get; }
    internal Button ToTerminal { get; }
    /// <summary>What it says of the agent, for verification.</summary>
    internal string Says => _words.Text;

    /// <param name="asks">The conversation itself says that the agent waits for the user's word.</param>
    internal void Show(SessionState session, bool asks)
    {
        var needs = session.Running && (asks || session.State == PaneState.Blocked);
        var words = needs ? "Agent needs your input" : session switch
        {
            { State: PaneState.Working } => "Agent is working…",
            { Process: SessionProcess.Exited } => "The agent has exited",
            { Process: SessionProcess.Starting } => "The agent is starting…",
            { State: PaneState.Error } => "The agent reported a failure",
            { Running: true } => "The agent is ready for you",
            _ => session.Words
        };
        // Set only when it is another, or a screen reader says it at every look.
        if (_words.Text != words)
        {
            _words.Text = words;
            FrameworkElementAutomationPeer.FromElement(_words)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
        _mark.Show(needs ? StatusMark.NeedsYou : session.Mark, _theme.PanelMarks);
        _banner.Background = needs ? _theme.Layer : _theme.Transparent;
        _banner.BorderBrush = needs ? _theme.Danger : _theme.Transparent;
    }
}
