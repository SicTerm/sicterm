using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Sic.App.Controls;
using Sic.Core.Agents;
using Sic.Core.Appearance;
using Sic.Core.Consult;
using Sic.Core.Hosts;
using Sic.Core.Sessions;
using Sic.Core.Sessions.Runtime;
using Sic.Core.State;
using Sic.Core.Teams;
using Sic.Core.Terminals;

namespace Sic.App;

/// <summary>
/// Consult another agent: a second opinion on a running session from another agent of the same host, in a pane beside it, and its answer back over the
/// pane that asked. It has nothing of agent teams: no lead, no token, no consent and no Team Comms. What is written, chosen and offered is
/// Sic.Core.Consult's; this starts the pane, looks at its transcript and shows it.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>A second opinion under way or answered, by the id of the pane that gives it. It outlives that pane while its answer is shown.</summary>
    private sealed class ConsultRun(SavedConsult record, string agent)
    {
        internal SavedConsult Record { get; set; } = record;
        internal string Agent { get; } = agent;
        internal ConsultWatch Watch { get; } = new(record.Nonce, record.Session, record.Answered);
        /// <summary>The answer over the pane that asked; null before there is one, and once it was dismissed or put in the prompt.</summary>
        internal ConsultAnswer? Offered { get; set; }
        internal bool Watched { get; set; }
        /// <summary>Where the question is, for an agent that is not started on it.</summary>
        internal QuestionPlace Question { get; set; }
        /// <summary>The line that points at the question, for the user to put in the prompt.</summary>
        internal string? Pointer { get; init; }
        /// <summary>The pane that gave the answer has begun another conversation since.</summary>
        internal bool Left { get; set; }
        /// <summary>The pane that asked is looked at while its answer is shown.</summary>
        internal bool SourceWatched { get; set; }
        /// <summary>The question's file on another host, by which Codex's session there is found.</summary>
        internal string? HostFile { get; init; }
        /// <summary>The question was asked by this SicTerm: a session its agent names itself is looked for by it. After a restart the pane may have begun another.</summary>
        internal bool Asked { get; init; }
        internal DateTimeOffset LaunchedAt { get; set; } = DateTimeOffset.UtcNow;
        internal bool FileDropped { get; set; }
        /// <summary>The agent of the pane that asked waits for an answer to a question of its own; null while that is not known.</summary>
        internal bool? SourceAsks { get; set; }
        internal (long Length, DateTime Written)? Seen { get; set; }
    }

    /// <summary>Where the question is: sent, with the launch or by the user since; for the user to put in the prompt (<see cref="ConsultInsert.ByHand"/>); or there, unsent.</summary>
    private enum QuestionPlace { Sent, ByHand, InPrompt }

    private readonly Dictionary<string, ConsultRun> _consults = new(StringComparer.Ordinal);

    /// <summary>How often a consulted agent's transcript is looked at while it rests, and how many of those looks pass between two while it works.</summary>
    private static readonly TimeSpan ConsultLook = TimeSpan.FromSeconds(2);
    private const int ConsultLooksAtWork = 5;
    /// <summary>How much of a transcript's end is read for what was said last: tool output takes most of it.</summary>
    private const int ConsultTail = 4 * 1024 * 1024;

    private void WireConsult(SessionPane pane)
    {
        pane.ConsultRequested += (source, at) => { if (source.CanConsult) ShowConsultPicker(source, at); };
        pane.AnswerClicked += async (source, from, action) => await AnswerAsync(source, from, action);
        pane.ConsultSourceRequested += consulted => { if (consulted.Descriptor.Consult is { } record && PaneById(record.SourcePane) is { } source) GoToPane(source); };
        pane.ConsultInsertRequested += consulted => { if (_consults.GetValueOrDefault(consulted.Descriptor.Id) is { Pointer: not null } run) _ = InsertQuestionAsync(consulted, run); };
        pane.ConsultCopyRequested += consulted =>
        {
            if (_consults.GetValueOrDefault(consulted.Descriptor.Id) is not { } run) return;
            if (run is { Question: QuestionPlace.ByHand, Pointer: not null }) CopyQuestion(consulted, run);
            else if (run.Watch.Latest is { } answer) CopyAnswer(consulted, run, answer);
        };
        pane.ExtendingMenu += (source, menu) =>
        {
            if (source.Descriptor.Consult is null) return;
            void Add(string text, string glyph, Action act)
            {
                var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph, FontFamily = Theme.Icons } };
                item.Click += (_, _) => { try { act(); } catch (Exception exception) when (exception is not OutOfMemoryException) { ShowError(exception.Message); } };
                menu.Items.Add(item);
            }
            if (_consults.GetValueOrDefault(source.Descriptor.Id) is { Watch.Latest: { } answer } run) Add("Copy answer", "\uE8C8", () => CopyAnswer(source, run, answer));
            if (_consults.GetValueOrDefault(source.Descriptor.Id) is { Question: not QuestionPlace.Sent, Pointer: not null } waiting)
            {
                Add("Insert question", "\uE8AC", () => _ = InsertQuestionAsync(source, waiting));
                Add("Copy question", "\uE8C8", () => CopyQuestion(source, waiting));
            }
            Add("Keep as normal session", "\uE73E", () => KeepAsNormal(source));
        };
        pane.StatusChanged += () => { WatchConsult(pane); RefreshAnswersOver(pane); };
        pane.PresenceChanged += RefreshAnswersOver;
        pane.IdentityChanged += changed =>
        {
            // A new session that asked before its agent had named it: the one it is linked to first is the one that asked.
            if (changed.Descriptor.SessionId is { } session)
                foreach (var (id, run) in _consults.Where(entry => entry.Value.Record is { SourceSession: null } record && record.SourcePane == changed.Descriptor.Id).ToList())
                    KeepConsultRecord(id, run, run.Record with { SourceSession = session });
            RefreshAnswersOver(changed);
        };
        pane.Disposed += ConsultPaneGone;
        ShowConsultOf(pane);
        // A restored layout makes the pane that asked after the one it asked, or in another tab: once all are there, each is known to the other.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closing) return;
            foreach (var other in AllPanes.Where(other => other == pane || other.Descriptor.Consult?.SourcePane == pane.Descriptor.Id).Where(other => other.Descriptor.Consult is not null).ToList()) ShowConsultOf(other);
        });
    }

    // ---- the picker ----

    private bool ConsultUsable(AgentDefinition agent) =>
        agent.IsOn && (agent.Host is { } its ? WslAgentSummary.IsDetected(agent, _wslReports.GetValueOrDefault(its)) : _available.GetValueOrDefault(agent.Id));

    /// <summary>What was asked for lately, and what the agents on this PC keep of their models.</summary>
    private readonly ConsultModels _consultModels = new();

    /// <summary>The parts of the picker the smoke test works as a user does.</summary>
    /// <param name="Rows">The agents, and <paramref name="Choices"/> the models offered, a button each; <paramref name="List"/> is what they are shown in.</param>
    /// <param name="Shelf">What the Options button opens, and <paramref name="Packet"/> what the Preview button does.</param>
    /// <param name="Go">Starts the agent that is selected while the options are open.</param>
    /// <param name="Pressed">What a key does anywhere in the picker before anything else has it, and <paramref name="ModelPressed"/> what one does in the model's box; whether it did something.</param>
    private sealed record ConsultPickerParts(StackPanel Page, TextBox Question, StackPanel Rows, TextBlock Summary, Button Options, Button Preview, StackPanel Shelf, StackPanel Packet,
        ComboBox Effort, TextBox Model, Button Drop, ScrollViewer List, StackPanel Choices, TextBlock Note, TextBlock Trouble, Button Go,
        Func<Windows.System.VirtualKey, bool> Pressed, Func<Windows.System.VirtualKey, bool> ModelPressed);

    /// <summary>The picker at the header's button: a question if there is one, and the other agents of the pane's host, a click on one starting it.</summary>
    private void ShowConsultPicker(SessionPane source, FrameworkElement anchor)
    {
        var flyout = new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        var presenter = new Style(typeof(FlyoutPresenter));
        presenter.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(10)));
        presenter.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, 0d));
        flyout.FlyoutPresenterStyle = presenter;
        flyout.Content = ConsultPicker(source, flyout.Hide).Page;
        // The question's box had the keyboard: it goes back where it was, a consulted agent's pane never taking it.
        flyout.Closed += (_, _) => { if (_activePane == source && ReferenceEquals(SelectedHost, HostOf(source))) source.FocusInput(); };
        flyout.ShowAt(anchor);
    }

    /// <summary>
    /// The picker's content. It reads the conversation as it opens, and what it shows then is what is sent. With its options shut a click on an agent starts it; while they are
    /// open it selects the agent they are for, and the button under them starts it.
    /// </summary>
    /// <param name="agents">The agents offered; null for those that are there.</param>
    /// <param name="models">What suggests the models; null for SicTerm's own.</param>
    /// <param name="launch">Starts the agent on what is shared and typed, with the effort and the model; null for <see cref="ConsultAsync"/>.</param>
    private ConsultPickerParts ConsultPicker(SessionPane source, Action close, Func<SessionPane, Task<ConsultSnapshot>>? read = null, IReadOnlyList<AgentDefinition>? agents = null,
        ConsultModels? models = null, Func<AgentDefinition, ConsultSnapshot, string, string?, string?, Task>? launch = null)
    {
        read ??= ConsultSnapshotAsync;
        models ??= _consultModels;
        launch ??= (agent, shared, typed, level, named) => ConsultAsync(source, agent, shared, typed, level, named);
        var on = source.Descriptor.RunsOn;
        var page = new StackPanel { Width = 300, Spacing = 8 };
        var heads = new StackPanel { Spacing = 1, Margin = new Thickness(4, 0, 4, 0) };
        heads.Children.Add(_theme.BodyText("Consult another agent", 13, 600));
        heads.Children.Add(_theme.Caption("From " + AgentName(source.Descriptor.AgentId) + " · " + source.Label).Sized(11));
        page.Children.Add(heads);
        // With no length of its own: a paste cut here could leave half a key, which is not known for one. The packet looks for keys first and cuts then.
        var question = new TextBox { PlaceholderText = "Optional: what do you want a second opinion on?", FontFamily = Theme.Body }.Sized(12);
        AutomationProperties.SetName(question, "Question");
        page.Children.Add(question);
        var hint = _theme.Caption("There is no conversation to share yet, so a question is needed.").Sized(11);
        hint.TextWrapping = TextWrapping.Wrap; hint.Margin = new Thickness(4, -2, 4, 0); hint.Visibility = Visibility.Collapsed;
        page.Children.Add(hint);
        var rows = new StackPanel { Spacing = 2 };
        page.Children.Add(rows);
        page.Children.Add(_theme.Divider());

        // The two buttons are under the summary, which has the whole line.
        var foot = new Grid { RowSpacing = 1, Margin = new Thickness(4, -2, 4, -2) };
        foot.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        foot.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var summary = _theme.Tertiary("Reading the conversation…").Sized(11);
        foot.Children.Add(summary);
        Button FootButton(string text)
        {
            var button = Theme.TextButton(text);
            button.MinHeight = 22; button.Padding = new Thickness(6, 0, 6, 1); button.Background = _theme.Transparent; button.BorderThickness = new Thickness(0); button.Foreground = _theme.TextSecondary;
            return button.Sized(11);
        }
        var (options, toggle) = (FootButton("Options ▸"), FootButton("Preview ▸"));
        toggle.IsEnabled = false;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Margin = new Thickness(-6, 0, 0, 0) };
        buttons.Children.Add(options); buttons.Children.Add(toggle);
        Grid.SetRow(buttons, 1); foot.Children.Add(buttons);
        page.Children.Add(foot);

        // The effort is kept for the next time. A model is one agent's alone, so it is asked for anew each time.
        var efforts = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 28, FontFamily = Theme.Body }.Sized(12);
        efforts.Items.Add(new ComboBoxItem { Content = "Agent default" });
        foreach (var level in SpawnEffort.Levels) efforts.Items.Add(new ComboBoxItem { Content = ConsultProfiles.EffortName(level), Tag = level });
        efforts.SelectedItem = efforts.Items.OfType<ComboBoxItem>().First(item => item.Tag as string == _preferences.ConsultEffort);
        AutomationProperties.SetName(efforts, "Effort");
        string? Level() => (efforts.SelectedItem as ComboBoxItem)?.Tag as string;
        var model = new TextBox { PlaceholderText = "Agent default", MinHeight = 28, FontFamily = Theme.Body, IsSpellCheckEnabled = false }.Sized(12);
        AutomationProperties.SetName(model, "Model");
        var drop = _theme.IconButton("\uE70D", "Show models", 28, 10);
        AutomationProperties.SetName(drop, "Show models");
        var box = new Grid { ColumnSpacing = 2 };
        box.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        box.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        box.Children.Add(model); Grid.SetColumn(drop, 1); box.Children.Add(drop);
        var shelf = new StackPanel { Spacing = 6, Margin = new Thickness(4, 0, 4, 0), Visibility = Visibility.Collapsed };
        var fields = new Grid { ColumnSpacing = 10, RowSpacing = 6 };
        fields.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        void Field(int at, string label, FrameworkElement field)
        {
            fields.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var words = _theme.Caption(label).Sized(11);
            Grid.SetRow(words, at); fields.Children.Add(words);
            Grid.SetRow(field, at); Grid.SetColumn(field, 1); fields.Children.Add(field);
        }
        Field(0, "Effort", efforts);
        Field(1, "Model", box);
        shelf.Children.Add(fields);
        // In the picker itself rather than a popup of its own: one over the flyout can take the focus from it, which shuts it.
        var choices = new StackPanel { XYFocusKeyboardNavigation = Microsoft.UI.Xaml.Input.XYFocusKeyboardNavigationMode.Enabled, TabFocusNavigation = Microsoft.UI.Xaml.Input.KeyboardNavigationMode.Once };
        var list = new ScrollViewer
        {
            Content = choices, MaxHeight = 150, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, BorderBrush = _theme.Stroke, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
            Padding = new Thickness(2), Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetName(list, "Models");
        shelf.Children.Add(list);
        TextBlock Words()
        {
            var words = _theme.Caption("").Sized(11);
            words.TextWrapping = TextWrapping.Wrap; words.Visibility = Visibility.Collapsed;
            shelf.Children.Add(words);
            return words;
        }
        var (note, trouble) = (Words(), Words());
        AutomationProperties.SetLiveSetting(trouble, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var go = _theme.PrimaryButton("Consult").Sized(12);
        go.HorizontalAlignment = HorizontalAlignment.Stretch; go.MinHeight = 30;
        shelf.Children.Add(go);
        page.Children.Add(shelf);

        var preview = new StackPanel { Spacing = 6, Margin = new Thickness(4, 0, 4, 0), Visibility = Visibility.Collapsed };
        var folder = _theme.MonoText(source.Descriptor.WorkingDirectory).Sized(11);
        ToolTipService.SetToolTip(folder, source.Descriptor.WorkingDirectory);
        var facts = new Grid { ColumnSpacing = 6 };
        facts.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        facts.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var size = _theme.Tertiary("").Sized(11);
        size.TextWrapping = TextWrapping.Wrap;
        var again = Theme.TextButton("Refresh", "Read the conversation again");
        again.MinHeight = 22; again.Padding = new Thickness(6, 0, 6, 1); again.Sized(11);
        facts.Children.Add(size); Grid.SetColumn(again, 1); facts.Children.Add(again);
        var text = new TextBlock { FontFamily = Theme.Mono, Foreground = _theme.TextSecondary, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }.Sized(10.5);
        preview.Children.Add(folder); preview.Children.Add(facts);
        preview.Children.Add(new ScrollViewer { Content = text, MaxHeight = 200, Padding = new Thickness(0, 0, 10, 0), VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        page.Children.Add(preview);

        var offered = agents ?? ConsultProfiles.Offered(_preferences.Agents, source.Descriptor.AgentId, on, ConsultUsable, _preferences.ConsultLast.GetValueOrDefault(on.ToString()));
        ConsultSnapshot? snapshot = null;
        ConsultPacket? composed = null;
        var asked = 0;
        // The agent the options are for, once they were opened; what was typed for each of the others is kept for it alone.
        AgentDefinition? selected = null;
        var drafts = new Dictionary<string, string>(StringComparer.Ordinal);
        var marks = new List<(AgentDefinition Agent, Button Row, FontIcon Check)>();
        bool Expanded() => shelf.Visibility == Visibility.Visible;
        bool Missing() => snapshot is { NeedsQuestion: true } && string.IsNullOrWhiteSpace(question.Text);
        string? ModelFor(AgentDefinition agent) => ConsultModels.Fixed(agent) is null
            && (ReferenceEquals(agent, selected) ? model.Text : drafts.GetValueOrDefault(agent.Id, "")).Trim() is { Length: > 0 } typed ? typed : null;

        // ---- the model's list ----
        IReadOnlyList<ConsultModel> offers = [];
        CancellationTokenSource? loading = null;
        // Whether the list is asked for: it is not shown while nothing in it matches, and comes once something does. And what it is narrowed to; null for all of it.
        var wanted = false;
        string? narrowed = null;
        // The text that was put in the box, or accepted in it. The box says that its text changed a moment later, and only what is typed opens the list.
        string? settled = "";
        // The text that was refused, for the same reason: the box may say that it was put there after that was said of it.
        string? refused = null;
        void Place(string value) { settled = value; model.Text = value; }
        void ShowChoices(bool open, string? typed = null)
        {
            wanted = open;
            narrowed = string.IsNullOrEmpty(typed) ? null : typed;
            // Once it is shut, only what is typed from here on opens it again.
            if (!open) settled = model.Text;
            choices.Children.Clear();
            if (open)
                foreach (var offer in offers.Where(offer => narrowed is null || offer.Id is not null && offer.Matches(narrowed)))
                {
                    var choice = ConsultModelRow(offer);
                    choice.Click += (_, _) => Pick(offer);
                    choices.Children.Add(choice);
                }
            list.Visibility = choices.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        void Pick(ConsultModel offer)
        {
            // Before the list goes, and the line that was clicked with it.
            model.Focus(FocusState.Programmatic);
            Quiet();
            Place(offer.Id ?? "");
            model.SelectionStart = model.Text.Length;
            ShowChoices(false);
            ShowOptions();
        }
        async Task LoadAsync(AgentDefinition agent)
        {
            loading?.Cancel();
            var mine = loading = new CancellationTokenSource();
            offers = models.Known(agent);
            try
            {
                var found = await models.SuggestAsync(agent, mine.Token);
                // Another agent's by now, or nobody's.
                if (mine != loading || mine.IsCancellationRequested || !ReferenceEquals(agent, selected)) return;
                if (found.SequenceEqual(offers)) return;
                offers = found;
                if (!wanted) return;
                // The line that has the keyboard goes with the others: the box has it meanwhile, and then the same line again, if it is still there.
                var held = choices.Children.OfType<Button>().FirstOrDefault(choice => choice.FocusState != FocusState.Unfocused);
                var (at, how) = (held?.Tag as ConsultModel, held?.FocusState ?? FocusState.Unfocused);
                if (held is not null) model.Focus(how);
                ShowChoices(true, narrowed);
                if (held is null) return;
                list.UpdateLayout();
                choices.Children.OfType<Button>().FirstOrDefault(choice => (choice.Tag as ConsultModel)?.Id == at?.Id)?.Focus(how);
            }
            catch (OperationCanceledException) { }
        }
        page.Unloaded += (_, _) => loading?.Cancel();

        void Quiet() { refused = null; trouble.Visibility = Visibility.Collapsed; }
        void Select(AgentDefinition agent)
        {
            if (ReferenceEquals(agent, selected)) return;
            if (selected is not null) drafts[selected.Id] = model.Text;
            selected = agent;
            Quiet();
            ShowChoices(false);
            Place(drafts.GetValueOrDefault(agent.Id, ""));
            var why = ConsultModels.Fixed(agent);
            model.IsEnabled = drop.IsEnabled = why is null;
            note.Text = why ?? ""; note.Visibility = why is null ? Visibility.Collapsed : Visibility.Visible;
            go.Content = "Consult " + agent.Name;
            ShowOptions();
            Show();
            _ = LoadAsync(agent);
        }

        // One of the two is open at a time.
        void Open(StackPanel? part)
        {
            shelf.Visibility = part == shelf ? Visibility.Visible : Visibility.Collapsed;
            preview.Visibility = part == preview ? Visibility.Visible : Visibility.Collapsed;
            toggle.Content = part == preview ? "Preview ▾" : "Preview ▸";
            ShowChoices(false);
            if (part == shelf && selected is null && offered.Count > 0) Select(offered[0]);
            ShowOptions();
            Show();
            if (part == preview) _ = ComposeAsync(TimeSpan.Zero);
        }
        // What is chosen is on the button while the options are shut, a model of any agent among it: a click on that agent starts it with the model.
        void ShowOptions()
        {
            var (open, level) = (Expanded(), Level());
            var chosen = offered.Select(agent => (agent.Name, Model: ModelFor(agent))).Where(item => item.Model is not null).ToList();
            var words = chosen.Count > 1 ? (level is null ? "" : ConsultProfiles.EffortName(level) + " + ") + chosen.Count + " models" : ConsultProfiles.Summary(level, chosen.FirstOrDefault().Model);
            options.Content = "Options" + (!open && words is not null ? " (" + words + ")" : "") + (open ? " ▾" : " ▸");
            ToolTipService.SetToolTip(options, "Effort: " + (level is null ? "Agent default" : ConsultProfiles.EffortName(level))
                + (chosen.Count == 0 ? "\nModel: Agent default" : string.Concat(chosen.Select(item => "\nModel for " + item.Name + ": " + item.Model))));
        }

        async Task StartAsync(AgentDefinition agent)
        {
            if (snapshot is not { } shared || Missing()) return;
            var (typed, level, named) = (question.Text, Level(), ModelFor(agent));
            // Said in the picker, which keeps the question and the model as they were typed.
            try { _ = ConsultProfiles.Chosen(agent, level, named); }
            catch (ConsultRefusal refusal)
            {
                Select(agent);
                Open(shelf);
                (refused, trouble.Text, trouble.Visibility) = (model.Text, refusal.Message, Visibility.Visible);
                return;
            }
            close();
            await launch(agent, shared, typed, level, named);
        }
        foreach (var agent in offered)
        {
            var (row, check) = ConsultAgentRow(agent);
            row.Click += async (_, _) => { if (Expanded()) Select(agent); else await StartAsync(agent); };
            marks.Add((agent, row, check));
            rows.Children.Add(row);
        }
        if (offered.Count == 0)
        {
            var none = _theme.Caption("No other agent is set up " + (on.IsLocal ? "on this PC." : "in " + on.Name + "."));
            none.Margin = new Thickness(4, 0, 4, 0);
            rows.Children.Add(none);
            model.IsEnabled = drop.IsEnabled = false;
            go.Visibility = Visibility.Collapsed;
        }

        // Composing goes through every word for keys, so it is done off this thread: as the conversation is read, and once the typing rests.
        async Task ComposeAsync(TimeSpan rest)
        {
            var (turn, shared, typed) = (++asked, snapshot, question.Text);
            if (shared is null) return;
            if (rest > TimeSpan.Zero) await Task.Delay(rest);
            if (turn != asked) return;
            var packet = shared.NeedsQuestion && string.IsNullOrWhiteSpace(typed) ? null : await Task.Run(() => ConsultPacket.Create(shared, typed));
            if (turn != asked) return;
            composed = packet;
            Show();
        }
        void Show()
        {
            var (missing, open) = (Missing(), Expanded());
            hint.Text = snapshot?.Uncertain == true ? "Which conversation the pane is in is not known for certain, so none is shared and a question is needed." : "There is no conversation to share yet, so a question is needed.";
            hint.Visibility = missing && offered.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            go.IsEnabled = snapshot is not null && !missing;
            foreach (var (agent, row, check) in marks)
            {
                // Selecting one starts nothing, so it waits for nothing.
                row.IsEnabled = open || go.IsEnabled;
                var chosen = open && ReferenceEquals(agent, selected);
                row.Background = chosen ? _theme.SelectedRow : _theme.Transparent;
                check.Visibility = chosen ? Visibility.Visible : Visibility.Collapsed;
                AutomationProperties.SetItemStatus(row, chosen ? "Selected" : "");
            }
            toggle.IsEnabled = snapshot is not null;
            if (snapshot is not { } shared) return;
            var packet = missing ? null : composed;
            var (shares, where) = shared.Context switch
            {
                ConsultContext.Selection => ("Using selected text", "Same folder"),
                ConsultContext.Conversation => (packet?.Messages switch { null => "Sharing the latest messages", 1 => "Sharing last message", var many => "Sharing last " + many + " messages" }, "Same folder"),
                _ when shared.Uncertain => ("Conversation not confirmed", "Folder context only"),
                _ => ("No conversation history yet", "Folder context only")
            };
            // The line has room for one of the two; the tooltip has both.
            var cut = packet is { Trimmed: > 0 } ? " · " + packet.Trimmed + " shortened" : "";
            summary.Text = shares + (cut.Length > 0 ? cut : " · " + where);
            ToolTipService.SetToolTip(summary, shares + cut + " · " + where);
            if (preview.Visibility != Visibility.Visible) return;
            size.Text = packet is null ? "Nothing to send yet"
                : (packet.Context == ConsultContext.Conversation ? packet.Messages + (packet.Messages == 1 ? " message · " : " messages · ") : "") + packet.Body.Length.ToString("N0") + " characters"
                    + (packet.Shortened ? " · shortened" : "") + (packet.Hidden > 0 ? " · " + packet.Hidden + (packet.Hidden == 1 ? " key hidden" : " keys hidden") : "");
            text.Text = packet?.Body ?? "";
        }
        async Task ReadAsync()
        {
            again.IsEnabled = false;
            try { snapshot = await read(source); }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                Diagnostics.Log("consult: the conversation could not be read: " + exception.Message);
                snapshot ??= new(AgentName(source.Descriptor.AgentId), source.Descriptor.WorkingDirectory, [], Session: source.Descriptor.SessionId);
            }
            again.IsEnabled = true;
            Show();
            await ComposeAsync(TimeSpan.Zero);
        }
        question.TextChanged += (_, _) =>
        {
            Show();
            // With the preview shut too: a longer question leaves the messages less room, which the line below says.
            _ = ComposeAsync(TimeSpan.FromMilliseconds(300));
        };
        // Enter goes to the agents, whose first is a second press away, or while one is selected to the button that starts it; it starts none by itself.
        question.KeyDown += (_, args) =>
        {
            if (args.Key is not (Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.Down)) return;
            var next = Expanded() && args.Key == Windows.System.VirtualKey.Enter ? go : rows.Children.OfType<Button>().FirstOrDefault(row => row.IsEnabled);
            args.Handled = next?.Focus(FocusState.Keyboard) == true;
        };
        efforts.SelectionChanged += (_, _) =>
        {
            Quiet();
            _preferences.ConsultEffort = Level();
            SavePreferences();
            ShowOptions();
        };
        model.TextChanged += (_, _) =>
        {
            if (model.Text != refused) Quiet();
            if (model.Text != settled) { settled = null; ShowChoices(true, model.Text.Trim()); }
            ShowOptions();
        };
        // Enter takes what is typed as it is, and starts nothing. Down goes into the list.
        bool ModelPressed(Windows.System.VirtualKey key)
        {
            if (key == Windows.System.VirtualKey.Enter) { ShowChoices(false); return true; }
            if (key != Windows.System.VirtualKey.Down) return false;
            if (list.Visibility != Visibility.Visible) ShowChoices(true);
            list.UpdateLayout();
            return choices.Children.OfType<Button>().FirstOrDefault()?.Focus(FocusState.Keyboard) == true;
        }
        // Escape shuts the list first, wherever the keyboard is, and the picker the next time. An open list of efforts is shut by it before either.
        bool Pressed(Windows.System.VirtualKey key)
        {
            if (key != Windows.System.VirtualKey.Escape || list.Visibility != Visibility.Visible || efforts.IsDropDownOpen) return false;
            model.Focus(FocusState.Keyboard);
            ShowChoices(false);
            return true;
        }
        // Before the box or the flyout has the key, either of which would act on it.
        model.PreviewKeyDown += (_, args) => { if (ModelPressed(args.Key)) args.Handled = true; };
        page.PreviewKeyDown += (_, args) => { if (Pressed(args.Key)) args.Handled = true; };
        // All of them, whatever is typed.
        drop.Click += (_, _) => ShowChoices(list.Visibility != Visibility.Visible);
        go.Click += async (_, _) => { if (selected is { } agent) await StartAsync(agent); };
        again.Click += async (_, _) => await ReadAsync();
        options.Click += (_, _) => Open(Expanded() ? null : shelf);
        toggle.Click += (_, _) => Open(preview.Visibility == Visibility.Visible ? null : preview);
        ShowOptions();
        Show();
        _ = ReadAsync();
        return new(page, question, rows, summary, options, toggle, shelf, preview, efforts, model, drop, list, choices, note, trouble, go, Pressed, ModelPressed);
    }

    /// <summary>A model in the picker's list: what its agent calls it, and its id where that is not the same.</summary>
    private Button ConsultModelRow(ConsultModel offer)
    {
        var line = new Grid { ColumnSpacing = 8 };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MaxWidth = 150 });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var words = _theme.BodyText(offer.Label, 12);
        line.Children.Add(words);
        if (offer is { Name: not null, Id: { } id })
        {
            var exact = _theme.Tertiary(id).Sized(10.5);
            exact.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetColumn(exact, 1); line.Children.Add(exact);
        }
        // Without a name the id has the whole line.
        else Grid.SetColumnSpan(words, 2);
        var button = new Button
        {
            Content = line, Tag = offer, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, MinHeight = 24, Padding = new Thickness(6, 2, 6, 3),
            Background = _theme.Transparent, BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(3)
        };
        if (offer.Id is not null) ToolTipService.SetToolTip(button, offer.Id);
        AutomationProperties.SetName(button, offer.Name is null || offer.Id is null ? offer.Label : offer.Name + ", " + offer.Id);
        return button;
    }

    /// <summary>An agent in the picker, and the check that is shown on it while it is the one the options are for.</summary>
    private (Button Row, FontIcon Check) ConsultAgentRow(AgentDefinition agent)
    {
        var profile = ConsultProfiles.Of(agent.ToolId)!;
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var tile = _theme.AgentTile(agent.Id, 16);
        tile.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(tile);
        var name = _theme.BodyText(agent.Name, 12, 600);
        Grid.SetColumn(name, 1); row.Children.Add(name);
        // The two share a column, so a row without the check is as it is with the options shut.
        var check = new FontIcon { Glyph = "\uE73E", FontFamily = Theme.Icons, FontSize = 11, Foreground = _theme.Accent, Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center };
        var badge = new Border { Child = _theme.Caption(profile.Badge).Sized(10), BorderBrush = _theme.Stroke, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3), Padding = new Thickness(5, 0, 5, 1), VerticalAlignment = VerticalAlignment.Center };
        var end = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        end.Children.Add(check); end.Children.Add(badge);
        Grid.SetColumn(end, 2); row.Children.Add(end);
        var button = new Button
        {
            Content = row, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, MinHeight = 32, Padding = new Thickness(6, 4, 6, 4),
            Background = _theme.Transparent, BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(4), IsEnabled = false
        };
        ToolTipService.SetToolTip(button, profile.Tip);
        AutomationProperties.SetName(button, agent.Name + ", " + profile.Badge);
        return (button, check);
    }

    // ---- what is shared ----

    /// <summary>
    /// The pane's conversation as it stands: the text selected in its terminal, else its newest messages. It is read only where the pane is known to have been in it, and
    /// shared only where it is known to be in it still (<see cref="PaneProof"/>): a link by the folder and the time is a guess, and shares nothing.
    /// </summary>
    private async Task<ConsultSnapshot> ConsultSnapshotAsync(SessionPane source)
    {
        var (saved, stamp) = (source.Descriptor, source.CurrentStamp);
        var found = new ConsultSnapshot(AgentName(saved.AgentId), saved.WorkingDirectory, [], Session: saved.SessionId, Consult: saved.Consult);
        var selected = await source.PickedTextAsync();
        // Each time something was waited for, before it is used: what was picked or read is of the pane as it was.
        if (!source.IsCurrentStamp(stamp)) return found with { Uncertain = true };
        if (!string.IsNullOrWhiteSpace(selected)) return found with { Selection = selected };
        if (saved.SessionId is not { } session || _preferences.Agents.FirstOrDefault(agent => agent.Id == saved.AgentId) is not { } agent) return found;
        if (!source.Proof.Names(session)) return found with { Uncertain = true };
        agent = agent with { HistoryDirectory = saved.HistoryDirectory };
        var key = TabLabels.Key(saved.AgentId, session);
        var messages = await PaneMessagesAsync(agent, saved, session);
        if (!await ConfirmAsync(source, saved, session, messages, stamp) || !source.IsCurrentStamp(stamp) || !source.Proof.Holds(session)) return found with { Uncertain = true };
        // The first request may be long gone from the end of the transcript; the catalog keeps the beginning.
        var first = await Task.Run(() => _catalog.GetBodyStart(key, 8000) is { } start ? ConsultPacket.FirstOf(start.Text, agent.Name, cut: start.Truncated) : null);
        if (!source.IsCurrentStamp(stamp)) return found with { Uncertain = true };
        return found with { Messages = messages, First = ConversationTitles.IsMeaningful(first) ? first : null };
    }

    /// <summary>The newest messages of a pane's conversation, wherever it runs, dated by this PC's clock.</summary>
    private async Task<IReadOnlyList<TranscriptMessage>> PaneMessagesAsync(AgentDefinition agent, SavedPane saved, string session) => agent.Host is null
        ? await Task.Run(() => TranscriptTail.OfSession(agent.ToolId, saved.HistoryDirectory, session) is { } transcript ? TranscriptTail.Messages(agent.ToolId, transcript, ConsultTail) : [])
        : await HostMessagesAsync(agent, saved, session);

    /// <summary>Whether the pane is in <paramref name="session"/> for certain, by what is known of it or by the conversation's <paramref name="messages"/> (<see cref="PaneProof"/>).</summary>
    /// <param name="stamp">The pane as it was when <paramref name="messages"/> were asked for. In another run or conversation since, they prove nothing, and its proof is left as it is.</param>
    private async Task<bool> ConfirmAsync(SessionPane pane, SavedPane saved, string session, IReadOnlyList<TranscriptMessage> messages, SessionStamp stamp)
    {
        if (!pane.IsCurrentStamp(stamp)) return false;
        if (pane.Proof.Holds(session)) return true;
        if (saved.Host is { } host) return pane.Proof.Holds(session, messages, _bridges.ClockOf(host)?.Best is { } clock ? TimeSpan.FromMicroseconds(clock.Uncertainty) : null);
        // Its times are of whole seconds, so where its requests stand is asked for as well.
        if (ToolOfAgent(saved.AgentId) == "agy") messages = [.. messages, .. await Task.Run(() => TranscriptTail.OfSession("agy", saved.HistoryDirectory, session) is { } transcript ? TranscriptTail.AgyPrompts(transcript) : [])];
        // What it finds is kept with the proof, which a start begins anew.
        return pane.IsCurrentStamp(stamp) && pane.Proof.Holds(session, messages, TimeSpan.Zero);
    }

    /// <summary>The newest messages of a conversation in a distribution; none when they could not be read.</summary>
    private async Task<IReadOnlyList<TranscriptMessage>> HostMessagesAsync(AgentDefinition agent, SavedPane saved, string session)
    {
        if (agent.ToolId is "claude" or "codex")
        {
            if (HostPath.NormalizePosix(saved.HistoryDirectory) is not { } home) return [];
            try { return await TeamHostOf(saved.Host!).ReadsOf(new("", agent.ToolId, home, session)).MessagesAsync(_lifetime.Token); }
            catch (Exception exception) when (exception is IOException or TeamRefusal) { return []; }
        }
        // The others are found there by their session alone.
        var messages = await _hostHistory.MessagesAsync(agent, new(agent.Id, session, "", null, default, default, "", saved.HistoryDirectory, ""), _lifetime.Token) ?? [];
        // Without the clocks' difference no time of its is one of this PC's.
        var ahead = _bridges.ClockOf(saved.Host!)?.Best is { } clock ? TimeSpan.FromMicroseconds(clock.Offset) : (TimeSpan?)null;
        return [.. messages.Select(message => message with { At = message.At - ahead })];
    }

    // ---- the start ----

    /// <summary>Starts <paramref name="agent"/> beside <paramref name="source"/> on the question, with what the picker showed; the keyboard stays where it is.</summary>
    /// <param name="effort">The effort chosen for it, and <paramref name="model"/> the model; null for the agent's default.</param>
    private async Task ConsultAsync(SessionPane source, AgentDefinition agent, ConsultSnapshot snapshot, string? question, string? effort = null, string? model = null)
    {
        try
        {
            if (HostOf(source) is not { } host || Leaving(source) || CloseDecided(source)) return;
            bool Still() => snapshot.StillOf(source.Descriptor.SessionId, source.Descriptor.WorkingDirectory) && (snapshot.Context != ConsultContext.Conversation || source.Proof.Holds(snapshot.Session));
            if (!Still()) throw new ConsultRefusal("The pane is in another conversation now. Nothing was started.");
            if (!ConsultUsable(agent)) throw new ConsultRefusal(agent.Name + " is not available. Nothing was started.");
            if (LiveOrStarting() >= ResumeAll.LiveLimit) throw new ConsultRefusal($"The limit is {ResumeAll.LiveLimit} panes running at once across a workspace's tabs. Nothing was started.");
            // The run alone: a new session may be named by its agent meanwhile, and is still the one that asks (Still).
            var asking = source.CurrentRunKey;
            var asker = source.Descriptor;
            var folder = asker.WorkingDirectory;
            if (asker.Host is null)
            {
                RequireThisPc(null, agent);
                RequireHome(agent.Id, agent.HistoryDirectory);
                if (!Path.IsPathFullyQualified(folder) || !await Task.Run(() => Directory.Exists(folder))) throw new ConsultRefusal("The pane's folder was not found: " + folder + ". Nothing was started.");
            }
            else RequireWslOn(asker.Host);
            // Before any pane is made: options that cannot be made safe refuse here.
            var ignored = new List<string>();
            _ = ConsultProfiles.Limited(agent, ignored);
            _ = ConsultProfiles.Chosen(agent, effort, model);
            if (ignored.Count > 0) Diagnostics.Log("consult: " + agent.Name + " starts without its option " + string.Join(", ", ignored));
            var (packet, kept, title) = await Task.Run(() => (ConsultPacket.Create(snapshot, question), ConsultPacket.Saved(question), ConsultPacket.Title(question)));
            if (HostOf(source) != host || Leaving(source) || CloseDecided(source)) return;
            asker = source.Descriptor;
            if (!source.IsCurrentRun(asking)) throw new ConsultRefusal("The pane was started again meanwhile. Nothing was started.");
            if (!Still()) throw new ConsultRefusal("The pane is in another conversation now. Nothing was started.");

            var (now, nonce) = (DateTimeOffset.UtcNow, TeamIds.NewNonce());
            var briefs = asker.Host is null ? TaskFiles.NewChildFolder(AgentAdapters.Of(agent.ToolId), _options.DataDirectory, Path.GetTempPath()) : null;
            // The conversation an agent is started in is its own; one that names its own is told by the question's nonce.
            var own = FreshStart.NewIdentity(agent.ToolId, now);
            var record = new SavedConsult(asker.Id, AgentName(asker.AgentId), source.Label, asker.SessionId, nonce, now, briefs is null ? null : Path.GetFileName(briefs), own, Question: kept) { Effort = effort, Model = model };
            var saved = new SavedPane(Guid.NewGuid().ToString("N"), agent.Id, title, folder, agent.HistoryDirectory, own, Unsaved: true, Host: asker.Host) { Consult = record };
            var (pane, beside) = PlaceConsult(host, source, saved);
            SaveLayout();
            _preferences.ConsultLast[agent.RunsOn.ToString()] = agent.Id;
            SavePreferences();
            if (ConsultProfiles.LeavesModel(agent)) NotifyBriefly("OpenCode's own model is used", "The model in Settings is not passed on to a second opinion in " + agent.Host!.Name + ".");
            else if (!beside) NotifyBriefly("Second opinion in a new tab", "There is no room beside the pane.");
            System.Runtime.ExceptionServices.ExceptionDispatchInfo? failed = null;
            // The pane's one start from here on: Resume all, or a start by hand, joins it.
            await pane.ResumeOnceAsync(async () =>
            {
                try
                {
                    await LaunchConsultAsync(pane, agent, packet, question, nonce, briefs, new("a second opinion for " + source.Label, now));
                    if (pane.IsRunning) _consultModels.Remember(agent, model);
                }
                catch (Exception exception) { failed = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception); }
                return pane.IsRunning;
            });
            if (failed is null) return;
            var closed = Leaving(pane) || CloseDecided(pane);
            DropConsultFile(saved, record);
            _consults.Remove(saved.Id);
            if (HostOf(pane) is { } its && !closed) await ClosePaneAsync(its, pane, decided: true, startFailed: true);
            if (failed.SourceException is OperationCanceledException && closed) return;
            throw new ConsultRefusal(agent.Name + " did not start: " + ConsultProfiles.Plain(failed.SourceException.Message), failed.SourceException);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) { if (!_closing) ShowError(ConsultProfiles.Plain(exception.Message)); }
    }

    /// <summary>The pane, beside the one that asks where that has the room, else in a tab of its own right after it, in its workspace; the tab shown stays shown.</summary>
    private (SessionPane Pane, bool Beside) PlaceConsult(TabHost host, SessionPane source, SavedPane saved)
    {
        if (host.Panes.Count < PaneLayout.MaxPanes && SplitThatFits(source) is { } direction) return (AddPane(host, saved, source, direction), true);
        RequirePlace(saved.FolderKey);
        var workspace = WorkspaceOf(host);
        var shown = ReferenceEquals(workspace, _workspace);
        var index = workspace is null ? -1 : shown ? _tabs.TabItems.IndexOf(host.Item) : workspace.Parked.IndexOf(host.Item);
        int? after = index >= 0 ? index + 1 : null;
        var made = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), saved.Title, [saved]), select: false, at: shown ? after : null);
        if (workspace is null) PlaceTab(made, follow: false);
        else
        {
            try { MoveTabToWorkspace(made, workspace, at: after, follow: false, remember: false); }
            catch (InvalidOperationException exception)
            {
                Diagnostics.Log("consult: the tab stays where its folder puts it: " + exception.Message);
                PlaceTab(made, follow: false);
            }
        }
        return (made.Panes[0], false);
    }

    private async Task LaunchConsultAsync(SessionPane pane, AgentDefinition agent, ConsultPacket packet, string? question, string nonce, string? briefs, StartRequest request)
    {
        var (saved, tool, adapter) = (pane.Descriptor, agent.ToolId, AgentAdapters.Of(agent));
        var session = adapter.AssignsSessionId ? saved.SessionId : null;
        var chosen = ConsultProfiles.Chosen(agent, saved.Consult!);
        var launchedAt = DateTimeOffset.UtcNow;
        Task BeginAsync(TerminalLaunchRequest launch)
        {
            launchedAt = DateTimeOffset.UtcNow;
            return pane.StartAsync(launch, request, () => !CloseDecided(pane), HeadlessGrid(pane), takeSpare: () => _terminalPool?.Take(launch.Light), cancellationToken: _lifetime.Token, takeKeyboard: false);
        }
        if (saved.Host is { } on)
        {
            // The file is written there, over the pane's own bridge, before the agent is started on it.
            await ConnectWslPaneAsync(pane);
            var asked = await ConsultFiles.WriteAsync(TeamHostOf(on), saved.Id, tool, packet, nonce, _lifetime.Token);
            var unsent = ConsultInsert.ByHand(tool, onHost: true);
            var there = ConsultProfiles.Limited(agent, read: ConsultFiles.ReadOptions(tool, asked.Path[..asked.Path.LastIndexOf('/')], linux: true));
            _consults[saved.Id] = new(saved.Consult!, agent.Name) { Asked = true, HostFile = asked.Path, Pointer = asked.Pointer, Question = unsent ? QuestionPlace.ByHand : QuestionPlace.Sent };
            await StartInWslAsync(pane, BeginAsync, host => LinuxLaunchPlan.Create(there, host, saved.WorkingDirectory, newSessionId: session, firstPrompt: unsent ? null : asked.Pointer,
                effort: chosen, statusLinePane: _preferences.ShowUsageLimits ? saved.Id : null));
            _consults[saved.Id].LaunchedAt = launchedAt;
            BindCreated(pane, agent, launchedAt);
            WatchConsult(pane);
            ShowConsultOf(pane);
            return;
        }
        using var plugin = await AgyStartTurnAsync(agent.Id, agent.Host, quiet: true, stop: _lifetime.Token);
        var limited = ConsultProfiles.Limited(agent, read: ConsultFiles.ReadOptions(tool, briefs!));
        var file = await Task.Run(() => ConsultFiles.Write(briefs!, packet, question, nonce));
        var settings = await Task.Run(() => LaunchSettings(limited, saved.WorkingDirectory));
        // OpenCode's first prompt goes with SicTerm's plugin, which says here what came of it (OpenCodeStart).
        var word = tool == "opencode" ? Path.Combine(briefs!, OpenCodeStart.WordName(nonce)) : null;
        var start = AgentLaunchBuilder.Build(AgentDetection.PowerShellPath, limited, saved.WorkingDirectory, newSessionId: session, extraArguments: settings.Arguments, firstPrompt: file.Pointer, effort: chosen, light: settings.Light, startWord: word);
        pane.TeamEnvironment = ConsultProfiles.Environment(saved.Id, tool);
        GiveCliPath(pane);
        _consults[saved.Id] = new(saved.Consult!, agent.Name) { Asked = true };
        try { await BeginAsync(start); }
        catch (Exception exception) when (pane.IsRunning) { Diagnostics.Log("consult: the agent started, but a step after its launch failed: " + exception.Message); }
        if (word is not null && await OpenCodeStart.HeldAsync(word, () => pane.IsRunning, _lifetime.Token) is { } held) throw new ConsultRefusal(held);
        WatchConsult(pane);
    }

    // ---- the answer ----

    /// <summary>Looks at the transcript of a consulted agent's pane from its start until it ends, one look at a time.</summary>
    private void WatchConsult(SessionPane pane)
    {
        if (_closing || !pane.IsRunning || pane.Descriptor.Consult is not { Nonce: not null } record) return;
        if (!_consults.TryGetValue(pane.Descriptor.Id, out var run)) _consults[pane.Descriptor.Id] = run = new(record, AgentName(pane.Descriptor.AgentId));
        if (run.Watched) return;
        run.Watched = true;
        _ = WatchConsultAsync(pane, run);
    }

    /// <summary>Whether the pane still gives this second opinion.</summary>
    private bool Consults(SessionPane pane, ConsultRun run) => !_closing && pane.Descriptor.Consult is not null && _consults.GetValueOrDefault(pane.Descriptor.Id) == run && PaneById(pane.Descriptor.Id) == pane;

    private async Task WatchConsultAsync(SessionPane pane, ConsultRun run)
    {
        try
        {
            for (var tick = 0; Consults(pane, run); tick++)
            {
                await Task.Delay(ConsultLook, _lifetime.Token);
                if (!Consults(pane, run)) break;
                // Read before its transcript is: what it wrote last is there by the look after it ended.
                var ended = !pane.IsRunning;
                var atRest = ended || pane.PresenceState is not (PaneState.Working or PaneState.Blocked);
                if (atRest || tick % ConsultLooksAtWork == 0)
                {
                    await LookAsync(pane, run, atRest);
                    if (ended && run.Watch.Pending) await LookAsync(pane, run, atRest);
                }
                if (ended) break;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is not OutOfMemoryException) { Diagnostics.Log("consult: the answer is not followed any more: " + exception.Message); }
        finally { run.Watched = false; }
        // Started again while the last look was made.
        if (Consults(pane, run) && pane.IsRunning) WatchConsult(pane);
    }

    /// <summary>What one look at a consulted agent's transcript found: the conversation it is of, the first request's turn, the newest messages, and how the file stood.</summary>
    private readonly record struct ConsultRead(string? Session, MarkedTurn? Marked, IReadOnlyList<TranscriptMessage>? Messages, (long, DateTime)? Seen);

    private async Task LookAsync(SessionPane pane, ConsultRun run, bool atRest)
    {
        var (saved, stamp) = (pane.Descriptor, pane.CurrentStamp);
        if (_preferences.Agents.FirstOrDefault(agent => agent.Id == saved.AgentId) is not { } agent) return;
        // The pane has gone on to another conversation, whose replies answer nobody here.
        if (run.Watch.Session is { } own && saved.SessionId is { } linked && !PaneProof.Same(own, linked)) { run.Seen = null; return; }
        var marking = run.Watch.NeedsMark;
        ConsultRead read;
        try
        {
            var (known, seen, record) = (run.Watch.Session, run.Watch.Pending ? null : run.Seen, run.Record);
            // One that names its own conversation is looked for by the question's file, never by a link that may be a guess.
            var search = known is null && run.Asked && !AgentAdapters.Of(agent).AssignsSessionId;
            read = saved.Host is not null ? await ReadOnHostAsync(agent with { HistoryDirectory = saved.HistoryDirectory }, saved, run, known ?? saved.SessionId, search, marking)
                : await Task.Run(() => ReadConsult(agent.ToolId, saved, record, search ? null : known ?? saved.SessionId, marking, seen));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or TeamRefusal) { return; }
        // What was read is of the pane as it was before. Started again, it is looked at anew (WatchConsultAsync).
        if (!Consults(pane, run) || !pane.IsCurrentStamp(stamp) || pane.Descriptor.HistoryDirectory != saved.HistoryDirectory) return;
        if (read is not { Session: { } session, Messages: { } messages }) return;
        if (run.Watch.Session is null && read.Marked is not null)
        {
            // It holds the question, so it is the one this process began, and the pane is linked to it in place of a guess or of none.
            if (run.Asked) pane.Proof.ProvedFromStart(session);
            if (pane.Proof.Names(session) && !PaneProof.Same(saved.SessionId, session) && !HeldFor(pane, session)) LinkInPlace(pane, session);
            // That link is this look's own.
            stamp = pane.CurrentStamp;
        }
        // After a line that may have moved the pane on, nothing counts until the conversation is known to hold what was submitted.
        if (!await ConfirmAsync(pane, saved, session, messages, stamp)) { run.Seen = null; return; }
        if (!Consults(pane, run) || !pane.IsCurrentStamp(stamp) || !pane.Proof.Holds(session)) { run.Seen = null; return; }
        var answer = run.Watch.Look(session, read.Marked, messages, atRest);
        // A look that was still at the first answer says nothing of the turns after it, which are read from the same file next.
        run.Seen = atRest && !marking ? read.Seen : null;
        if (run.Watch.Session is { } bound && run.Record.Session is null) KeepConsultRecord(saved.Id, run, run.Record with { Session = bound });
        if (read.Marked is not null && run.Question != QuestionPlace.Sent) { run.Question = QuestionPlace.Sent; ShowConsultOf(pane); }
        if (run.Watch.FirstOver && !run.FileDropped) { run.FileDropped = true; DropConsultFile(saved, run.Record); }
        if (answer is null) return;
        run.Offered = answer;
        run.SourceAsks = null;
        RefreshAnswer(saved.Id, run);
        ShowConsultOf(pane);
        WatchSource(saved.Id, run);
    }

    /// <summary>A consulted agent's transcript on this PC. Off the window's thread.</summary>
    /// <param name="session">Its conversation; null to look for the one that began with the question's file.</param>
    /// <param name="marking">Whether the first request's turn is asked for.</param>
    /// <param name="seen">How its file stood at the last look: with nothing written since, there is nothing to read, and no messages come back.</param>
    private static ConsultRead ReadConsult(string tool, SavedPane saved, SavedConsult record, string? session, bool marking, (long, DateTime)? seen)
    {
        var source = session is not null ? TranscriptTail.OfSession(tool, saved.HistoryDirectory, session)
            : record is { Folder: { } folder, Nonce: { } nonce } ? TranscriptTail.FindChildSession(tool, saved.HistoryDirectory, folder, nonce, record.AskedAt).Source : null;
        if (source is null) return default;
        (long, DateTime)? stands = null;
        // A database's newest rows are beside its file, whose time says nothing of them.
        if (tool is "claude" or "codex" or "agy" && new FileInfo(source.Path) is { Exists: true } file) stands = (file.Length, file.LastWriteTimeUtc);
        if (stands is not null && stands == seen) return new(session, null, null, seen);
        return new(session ?? source.SessionOf(tool), marking && record.Nonce is { } mark ? TranscriptTail.ConsultReply(tool, source, mark) : null, TranscriptTail.Messages(tool, source), stands);
    }

    private async Task<ConsultRead> ReadOnHostAsync(AgentDefinition agent, SavedPane saved, ConsultRun run, string? session, bool search, bool marking)
    {
        if (agent.ToolId is "claude" or "codex")
        {
            // By the question's file: the pane may have been linked by its folder and the time meanwhile.
            if (search && run.HostFile is not null) session = null;
            if (HostPath.NormalizePosix(saved.HistoryDirectory) is not { } home || session is null && run.HostFile is null) return default;
            string? path = null;
            var reads = TeamHostOf(saved.Host!).ReadsOf(new("", agent.ToolId, home, session, null, run.HostFile, run.LaunchedAt), found => path = found);
            var marked = marking ? await reads.MarkedAsync(new(run.Record.Nonce!), _lifetime.Token) : null;
            var said = await reads.MessagesAsync(_lifetime.Token);
            return new(session ?? (path is null ? null : CodexSessionIndex.SessionIdOf(path)), marked, said, null);
        }
        if (session is null) return default;
        var messages = await HostMessagesAsync(agent, saved, session);
        return new(session, marking ? ConsultWatch.Marked(messages, run.Record.Nonce!) : null, messages, null);
    }

    // ---- the pane that asked ----

    /// <summary>Keeps up whether an answer that is shown can go into the prompt of the pane that asked, for as long as it is shown, the agent that gave it running or not.</summary>
    private void WatchSource(string id, ConsultRun run)
    {
        if (run.SourceWatched) return;
        run.SourceWatched = true;
        _ = Watch();

        async Task Watch()
        {
            try
            {
                while (!_closing && run.Offered is not null && _consults.GetValueOrDefault(id) == run && PaneById(run.Record.SourcePane) is { } source)
                {
                    await LookAtSourceAsync(id, run);
                    await Task.Delay(source.Descriptor.Host is null ? ConsultLook : ConsultLook * ConsultLooksAtWork, _lifetime.Token);
                }
            }
            catch (OperationCanceledException) { }
            // Left as not known, which keeps Insert off until a click looks again.
            catch (Exception exception) when (exception is not OutOfMemoryException) { run.SourceAsks = null; Diagnostics.Log("consult: the pane that asked is not looked at any more: " + exception.Message); }
            finally { run.SourceWatched = false; }
        }
    }

    /// <summary>
    /// Looks whether the pane that asked is in its conversation still, and whether its agent waits for the user on a question that its transcript alone shows, on either
    /// host. What cannot be read is not known, and nothing is put in the prompt then.
    /// </summary>
    private async Task LookAtSourceAsync(string id, ConsultRun run)
    {
        if (PaneById(run.Record.SourcePane) is not { } pane) return;
        var (saved, stamp) = (pane.Descriptor, pane.CurrentStamp);
        var tool = ToolOfAgent(saved.AgentId);
        var (found, shown) = (false, (bool?)null);
        try
        {
            if (saved.SessionId is { } session && pane.Proof.Names(session) && _preferences.Agents.FirstOrDefault(agent => agent.Id == saved.AgentId) is { } agent)
            {
                if (!pane.Proof.Holds(session)) await ConfirmAsync(pane, saved, session, await PaneMessagesAsync(agent with { HistoryDirectory = saved.HistoryDirectory }, saved, session), stamp);
                if (TranscriptTail.Asks(tool)) (found, shown) = await QuestionOpenAsync(tool, saved, session);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or TeamRefusal) { (found, shown) = (true, null); }
        var same = PaneById(run.Record.SourcePane) == pane && pane.IsCurrentStamp(stamp);
        run.SourceAsks = same ? ConsultInsert.Asks(tool, found, shown, pane.Presence.Reporting, pane.Proof.IsEmpty) : null;
        RefreshAnswer(id, run);
    }

    /// <summary>Whether a conversation has a transcript, and whether that shows a question of its agent's open; null when it cannot be told.</summary>
    private async Task<(bool Found, bool? Shown)> QuestionOpenAsync(string tool, SavedPane saved, string session)
    {
        if (saved.Host is null)
            return await Task.Run(() => TranscriptTail.OfSession(tool, saved.HistoryDirectory, session) is { } source && File.Exists(source.Path) ? (true, ConsultInsert.Shown(tool, source)) : (false, (bool?)null));
        if (HostPath.NormalizePosix(saved.HistoryDirectory) is not { } home) return (true, null);
        var reads = TeamHostOf(saved.Host).ReadsOf(new("", tool, home, session));
        // Of no turn of a lead's: the transcript's end is read.
        var shown = await reads.QuestionAsync(new TurnRecord("", TurnStatus.Working, DateTimeOffset.UtcNow), _lifetime.Token);
        return (shown is not null || tool == "agy" || await reads.StandsAsync(_lifetime.Token) is not null, shown);
    }

    /// <summary>Why an answer cannot go into the prompt of the pane that asked now; null when it can.</summary>
    private static string? InsertOff(SessionPane source, ConsultRun run) =>
        ConsultInsert.Off(source.IsRunning, ConsultInsert.Place(run.Record.SourceSession, source.Descriptor.SessionId, source.Proof.Holds(source.Descriptor.SessionId), source.Proof.IsEmpty),
            source.PresenceState == PaneState.Blocked || source.Presence.Reported == ProgramState.Blocked, run.SourceAsks);

    private void RefreshAnswersOver(SessionPane source)
    {
        foreach (var (id, run) in _consults.Where(entry => entry.Value.Record.SourcePane == source.Descriptor.Id).ToList()) RefreshAnswer(id, run);
    }

    /// <summary>The answer's row over the pane that asked, as things stand now, or none.</summary>
    private void RefreshAnswer(string id, ConsultRun run)
    {
        if (_closing || PaneById(run.Record.SourcePane) is not { } source) return;
        if (run.Offered is null) source.HideAnswer(id);
        else source.ShowAnswer(id, run.Agent, InsertOff(source, run), PaneById(id) is null ? run.Agent + "'s pane has closed." : run.Left ? run.Agent + "'s pane is in another conversation now." : null);
    }

    private async Task AnswerAsync(SessionPane source, string from, SessionPane.AnswerAction action)
    {
        if (_consults.GetValueOrDefault(from) is not { Offered: { } answer } run) { source.HideAnswer(from); return; }
        try
        {
            switch (action)
            {
                case SessionPane.AnswerAction.Copy: CopyAnswer(source, run, answer); return;
                case SessionPane.AnswerAction.View: if (PaneById(from) is { } pane) GoToPane(pane); return;
                case SessionPane.AnswerAction.Insert:
                    // As things are at the click: a question may have come since the last look, and while it is looked for the pane may have gone on.
                    var (terminal, entered, into) = (source.Terminal, source.UserInput.Count, source.CurrentRunKey);
                    await LookAtSourceAsync(from, run);
                    if (run.Offered != answer || PaneById(run.Record.SourcePane) != source || source.Terminal != terminal || !source.IsCurrentRun(into) || source.UserInput.Count != entered || InsertOff(source, run) is not null) { RefreshAnswer(from, run); return; }
                    // What is typed after it is a paragraph of its own.
                    if (!await source.InsertTextAsync(answer.For(run.Agent) + "\n\n", takeKeyboard: true)) return;
                    // It went with the prompt of the run before: it stays on offer.
                    if (!source.IsCurrentRun(into)) { RefreshAnswer(from, run); return; }
                    break;
            }
            // Put in the prompt or dismissed: a later answer brings the row back, and this one does not, after a restart either.
            if (run.Offered == answer) run.Offered = null;
            KeepConsultRecord(from, run, run.Record with { Answered = answer.Mark });
            RefreshAnswer(from, run);
            if (PaneById(from)?.Descriptor.Consult is null) _consults.Remove(from);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) { ShowError(exception.Message); }
    }

    /// <summary>The user puts the question in the prompt, which they see is there; SicTerm never does so by itself, and it is not sent.</summary>
    private async Task InsertQuestionAsync(SessionPane pane, ConsultRun run)
    {
        try
        {
            var into = pane.CurrentRunKey;
            // With the terminal ready it goes in at once, into the one the user looks at.
            var takes = ConsultInsert.TakesQuestion(Consults(pane, run), pane is { IsRunning: true, Terminal.Ready.IsCompletedSuccessfully: true }, pane.PresenceState == PaneState.Blocked || pane.Presence.Reported == ProgramState.Blocked);
            if (!takes || !await pane.InsertTextAsync(run.Pointer!, takeKeyboard: true, onOwnScreen: true))
            {
                NotifyBriefly("Question not inserted", run.Agent + " takes no text in its prompt now.");
                return;
            }
            if (!Consults(pane, run) || !pane.IsCurrentRun(into)) return;
            if (run.Question == QuestionPlace.ByHand) run.Question = QuestionPlace.InPrompt;
            ShowConsultOf(pane);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) { ShowError(exception.Message); }
    }

    private void CopyQuestion(SessionPane on, ConsultRun run)
    {
        try { on.CopyAnswer(run.Pointer!); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { ShowError(exception.Message); return; }
        NotifyBriefly("Question copied", "It goes into " + run.Agent + "'s prompt.");
    }

    private void CopyAnswer(SessionPane on, ConsultRun run, ConsultAnswer answer)
    {
        try { on.CopyAnswer(answer.For(run.Agent)); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { ShowError(exception.Message); return; }
        NotifyBriefly("Answer copied", run.Agent + "'s second opinion is on the clipboard.");
    }

    // ---- the pane ----

    private void KeepConsultRecord(string id, ConsultRun run, SavedConsult record)
    {
        run.Record = record;
        if (PaneById(id) is not { Descriptor.Consult: not null } pane) return;
        pane.KeepConsult(record);
        SaveLayout();
    }

    /// <summary>The badges and the row of a consulted agent's pane, or none for any other.</summary>
    private void ShowConsultOf(SessionPane pane)
    {
        if (pane.Descriptor.Consult is not { } record || ConsultProfiles.Of(ToolOfAgent(pane.Descriptor.AgentId)) is not { } profile) { pane.ShowConsult(null); return; }
        var run = _consults.GetValueOrDefault(pane.Descriptor.Id);
        var open = PaneById(record.SourcePane) is not null;
        var chosen = _preferences.Agents.FirstOrDefault(agent => agent.Id == pane.Descriptor.AgentId) is { } its ? ConsultProfiles.Describe(its, record) : null;
        pane.ShowConsult(new(profile.Badge, profile.Tip + (chosen is { } all ? "\n" + all.Full : ""), run?.Question switch
            {
                QuestionPlace.InPrompt => "The question is in the prompt, not sent yet",
                QuestionPlace.ByHand => "The question is not in the prompt yet",
                _ => record.Source is { } source ? "Consulting on " + source + (chosen is { } brief ? " · " + brief.Short : "") : null
            },
            open ? "Go to " + record.SourceAgent + "'s pane" : null, Copy: run?.Question == QuestionPlace.ByHand ? "Copy question" : !open && run?.Watch.Latest is not null ? "Copy answer" : null,
            Insert: run?.Question == QuestionPlace.ByHand));
    }

    /// <summary>The pane is an ordinary session from here on: its agent runs on as it was started, and has its own options from Settings at its next start.</summary>
    private void KeepAsNormal(SessionPane pane)
    {
        if (pane.Descriptor.Consult is not { } record) return;
        pane.UpdateIdentity(pane.Descriptor with { Consult = null });
        EndConsult(pane, record, another: false);
        SaveLayout();
        NotifyBriefly("Kept as a normal session", AgentName(pane.Descriptor.AgentId) + "'s own options apply from its next start.");
    }

    /// <summary>What a pane that is no consultation any more still has of one goes: its badges and its row, the question's file, and the watch for an answer. One that is shown stays.</summary>
    /// <param name="another">The pane begins another conversation, so the answer is not found there any more.</param>
    private void EndConsult(SessionPane pane, SavedConsult record, bool another)
    {
        // An agent still on its first answer may not have read the question yet: the file goes by its age then.
        if (!pane.IsRunning) DropConsultFile(pane.Descriptor, record);
        if (_consults.GetValueOrDefault(pane.Descriptor.Id) is { } run)
        {
            run.Left |= another;
            if (run.Offered is null) _consults.Remove(pane.Descriptor.Id);
            else RefreshAnswer(pane.Descriptor.Id, run);
        }
        ShowConsultOf(pane);
    }

    private void ConsultPaneGone(SessionPane pane)
    {
        // With SicTerm closing, every pane goes and comes back: a question under way is read again then.
        if (_closing) return;
        var id = pane.Descriptor.Id;
        if (pane.Descriptor.Consult is { } record) DropConsultFile(pane.Descriptor, record);
        if (_consults.GetValueOrDefault(id) is { } own && own.Offered is null) _consults.Remove(id);
        // Once the pane is out of its tab, which it still is in while it is disposed.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closing) return;
            if (_consults.GetValueOrDefault(id) is { } kept) RefreshAnswer(id, kept);
            foreach (var other in _consults.Where(entry => entry.Value.Record.SourcePane == id).Select(entry => entry.Key).ToList())
                if (PaneById(other) is null) _consults.Remove(other);
            foreach (var other in AllPanes.Where(other => other.Descriptor.Consult?.SourcePane == id).ToList()) ShowConsultOf(other);
        });
    }

    /// <summary>Removes the question's file, which the agent has read or never will. Of no matter when it cannot be: it goes by its age.</summary>
    private void DropConsultFile(SavedPane saved, SavedConsult record)
    {
        if (saved.Host is { } host) { _ = TeamHostOf(host).DropBriefsAsync(saved.Id); return; }
        if (record is not { Folder: { } folder, Nonce: { } nonce }) return;
        var (tool, data) = (ToolOfAgent(saved.AgentId), _options.DataDirectory);
        _ = Task.Run(() => ConsultFiles.Drop(tool, data, Path.GetTempPath(), folder, nonce));
    }
}
