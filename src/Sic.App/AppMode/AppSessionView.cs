using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Sic.Core.Agents;
using Sic.Core.Sessions.Live;
using Windows.System;

namespace Sic.App;

/// <summary>
/// A pane's session as an app: its conversation in WinUI's own controls, over the terminal the agent runs in and opaque from edge to edge. It shows what the pane has it
/// read (<see cref="Read"/>) and is told how the pane stands (<see cref="Stand"/>); whether anything may be read at all is the pane's to say (SessionPane.AppMode.cs).
/// </summary>
internal sealed class AppSessionView : IPaneAppSurface, IDisposable
{
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _queue;
    private readonly AppTranscriptModel _model = new();
    private readonly AppTranscriptList _list;
    private readonly AppComposer _foot;
    private readonly Grid _canvas;
    /// <summary>All there is on the canvas; taken out of sight as a whole while the view is covered, and with it out of a screen reader's and the Tab key's way.</summary>
    private readonly Grid _content = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock _modelName, _turn, _connection;
    private readonly StackPanel _page;
    private readonly ProgressRing _busy;
    private readonly TextBlock _pageTitle, _pageWords;
    private readonly Button _link;
    private AppFeedBinding? _binding;
    private AppSituation _pane;
    private SessionState _session = SessionState.Of(SessionProcess.NotRunning, PaneState.Idle);
    /// <summary>The conversation the rows are of.</summary>
    private (string Tool, string Home, string Session)? _shown;
    private bool _covered = true;

    /// <param name="toTerminal">Shows the session's terminal.</param>
    /// <param name="link">Opens the dialog that links the pane to a conversation.</param>
    /// <param name="copy">Puts a text on the clipboard, and reports its own failure.</param>
    internal AppSessionView(Theme theme, Action toTerminal, Action link, Action<string> copy)
    {
        _list = new AppTranscriptList(theme, _model, copy);
        _foot = new AppComposer(theme, toTerminal);

        (_modelName, _turn, _connection) = (theme.Caption(""), theme.Tertiary(""), theme.Tertiary(""));
        var bar = new Grid { ColumnSpacing = 12, Padding = new Thickness(20, 6, 20, 6) };
        foreach (var width in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto }) bar.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        Grid.SetColumn(_turn, 1); Grid.SetColumn(_connection, 2);
        bar.Children.Add(_modelName); bar.Children.Add(_turn); bar.Children.Add(_connection);
        var top = new Border { Child = bar, BorderBrush = theme.Stroke, BorderThickness = new Thickness(0, 0, 0, 1) };

        _busy = new ProgressRing { Width = 20, Height = 20, IsActive = false, Foreground = theme.PanelAccent, HorizontalAlignment = HorizontalAlignment.Center };
        _pageTitle = theme.Heading("", 16);
        _pageWords = theme.Caption("");
        foreach (var text in new[] { _pageTitle, _pageWords }) (text.TextWrapping, text.TextTrimming, text.TextAlignment, text.HorizontalAlignment) = (TextWrapping.Wrap, TextTrimming.None, TextAlignment.Center, HorizontalAlignment.Center);
        AutomationProperties.SetHeadingLevel(_pageTitle, AutomationHeadingLevel.Level2);
        _link = Theme.IconTextButton("\uE71B", "Link to a saved conversation…");
        _link.HorizontalAlignment = HorizontalAlignment.Center;
        _link.Click += (_, _) => link();
        _page = new StackPanel { Spacing = 10, MaxWidth = 460, Padding = new Thickness(24), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        foreach (var part in new UIElement[] { _busy, _pageTitle, _pageWords, _link }) _page.Children.Add(part);

        foreach (var height in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto }) _content.RowDefinitions.Add(new RowDefinition { Height = height });
        Grid.SetRow(_list.Root, 1); Grid.SetRow(_page, 1); Grid.SetRow(_foot.Root, 2);
        _content.Children.Add(top); _content.Children.Add(_list.Root); _content.Children.Add(_page); _content.Children.Add(_foot.Root);
        _canvas = new Grid { Background = theme.AppCanvas };
        AutomationProperties.SetName(_canvas, "App view");
        _canvas.Children.Add(_content);
        _canvas.KeyDown += OnKey;
        _queue = _canvas.DispatcherQueue;
        Draw();
    }

    public FrameworkElement Element => _canvas;

    /// <summary>The way back to the terminal: there in every state, and a key typed there writes nothing anywhere. The Page keys, Home and End move the conversation from it.</summary>
    public UIElement? KeyboardStop => _foot.ToTerminal;

    public Task FocusInputAsync()
    {
        // Uncovered just now, it is not laid out yet.
        if (_canvas.IsLoaded) _canvas.UpdateLayout();
        _foot.ToTerminal.Focus(FocusState.Programmatic);
        return Task.CompletedTask;
    }

    /// <summary>Called at every change of the pane's views, so mostly with what it is already.</summary>
    public void Cover(bool covered)
    {
        if (_covered == covered) return;
        _covered = covered;
        _content.Visibility = covered ? Visibility.Collapsed : Visibility.Visible;
        if (covered) Read(null);
        else Draw();
    }

    /// <summary>
    /// Shows what <paramref name="lease"/> reads from now on; null for nothing more. The rows there are stay, for when the same conversation is read again, but for those
    /// of another one.
    /// </summary>
    internal void Read(HybridFeedLease? lease)
    {
        if (ReferenceEquals(_binding?.Lease, lease)) return;
        _binding?.Dispose();
        _binding = null;
        if (lease is null) _model.ReleaseCaches();
        else
        {
            var target = lease.Target;
            if (_shown is not { } shown || shown != (target.Tool, target.Home, target.Session))
            {
                _shown = (target.Tool, target.Home, target.Session);
                _model.Clear();
                _list.Restart();
            }
            _binding = new AppFeedBinding(lease, _model, action => _queue.TryEnqueue(() => action()), Draw);
            _ = LogFailureAsync(_binding);
        }
        Draw();
    }

    private static async Task LogFailureAsync(AppFeedBinding binding)
    {
        await binding.Completion;
        if (binding.Failure is { } failure) Diagnostics.Log("app view: the conversation is no longer followed: " + failure);
    }

    /// <summary>What the pane knows of its session now.</summary>
    internal void Stand(AppSituation pane, SessionState session)
    {
        if ((pane, session) == (_pane, _session)) return;
        (_pane, _session) = (pane, session);
        Draw();
    }

    /// <summary>What it shows, for verification.</summary>
    internal AppViewState State { get; private set; }
    internal AppTranscriptModel Transcript => _model;
    internal AppTranscriptList List => _list;
    internal AppComposer Foot => _foot;
    internal bool Covered => _covered;
    internal bool ContentShown => _content.Visibility == Visibility.Visible;
    internal bool Reading => _binding is not null;
    /// <summary>What was read was not shown, since the pane was elsewhere at that moment: it is to be read anew.</summary>
    internal bool Voided => _binding?.Voided == true;

    private void Draw()
    {
        // Drawn whole once it is uncovered.
        if (_covered) return;
        var lease = _binding?.Lease;
        State = AppViewStates.Of(_pane, lease?.Phase, lease?.Misses ?? 0, _model.Unavailable is not null, _model.Rows.Count > 0, _binding?.Settled == true, _binding?.Drained == true);
        var transcript = State.ShowsTranscript();
        Set(_list.Root, transcript);
        Set(_page, !transcript);
        _list.EarlierLeftOut = _model.EarlierDropped || lease?.StartsLate == true;
        Say(_modelName, transcript ? _model.Model ?? "" : "");
        Say(_turn, transcript ? TurnWords() : "");
        Say(_connection, State switch
        {
            AppViewState.Live => _binding?.Settled == true ? "Live" : "Connecting…",
            AppViewState.Reconnecting => "Reconnecting…",
            AppViewState.Exited or AppViewState.ExitedEmpty => "Session ended",
            AppViewState.Connecting => "Connecting…",
            _ => ""
        });
        ToolTipService.SetToolTip(_connection, State == AppViewState.Reconnecting ? _model.Unavailable : null);
        _foot.Show(_session, transcript && _model.AwaitsApproval);
        if (!transcript) DrawPage();
        else if (_busy.IsActive) _busy.IsActive = false;
    }

    private string TurnWords() => _session.Running && _session.State == PaneState.Working ? "Working" : _model.Turn switch
    {
        { Outcome: TurnOutcome.Completed } => "Turn finished",
        { Outcome: TurnOutcome.Interrupted, ProviderReason: "interrupted" } or { Outcome: TurnOutcome.Cancelled } => "Turn interrupted",
        { Outcome: TurnOutcome.Interrupted } => "Turn cut short",
        { Outcome: TurnOutcome.Failed } => "Turn failed",
        _ => ""
    };

    private void DrawPage()
    {
        var (title, words) = State switch
        {
            AppViewState.NotRead => ("Not in App view yet", "App view shows Claude Code sessions for now. This agent runs on in its terminal."),
            AppViewState.WaitingForId => ("Waiting for the conversation", "The agent has not said yet which conversation this is. It shows here once it has, or once you link it."),
            AppViewState.Unconfirmed when _pane.Exited => ("Which conversation this was is not certain", "The agent exited before it was clear that it was still in the linked conversation. Link it to show it here."),
            AppViewState.Unconfirmed => ("Checking the conversation", "It is not certain yet that the agent is still in the linked conversation. It shows here once the agent says so, or once you link it."),
            AppViewState.Empty => ("Nothing here yet", "Ask the agent something in its terminal, and the conversation shows here."),
            AppViewState.Unavailable => ("The conversation cannot be read", (_model.Unavailable is { Length: > 0 } reason ? reason.TrimEnd('.') + "." : "Its saved history was not found.") + " The session itself is not affected."),
            AppViewState.ExitedEmpty => ("The session has ended", "Nothing was said in it."),
            _ => ("Connecting…", "Reading the conversation.")
        };
        Say(_pageTitle, title);
        Say(_pageWords, words);
        Set(_link, State is AppViewState.WaitingForId or AppViewState.Unconfirmed);
        var busy = State == AppViewState.Connecting || State == AppViewState.Unconfirmed && !_pane.Exited;
        Set(_busy, busy);
        if (_busy.IsActive != busy) _busy.IsActive = busy;
    }

    private static void Say(TextBlock text, string words) { if (text.Text != words) text.Text = words; }

    private static void Set(UIElement part, bool shown)
    {
        var to = shown ? Visibility.Visible : Visibility.Collapsed;
        if (part.Visibility != to) part.Visibility = to;
    }

    private void OnKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || !State.ShowsTranscript()) return;
        switch (args.Key)
        {
            case VirtualKey.PageUp: _list.Page(-0.9); break;
            case VirtualKey.PageDown: _list.Page(0.9); break;
            case VirtualKey.Home: _list.ToStart(); break;
            case VirtualKey.End: _list.JumpToLatest(); break;
            default: return;
        }
        args.Handled = true;
    }

    /// <summary>The pane is closed, or has no app view any more.</summary>
    public void Dispose()
    {
        _binding?.Dispose();
        _binding = null;
    }
}
