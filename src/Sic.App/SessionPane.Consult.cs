using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Sic.Core.Consult;

namespace Sic.App;

/// <summary>What a pane shows of second opinions: the header's button, what a consulted agent's pane says it is, and an answer over the pane that asked.</summary>
internal sealed partial class SessionPane
{
    /// <summary>The message glyph, apart from Team Comms' own.</summary>
    internal const string ConsultGlyph = "\uE8BD";
    private const string GoToGlyph = "\uE8A7", DismissGlyph = "\uE8BB";

    private readonly Button _consultButton;
    private readonly Border _consultRole, _consultMode;
    private (Border Row, TextBlock Text, Button Insert, Button Copy, Button GoTo)? _consultStrip;
    private readonly Dictionary<string, (Border Row, TextBlock Text, Button Insert, Button View)> _answers = new(StringComparer.Ordinal);

    /// <summary>Whether the pane is in the conversation it is linked to for certain.</summary>
    internal PaneProof Proof { get; } = new();

    /// <summary>What a button on an answer does.</summary>
    internal enum AnswerAction { Insert, Copy, View, Dismiss }

    /// <summary>What a consulted agent's pane says of itself.</summary>
    /// <param name="Mode">What it is held to, in a word or two, and in a sentence.</param>
    /// <param name="Text">The row over its terminal; null for none, as when it is not known who asked.</param>
    /// <param name="GoTo">The name of the button that goes to the pane that asked; null once that has closed.</param>
    /// <param name="Copy">What the row's own button copies, as it is labelled; null for no button.</param>
    /// <param name="Insert">Whether the row has a button that puts the question in the prompt.</param>
    internal sealed record ConsultShown(string Mode, string ModeTip, string? Text, string? GoTo, string? Copy, bool Insert = false);

    /// <summary>Consult another agent was chosen, on the element the picker opens at.</summary>
    internal event Action<SessionPane, FrameworkElement>? ConsultRequested;
    /// <summary>A button on an answer over this pane was clicked, by the id of the pane that gave it.</summary>
    internal event Action<SessionPane, string, AnswerAction>? AnswerClicked;
    /// <summary>The row of a consulted agent's pane was asked for the pane that asked it.</summary>
    internal event Action<SessionPane>? ConsultSourceRequested;
    /// <summary>The row of a consulted agent's pane was asked for what its button copies.</summary>
    internal event Action<SessionPane>? ConsultCopyRequested;

    /// <summary>The row of a consulted agent's pane was asked to put the question in the prompt.</summary>
    internal event Action<SessionPane>? ConsultInsertRequested;

    /// <summary>A second opinion is asked about an agent's running session.</summary>
    internal bool CanConsult => IsRunning && Descriptor.AgentId != "shell";

    private void RefreshConsultButton()
    {
        var to = CanConsult ? Visibility.Visible : Visibility.Collapsed;
        if (_consultButton.Visibility == to) return;
        _consultButton.Visibility = to;
        FitHeader();
    }

    /// <summary>Shows what a consulted agent's pane is, or nothing of it.</summary>
    internal void ShowConsult(ConsultShown? shown)
    {
        ((TextBlock)_consultRole.Child).Text = shown is null ? "" : "Consult";
        ((TextBlock)_consultMode.Child).Text = shown?.Mode ?? "";
        ToolTipService.SetToolTip(_consultMode, shown?.ModeTip);
        if (shown?.Text is not { } text) { if (_consultStrip is { } gone) gone.Row.Visibility = Visibility.Collapsed; }
        else
        {
            if (_consultStrip is not { } strip)
            {
                var words = _theme.Caption(text);
                var insert = Compact(_theme.PrimaryButton("Insert question"));
                ToolTipService.SetToolTip(insert, "Put the question in this pane's prompt, unsent");
                insert.Click += (_, _) => ConsultInsertRequested?.Invoke(this);
                var copy = Compact(Theme.TextButton("Copy"));
                copy.Click += (_, _) => ConsultCopyRequested?.Invoke(this);
                var goTo = _theme.IconButton(GoToGlyph, "", 22, 11);
                goTo.Click += (_, _) => ConsultSourceRequested?.Invoke(this);
                _consultStrip = strip = (NoticeRow(_theme.Stroke, null, words, insert, copy, goTo), words, insert, copy, goTo);
                _notices.Children.Add(strip.Row);
            }
            strip.Text.Text = text;
            ToolTipService.SetToolTip(strip.Text, text);
            strip.Insert.Visibility = shown.Insert ? Visibility.Visible : Visibility.Collapsed;
            strip.Copy.Content = shown.Copy ?? "";
            strip.Copy.Visibility = shown.Copy is null ? Visibility.Collapsed : Visibility.Visible;
            strip.GoTo.Visibility = shown.GoTo is null ? Visibility.Collapsed : Visibility.Visible;
            ToolTipService.SetToolTip(strip.GoTo, shown.GoTo);
            AutomationProperties.SetName(strip.GoTo, shown.GoTo ?? "");
            strip.Row.Visibility = Visibility.Visible;
        }
        FitHeader();
    }

    /// <summary>Shows that the agent of the pane <paramref name="from"/> has answered, in a row over this pane's terminal, or changes that row.</summary>
    /// <param name="insertOff">Why the answer cannot go into this pane's prompt now; null when it can.</param>
    /// <param name="viewOff">Why there is no pane to go to; null when there is.</param>
    internal void ShowAnswer(string from, string agent, string? insertOff, string? viewOff)
    {
        if (!_answers.TryGetValue(from, out var answer))
        {
            Button Act(Button button, AnswerAction action) { button.Click += (_, _) => AnswerClicked?.Invoke(this, from, action); return button; }
            var words = _theme.BodyText("", 12, 600);
            var insert = Act(Compact(_theme.PrimaryButton("Insert")), AnswerAction.Insert);
            var copy = Act(Compact(Theme.TextButton("Copy", "Copy the answer")), AnswerAction.Copy);
            var view = Act(Compact(Theme.TextButton("View")), AnswerAction.View);
            var dismiss = Act(_theme.IconButton(DismissGlyph, "Dismiss", 22, 9), AnswerAction.Dismiss);
            AutomationProperties.SetName(dismiss, "Dismiss");
            // The tooltip of a button that is off is not shown; the row says why.
            answer = (NoticeRow(_theme.Accent, ConsultGlyph, words, insert, copy, view, dismiss), words, insert, view);
            AutomationProperties.SetLiveSetting(words, AutomationLiveSetting.Polite);
            _notices.Children.Add(answer.Row);
            _answers[from] = answer;
        }
        answer.Text.Text = agent + " answered";
        answer.Insert.IsEnabled = insertOff is null;
        answer.View.IsEnabled = viewOff is null;
        ToolTipService.SetToolTip(answer.Insert, "Put the answer in this pane's prompt, unsent");
        ToolTipService.SetToolTip(answer.View, "Go to " + agent + "'s pane");
        ToolTipService.SetToolTip(answer.Row, string.Join("\n", new[] { insertOff, viewOff }.OfType<string>()) is { Length: > 0 } why ? why : null);
    }

    /// <summary>Takes the row of an answer away.</summary>
    internal void HideAnswer(string from)
    {
        if (_answers.Remove(from, out var answer)) _notices.Children.Remove(answer.Row);
    }

    /// <summary>Puts text in the agent's prompt, unsent whatever it holds, and gives the terminal the keyboard when the user asked for it there.</summary>
    /// <param name="onOwnScreen">Only while the program shows a screen of its own that takes pastes.</param>
    /// <returns>Whether it went in.</returns>
    internal async Task<bool> InsertTextAsync(string text, bool takeKeyboard, bool onOwnScreen = false)
    {
        if (Terminal is not { } terminal || !await terminal.InsertAsync(text, onOwnScreen)) return false;
        if (!takeKeyboard || !ReferenceEquals(Terminal, terminal)) return true;
        // Text put in its prompt at the user's word chooses the pane; the press on the row's button does not (TakePress).
        Chosen = true;
        await ReturnKeyboardAsync(terminal);
        return true;
    }

    /// <summary>Copies an answer, as the terminal's own copy does.</summary>
    internal void CopyAnswer(string text) => CopyToClipboard(text);

    private static Button Compact(Button button)
    {
        button.MinHeight = 22; button.MinWidth = 0; button.Padding = new Thickness(8, 0, 8, 1); button.VerticalAlignment = VerticalAlignment.Center;
        return button.Sized(11);
    }

    /// <summary>One line over the terminal: words that are cut short before a button is.</summary>
    private Border NoticeRow(Microsoft.UI.Xaml.Media.Brush edge, string? glyph, TextBlock words, params Button[] buttons)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (glyph is not null) row.Children.Add(Theme.Icon(glyph, 12, edge));
        words.TextWrapping = TextWrapping.NoWrap; words.TextTrimming = TextTrimming.CharacterEllipsis;
        SetColumn(words, 1); row.Children.Add(words);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        foreach (var button in buttons) actions.Children.Add(button);
        SetColumn(actions, 2); row.Children.Add(actions);
        return new Border { Background = _theme.Layer, BorderBrush = edge, BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(glyph is null ? 2 : 10, 3, 4, 3), Child = row };
    }

    /// <summary>Verification: whether the header has the button, and what it says of a consulted agent.</summary>
    internal (bool Button, string Role, string Mode) ConsultHeader => (_consultButton.Visibility == Visibility.Visible, Words(_consultRole), Words(_consultMode));
    /// <summary>Verification: the button itself, as if the pane ran an agent.</summary>
    internal void ShowConsultButton(bool on) { _consultButton.Visibility = on ? Visibility.Visible : Visibility.Collapsed; FitHeader(); }
    /// <summary>Verification: the row of a consulted agent's pane; null while there is none.</summary>
    internal (string Text, bool GoTo, bool Copy, bool Insert)? ConsultRow => _consultStrip is { Row.Visibility: Visibility.Visible } strip ? (strip.Text.Text, strip.GoTo.Visibility == Visibility.Visible, strip.Copy.Visibility == Visibility.Visible, strip.Insert.Visibility == Visibility.Visible) : null;
    /// <summary>Verification: the answers over the pane.</summary>
    internal IReadOnlyList<(string From, string Text, bool Insert, bool View)> AnswerRows => [.. _answers.Select(answer => (answer.Key, answer.Value.Text.Text, answer.Value.Insert.IsEnabled, answer.Value.View.IsEnabled))];
    /// <summary>Verification: clicks a button of an answer.</summary>
    internal void ClickAnswer(string from, AnswerAction action) => AnswerClicked?.Invoke(this, from, action);
}
