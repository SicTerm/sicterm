using Sic.App.Controls;
using Sic.Core.Agents;
using Sic.Core.Appearance;
using Sic.Core.Limits;
using Sic.Core.Sessions;
using Sic.Core.Sessions.Runtime;
using Sic.Core.Shell;
using Sic.Core.State;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;

namespace Sic.App;

internal enum PaneStatus { Idle, Starting, Running, Exited, Failed }

/// <summary>An Enter of the user's in a pane, all of the moment it was pressed (<see cref="SessionPane.UserEntered"/>).</summary>
/// <param name="Submitted">What the line it ended held, as their keys tell.</param>
/// <param name="Outcome">What the key was to a sub-agent's turns (<see cref="SessionPane.KeyOutcome"/>).</param>
/// <param name="Waits">The program had said that it waits for an answer.</param>
/// <param name="At">When, taken before the agent was given the key.</param>
/// <param name="From">For Antigravity, where its transcript ended then.</param>
internal sealed record UserEnter(DraftSubmit Submitted, UserKey Key, InputOutcome? Outcome, bool Waits, DateTimeOffset At, AgyPromptPosition? From, RunKey Run);

/// <summary>A start refused because the pane already holds a terminal, running or still starting. The message is the short form; the rest is for <see cref="StartConflict"/>.</summary>
/// <summary>What the catalog holds of a placeholder pane's conversation (SessionPane.Record).</summary>
internal enum PlaceholderRecord
{
    /// <summary>The conversation is in the catalog and its agent holds it: Resume opens it.</summary>
    Active,
    /// <summary>Its agent no longer holds it: its text is shown, Resume is off, Start new session here is offered.</summary>
    MarkedRemoved,
    /// <summary>Removed in its agent and deleted from SicTerm: nothing to read, Resume off, Start new session here offered.</summary>
    DeletedFromSicTerm,
    /// <summary>The catalog has no record of it (not imported yet, or never): the pane resumes by its id as it always has.</summary>
    Unavailable
}

/// <summary>
/// A start called off right before its process was made, for the reason given (TerminalView.StartAsync's refusal): a resume whose
/// conversation was marked removed in its agent, or deleted from SicTerm, while the start waited. Nothing was started.
/// </summary>
internal sealed class StartRefusedException(string message) : InvalidOperationException(message);

internal sealed class PaneStartedException(StartRequest holder, bool running, int? processId, DateTimeOffset? processStartedAt)
    : InvalidOperationException(running ? "This pane is already running." : "This pane is still starting.")
{
    internal StartRequest Holder { get; } = holder;
    internal bool Running { get; } = running;
    internal int? ProcessId { get; } = processId;
    internal DateTimeOffset? ProcessStartedAt { get; } = processStartedAt;
}

/// <summary>
/// One terminal slot inside a tab: a compact header (agent, the pane's name, its folder, status, and the find, split and
/// close buttons), an optional find bar, and either a live terminal or a saved-conversation placeholder. The name is the
/// pane's own (<see cref="TabLabels.PaneTitle"/>) and is renamed in place, like a tab's.
/// </summary>
internal sealed partial class SessionPane : Grid, IAsyncDisposable
{
    private readonly string _browserDirectory;
    private readonly AppPreferences _preferences;
    private readonly Theme _theme;
    /// <summary>The tab's paint, whose header brushes this pane's header uses; its dot brushes are vivid against the header's surface. Swapped when the pane moves to another tab (<see cref="Rechrome"/>).</summary>
    private TabPaint _chrome;
    private readonly Func<SessionPane, Task> _resume;
    private readonly Func<SessionPane, Task> _link;
    private readonly Func<SessionPane, string, Task> _rename;
    /// <summary>The emoji of the pinned folder a working folder is in, or null (MainWindow.FolderMarkFor).</summary>
    private readonly Func<string, string?> _folderMark;
    /// <summary>Asks whether to send text of several lines to this shell, given by name, as it will be sent (MainWindow.ConfirmPasteAsync).</summary>
    private readonly Func<string, string, Task<bool>> _confirmPaste;
    /// <summary>Whether the pane has a saved conversation to pin to the top of Sessions (MainWindow.PinnableKey).</summary>
    private readonly Func<SessionPane, bool> _canPin;
    // The terminal or the placeholder, and over it the accent border that marks the pane with the keyboard in a split tab
    // (SetActive). The border is drawn on top, in the terminal page's margin around the cells, so its width (Settings → Active
    // pane border) resizes nothing, and an inactive pane shows no frame of the pane's own color round a terminal of another.
    private readonly Grid _frame = new();
    /// <summary>The terminal or the placeholder, less the header and the find bar: what a notice may cover.</summary>
    internal FrameworkElement TerminalArea => _frame;
    /// <summary>What the pane's own rows take over the terminal, for verification.</summary>
    internal ScrollViewer NoticeRows => _noticeScroll;
    /// <summary>The row over the terminal for results the lead does not take up (<see cref="ShowTeam"/>), its words and its button; null until one shows.</summary>
    private (Border Row, TextBlock Text, Button Button)? _held;
    // The pane's own rows (results held, a consulted agent, an answer, its host), over the top of the terminal: they take no room from
    // it, so one that comes or goes resizes nothing. Rows that would cover more of it than NoticeLayout allows scroll.
    private readonly StackPanel _notices = new();
    private readonly ScrollViewer _noticeScroll;
    private readonly ContentControl _hostNotice = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false, Visibility = Visibility.Collapsed };
    private readonly PaneViewHost _views = new();
    /// <summary>What shows the pane's session: its terminal, an app view over it, or the placeholder.</summary>
    internal PaneViewHost Views => _views;
    private readonly Border _ringLine = new() { BorderThickness = new Thickness(1), IsHitTestVisible = false };
    // The zoom's cover (PaneCanvas.Flip): the whole pane, its header too, in the terminal's own solid color while a transform
    // draws it from one place to another, so no letter is seen stretched, and the terminal refits beneath it. Its line is the
    // active pane's border again, in the same brush.
    private readonly Grid _cover = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly Border _coverLine = new() { BorderThickness = new Thickness(1), IsHitTestVisible = false };
    private readonly Sic.Core.Appearance.PaneCover _covered = new();
    private Microsoft.UI.Xaml.Media.Animation.Storyboard? _coverFade;
    private readonly Border _tileHost = new() { VerticalAlignment = VerticalAlignment.Center };

    /// <summary>The agent tile in the pane's header, for the smoke.</summary>
    private readonly IconWell _tileWell;
    private IconWell? _pageWell;
    /// <summary>The agent's icon where the pane has it: in the header, and on the page of a pane that is not running.</summary>
    internal IEnumerable<IconWell> IconWells => _pageWell is { IsLoaded: true } page ? [_tileWell, page] : [_tileWell];
    internal Border? HeaderTile => _tileHost.Child as Border;
    private readonly TextBlock _name;
    /// <summary>The folder emoji before the name (docs/decisions/folder-emoji.md); collapsed while the folder has none.</summary>
    private readonly TextBlock _mark;
    /// <summary>The distribution the pane runs in, beside its agent's tile; null on Windows, which has none.</summary>
    private readonly Border? _hostBadge;
    private readonly TextBlock _path;
    /// <summary>The header's parts between the name and the buttons: the badges, the context, the status and Link.</summary>
    private readonly StackPanel _info;
    /// <summary>The buttons a narrow header leaves to its menu (<see cref="HeaderFit"/>), and the menu button that takes their place.</summary>
    private readonly StackPanel _tools;
    private readonly Button _menuButton;
    // Off-tree twin of the header path, used only to measure candidate strings in the same font.
    private readonly TextBlock _pathMeasure = new TextBlock { FontFamily = Theme.Mono }.Sized(11);
    // The name and the folder share the header's stretching column: the name takes what it needs, up to a limit, and the
    // folder the rest. The TextBlocks' own widths follow their text; the column's is the room available.
    private readonly Grid _titleArea = new() { VerticalAlignment = VerticalAlignment.Stretch };
    private readonly ColumnDefinition _pathColumn = new() { Width = new GridLength(1, GridUnitType.Star) };
    private readonly TextBlock _state;
    /// <summary>The header's status mark, in the tab's inks; no room is kept for it while there is none, since the state's word follows it.</summary>
    private readonly StatusMarkView _status;
    // One tooltip whose words change: a new one set in its place would close the one being read, and a turn's time changes by the second.
    private readonly ToolTip _statusTip = new();
    private readonly Button _pinButton;
    private bool _pinShown;
    private readonly StackPanel _context;
    private readonly Grid _contextMeter;
    private readonly Border _contextTrack, _contextFill;
    private readonly TextBlock _contextModel, _contextText, _contextVerified;
    /// <summary>Whether the context has a model and a share to show; the header's width decides whether it does (FitHeader).</summary>
    private bool _contextWanted, _contextModelWanted, _contextMeterWanted, _contextVerifiedWanted;
    /// <summary>How often the session was compacted, beside its context; there once it was (<see cref="ShowCompactions"/>).</summary>
    private readonly Border _compactionsBadge;
    private readonly FontIcon _compactionsIcon;
    private readonly TextBlock _compactionsText;
    private readonly Button _linkButton;
    private readonly Button _splitButton;
    private readonly MenuFlyoutItem _splitRight, _splitDown;
    private readonly Button _folderButton;
    private readonly StackPanel _actions;
    // Agent teams (MainWindow.Teams.cs): a lead's Direct switch; a sub-agent's Waiting on badge, role, permission mode and model,
    // and its Take over or Hand back. Collapsed on every other pane.
    private readonly ToggleButton _direct;
    /// <summary>The Direct pill's word, which a narrow header drops, leaving the glyph (FitHeader).</summary>
    private readonly TextBlock _directLabel;
    private readonly FontIcon _directIcon, _directWarning;
    private readonly Border _teamWaiting, _teamState, _teamRole, _teamMode, _teamModel;
    /// <summary>Whether the model badge has something to say (RenderTeamModel); FitHeader decides whether there is room for it.</summary>
    private bool _teamModelWanted;
    private readonly Button _teamControl;
    private readonly FontIcon _teamControlIcon;
    private readonly TextBlock _teamControlText;
    /// <summary>The 2 px edge at the header's left that says the pane's part in an agent team (TeamSpine); never round the pane, where the focus ring is.</summary>
    private readonly Border _teamSpine;
    /// <summary>A lead's Lead · N chip, with a pip per sub-agent; a click opens its roster (<see cref="LeadRosterRequested"/>).</summary>
    private readonly Button _leadChip;
    private readonly TextBlock _leadChipText, _leadChipMore;
    private readonly StackPanel _leadPips;
    private readonly Grid _header;
    private readonly FindBar _find;
    private readonly Microsoft.UI.Xaml.Media.SolidColorBrush _ring = new(Microsoft.UI.Colors.Transparent);
    // The saved conversation the placeholder last showed, so a failed start can show it again.
    private Conversation? _previewed;

    internal SavedPane Descriptor { get; private set; }
    internal TerminalView? Terminal
    {
        get => _terminal;
        private set
        {
            _terminal = value;
            // The header's line and the border lie against the terminal, which may be of the other background than the last one was.
            _header.BorderBrush = Seam;
            if (_ring.Color.A > 0) _ring.Color = Highlight;
        }
    }
    private TerminalView? _terminal;
    private Microsoft.UI.Xaml.Media.SolidColorBrush Seam => Terminal?.Light == true ? _chrome.LightSeam : _chrome.Seam;
    /// <summary>The border's color and find's, for the background the terminal has.</summary>
    private Windows.UI.Color Highlight
    {
        get
        {
            var color = RingColor ?? _theme.Accent.Color;
            return Terminal?.Light == true ? Theme.Parse(Sic.Core.Appearance.PaneBorder.OnLight(Theme.HexOf(color), _theme.Needs)) : color;
        }
    }
    internal PaneStatus Status { get; private set; } = PaneStatus.Idle;
    /// <summary>How the run the pane shows ended; null while it has not, and from the moment another takes its place.</summary>
    internal int? ExitCode => Controller.Exits.Code;
    internal bool IsRunning => Terminal?.IsRunning == true;
    /// <summary>What asked for the terminal the pane holds or is starting, so a request that finds it taken can say which came first.</summary>
    internal StartRequest? CurrentStart { get; private set; }
    private bool _starting;
    private readonly SingleFlight<bool> _exit = new();
    private readonly SingleFlight<bool> _resuming = new();
    /// <summary>True from the moment a resume is asked for until it has started the terminal or failed, checks of the saved history included.</summary>
    internal bool Resuming => _resuming.Running;
    internal FindBar Find => _find;
    /// <summary>The header's fill: the owning tab's selected fill, so a colored active tab washes its pane headers too.</summary>
    internal Microsoft.UI.Xaml.Media.Brush HeaderFill => _header.Background;
    /// <summary>The header itself, for verification.</summary>
    internal Grid Header => _header;
    /// <summary>The header's split button, which the welcome tour points at; the menu button while a narrow header has the split there.</summary>
    internal Button SplitButton => _tools.Visibility == Visibility.Visible ? _splitButton : _menuButton;
    /// <summary>False once the tab holds as many panes as it can; the split button and menu items are disabled.</summary>
    internal bool CanSplit
    {
        get => _splitButton.IsEnabled;
        // The glyph carries its own ink, which the button's disabled state does not dim.
        set { _splitButton.IsEnabled = value; _splitButton.Opacity = value ? 1 : 0.4; }
    }
    /// <summary>Whether the pane, at its laid-out size, has the room to be split this way: two minimum panes and the divider. Unknown sizes do not refuse.</summary>
    internal bool FitsSplit(PaneSplit direction) => PaneLayout.CanSplit(direction, ActualWidth, ActualHeight, PaneSplitter.GrabSize);
    /// <summary>Whether the pane's tab keeps its panes even, as the window last said: what the Keep panes even items show ticked.</summary>
    internal bool KeepEven { get; set; }
    /// <summary>The sides the pane's terminal takes Alt+Arrow toward (<see cref="TerminalView.Neighbors"/>), kept for a terminal started later too.</summary>
    internal PaneNeighbors Neighbors
    {
        get => _neighbors;
        set { _neighbors = value; if (Terminal is { } terminal) terminal.Neighbors = value; }
    }
    private PaneNeighbors _neighbors;
    /// <summary>
    /// Whether the header runs along the pane's bottom, under the terminal, as every bar does with the bars at the bottom
    /// (Settings → Tabs), so the selected tab under a bottom pane meets its header as it does at the top. The find bar stays
    /// beside the header, between it and the terminal.
    /// </summary>
    internal bool HeaderAtBottom
    {
        get => _headerAtBottom;
        set { if (_headerAtBottom != value) { _headerAtBottom = value; PlaceHeader(); } }
    }
    private bool _headerAtBottom;
    /// <summary>When the pane last became its tab's focused pane, as a running count (0 for never): Alt+Arrow prefers the pane focused last, and a tab shown again gives it the focus back.</summary>
    internal long LastActive { get; set; }
    /// <summary>Whether the agent is working, idle, or waiting for the user: fed by the terminal, re-read by the window twice a second.</summary>
    internal PresenceTracker Presence { get; private set; }
    /// <summary>The state <see cref="RefreshPresence"/> last read.</summary>
    internal PaneState PresenceState { get; private set; }
    /// <summary>For an Antigravity lead, whether it is shown at rest though it reports work (MainWindow.AgyPresence.cs); null for every other pane.</summary>
    internal AgyPresenceWatch? AgyPresence { get; set; }

    /// <summary>
    /// The pane's state as every surface shows it: its process, its agent and its team together (<see cref="SessionState"/>).
    /// <see cref="PresenceState"/> is the agent's own part, for what follows its turns (wakes, the chime, a turn's end).
    /// </summary>
    internal SessionState Session => SessionState.Of(ProcessState, AgyPresence?.Shown(PresenceState) ?? PresenceState, Presence.BlockedKind, _teamBadges switch { { QuotaStopped: true } => TeamHold.LimitReached, { Spine: SpineState.Blocked } => TeamHold.Waiting, { Held: not null } => TeamHold.Results, _ => TeamHold.None });
    private SessionProcess ProcessState => Status switch
    {
        PaneStatus.Starting => SessionProcess.Starting, PaneStatus.Running => SessionProcess.Running, PaneStatus.Exited => SessionProcess.Exited, PaneStatus.Failed => SessionProcess.Failed,
        _ => SessionProcess.NotRunning
    };
    /// <summary>The header's status word, for verification.</summary>
    internal string StatusText => _state.Text;
    /// <summary>The name the header shows, for verification.</summary>
    internal string NameText => _name.Text;
    /// <summary>The folder emoji as the header shows it; empty while the folder has none.</summary>
    internal string FolderMarkText => _mark.Text;

    /// <summary>Re-reads the emoji of the pinned folder this pane works in, before its name: on creation, a link, a pin or a mark change.</summary>
    internal void RefreshFolderMark()
    {
        var mark = _folderMark(Descriptor.FolderKey) ?? "";
        if (_mark.Text != mark) _mark.Text = mark;
        _mark.Visibility = mark.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ToolTipService.SetToolTip(_mark, mark.Length == 0 ? null : "The emoji of this pane's pinned folder");
    }
    /// <summary>The in-place rename box while a rename is open.</summary>
    internal TextBox? Editor { get; private set; }
    /// <summary>The text this pane last put on the clipboard, for verification.</summary>
    internal string? LastCopied { get; private set; }
    /// <summary>
    /// The program put this text on the clipboard, this long after the user's last key, click or drag in the pane (null when
    /// there was none); the window decides what to say (<see cref="ClipboardText.NoticeForProgramCopy"/>), since anything a pane prints can copy.
    /// </summary>
    /// <summary>A program's copy: its text, how long after the last key or click in the pane, and whether it was held rather than copied.</summary>
    internal event Action<SessionPane, string, TimeSpan?, bool>? ProgramCopied;

    /// <summary>A held program copy, put on the clipboard when its notice's Copy is clicked; throws as a copy does.</summary>
    internal void CopyHeldProgramText(string text) => CopyToClipboard(text);
    /// <summary>The program asked to put this many characters on the clipboard, too many for SIC to take; nothing was copied.</summary>
    internal event Action<SessionPane, int>? ProgramCopyRefused;
    /// <summary>Text the user pasted, dropped or, when true, copied was too large (<see cref="ClipboardText.TooLarge"/>); nothing was pasted or copied.</summary>
    internal event Action<SessionPane, bool>? TextTooLarge;
    /// <summary>The keyboard or a press came to the pane. False when a start moved the keyboard here, which is no move of the user's (<see cref="FocusedByStart"/>).</summary>
    internal event Action<SessionPane, bool>? Selected;
    /// <summary>The pane's process or its team changed what it shows; its agent's part comes by <see cref="PresenceChanged"/>.</summary>
    internal event Action? StatusChanged;
    internal event Action<SessionPane>? PresenceChanged;
    /// <summary>A split of this pane, into columns (the new pane to the right) or rows (below).</summary>
    internal event Action<SessionPane, PaneSplit>? SplitRequested;
    /// <summary>Keep panes even ticked or unticked on the pane's menus, for its tab (docs/decisions/keep-panes-even.md).</summary>
    internal event Action<SessionPane, bool>? KeepEvenRequested;
    /// <summary>A new session of this pane's agent in this pane's folder, in a tab of its own.</summary>
    internal event Action<SessionPane>? DuplicateRequested;
    /// <summary>This pane out of its split tab into a tab of its own.</summary>
    internal event Action<SessionPane>? MoveOutRequested;
    /// <summary>The window adds items that depend on the pane's current workspace and team.</summary>
    internal event Action<SessionPane, MenuFlyout>? ExtendingMenu;
    /// <summary>The window adds what copies the agent's reply (MainWindow.CleanCopy.cs), a group of its own on either menu; nothing for a shell.</summary>
    internal event Action<SessionPane, MenuFlyout>? AddingCopyItems;
    /// <summary>The newest finished reply of the saved conversation, asked for on the placeholder page: nothing is resumed for it (MainWindow.CleanCopy.cs).</summary>
    internal event Action<SessionPane>? CopyReplyRequested;
    /// <summary>This pane's conversation pinned to the top of Sessions, or unpinned while it is there (<see cref="IsPinned"/>); the pane stays.</summary>
    internal event Action<SessionPane>? PinRequested;
    /// <summary>This pane's conversation pinned to the top of Sessions and this pane alone closed.</summary>
    internal event Action<SessionPane>? PinAndCloseRequested;
    /// <summary>The key the pane's conversation is pinned and named under, or null for a shell or a pane not linked to one.</summary>
    internal string? ConversationKey => Descriptor.AgentId != "shell" && Descriptor.SessionId is { } id ? TabLabels.Key(Descriptor.AgentId, id) : null;
    /// <summary>Whether the pane's conversation is at the top of Sessions.</summary>
    internal bool IsPinned => ConversationKey is { } key && _preferences.PinnedConversations.Contains(key);
    /// <summary>Whether the pane has a conversation to pin, as the window judges it (MainWindow.PinnableKey); the pin items are greyed otherwise.</summary>
    internal bool CanPin => _canPin(this);
    internal InputOwnership UserInput => Controller.UserInput;
    internal UserSubmissions? Submissions { get; private set; }
    internal Func<TranscriptSource?>? AgySubmissionSource { get; set; }
    /// <summary>Whether the pane has received typing that makes a new conversation pinnable.</summary>
    internal bool TypedInto { get; private set; }
    /// <summary>
    /// The header's pin button (MainWindow.RefreshPinMarks): a filled pin while the pane's conversation is at the top of Sessions,
    /// or its tab is pinned whole; a hollow one otherwise, dimmed while the pane has nothing to pin yet (<paramref name="pinnable"/>,
    /// as the window judges it at each draw, so a pane that gains its identity or its first keystroke shows it without waiting).
    /// A click always asks (<see cref="PinRequested"/>): the window pins, unpins, or says why it cannot. The button is always
    /// there, so the header's buttons keep their places.
    /// </summary>
    internal void ShowPinned(bool pinned, bool pinnable)
    {
        _pinShown = pinned;
        RenderPin(pinnable);
    }

    /// <summary>The pin as the header draws it: filled or hollow, and in which header ink; the glyph is made again only when one of them changes.</summary>
    private (bool Filled, Microsoft.UI.Xaml.Media.Brush Ink)? _pinDrawn;

    private void RenderPin() => RenderPin(_pinShown || CanPin);

    private void RenderPin(bool pinnable)
    {
        pinnable |= _pinShown;
        // Drawn on every status change of the tab: the glyph (a path parsed from its data, or an icon) is kept between draws.
        if (_pinDrawn != (_pinShown, _chrome.HeaderInk))
        {
            _pinButton.Content = _pinShown ? PinMark.Create(_chrome.HeaderInk, 11) : Theme.Icon(Theme.PinGlyph, 11, _chrome.HeaderInk);
            _pinDrawn = (_pinShown, _chrome.HeaderInk);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_pinButton, _pinShown ? "Unpin pane" : "Pin pane");
        }
        var opacity = pinnable ? 1 : 0.45;
        if (_pinButton.Opacity != opacity) _pinButton.Opacity = opacity;
        var words = _pinShown ? "Unpin" : pinnable ? "Pin to the top of Sessions" : "Nothing to pin yet";
        if (ToolTipService.GetToolTip(_pinButton) is not string current || current != words) ToolTipService.SetToolTip(_pinButton, words);
    }
    /// <summary>Whether the header shows the pinned mark, for verification.</summary>
    internal bool PinShown => _pinShown;
    /// <summary>The header's pin button, for verification.</summary>
    internal Button PinButton => _pinButton;
    /// <summary>A press on the header has moved far enough to be a drag of the pane: the window takes the pointer and shows where it would land.</summary>
    internal event Action<SessionPane, PointerRoutedEventArgs>? MoveRequested;
    /// <summary>How far a press on the header moves before it is a drag of the pane rather than a click.</summary>
    internal const double MoveThreshold = 4;
    private Windows.Foundation.Point? _pressedAt;
    private uint _pressedPointer;
    /// <summary>False in a tab of one pane, which already is a tab of its own; the Move pane to new tab item is greyed.</summary>
    internal bool CanMoveOut { get; set; }

    /// <summary>Whether the pane is its tab's zoomed one (MainWindow.Zoom.cs), shown as a card over the other panes unless it is alone in its tab; the pane's menu offers Zoom out then.</summary>
    internal bool IsZoomed { get; set; }

    /// <summary>
    /// Whether the pane is shown as the zoom's card, over its tab's other panes. A card is painted on the terminal's solid
    /// color: under a frosted or clear chrome a pane has no base of its own (Theme.PaneBase), and a card without one would
    /// show the dimmed panes beneath it through its header.
    /// </summary>
    internal bool OnCard
    {
        get => ReferenceEquals(Background, _theme.Terminal);
        set { Background = value ? _theme.Terminal : _theme.PaneBase; if (Terminal is { } terminal) terminal.Card = value; }
    }

    /// <summary>The pane's menu asked to zoom the pane, or to put it back while it is zoomed.</summary>
    internal event Action<SessionPane>? ZoomRequested;
    /// <summary>The placeholder's Turn on, for an agent switched off in Settings: the agent's ID.</summary>
    internal event Action<string>? TurnOnAgentRequested;
    /// <summary>The placeholder's download button, on a pane that did not start for want of the WebView2 Runtime.</summary>
    internal event Action? RuntimeDownloadRequested;

    /// <summary>The placeholder's Start new session here (<see cref="FreshStart.Offered"/>).</summary>
    internal event Action<SessionPane>? StartNewHereRequested;
    /// <summary>
    /// Why the last resume found no saved history for the pane's conversation, shown on the placeholder beside Start new
    /// session here; null when it has not failed so. A new identity (a link, a new session) clears it.
    /// </summary>
    internal string? HistoryMissing { get; set; }

    /// <summary>
    /// What the catalog held of the placeholder's conversation when its page was last drawn (<see cref="PlaceholderRecord"/>). Resume is
    /// off for one marked removed in its agent or deleted from SicTerm, and Start new session here is offered; a conversation that
    /// comes back (found back, or imported again after it was deleted) is drawn again as active, its warning gone.
    /// </summary>
    internal PlaceholderRecord Record { get; private set; }

    /// <summary>Whether the placeholder's conversation is one that is not resumed: marked removed in its agent, or deleted from SicTerm.</summary>
    internal bool ShowsRemovedConversation => Record is PlaceholderRecord.MarkedRemoved or PlaceholderRecord.DeletedFromSicTerm;

    /// <summary>
    /// Records that Remove from SicTerm deleted the pane's conversation, in its descriptor (<see cref="SavedPane.RemovedFromSicTerm"/>),
    /// which the layout keeps across a restart and a pinned tab's group with it: the next page drawn says so, Resume off, until the
    /// conversation comes back. A pane showing a terminal, running or exited, is recorded too, and its terminal, process and status
    /// are left exactly as they are. The caller saves the layout.
    /// </summary>
    internal void NoteDeletedFromSicTerm() => Descriptor = RemovedConversations.Deleted(Descriptor);

    /// <summary>Records that the pane's conversation is back in the catalog (imported again): no longer deleted. The caller saves the layout.</summary>
    internal void ForgetDeletedFromSicTerm() { if (Descriptor.RemovedFromSicTerm) Descriptor = Descriptor with { RemovedFromSicTerm = false }; }

    /// <summary>
    /// The state a page drawn now would show for <paramref name="conversation"/>, the catalog's record of the pane's conversation or
    /// null. Deletion from SicTerm comes before <see cref="SavedPane.Unsaved"/>: a pane recorded as deleted is never taken for a new session.
    /// </summary>
    internal PlaceholderRecord RecordFor(Conversation? conversation) => conversation switch
    {
        null when Descriptor.RemovedFromSicTerm => PlaceholderRecord.DeletedFromSicTerm,
        _ when Descriptor.Unsaved => PlaceholderRecord.Active,
        { RemovedInAgent: true } => PlaceholderRecord.MarkedRemoved,
        not null => PlaceholderRecord.Active,
        _ => PlaceholderRecord.Unavailable
    };

    /// <summary>
    /// Whether the last resume could not read the pane's saved conversation this time (<see cref="ResumeVerdict.Unavailable"/>): the
    /// placeholder offers Start new session here beside the error. A read that succeeds, or a new identity, clears it.
    /// </summary>
    internal bool HistoryUnreadable { get; set; }

    /// <summary>
    /// Why the last start of a sub-agent's pane was refused: the limits it was started with could not be given again (<see cref="TeamResume"/>);
    /// or of a YOLO session's, sub-agent or not: YOLO mode is off in Settings.
    /// The placeholder says so beside Start new session here. A start that succeeds, or a new identity, clears it.
    /// </summary>
    internal string? LimitsRefused { get; set; }

    /// <summary>Replaces what is saved of the pane's sub-agent. The caller saves the layout.</summary>
    internal void KeepTeam(SavedTeam team) => Descriptor = Descriptor with { Team = team };

    /// <summary>Replaces the record of the second opinion the pane was asked for. The caller saves the layout.</summary>
    internal void KeepConsult(Sic.Core.Consult.SavedConsult consult) => Descriptor = Descriptor with { Consult = consult };

    /// <summary>Replaces the notes saved with the pane: its lead's tasks, and the rules its agent was last given. The caller saves the layout.</summary>
    internal void KeepNotes(LeadTaskList? tasks, SavedRules? rules) => Descriptor = Descriptor with { Tasks = tasks, Rules = rules };

    /// <summary>A reading of the context window is shown (<see cref="ShowContext"/>).</summary>
    internal Action<ContextReading?>? ContextRead { get; set; }

    /// <summary>
    /// Puts the placeholder back in place of a terminal whose process has ended, as a failed start does: for a resume of an exited
    /// pane that could not read its conversation, so the placeholder's Start new session here is in reach, which the exited
    /// terminal would otherwise cover. A running or starting pane is left as it is.
    /// </summary>
    internal void ReturnToPlaceholder()
    {
        if (Terminal is not { } view || view.IsRunning || _starting) return;
        Terminal = null; CurrentStart = null;
        RefreshLinkButton();
        ShowPreview(_previewed, PreviewWarning);
        // Torn down in the background: the process has ended, and nothing waits on its terminal.
        _ = DisposeExitedAsync(view);
    }

    private static async Task DisposeExitedAsync(TerminalView view)
    {
        try { await view.DisposeAsync(); }
        catch (Exception disposal) when (disposal is not OutOfMemoryException) { /* The placeholder is back; a teardown failure changes nothing. */ }
    }

    /// <summary>Whether this pane's agent is switched off in Settings → Agents; PowerShell never is.</summary>
    /// <summary>The tool the pane's agent starts (<see cref="AgentDefinition.ToolId"/>), "shell" for a terminal: what the pane's behavior goes by. The agent's id is what is kept.</summary>
    private string AgentTool => _preferences.Agents.FirstOrDefault(agent => agent.Id == Descriptor.AgentId)?.ToolId ?? Descriptor.AgentId;

    /// <summary>The agent as the user sees it (<see cref="Theme.AgentName(string, IEnumerable{AgentDefinition})"/>).</summary>
    private string AgentName => Theme.PaneAgentName(Descriptor, _preferences.Agents);

    private bool AgentOff => Descriptor.AgentId != "shell" && !_preferences.Agents.Any(agent => agent.Id == Descriptor.AgentId && agent.IsOn);

    /// <summary>
    /// Whether the placeholder offers Link saved conversation…: an agent pane with no session ID that is not a new session
    /// nothing has been saved in yet (that one starts again on Start session), or a conversation whose folder nothing knows,
    /// which the Link dialog's folder box alone can set, since SicTerm never guesses one. Every agent placeholder had the
    /// button until October 16, 2026, and on a new session closed before its first message it was the one button that led nowhere.
    /// A sub-agent that was refused because its conversation is not known has it too: the user's pick makes it known.
    /// </summary>
    private bool LinkOffered => Descriptor.AgentId != "shell" && (Descriptor.SessionId is null && !Descriptor.Unsaved || Descriptor.WorkingDirectory.Length == 0
        || LimitsRefused is not null && ChildLink.MustSearch(Descriptor));

    /// <summary>
    /// The header's Link, for a pane with no session ID whose placeholder is not showing or would not offer Link: a Codex session
    /// that could not be bound (two candidates, or the terminal has exited) has no other route to its identity. A new session
    /// nothing has been saved in yet shows it only once its terminal is in the pane.
    /// </summary>
    private void RefreshLinkButton()
    {
        _linkWanted = Descriptor.AgentId != "shell" && Descriptor.SessionId is null && (Terminal is not null || !Descriptor.Unsaved);
        FitHeader();
    }
    private bool _linkWanted;

    /// <summary>Turns <paramref name="button"/> back on (<paramref name="enabled"/>) once <paramref name="run"/>, a start of the pane, has ended.</summary>
    private static async Task EnabledAfterAsync(Button button, Task run, bool enabled)
    {
        try { await run; }
        catch (Exception failure) when (failure is not OutOfMemoryException) { /* Its failure is reported by the start itself. */ }
        button.IsEnabled = enabled;
    }

    /// <summary>Draws the placeholder again, as when an agent's switch changed; a running pane is left as it is.</summary>
    internal void RefreshPreview() { if (Terminal is null) ShowPreview(_previewed, PreviewWarning); }

    /// <summary>The WebView2 Runtime is there now: a pane that did not start for want of it is a plain placeholder again, its button ready.</summary>
    internal void ForgetRuntimeWarning()
    {
        if (Terminal is not null || !WebViewRuntime.Mentions(PreviewWarning)) return;
        SetStatus(PaneStatus.Idle, "Not started");
        ShowPreview(_previewed);
    }
    internal event Action<SessionPane>? CloseRequested;
    internal event Action<string>? Shortcut;

    internal SessionPane(SavedPane descriptor, string browserDirectory, AppPreferences preferences, Theme theme, TabPaint chrome,
        Func<SessionPane, Task> resume, Func<SessionPane, Task> link, Func<SessionPane, string, Task> rename, Func<string, string?> folderMark,
        Func<string, string, Task<bool>> confirmPaste, Func<SessionPane, bool> canPin)
    {
        Controller = new(descriptor.SessionId);
        Descriptor = descriptor; _browserDirectory = browserDirectory; _preferences = preferences; _chrome = chrome;
        _theme = theme; _resume = resume; _link = link; _rename = rename; _folderMark = folderMark; _confirmPaste = confirmPaste; _canPin = canPin;
        Presence = new PresenceTracker(AgentTool, selected: false);
        LiveTitle = new LiveTitleFence(AgentTool);
        Background = _theme.PaneBase;
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // The active tab is filled with this same brush, so the tab flows into its pane header without a seam.
        var header = _header = new Grid { Background = chrome.Selected, BorderBrush = chrome.Seam, BorderThickness = new Thickness(0, 0, 0, 1), MinHeight = _theme.Sizes.HeaderHeight, Padding = new Thickness(8, 0, 2, 0), ColumnSpacing = 6 };
        // The tile and the folder emoji, the name and folder (stretching), what is said of the pane, and the buttons (FitHeader).
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        // The team spine, at the header's very left edge over its padding; collapsed for a pane of no team (RenderTeamChrome).
        _teamSpine = new Border { Width = 2, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(-8, 0, 0, 0), IsHitTestVisible = false, Visibility = Visibility.Collapsed };
        header.Children.Add(_teamSpine);
        _tileHost.Child = _theme.AgentTile(descriptor.AgentId, 14);
        var lead = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        lead.Children.Add(_tileWell = new IconWell(_tileHost));
        _mark = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed }.Sized(11);
        if (Sic.Core.Hosts.HostLabels.Badge(descriptor.Host) is { } distribution)
        {
            _hostBadge = Badge(Sic.Core.Hosts.HostLabels.Spoken(distribution));
            ((TextBlock)_hostBadge.Child).Text = distribution;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_hostBadge, Sic.Core.Hosts.HostLabels.Spoken(distribution));
            lead.Children.Add(_hostBadge);
        }
        lead.Children.Add(_mark);
        header.Children.Add(lead);
        // A transparent fill makes the whole name-and-folder area, not just the glyphs, a double-click target for the rename.
        _titleArea.Background = _theme.Transparent;
        _titleArea.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _titleArea.ColumnDefinitions.Add(_pathColumn);
        _name = _theme.BodyText(Label, _theme.Sizes.HeaderTitle, 600);
        _name.Foreground = chrome.SelectedInk; _name.MaxWidth = TitleMost;
        _titleArea.Children.Add(_name);
        _path = _theme.MonoText(descriptor.WorkingDirectory);
        // The room before the folder is its own, so none is lost to the name while no folder shows.
        _path.Sized(11); _path.Foreground = chrome.HeaderInk; _path.Margin = new Thickness(PathGap, 0, 0, 0);
        // A press on the header that moves MoveThreshold px begins a move of the pane (MoveRequested): the window takes the pointer
        // from there. No capture here, which would keep the double-tap from the name-and-folder area; the header is low and
        // the threshold small, so the move begins before the pointer can leave it. The buttons handle their own presses.
        header.PointerPressed += (_, args) =>
        {
            var point = args.GetCurrentPoint(header);
            if (!point.Properties.IsLeftButtonPressed || Editor is not null) return;
            _pressedAt = point.Position; _pressedPointer = args.Pointer.PointerId;
        };
        header.PointerMoved += (_, args) =>
        {
            if (_pressedAt is not { } from || args.Pointer.PointerId != _pressedPointer || !args.GetCurrentPoint(header).Properties.IsLeftButtonPressed) { _pressedAt = null; return; }
            var at = args.GetCurrentPoint(header).Position;
            if (Math.Abs(at.X - from.X) < MoveThreshold && Math.Abs(at.Y - from.Y) < MoveThreshold) return;
            _pressedAt = null;
            MoveRequested?.Invoke(this, args);
        };
        header.PointerReleased += (_, _) => _pressedAt = null;
        header.PointerCaptureLost += (_, _) => _pressedAt = null;
        header.PointerCanceled += (_, _) => _pressedAt = null;
        // A right-click on the header opens the pane's menu, as a right-click on a tab opens the tab's: the one route to the pane
        // items for a pane that is not running, since the placeholder has no terminal to right-click in.
        header.ContextRequested += (_, args) =>
        {
            args.Handled = true;
            ShowPaneMenu(header, args.TryGetPosition(header, out var point) ? point : null);
        };
        // The folder's room follows the header's width and what the name takes of it; the name's width settles a layout pass after its limit is set.
        _titleArea.SizeChanged += (_, _) => FitPath();
        header.SizeChanged += (_, change) => { if (_fitDue || change.NewSize.Width != change.PreviousSize.Width) FitHeader(); };
        header.Loaded += (_, _) => { if (_fitDue) FitHeader(); };
        _name.SizeChanged += (_, _) => FitPath();
        ShowFolderTip();
        SetColumn(_path, 1); _titleArea.Children.Add(_path);
        _titleArea.AddHandler(DoubleTappedEvent, new DoubleTappedEventHandler((_, args) =>
        {
            if (Editor is not null) return;
            args.Handled = true;
            BeginRename();
        }), handledEventsToo: true);
        SetColumn(_titleArea, 1); header.Children.Add(_titleArea);
        _status = new StatusMarkView(_theme.Sizes.HeaderStatusRing, _theme.Sizes.HeaderStatusDot, _theme.Sizes.HeaderStatusRing) { IsHitTestVisible = true };
        ToolTipService.SetToolTip(_status, _statusTip);
        _state = _theme.Tertiary("Not started");
        _state.Sized(11); _state.Foreground = chrome.HeaderInkMuted;
        var status = _info = new StackPanel { Orientation = Orientation.Horizontal, Spacing = HeaderGap, VerticalAlignment = VerticalAlignment.Center };
        // The context window of a Claude Code session, before the status dot (docs/decisions/context-window.md): a meter like the
        // status bar's and the share used, shown while the pane runs and its session has reported one (ShowContext).
        _context = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 2, 0), Visibility = Visibility.Collapsed };
        // The model's name first, in the header's secondary ink, then the meter and the share; an agent that reports no usage shows the name alone.
        _contextModel = _theme.Tertiary("");
        _contextModel.Sized(11); _contextModel.Foreground = chrome.HeaderInk; _contextModel.MaxWidth = ModelMost;
        // A sub-agent's tick: the model named is the one its session reported (TeamBadges.ModelVerified), shown once, here.
        _contextVerified = _theme.Tertiary("\u2713");
        _contextVerified.Sized(11); _contextVerified.Foreground = chrome.HeaderSuccess; _contextVerified.Visibility = Visibility.Collapsed;
        ToolTipService.SetToolTip(_contextVerified, "The model the session reports it runs");
        _contextMeter = new Grid { Width = ContextMeterWidth, Height = 8, VerticalAlignment = VerticalAlignment.Center };
        _contextTrack = new Border { Height = 4, CornerRadius = new CornerRadius(2), Background = chrome.HeaderInkMuted, Opacity = 0.35, VerticalAlignment = VerticalAlignment.Center };
        _contextFill = new Border { Height = 4, Width = 2, CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        _contextMeter.Children.Add(_contextTrack); _contextMeter.Children.Add(_contextFill);
        _contextText = _theme.Tertiary("");
        _contextText.Sized(11); _contextText.Foreground = chrome.HeaderInkMuted;
        _context.Children.Add(_contextVerified); _context.Children.Add(_contextModel); _context.Children.Add(_contextMeter); _context.Children.Add(_contextText);
        // How often the session was compacted: a mark and the number, in the warning ink once there were many.
        _compactionsIcon = new FontIcon { Glyph = "\uE72C", FontFamily = Theme.Icons, FontSize = 9, VerticalAlignment = VerticalAlignment.Center };
        _compactionsText = _theme.Tertiary("");
        _compactionsText.Sized(10);
        var compactions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = CompactionsGap, VerticalAlignment = VerticalAlignment.Center };
        compactions.Children.Add(_compactionsIcon); compactions.Children.Add(_compactionsText);
        _compactionsBadge = new Border { Child = compactions, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3), Padding = new Thickness(4, 0, 4, 1), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        PaintCompactions();
        Border Badge(string tip)
        {
            var text = _theme.Tertiary(""); text.Sized(10); text.Foreground = chrome.HeaderInk; text.MaxWidth = BadgeMost; text.TextTrimming = TextTrimming.CharacterEllipsis;
            var badge = new Border { Child = text, BorderBrush = chrome.HeaderInkMuted, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3), Padding = new Thickness(4, 0, 4, 1), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
            ToolTipService.SetToolTip(badge, tip);
            return badge;
        }
        // What a sub-agent's label says beside its role: a state of its place in the team, such as that it is not joined to its lead.
        _teamState = Badge("The sub-agent's place in its team");
        _teamRole = Badge("The role its lead gave this sub-agent");
        _teamMode = Badge("The permission mode of the profile it started with");
        _teamModel = Badge("The model");
        // A prompt only the user answers: the badge Team Comms shows on its card, in the theme's danger.
        _teamWaiting = Badge(WaitingTip);
        _teamWaiting.BorderBrush = chrome.HeaderDanger;
        var waitingText = (TextBlock)_teamWaiting.Child;
        waitingText.Foreground = chrome.SelectedInk; waitingText.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        // Direct: a pill of the people glyph and the word, so it reads as a switch and not as a button for Team Comms (a bare glyph
        // did, in use). Off it is outlined in the header's muted ink with its words in the header's ink on no fill; on, the accent
        // outlines it and inks it over a soft accent tint. The glyph and the word take the button's ink (no brush of their own),
        // which the checked states set from the overrides below; the unchecked ones follow the tab's paint (RenderTeamChrome).
        _directLabel = new TextBlock { Text = "Direct", FontFamily = Theme.Body, VerticalAlignment = VerticalAlignment.Center }.Sized(10.5);
        var directContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        _directIcon = new FontIcon { Glyph = PeopleGlyph, FontFamily = Theme.Icons, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        directContent.Children.Add(_directIcon);
        directContent.Children.Add(_directLabel);
        // A warning glyph, in the header's warning ink, while the lead's agent did not load SicTerm's tools (TeamBadges.ToolsMissing).
        _directWarning = new FontIcon { Glyph = "\uE7BA", FontFamily = Theme.Icons, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        directContent.Children.Add(_directWarning);
        _direct = new ToggleButton
        {
            Content = directContent, MinHeight = 20, MinWidth = 0, Padding = DirectPadding, CornerRadius = new CornerRadius(3),
            BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center, Foreground = chrome.HeaderInk, BorderBrush = chrome.HeaderInkMuted,
            Background = _theme.Transparent
        };
        foreach (var key in new[] { "ToggleButtonBackgroundChecked", "ToggleButtonBackgroundCheckedPointerOver", "ToggleButtonBackgroundCheckedPressed" }) Theme.Override(_direct.Resources, key, _theme.AccentSoft);
        foreach (var key in new[] { "ToggleButtonForegroundChecked", "ToggleButtonForegroundCheckedPointerOver", "ToggleButtonForegroundCheckedPressed" }) Theme.Override(_direct.Resources, key, _theme.Accent);
        foreach (var key in new[] { "ToggleButtonBorderBrushChecked", "ToggleButtonBorderBrushCheckedPointerOver", "ToggleButtonBorderBrushCheckedPressed" }) Theme.Override(_direct.Resources, key, _theme.Accent);
        OverrideDirectInks(chrome);
        AutomationProperties.SetName(_direct, "Direct sub-agents");
        ToolTipService.SetToolTip(_direct, "Direct sub-agents (Off)");
        _direct.Click += (_, _) => DirectToggled?.Invoke(this, _direct.IsChecked == true);
        // A lead's chip: Lead · N and a pip per sub-agent, never blinking; the lead's own dot keeps its own state.
        _leadChipText = new TextBlock { FontFamily = Theme.Body, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center }.Sized(10);
        _leadPips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = PipGap, VerticalAlignment = VerticalAlignment.Center };
        _leadChipMore = new TextBlock { FontFamily = Theme.Body, VerticalAlignment = VerticalAlignment.Center }.Sized(10);
        var chipRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        chipRow.Children.Add(_leadChipText); chipRow.Children.Add(_leadPips); chipRow.Children.Add(_leadChipMore);
        _leadChip = new Button
        {
            Content = chipRow, MinHeight = 20, MinWidth = 0, Padding = new Thickness(6, 0, 6, 1), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3), Background = _theme.Transparent, BorderBrush = _theme.Accent, VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        _leadChip.Click += (_, _) => LeadRosterRequested?.Invoke(this, _leadChip);
        var initialControl = TeamControlAction(userHasControl: false);
        _teamControl = Theme.TextButton(initialControl.Text, initialControl.Tip);
        _teamControl.Padding = new Thickness(6, 0, 6, 1); _teamControl.MinHeight = 20; _teamControl.MinWidth = 0; _teamControl.Sized(10);
        // Its words, and on a narrow header its icon alone, the words then its tooltip's and its name's (ShowControl).
        _teamControlText = new TextBlock { FontFamily = Theme.Body, VerticalAlignment = VerticalAlignment.Center }.Sized(10);
        _teamControlIcon = new FontIcon { FontFamily = Theme.Icons, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        var controlContent = new Grid();
        controlContent.Children.Add(_teamControlText); controlContent.Children.Add(_teamControlIcon);
        _teamControl.Content = controlContent;
        // For Hand back, whose style takes these brushes: the theme's own, which follow a change of theme.
        _theme.PaintHandBack(_teamControl.Resources);
        ShowControl(userHasControl: false);
        _teamControl.Click += (_, _) => RequestTeamControl(takeOver: _teamBadges?.UserHasControl == false);
        _teamControl.Visibility = _direct.Visibility = Visibility.Collapsed;
        _alert = new FontIcon { Glyph = "\uE7BA", FontFamily = Theme.Icons, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        // YOLO, in the header's warning ink: there at any width, for as long as the pane runs so or would be started so.
        _yoloBadge = Badge("Runs any command and changes any file without asking");
        ((TextBlock)_yoloBadge.Child).Text = Sic.Core.Agents.YoloLaunch.Name;
        ((TextBlock)_yoloBadge.Child).FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        PaintYolo();
        // An agent asked for a second opinion says so, and what it is held to (SessionPane.Consult.cs).
        _consultRole = Badge("This agent was asked for a second opinion");
        _consultMode = Badge("");
        foreach (var part in new UIElement[] { _teamWaiting, _alert, _yoloBadge, _teamState, _teamRole, _teamMode, _consultRole, _consultMode, _teamModel, _teamControl, _leadChip, _direct, _context, _compactionsBadge, _status, _state }) status.Children.Add(part);
        SetColumn(status, 2); header.Children.Add(status);
        _linkButton = Theme.TextButton("Link", "Associate this pane with an exact saved conversation");
        _linkButton.Padding = new Thickness(6, 0, 6, 1); _linkButton.MinHeight = 20; _linkButton.Sized(11);
        _linkButton.Click += async (_, _) => await _link(this);
        status.Children.Add(_linkButton);
        // The buttons that act on the pane, or, on a header too narrow for them, one that opens the pane's menu, which has them all;
        // and Close, which is always there.
        var actions = _actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var tools = _tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        // The pin first among the buttons, always there: filled while the conversation (or the tab, whole) is pinned, hollow
        // otherwise, dimmed with nothing to pin (ShowPinned). Until October 16, 2026 a filled mark stood before the status
        // while pinned, and the tab carried one after its title.
        _pinButton = _theme.MarkButton(new Border(), "Pin to the top of Sessions", 22);
        _pinButton.Click += (_, _) => PinRequested?.Invoke(this);
        tools.Children.Add(_pinButton);
        RenderPin();
        _folderButton = _theme.IconButton("", "Open the working folder in File Explorer (Ctrl+Shift+E)", 22, 11, chrome.HeaderInk);
        _folderButton.Click += async (_, _) => await OpenFolderAsync();
        UpdateFolderButton();
        var find = _findButton = _theme.IconButton("", "Find in terminal (Ctrl+Shift+F)", 22, 11, chrome.HeaderInk);
        find.Click += (_, _) => OpenFind();
        _splitButton = _theme.IconButton("", "Split this pane: a new session to its right or below it", 22, 11, chrome.HeaderInk);
        var splits = new MenuFlyout { Placement = FlyoutPlacementMode.Bottom };
        _splitRight = SplitItem(PaneSplit.Columns);
        _splitDown = SplitItem(PaneSplit.Rows);
        var keepEven = KeepEvenItem();
        splits.Items.Add(_splitRight); splits.Items.Add(_splitDown); splits.Items.Add(keepEven);
        splits.Opening += (_, _) => { RefreshSplitItems(_splitRight, _splitDown); keepEven.IsChecked = KeepEven; };
        _splitButton.Flyout = splits;
        var close = _theme.IconButton("", "Close pane", 22, 10, chrome.HeaderInk);
        close.Click += (_, _) => CloseRequested?.Invoke(this);
        _consultButton = _theme.IconButton(ConsultGlyph, "Consult another agent", 22, 11, chrome.HeaderInk);
        AutomationProperties.SetName(_consultButton, "Consult another agent");
        _consultButton.Visibility = Visibility.Collapsed;
        _consultButton.Click += (_, _) => ConsultRequested?.Invoke(this, _consultButton);
        tools.Children.Add(_folderButton); tools.Children.Add(find); tools.Children.Add(_viewButton = MakeViewButton()); tools.Children.Add(_splitButton); tools.Children.Add(_consultButton);
        _menuButton = _theme.IconButton("\uE712", "More", 22, 11, chrome.HeaderInk);
        AutomationProperties.SetName(_menuButton, "More pane actions");
        _menuButton.Visibility = Visibility.Collapsed;
        _menuButton.Click += (_, _) => ShowPaneMenu(_menuButton, null);
        actions.Children.Add(tools); actions.Children.Add(_menuButton); actions.Children.Add(close);
        SetColumn(actions, 3); header.Children.Add(actions);
        Children.Add(header);
        RefreshName();
        RefreshStatusMark();
        RefreshLinkButton();

        _find = new FindBar(_theme);
        // Only a terminal whose page has loaded is searched. These handlers are async void: an exception leaving one ends SIC
        // and every agent with it, so a failure is reported in the header instead.
        _find.FindRequested += async (query, backward, incremental) =>
        {
            if (Terminal is not { Ready.IsCompletedSuccessfully: true } terminal) return;
            try { await terminal.FindAsync(query, backward, incremental); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { SetStatus(Status, "Error: " + exception.Message); }
        };
        _find.Closed += async () =>
        {
            if (Terminal is not { Ready.IsCompletedSuccessfully: true } terminal) return;
            try { await terminal.ClearFindAsync(); await ReturnKeyboardAsync(terminal); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { SetStatus(Status, "Error: " + exception.Message); }
        };
        SetRow(_find, 1); Children.Add(_find);

        _ringLine.BorderBrush = _ring;
        // The rows are drawn over the terminal and under the active pane's border, by the order of the children, which a WebView2 keeps
        // to (PaneCanvas.KeepZoomedLast); the Tab key still reaches them first. A row's fill is part clear in a dark theme, so the
        // terminal's own color is laid under it. With no row there is nothing to press.
        _notices.Background = _theme.Terminal;
        _notices.Children.Add(_hostNotice);
        _noticeScroll = NoticeScroll.Around(_notices, () => FocusInput());
        _noticeScroll.VerticalAlignment = VerticalAlignment.Top;
        _noticeScroll.TabIndex = 0;
        _views.KeyboardLate = () => FocusInput();
        _views.SurfaceLoaded += FocusWhenLoaded;
        _views.Show(Descriptor.ViewMode);
        _frame.Children.Add(_views.Layers);
        _frame.Children.Add(_noticeScroll);
        _frame.Children.Add(_ringLine);
        _frame.SizeChanged += (_, changed) => _noticeScroll.MaxHeight = NoticeLayout.MostOverPane(changed.NewSize.Height);
        // The page of a pane that is not running starts under the rows; a terminal never moves for them.
        _noticeScroll.SizeChanged += (_, changed) => { if (_views.Page is { } page) page.Padding = new Thickness(0, changed.NewSize.Height, 0, 0); };
        SetRow(_frame, 2); Children.Add(_frame);
        // The last child, over the terminal by the order of the children as the rows and the border are, and in every row
        // wherever the header lies.
        _coverLine.BorderBrush = _ring;
        _cover.Children.Add(_coverLine);
        SetRowSpan(_cover, RowDefinitions.Count); Children.Add(_cover);
        // GotFocus is raised asynchronously, after the focus may have moved on: Alt+Arrow pressed twice in quick succession moves
        // it twice before the first pane hears of it, and a pane selected then would take the focused pane back a step. A pane
        // is selected only while it still holds the focus.
        GotFocus += (_, _) =>
        {
            var returned = _keyboardReturns;
            _keyboardReturns = false;
            if (!HoldsFocus()) return;
            // In the terminal or the placeholder the user has entered the pane. The find bar, the header's name box and a notice only give the keyboard back.
            if (HoldsKeys()) Handover.End();
            if (returned) KeyboardReturned?.Invoke(this);
            else Selected?.Invoke(this, !FocusedByStart);
        };
        LostFocus += (_, _) => { if (IsTabStop && XamlRoot is { } root && !ReferenceEquals(FocusManager.GetFocusedElement(root), this)) IsTabStop = false; };
        // A press anywhere in the pane chooses it, one that its terminal or a button takes for itself included. The terminal's own claim
        // to the focus came before this, and was turned away when the pane is a sub-agent.
        AddHandler(PointerPressedEvent, new PointerEventHandler((_, args) => TakePress(args.OriginalSource as DependencyObject, args.Handled)), handledEventsToo: true);
        Loaded += FocusWhenLoaded;
        RefreshFolderMark();
        // The placeholder page is the window's to show (ShowPreview), with the saved conversation when the pane has one: built
        // here as well, every restored pane's page was made twice.
    }

    /// <summary>What the header shows of agent teams; null shows nothing (MainWindow.Teams.cs).</summary>
    /// <param name="Waiting">The Waiting on badge while a prompt in the pane waits for the user (TeamCommsLog.WaitingLabel); null otherwise.</param>
    /// <param name="Spine">The pane's part in its team, which colors the header's left edge (TeamSpine.Of).</param>
    /// <param name="Pips">A lead's sub-agents for its Lead · N chip, while it is one (<see cref="SpineState.Lead"/>).</param>
    /// <param name="QuotaStopped">The sub-agent stopped at its usage limit: <paramref name="Waiting"/> then says Limit reached (QuotaSignals.HeaderBadge).</param>
    /// <param name="NotJoined">Why a sub-agent has no lead now (<see cref="TeamRejoin"/>), for its role's tooltip.</param>
    /// <param name="Held">Results the lead does not take up, in a row over its terminal.</param>
    /// <param name="ToolsMissing">A lead with Direct on whose agent did not load SicTerm's tools (TeamToolsCheck): the Direct switch carries a warning.</param>
    internal sealed record TeamBadges(bool DirectShown, bool DirectOn, string? Role, string? Mode, string? Model, bool ModelVerified, bool? UserHasControl, string? Waiting = null,
        SpineState Spine = SpineState.None, PipSummary? Pips = null, bool QuotaStopped = false, bool ToolsMissing = false, string? NotJoined = null, HeldNotice? Held = null);

    /// <summary>The Waiting on badge's tooltip, and the one it takes while it says Limit reached.</summary>
    private const string WaitingTip = "A prompt in this pane waits for the user; only the user answers it",
        QuotaTip = "This sub-agent stopped at its usage limit, and its lead's turn with it is over. Typing here makes it the user's.";

    /// <summary>The people glyph: the Direct switch, a team's tab and its rows.</summary>
    internal const string PeopleGlyph = "\uE716";

    /// <summary>A lead's Lead · N chip was clicked: the window opens its roster at the chip.</summary>
    internal event Action<SessionPane, FrameworkElement>? LeadRosterRequested;

    /// <summary>The header's Direct switch was clicked: on or off.</summary>
    internal event Action<SessionPane, bool>? DirectToggled;
    /// <summary>A sub-agent's Take over, or its Hand back, was clicked.</summary>
    internal event Action<SessionPane, ChildControl>? TeamControlRequested;
    /// <summary>Whether the first click into this pane is for focus alone, evaluated on each focusing press.</summary>
    internal Func<bool>? ConsumeFocusingClick { get; set; }
    /// <summary>The user sent a key, a paste, a drop or a mouse click to the terminal: which of them, its kind for the log (<see cref="TerminalInput.LogKind"/>), never what it said, and what was known as it was pressed.</summary>
    internal event Action<SessionPane, InputSource, string, UserKey>? UserTyped;
    /// <summary>
    /// The user pressed Enter in the pane, with what the line it submits held as their keys tell (<see cref="DraftLine"/>): a request of
    /// theirs may have been submitted (SicTeams' hand-back reads it). An Enter on an empty line submits nothing, nor does one at a prompt the program had reported. Whose it
    /// is was told for the key (<see cref="KeyOutcome"/>); what it says of the pane's conversation (<see cref="Proof"/>) is for whoever is told, which may have to wait.
    /// </summary>
    internal event Action<SessionPane, UserEnter>? UserEntered;
    /// <summary>What the key now being taken in was to the sub-agent's turns, set by whoever puts it to them (<see cref="UserTyped"/>); null for one that was not.</summary>
    internal InputOutcome? KeyOutcome { get; set; }
    /// <summary>The newest of the program's reports that was handed on (<see cref="ProgramReported"/>), numbered as the one a key was pressed on (<see cref="UserKey.Prompt"/>), which may be ahead of it.</summary>
    internal PromptSnapshot Heard { get; private set; } = PromptSnapshot.None;
    /// <summary>The run of the pane that <see cref="Heard"/> is of.</summary>
    internal long HeardRun { get; private set; }
    /// <summary>When the user last sent anything to the run of <see cref="HeardRun"/>.</summary>
    internal Sic.Core.Alerts.RunInput RunInput { get; private set; } = new();
    private bool _exitFailed;
    /// <summary>How the pane needs the user to get it going again (<see cref="Sic.Core.Alerts.AttentionWatch.BreaksOf"/>).</summary>
    internal Sic.Core.Alerts.PaneBreaks Breaks => Sic.Core.Alerts.AttentionWatch.BreaksOf(ProcessState, IsRunning, _exitFailed, outputLost: Terminal?.OutputFailure is not null, viewLost: Terminal?.ViewFailure is not null);
    /// <summary>The program reported its state (OSC 7501).</summary>
    internal event Action<SessionPane, ProgramStatus>? ProgramReported;
    /// <summary>The program gave the terminal a title, each as it came.</summary>
    internal event Action<SessionPane, string>? TitleReported;
    /// <summary>The pane's process ended, that of the run given: something may have been made for the next one already.</summary>
    internal event Action<SessionPane, Sic.Core.Sessions.Runtime.RunKey>? ProcessExited;
    /// <summary>The pane was disposed: closed, or its tab closed.</summary>
    internal event Action<SessionPane>? Disposed;

    /// <summary>Variables SicTerm's team tools need in this pane's next start (the pipe, the pane's token, the data folder); null for none.</summary>
    internal IReadOnlyDictionary<string, string?>? TeamEnvironment { get; set; }

    /// <summary>Folders put first on the PATH of the pane's next start: SicTerm's cli folder, for <c>sic</c>.</summary>
    internal IReadOnlyList<string>? PathPrepend { get; set; }

    /// <summary>Whether the header says that the sub-agent stopped at its usage limit.</summary>
    internal bool LimitShown => _teamBadges?.QuotaStopped == true;

    private readonly Border _yoloBadge;
    /// <summary>The process that runs now was started in YOLO, whatever the pane's session or team has become since.</summary>
    private bool _runsYolo;

    /// <summary>Whether the header says YOLO: the pane runs so, or its session is one that starts so.</summary>
    internal bool YoloShown => Descriptor.StartsYolo || _runsYolo && IsRunning;
    /// <summary>Whether the badge is in view, for verification.</summary>
    internal bool YoloBadgeInView => _yoloBadge.Visibility == Visibility.Visible;

    private void PaintYolo()
    {
        _yoloBadge.BorderBrush = _chrome.HeaderWarning;
        ((TextBlock)_yoloBadge.Child).Foreground = _chrome.HeaderWarning;
    }

    /// <summary>Shows <paramref name="badges"/> in the header, or nothing of agent teams.</summary>
    internal void ShowTeam(TeamBadges? badges)
    {
        var before = (Session, _teamBadges?.Waiting, _teamBadges?.UserHasControl, NotJoinedTip);
        _teamBadges = badges;
        // With no team left, none of its words are.
        ((TextBlock)_teamWaiting.Child).Text = badges?.Waiting ?? "";
        // YOLO has a badge of its own, which no width takes away.
        ((TextBlock)_teamMode.Child).Text = YoloShown ? "" : badges?.Mode ?? "";
        if (badges is not null)
        {
            ToolTipService.SetToolTip(_teamWaiting, badges.QuotaStopped ? QuotaTip : WaitingTip);
            _direct.IsChecked = badges.DirectOn;
            ShowControl(badges.UserHasControl == true);
        }
        ShowHeld(badges?.Held);
        RenderTeamModel();
        RefreshStateWords();
        RenderTeamChrome();
        // What the tab, the side panel and the status bar show of the pane has its team in it too.
        if (before != (Session, _teamBadges?.Waiting, _teamBadges?.UserHasControl, NotJoinedTip)) StatusChanged?.Invoke();
    }

    /// <summary>The row's button was clicked: Resume lead.</summary>
    internal event Action<SessionPane>? HeldClicked;

    /// <summary>What the row over the terminal says of results the lead does not take up, and its button, if it has one; null while there is no row.</summary>
    internal (string Text, string? Button)? HeldRow => _held is { Row.Visibility: Visibility.Visible } held ? (held.Text.Text, held.Button.Visibility == Visibility.Visible ? (string)held.Button.Content : null) : null;

    /// <summary>Clicks that row's button, for verification; nothing where it has none.</summary>
    internal void ClickHeld() { if (_held is { Button.Visibility: Visibility.Visible } held) new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(held.Button).Invoke(); }

    /// <summary>Shows <paramref name="notice"/> in a row over the terminal, which keeps its size, or takes the row away; its words change in place, each minute.</summary>
    private void ShowHeld(HeldNotice? notice)
    {
        if (notice is null) { if (_held is { } gone) gone.Row.Visibility = Visibility.Collapsed; return; }
        if (_held is not { } held)
        {
            var button = Theme.TextButton(notice.Button);
            button.Click += (_, _) => HeldClicked?.Invoke(this);
            var row = Banner(_theme.PanelDanger, "\uE7BA", notice.Text, trailing: button);
            row.CornerRadius = new CornerRadius(0); row.BorderThickness = new Thickness(0, 0, 0, 1);
            _notices.Children.Add(row);
            _held = held = (row, ((Grid)row.Child).Children.OfType<TextBlock>().Single(), button);
        }
        held.Text.Text = notice.Text;
        held.Button.Visibility = notice.PaneButton is null ? Visibility.Collapsed : Visibility.Visible;
        held.Button.Content = notice.Button;
        AutomationProperties.SetName(held.Button, notice.Button);
        ToolTipService.SetToolTip(held.Button, notice.Tip);
        held.Row.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Take over, or Hand back: its words, its icon for a narrow header, and its tooltip, which says what it does. Hand back is in the accent (<see cref="Sic.Core.Appearance.HandBackColors"/>): until it is
    /// clicked the sub-agent's lead is shut out of the pane, which nothing else in the header says as plainly.
    /// </summary>
    private void ShowControl(bool userHasControl)
    {
        var action = TeamControlAction(userHasControl);
        _teamControlText.Text = action.Text;
        _teamControlIcon.Glyph = userHasControl ? HandBackGlyph : TakeOverGlyph;
        AutomationProperties.SetName(_teamControl, action.Text);
        ToolTipService.SetToolTip(_teamControl, action.Text + ". " + action.Tip);
        if (_controlAccented == userHasControl) return;
        _controlAccented = userHasControl;
        // Its style, not its colors: those under the pointer and pressed come from the style alone.
        if (userHasControl) _teamControl.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        else _teamControl.ClearValue(StyleProperty);
        _teamControlText.FontWeight = userHasControl ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
    }

    /// <summary>Whether the button is in the accent now.</summary>
    private bool _controlAccented;

    private const string TakeOverGlyph = "\uE77B", HandBackGlyph = "\uE72B";

    // ---- What the header shows at its width ----

    /// <summary>The room between the header's parts, the most a name takes of it at the usual text size, and the most a badge's words take.</summary>
    private const double HeaderGap = 4, TitleMost = 260, BadgeMost = 150, ModelMost = 170;

    /// <summary>What the header shows now; null until it is laid out.</summary>
    internal HeaderShown? HeaderShows { get; private set; }

    /// <summary>
    /// Each part's own width, by what it says: a part is measured again only when its words change, since the header is fitted at
    /// every step of a drag or of the panel's slide. Emptied when the text takes another size (<see cref="ApplyInterface"/>).
    /// </summary>
    private readonly Dictionary<FrameworkElement, (string Words, double Width)> _partWidths = [];

    private double PartWidth(FrameworkElement part, string words)
    {
        if (_partWidths.TryGetValue(part, out var known) && known.Words == words) return known.Width;
        part.Visibility = Visibility.Visible;
        var text = part as TextBlock ?? (part as Border)?.Child as TextBlock;
        var most = text?.MaxWidth ?? 0;
        if (text is not null) text.MaxWidth = double.PositiveInfinity;
        part.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        var width = Math.Ceiling(part.DesiredSize.Width);
        if (text is not null) text.MaxWidth = most;
        // A control with no template yet has no width to keep.
        if (width > 0) _partWidths[part] = (words, width);
        return width;
    }

    /// <summary>The words what the pane is doing takes in the header: none for one that runs, which the terminal under it shows, nor for one whose badge says what it waits for, unless they are an error.</summary>
    private string StateWords => _state.Text == RunningWord || _teamBadges?.Waiting is { Length: > 0 } && StatusMarks.Wanted(_status.Shown) && !HeaderFit.IsError(_state.Text) ? "" : _state.Text;
    private const string RunningWord = "Running";

    private static string Words(Border badge) => ((TextBlock)badge.Child).Text;

    /// <summary>
    /// Shows what the header has room for, by the one rule every pane has (<see cref="HeaderFit"/>). Run when its width or
    /// anything it says changes.
    /// </summary>
    private void FitHeader()
    {
        // Not until it is laid out: one out of view, or being renamed, is fitted when it is back.
        _fitDue = !_header.IsLoaded || _header.ActualWidth <= 0 || Editor is not null;
        if (_fitDue) return;
        double Of(FrameworkElement part, string words) => words.Length == 0 ? 0 : PartWidth(part, words);
        double Badge(Border badge) => Math.Min(Of(badge, Words(badge)), BadgeMost * TextSizes.Scale + BadgeEdges);
        var badges = _teamBadges;
        var state = StateWords;
        var marks = _status.Shown == StatusMark.None ? 0 : _status.Width + HeaderGap;
        var model = _contextWanted && _contextModelWanted
            ? Math.Min(PartWidth(_contextModel, _contextModel.Text), ModelMost * TextSizes.Scale) + (_contextVerifiedWanted ? PartWidth(_contextVerified, _contextVerified.Text) + ContextGap : 0) + ContextGap
            : _teamModelWanted ? Badge(_teamModel) : 0;
        // The pills by their own parts, since what is drawn of them now may be the shorter form.
        var directIcons = badges?.DirectShown == true ? PartWidth(_directIcon, "direct") + (badges.ToolsMissing ? PartWidth(_directWarning, "warning") + HeaderGap : 0) : 0;
        var chipWords = _leadWanted ? PartWidth(_leadChipText, _leadChipText.Text) + PillEdges : 0;
        var pips = _leadPips.Children.Count;
        var control = badges?.UserHasControl is null ? "" : _teamControlText.Text;
        var error = HeaderFit.IsError(state);
        var teamState = Words(_teamState);
        var yolo = YoloShown;
        var parts = new HeaderParts
        {
            Fixed = (yolo ? Badge(_yoloBadge) + HeaderGap : 0) + _header.Padding.Left + _header.Padding.Right + 3 * _header.ColumnSpacing + _tileHost.ActualWidth + (_mark.Text.Length > 0 ? PartWidth(_mark, _mark.Text) + 6 : 0) + marks + 22 + 2,
            Gap = HeaderGap,
            Title = Math.Min(Of(_name, _name.Text), TitleMost * TextSizes.Scale),
            Tools = _tools.Children.Count(button => button.Visibility == Visibility.Visible) * 24 - 2, Menu = 22,
            State = Of(_state, state), StateUrgent = StatusMarks.Wanted(_status.Shown) || Status == PaneStatus.Failed || error,
            Alert = error || teamState.Length > 0 && control.Length == 0 ? PartWidth(_alert, "alert") : 0,
            Model = model, Mode = Badge(_teamMode) + Badge(_consultMode), Context = _contextWanted && _contextMeterWanted ? ContextMeterWidth + ContextGap + PartWidth(_contextText, _contextText.Text + _contextText.FontWeight.Weight) : 0,
            Compactions = _compactionsWanted ? PartWidth(_compactionsIcon, _compactionsIcon.Glyph) + CompactionsGap + PartWidth(_compactionsText, _compactionsText.Text + _compactionsText.FontWeight.Weight) + BadgeEdges : 0,
            Host = _hostBadge is { } on ? Badge(on) + 2 : 0, Role = Badge(_teamRole) + Badge(_consultRole), TeamState = Of(_teamState, teamState), Waiting = Of(_teamWaiting, Words(_teamWaiting)),
            Control = control.Length > 0 ? PartWidth(_teamControlText, control) + PillEdges : 0, ControlShort = control.Length > 0 ? PartWidth(_teamControlIcon, _teamControlIcon.Glyph) + PillShortEdges : 0,
            Chip = _leadWanted ? chipWords + (pips > 0 ? ContextGap + pips * (_theme.Sizes.PipSlot + PipGap) - PipGap : 0) + (_leadMore ? PartWidth(_leadChipMore, _leadChipMore.Text) + ContextGap : 0) : 0, ChipShort = chipWords,
            Direct = directIcons > 0 ? directIcons + PartWidth(_directLabel, _directLabel.Text) + HeaderGap + PillEdges : 0, DirectShort = directIcons > 0 ? directIcons + PillShortEdges : 0,
            Link = _linkWanted ? PartWidth(_linkButton, "Link") : 0
        };
        var shown = HeaderShows = HeaderFit.Fit(_header.ActualWidth, parts, TextSizes.Scale);
        static void Set(FrameworkElement part, bool on) { var to = on ? Visibility.Visible : Visibility.Collapsed; if (part.Visibility != to) part.Visibility = to; }
        static void Room(TextBlock text, double room) { if (text.MaxWidth != room) text.MaxWidth = room; }
        void Cut(Border badge, double room) { Set(badge, room > 0); if (room > 0) Room((TextBlock)badge.Child, Math.Max(0, room - BadgeEdges)); }
        Set(_tools, shown.Tools); Set(_menuButton, !shown.Tools);
        if (_hostBadge is { } host) Set(host, shown.Host);
        Cut(_teamWaiting, shown.Waiting); Cut(_teamState, shown.TeamState);
        Set(_state, shown.State > 0); if (shown.State > 0) Room(_state, shown.State);
        // What is urgent and not whole here is whole in the mark's tooltip and in the menu.
        (string Words, bool Whole)[] urgent = [(state, !parts.StateUrgent || shown.State >= parts.State), (NotJoinedTip ?? teamState, shown.TeamState >= parts.TeamState), (Words(_teamWaiting), shown.Waiting >= parts.Waiting)];
        _cutWords = urgent.Where(part => part.Words.Length > 0 && !part.Whole).Select(part => part.Words).ToList();
        Set(_alert, shown.Alert);
        Set(_yoloBadge, yolo);
        PaintAlert(error);
        Set(_teamRole, shown.Role && Words(_teamRole).Length > 0); Set(_teamMode, shown.Mode && Words(_teamMode).Length > 0);
        Set(_consultRole, shown.Role && Words(_consultRole).Length > 0); Set(_consultMode, shown.Mode && Words(_consultMode).Length > 0); Set(_teamModel, shown.Model && _teamModelWanted && parts.Model > 0);
        var modelShown = _contextWanted && _contextModelWanted && shown.Model;
        var meterShown = _contextWanted && _contextMeterWanted && shown.Context;
        Set(_contextModel, modelShown); Set(_contextVerified, modelShown && _contextVerifiedWanted); Room(_contextModel, ModelMost * TextSizes.Scale);
        Set(_contextMeter, meterShown); Set(_contextText, meterShown); Set(_context, modelShown || meterShown);
        Set(_compactionsBadge, _compactionsWanted && shown.Compactions);
        Set(_teamControl, badges?.UserHasControl is not null); Set(_teamControlText, shown.ControlWhole); Set(_teamControlIcon, !shown.ControlWhole);
        var controlPadding = shown.ControlWhole ? DirectPadding : DirectCompactPadding;
        if (_teamControl.Padding != controlPadding) _teamControl.Padding = controlPadding;
        Set(_leadChip, _leadWanted && shown.Chip); ChipWhole(shown.ChipWhole);
        Set(_direct, badges?.DirectShown == true && shown.Direct); CompactDirect(!shown.DirectWhole);
        Set(_linkButton, _linkWanted && shown.Link);
        FitPath();
    }

    /// <summary>Whether the header has changed, or its room, since it was last fitted: it could not be then.</summary>
    private bool _fitDue;

    /// <summary>The mark of an action's error, or of a sub-agent's state in its team, while the header has not the room for the words.</summary>
    private readonly FontIcon _alert;
    private IReadOnlyList<string> _cutWords = [];

    /// <summary>Says something in the header as a failed action does, for verification.</summary>
    internal void SayState(string words) => SetStatus(Status, words);

    /// <summary>The urgent words the header cuts or leaves out, and whether their mark shows, for verification.</summary>
    internal (IReadOnlyList<string> Cut, bool Marked, string Tip) HeaderAlert => (_cutWords, _alert.Visibility == Visibility.Visible, ToolTipService.GetToolTip(_alert) as string ?? "");

    private void PaintAlert(bool error)
    {
        _alert.Foreground = error ? _chrome.HeaderDanger : _chrome.HeaderWarning;
        var words = string.Join("\n", _cutWords);
        ToolTipService.SetToolTip(_alert, words);
        AutomationProperties.SetName(_alert, words);
        ToolTipService.SetToolTip(_state, HeaderFit.IsError(_state.Text) ? _state.Text : null);
    }

    /// <summary>A badge's border and padding, either side, and the room between the context's own parts.</summary>
    private const double BadgeEdges = 10, ContextGap = 5;
    /// <summary>A pill's border and padding, either side, with its words and as its icon alone; and the room between a chip's pips.</summary>
    private const double PillEdges = 14, PillShortEdges = 10, PipGap = 3;

    /// <summary>Shows the lead's chip with its sub-agents' marks (<paramref name="whole"/>), or its words alone.</summary>
    private void ChipWhole(bool whole)
    {
        _leadPips.Visibility = whole && _leadPips.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _leadChipMore.Visibility = whole && _leadMore ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Whether the pane leads sub-agents, whose chip the header then has if there is room, and whether there are more than their marks show.</summary>
    private bool _leadWanted, _leadMore;

    /// <summary>
    /// The interface's text size or density changed, or Windows' text size: the header takes its new height, every width measured
    /// before is forgotten, and it is fitted anew.
    /// </summary>
    internal void ApplyInterface()
    {
        _header.MinHeight = _theme.Sizes.HeaderHeight;
        TextSizes.Redraw(this);
        TextSizes.Redraw(_pathMeasure);
        _partWidths.Clear();
        _pathWidths.Clear();
        _lastFit = null;
        FitHeader();
    }

    /// <summary>Verification: whether the header shows its folder, Find, Pin and Split buttons, and the menu that has them otherwise.</summary>
    internal (bool Buttons, bool Menu) HeaderToolsShown => (_tools.Visibility == Visibility.Visible, _menuButton.Visibility == Visibility.Visible);

    /// <summary>Verification: the size the header draws its name at.</summary>
    internal double HeaderTitleSize => _name.FontSize;

    /// <summary>Verification: nothing the header shows is cut off by its edge, Close is there whole, and the name has at least the least room it is promised.</summary>
    internal bool HeaderFits()
    {
        if (!_header.IsLoaded || _header.ActualWidth <= 0) return false;
        bool Inside(FrameworkElement part)
        {
            if (part.Visibility != Visibility.Visible || part.ActualWidth <= 0) return true;
            var left = part.TransformToVisual(_header).TransformPoint(default).X;
            return left >= -0.5 && left + part.ActualWidth <= _header.ActualWidth + 0.5;
        }
        var close = _actions.Children[^1] as FrameworkElement;
        return _info.Children.OfType<FrameworkElement>().All(Inside) && _actions.Children.OfType<FrameworkElement>().All(Inside) && close is { ActualWidth: >= 20 }
            && _name.ActualWidth <= _titleArea.ActualWidth + 0.5 && _name.ActualWidth >= Math.Min(HeaderFit.TitleLeast, _partWidths.TryGetValue(_name, out var name) ? name.Width : 0) - 1;
    }

    /// <summary>The Direct pill's padding with its word, and the tighter one round the glyph alone.</summary>
    private static readonly Thickness DirectPadding = new(6, 0, 6, 1), DirectCompactPadding = new(4, 0, 4, 1);

    /// <summary>Shows the Direct pill as the glyph alone (<paramref name="compact"/>) or with its word.</summary>
    private void CompactDirect(bool compact)
    {
        _directLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        _direct.Padding = compact ? DirectCompactPadding : DirectPadding;
    }

    /// <summary>
    /// The Direct pill's unchecked inks, the tab's: outlined in its muted ink, worded in its ink, on no fill, the pointer's states
    /// included, since they would otherwise take the system's ink, which a colored tab's header can hide.
    /// </summary>
    private void OverrideDirectInks(TabPaint chrome)
    {
        _direct.Foreground = chrome.HeaderInk;
        _direct.BorderBrush = chrome.HeaderInkMuted;
        _direct.Background = _theme.Transparent;
        foreach (var key in new[] { "ToggleButtonForegroundPointerOver", "ToggleButtonForegroundPressed" }) Theme.Override(_direct.Resources, key, chrome.HeaderInk);
        foreach (var key in new[] { "ToggleButtonBorderBrush", "ToggleButtonBorderBrushPointerOver", "ToggleButtonBorderBrushPressed" }) Theme.Override(_direct.Resources, key, chrome.HeaderInkMuted);
        Theme.Override(_direct.Resources, "ToggleButtonBackground", _theme.Transparent);
    }

    /// <summary>Whether the Direct pill shows its word, for verification.</summary>
    internal bool DirectLabelShown => _direct.Visibility == Visibility.Visible && _directLabel.Visibility == Visibility.Visible;

    /// <summary>Whether the Direct switch shows that SicTerm's tools did not connect, for verification.</summary>
    internal bool DirectToolsWarningShown => _teamBadges?.DirectShown == true && _directWarning.Visibility == Visibility.Visible;

    /// <summary>The parts drawn quieter by fading, for a theme that fades more or less.</summary>
    internal void RefreshFaded() => RenderTeamChrome();

    /// <summary>
    /// The team parts drawn in the tab's inks now: the spine (accent for a lead and a sub-agent its lead directs, danger while
    /// one waits on the user, warning while the user has it, neutral once it exited, none otherwise), the Lead · N chip and
    /// its pips, an orphan's muted role, the Direct switch's ink and words, and the header dot. Run by ShowTeam and Rechrome.
    /// </summary>
    private void RenderTeamChrome()
    {
        var spine = _teamBadges?.Spine ?? SpineState.None;
        _teamSpine.Background = spine switch
        {
            SpineState.Lead or SpineState.Follower => _theme.Accent,
            SpineState.Blocked => _chrome.HeaderDanger,
            SpineState.TakenOver => _chrome.HeaderWarning,
            SpineState.Exited => _theme.Neutral,
            _ => null
        };
        _teamSpine.Visibility = _teamSpine.Background is null ? Visibility.Collapsed : Visibility.Visible;
        var orphaned = spine == SpineState.Orphaned;
        ((TextBlock)_teamRole.Child).Foreground = orphaned ? _chrome.HeaderInkMuted : _chrome.HeaderInk;
        _teamRole.BorderBrush = _chrome.HeaderInkMuted;
        _teamRole.Opacity = orphaned ? _theme.Faded(0.75) : 1;
        _teamState.BorderBrush = orphaned ? _chrome.HeaderInkMuted : _chrome.HeaderWarning;
        ((TextBlock)_teamState.Child).Foreground = orphaned ? _chrome.HeaderInk : _chrome.SelectedInk;
        ToolTipService.SetToolTip(_teamRole, NotJoinedTip ?? "The role its lead gave this sub-agent");
        ToolTipService.SetToolTip(_teamState, NotJoinedTip ?? "The sub-agent's place in its team");
        var pips = spine == SpineState.Lead ? _teamBadges?.Pips : null;
        _leadWanted = pips is not null;
        _leadMore = pips is { More: > 0 };
        if (pips is not null)
        {
            _leadChipText.Text = TeamSpine.LeadLabel(pips.Total);
            _leadChipText.Foreground = _chrome.SelectedInk;
            _leadChip.BorderBrush = _theme.Accent;
            _leadPips.Children.Clear();
            foreach (var pip in pips.Shown)
            {
                var mark = new StatusMarkView(_theme.Sizes.PipSlot, _theme.Sizes.PipDot, _theme.Sizes.PipSlot);
                mark.Show(PipMark(pip), _chrome.HeaderMarks);
                _leadPips.Children.Add(mark);
            }
            _leadChipMore.Text = pips.MoreText;
            _leadChipMore.Foreground = _chrome.HeaderInkMuted;
            var counts = string.Join(", ", pips.Shown.GroupBy(pip => pip).Select(group => group.Count() + " " + TeamSpine.Words(group.Key).ToLowerInvariant())
                .Concat(pips.Ready > 0 ? [pips.Ready + " " + TeamSpine.Words(PipState.Ready).ToLowerInvariant()] : []));
            var words = TeamSpine.LeadLabel(pips.Total) + (counts.Length > 0 ? ": " + counts : "") + (pips.More > 0 ? ", " + pips.More + " more" : "");
            AutomationProperties.SetName(_leadChip, words);
            ToolTipService.SetToolTip(_leadChip, words + ". Click for the roster.");
        }
        // Unchecked, the tab's inks (a moved pane takes its new tab's); checked, the accent from the overrides set once.
        OverrideDirectInks(_chrome);
        var toolsMissing = _teamBadges?.ToolsMissing == true;
        _directWarning.Visibility = toolsMissing ? Visibility.Visible : Visibility.Collapsed;
        _directWarning.Foreground = _chrome.HeaderWarning;
        var directWords = _direct.IsChecked == true ? "Direct sub-agents (On)" : "Direct sub-agents (Off)";
        ToolTipService.SetToolTip(_direct, toolsMissing ? directWords + ". " + TeamToolsCheck.MissingText : directWords);
        AutomationProperties.SetName(_direct, toolsMissing ? "Direct sub-agents. " + TeamToolsCheck.MissingText : "Direct sub-agents");
        RenderTeamRole();
        RefreshStatusMark();
        FitHeader();
    }

    /// <summary>The sub-agent's role and its state in the team, each in a badge of its own (<see cref="TabLabels.TeamWords"/>).</summary>
    private void RenderTeamRole()
    {
        var (role, state) = _teamBadges is { } badges ? TabLabels.TeamWords(badges.Role, Label, badges.Spine == SpineState.Orphaned) : (null, null);
        ((TextBlock)_teamRole.Child).Text = role ?? "";
        ((TextBlock)_teamState.Child).Text = state ?? "";
    }

    /// <summary>A sub-agent's pip on its lead's chip, in the marks a session has: the ring while it works, yellow while the user has it, red while it waits or once it failed, hollow once it exited.</summary>
    private static StatusMark PipMark(PipState pip) => pip switch
    {
        PipState.Blocked or PipState.Failed => StatusMark.NeedsYou,
        PipState.TakenOver => StatusMark.YourTurn,
        PipState.Exited => StatusMark.NotRunning,
        PipState.Working => StatusMark.Working,
        _ => StatusMark.None
    };

    /// <summary>The spine's state, its fill, and the Lead · N chip's words and pip count, for verification.</summary>
    internal (SpineState Spine, Brush? Fill, string Chip, int Pips, string More) SpineShown =>
        (_teamBadges?.Spine ?? SpineState.None, _teamSpine.Visibility == Visibility.Visible ? _teamSpine.Background : null,
         _leadWanted ? _leadChipText.Text : "", _leadWanted ? _leadPips.Children.Count : 0, _leadChipMore.Text);

    /// <summary>The header's Direct switch clicked, for verification: it flips, then says so, as a click does.</summary>
    internal void ClickDirect()
    {
        _direct.IsChecked = _direct.IsChecked != true;
        DirectToggled?.Invoke(this, _direct.IsChecked == true);
    }

    /// <summary>The header's Take over / Hand back button clicked, for verification.</summary>
    internal void ClickTeamControl() => new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(_teamControl).Invoke();

    /// <summary>What the header has to say of agent teams, whether or not it has the room for all of it (<see cref="HeaderShows"/>).</summary>
    internal (bool Shown, bool DirectShown, bool DirectOn, string Role, string Model, string Control, string Waiting) TeamShown =>
        (_teamBadges is not null, _teamBadges?.DirectShown == true, _direct.IsChecked == true,
         string.Join(" · ", new[] { Words(_teamRole), Words(_teamState) }.Where(words => words.Length > 0)), _teamModelWanted ? Words(_teamModel) : "",
         _teamBadges?.UserHasControl is null ? "" : _teamControlText.Text, Words(_teamWaiting));

    /// <summary>Why the pane is not joined to its lead, for the tooltips of its role and its state, in a narrow header for the mark and the menu, and for its row and its hover card; null for one that is.</summary>
    internal string? NotJoinedTip => _teamBadges is { Spine: SpineState.Orphaned } badges ? TeamRejoin.Tip(badges.NotJoined ?? "its lead was closed") : null;

    /// <summary>The same as the tooltips have it, for verification; null when it does not.</summary>
    internal string? NotJoinedShown => _teamBadges?.Spine == SpineState.Orphaned ? ToolTipService.GetToolTip(_teamState) as string : null;

    /// <summary>The role the header is given, whether or not it has room to show it (HeaderFit), for verification; empty with no badges.</summary>
    internal string TeamRoleGiven => _teamBadges?.Role ?? "";

    /// <summary>
    /// The name the pane goes by, by the title ladder: its conversation's local name or its own, given by hand; a sub-agent's role,
    /// and a title its agent gave in its history, both of which are its saved title (MainWindow.AutoTitles.cs); then, with
    /// Settings → Layout → Auto-name sessions on, the title its agent set on its terminal (<see cref="LiveName"/>); then a title
    /// from its history made from the first request, its polite opening trimmed; and else the title SicTerm made, agent and
    /// folder (<see cref="TabLabels.PaneName"/>).
    /// </summary>
    internal string DisplayName => TabLabels.PaneName(Descriptor, _preferences.ConversationNames,
        _preferences.AutoNameSessions && !LiveTitleSuppressed ? LiveTitle.Adopted : null);

    /// <summary>The terminal titles the pane's agent sets, fenced; held in memory only, never saved.</summary>
    internal LiveTitleFence LiveTitle { get; }

    /// <summary>Set while the pane is an active sub-agent, whose role names it and whose terminal title is not listened to.</summary>
    internal bool LiveTitleSuppressed { get; set; }

    /// <summary>Whether the pane has a name given by hand: its own, or its conversation's local name.</summary>
    internal bool HasCustomName => Descriptor.CustomTitle is not null
        || Descriptor.SessionId is { } id && _preferences.ConversationNames.ContainsKey(TabLabels.Key(Descriptor.AgentId, id));

    /// <summary>
    /// The live terminal title the pane goes by: adopted by the fence, with Auto-name sessions on, while nothing above it in the
    /// ladder names the pane (no name by hand, not a sub-agent, no title its agent gave in its history: the saved title still the
    /// one SicTerm made, or one made from the first request, which a live title stands over); null otherwise.
    /// </summary>
    internal string? LiveName => _preferences.AutoNameSessions && !LiveTitleSuppressed && LiveTitle.Adopted is { } live && !HasCustomName
        && AwaitsAgentTitle ? live : null;

    /// <summary>Whether the pane's saved title is no agent's own: the one SicTerm made, a placeholder, or one made from the first request.</summary>
    internal bool AwaitsAgentTitle => TabLabels.AwaitsAgentTitle(Descriptor);

    /// <summary>The name as the header shows it: without the harness name, which the agent tile beside it already says.</summary>
    internal string Label => TabLabels.WithoutAgentName(DisplayName);

    /// <summary>Re-reads the name after a rename, a link, or a change to the conversation's local name.</summary>
    internal void RefreshName()
    {
        var label = Label;
        if (_name.Text != label) _name.Text = label;
        // The folder rides along, since a narrow pane shows the name alone.
        ToolTipService.SetToolTip(_name, DisplayName + "\n" + Descriptor.WorkingDirectory + "\nDouble-click to rename this pane (F2)");
        AutomationProperties.SetName(_name, "Pane name: " + DisplayName);
        // The title may have become the role, or stopped being it.
        RenderTeamRole();
        FitHeader();
    }

    /// <summary>A split item for the split button's flyout and for the pane's right-click menu, with the direction's shortcut.</summary>
    private MenuFlyoutItem SplitItem(PaneSplit direction)
    {
        var columns = direction == PaneSplit.Columns;
        var item = Theme.SplitMenuItem(direction);
        ToolTipService.SetToolTip(item, columns ? "A new session to the right of this pane, in the same tab" : "A new session below this pane, in the same tab");
        item.Click += (_, _) => SplitRequested?.Invoke(this, direction);
        return item;
    }

    /// <summary>The Keep panes even toggle for the split button's flyout and the pane's right-click menu: the tab's choice, which the window keeps (docs/decisions/keep-panes-even.md).</summary>
    private ToggleMenuFlyoutItem KeepEvenItem()
    {
        var item = new ToggleMenuFlyoutItem { Text = "Keep panes even", IsChecked = KeepEven };
        ToolTipService.SetToolTip(item, Theme.KeepEvenTip);
        item.Click += (_, _) => KeepEvenRequested?.Invoke(this, item.IsChecked);
        return item;
    }

    /// <summary>A direction the pane has no room for is offered greyed, so the refusal is seen before the click.</summary>
    private void RefreshSplitItems(MenuFlyoutItem right, MenuFlyoutItem down)
    {
        right.IsEnabled = CanSplit && FitsSplit(PaneSplit.Columns);
        down.IsEnabled = CanSplit && FitsSplit(PaneSplit.Rows);
    }

    /// <summary>Turns the header's name into a text box in place. Enter or clicking away saves, Esc cancels.</summary>
    internal void BeginRename()
    {
        if (Editor is { } open) { open.Focus(FocusState.Programmatic); return; }
        // Exactly the header's height less its rule, so renaming does not move the terminal.
        var editor = InlineRename.Editor(_theme, Label, Math.Max(22, _header.ActualHeight - 2), _theme.Sizes.HeaderTitle, 320, "Pane name", EndRenameAsync);
        editor.HorizontalAlignment = HorizontalAlignment.Left;
        Editor = editor;
        // A focus still waiting for the pane to load must not take the keyboard from the editor.
        CancelFocus();
        _name.Visibility = _path.Visibility = Visibility.Collapsed;
        // A narrow header gives the box the room of all beside it while it is open.
        if (_titleArea.ActualWidth < editor.MinWidth) _info.Visibility = _actions.Visibility = Visibility.Collapsed;
        SetColumnSpan(editor, 2);
        _titleArea.Children.Add(editor);
    }

    /// <summary>Closes the in-place editor. Only a keyboard finish hands focus back to the terminal; clicking away leaves focus where the click put it.</summary>
    internal async Task EndRenameAsync(bool commit, bool refocus)
    {
        if (Editor is not { } editor) return;
        Editor = null;
        var name = editor.Text.Trim();
        _titleArea.Children.Remove(editor);
        _name.Visibility = _path.Visibility = _info.Visibility = _actions.Visibility = Visibility.Visible;
        _lastFit = null;
        FitHeader();
        // The window reports what went wrong; a failure here must not escape an event handler.
        if (commit && name.Length > 0 && name != Label) await _rename(this, name);
        if (refocus && IsRunning && Terminal is { } terminal) _ = ReturnKeyboardAsync(terminal);
    }

    /// <summary>
    /// Lays the header, the find bar and the terminal from the top down, or the other way up (<see cref="HeaderAtBottom"/>): the
    /// header's rule on its side towards the terminal, and the split menu opening away from the window's edge.
    /// </summary>
    private void PlaceHeader()
    {
        var bottom = _headerAtBottom;
        RowDefinitions[0].Height = bottom ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        RowDefinitions[2].Height = bottom ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        SetRow(_header, bottom ? 2 : 0);
        PlaceFrame();
        _header.BorderThickness = bottom ? new Thickness(0, 1, 0, 0) : new Thickness(0, 0, 0, 1);
        if (_splitButton.Flyout is MenuFlyout splits) splits.Placement = bottom ? FlyoutPlacementMode.Top : FlyoutPlacementMode.Bottom;
    }

    /// <summary>
    /// The terminal's place, beside the find bar's row; and over that row too while an app view covers both (<see cref="CoverFind"/>), with the terminal kept out of it,
    /// so that its size does not change.
    /// </summary>
    private void PlaceFrame()
    {
        var find = _findCovered ? RowDefinitions[1].ActualHeight : 0;
        SetRow(_frame, _headerAtBottom ? 0 : _findCovered ? 1 : 2);
        SetRowSpan(_frame, _findCovered ? 2 : 1);
        _views.TerminalInset = _headerAtBottom ? new Thickness(0, 0, 0, find) : new Thickness(0, find, 0, 0);
    }

    /// <summary>
    /// Draws the border, <see cref="RingWidth"/> wide in <see cref="RingColor"/> or the theme's accent, that marks the pane
    /// receiving keyboard input; <paramref name="faint"/> draws it at a third of its strength, for a pane that keeps its place as
    /// the active one while the keyboard is elsewhere (the tab strip).
    /// </summary>
    internal void SetActive(bool active, bool faint = false)
    {
        _ring.Color = active ? Highlight : Microsoft.UI.Colors.Transparent;
        _ringLine.Opacity = _coverLine.Opacity = active && faint ? FaintRing : 1;
    }

    /// <summary>Whether the zoom's cover is over the pane, opaque or fading.</summary>
    internal bool Covered => _covered.Shown;

    /// <summary>Whether the cover hides the pane whole, and in the terminal's own color, for verification.</summary>
    internal bool CoveredWhole => _covered is { Shown: true, Fading: false } && _cover is { Visibility: Visibility.Visible, Opacity: 1, IsHitTestVisible: false }
        && ReferenceEquals(Children[^1], _cover) && _cover.ActualWidth >= ActualWidth - 1 && _cover.ActualHeight >= ActualHeight - 1
        && _cover.Background is Microsoft.UI.Xaml.Media.SolidColorBrush { Color.A: 255 } fill && ReferenceEquals(fill, Terminal?.SolidBackground ?? _theme.Terminal);

    /// <summary>Whether nothing of the cover is left, for verification.</summary>
    internal bool Uncovered => !_covered.Shown && _coverFade is null && _cover.Visibility == Visibility.Collapsed;

    /// <summary>
    /// Covers the whole pane at once and opaque, before the zoom draws it anywhere but in its place: in the background its
    /// terminal shows, a program's own included, or the theme's in a pane not running, each by the brush that follows it.
    /// </summary>
    internal void Cover()
    {
        _covered.Show();
        _cover.Background = Terminal?.SolidBackground ?? _theme.Terminal;
        StopCoverFade();
        _cover.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Fades the cover away, the pane being in its place, and does not wait for the agent to have drawn again. The window may be
    /// hidden meanwhile, when no animation ends: a timer then takes the cover away.
    /// </summary>
    internal void FadeCover()
    {
        if (_covered.Fade() is not { } number) return;
        if (!IsLoaded) { ClearCover(); return; }
        var motion = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation { From = 1, To = 0, Duration = new Duration(Sic.Core.Appearance.PaneCover.FadeTime) };
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(motion, _cover);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(motion, "Opacity");
        var fade = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        fade.Children.Add(motion);
        fade.Completed += (_, _) => EndCoverFade(number);
        _coverFade = fade;
        fade.Begin();
        _ = LimitCoverFadeAsync(number);
    }

    private async Task LimitCoverFadeAsync(int number)
    {
        await Task.Delay(Sic.Core.Appearance.PaneCover.FadeLimit);
        EndCoverFade(number);
    }

    private void EndCoverFade(int number) { if (_covered.End(number)) HideCover(); }

    /// <summary>Takes the cover away at once: the pane is tiled anew, leaves the tab or is not seen.</summary>
    internal void ClearCover()
    {
        if (!_covered.Shown) return;
        _covered.Clear();
        HideCover();
    }

    // Collapsed before the fade is stopped, which puts the cover back to opaque.
    private void HideCover()
    {
        _cover.Visibility = Visibility.Collapsed;
        StopCoverFade();
    }

    private void StopCoverFade()
    {
        _coverFade?.Stop();
        _coverFade = null;
        _cover.Opacity = 1;
    }

    private const double FaintRing = 0.35;

    /// <summary>Whether the border is drawn faint (<see cref="SetActive"/>), for verification.</summary>
    internal bool RingFaint => _ringLine.Opacity < 1;

    /// <summary>The border's color when one is chosen (Settings → Highlight color); null for the theme's accent. Shown by the next <see cref="SetActive"/>.</summary>
    internal Windows.UI.Color? RingColor { get; set; }

    /// <summary>The accent border's width in DIPs (Settings → Session Indicator Width, <see cref="PaneBorder"/>).</summary>
    internal double RingWidth
    {
        get => _ringLine.BorderThickness.Left;
        set => _ringLine.BorderThickness = _coverLine.BorderThickness = new Thickness(value);
    }

    /// <summary>The accent border itself, for verification.</summary>
    internal Border RingLine => _ringLine;

    /// <summary>
    /// Takes another tab's paint, for a pane moved into that tab: the header's fill and every ink on it are that tab's live
    /// brushes from here on, so the header follows the tab's color and selection as the tab's other panes do.
    /// </summary>
    internal void Rechrome(TabPaint chrome)
    {
        _chrome = chrome;
        _header.Background = chrome.Selected;
        _header.BorderBrush = Seam;
        _name.Foreground = chrome.SelectedInk;
        _path.Foreground = chrome.HeaderInk;
        _state.Foreground = chrome.HeaderInkMuted;
        _contextTrack.Background = chrome.HeaderInkMuted;
        _contextText.Foreground = chrome.HeaderInkMuted;
        _contextModel.Foreground = chrome.HeaderInk;
        _contextVerified.Foreground = chrome.HeaderSuccess;
        foreach (var badge in new[] { _teamRole, _teamMode, _teamModel, _consultRole, _consultMode }) { badge.BorderBrush = chrome.HeaderInkMuted; ((TextBlock)badge.Child).Foreground = chrome.HeaderInk; }
        if (_hostBadge is { } on) { on.BorderBrush = chrome.HeaderInkMuted; ((TextBlock)on.Child).Foreground = chrome.HeaderInk; }
        _teamWaiting.BorderBrush = chrome.HeaderDanger; ((TextBlock)_teamWaiting.Child).Foreground = chrome.SelectedInk;
        PaintYolo();
        PaintCompactions();
        RenderTeamChrome();
        RefreshStatusMark();
        foreach (var button in _tools.Children.Concat(_actions.Children).OfType<Button>()) if (button.Content is FontIcon icon) icon.Foreground = chrome.HeaderInk;
        RenderPin();
        // The dot's running and starting brushes are the tab's too, and the context meter's fill.
        SetStatus(Status, _state.Text);
        PaintAlert(HeaderFit.IsError(_state.Text));
        // Shown again in the theme's colors: no news of the conversation.
        ShowContext(Context, sample: true);
    }

    /// <summary>What the meter's tooltip says of a lead's conversation below its reading; null for nothing. Set as a reading comes in (<see cref="ContextRead"/>).</summary>
    internal string? ContextNote { get; set; }

    /// <summary>The meter's width; its fill is the share of the context window used.</summary>
    private const double ContextMeterWidth = 30;

    /// <summary>The context reading the header shows, or null while it shows none.</summary>
    internal ContextReading? Context { get; private set; }
    /// <summary>The reads of it under way: whatever is shown makes those that began before it late.</summary>
    internal ReadingOrder ContextReads { get; } = new();

    /// <summary>Shows what the read <paramref name="number"/> of <see cref="ContextReads"/> found, unless something newer is shown.</summary>
    internal void ShowContextRead(ContextReading? reading, long number)
    {
        if (!ContextReads.IsLate(number)) ShowContext(reading, number: number);
    }
    /// <summary>
    /// The Claude Code process the pane's session reports from (<see cref="PaneOrigin"/>), learned from its first reading and
    /// forgotten when the pane starts again; a reading of another session from this process moves the pane to it. Replacing one
    /// already known with another raises <see cref="IdentityChanged"/>.
    /// </summary>
    internal int? AgentProcess
    {
        get => _agentProcess;
        set
        {
            var was = _agentProcess;
            _agentProcess = value;
            if (was is not null && value is not null && was != value) IdentityChanged?.Invoke(this);
        }
    }
    private int? _agentProcess;

    /// <summary>
    /// The pane's session (<see cref="SavedPane.SessionId"/>) changed, however it changed (linked by hand or found, followed, bound
    /// anew), or its known agent process was replaced by another: raised synchronously, before anything else reads the new one.
    /// </summary>
    internal event Action<SessionPane>? IdentityChanged;
    /// <summary>Whether the header has a context to show, for verification.</summary>
    internal bool ContextShown => _contextWanted;
    /// <summary>The share the header says, for verification.</summary>
    internal string ContextText => _contextText.Text;
    /// <summary>The model the header names, for verification; empty when it names none.</summary>
    internal string ContextModelText => _contextModel.Text;
    /// <summary>Whether it has a share, which the meter draws, for verification.</summary>
    internal bool ContextMeterShown => _contextMeterWanted;
    /// <summary>The meter's fill brush, for verification.</summary>
    internal Microsoft.UI.Xaml.Media.Brush? ContextFill => _contextFill.Background;
    /// <summary>The words behind the meter (its tooltip), for verification.</summary>
    internal string? ContextWords => ToolTipService.GetToolTip(_context) as string;

    /// <summary>
    /// Shows the session's model and how full its context window is (<see cref="ContextWindow"/>): the model's name with its effort, then the
    /// meter's fill at the share used, green with room to spare, amber from <see cref="ContextWindow.FillingPercent"/> and red
    /// from <see cref="ContextWindow.NearPercent"/>, the hues the header's dots use, and the share beside it, bold when near. A
    /// reading without a share (an agent that reports no usage) shows the model alone. The tooltip adds what the header does not
    /// show: the tokens and the window's size. Null, or a reading with nothing in it, takes it all away.
    /// </summary>
    /// <param name="sample">Made up for the tour, or shown again: no news of the conversation.</param>
    /// <param name="number">The read it is from (<see cref="ShowContextRead"/>); null for what was not read for, as a status line's word.</param>
    internal void ShowContext(ContextReading? reading, bool sample = false, long? number = null)
    {
        if (number is { } read) ContextReads.Take(read);
        else if (!sample) ContextReads.Supersede();
        Context = reading;
        if (!sample) ContextRead?.Invoke(reading);
        _contextWanted = reading is { HasContent: true };
        if (reading is not { HasContent: true }) { RenderTeamModel(); return; }
        var model = ContextWindow.Label(reading);
        _contextModel.Text = model;
        _contextModelWanted = model.Length > 0;
        if (reading.UsedPercent is { } used)
        {
            _contextFill.Width = Math.Max(2, ContextMeterWidth * Math.Clamp(used, 0, 100) / 100);
            _contextFill.Background = reading.State switch
            {
                ContextState.Near => _theme.Danger,
                ContextState.Filling => _chrome.HeaderWarning,
                _ => _chrome.HeaderSuccess
            };
            _contextText.Text = ContextWindow.Share(reading);
            _contextText.FontWeight = new Windows.UI.Text.FontWeight { Weight = (ushort)(reading.State == ContextState.Near ? 700 : 400) };
        }
        else _contextText.Text = "";
        _contextMeterWanted = reading.UsedPercent is not null;
        var words = ContextWindow.Describe(reading) + (ContextNote is { } note ? "\n" + note : "");
        ToolTipService.SetToolTip(_context, words);
        AutomationProperties.SetName(_context, words);
        RenderTeamModel();
    }

    // ---- how often the session was compacted ----

    /// <summary>The room between the mark and the number.</summary>
    private const double CompactionsGap = 3;

    /// <summary>The count the header has; null while none is known.</summary>
    internal CompactionReading? Compactions { get; private set; }
    /// <summary>The counts under way: whatever is shown makes those that began before it late.</summary>
    internal ReadingOrder CompactionReads { get; } = new();
    private bool _compactionsWanted;

    /// <summary>Shows what the read <paramref name="number"/> of <see cref="CompactionReads"/> found, unless something newer is shown.</summary>
    internal void ShowCompactionsRead(CompactionReading reading, long number)
    {
        if (CompactionReads.Take(number)) SetCompactions(reading);
    }

    /// <summary>Shows a count that was not read for, or with null takes it away: every read under way is late.</summary>
    internal void ShowCompactions(CompactionReading? reading)
    {
        CompactionReads.Supersede();
        SetCompactions(reading);
    }

    /// <summary>Shows how often the session was compacted, once it was; nothing for an agent that does not say.</summary>
    private void SetCompactions(CompactionReading? reading)
    {
        if (Compactions == reading) return;
        Compactions = reading;
        _compactionsWanted = reading is { Supported: true, Count: > 0 };
        if (_compactionsWanted)
        {
            var count = reading!.Count;
            _compactionsText.Text = count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            _compactionsText.FontWeight = CompactionFormat.IsWarning(count) ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
            ToolTipService.SetToolTip(_compactionsBadge, CompactionFormat.Tooltip(count));
            AutomationProperties.SetName(_compactionsBadge, CompactionFormat.AccessibleName(count));
            PaintCompactions();
        }
        FitHeader();
    }

    private void PaintCompactions()
    {
        var warns = Compactions is { Supported: true } reading && CompactionFormat.IsWarning(reading.Count);
        _compactionsBadge.BorderBrush = warns ? _chrome.HeaderWarning : _chrome.HeaderInkMuted;
        _compactionsIcon.Foreground = _compactionsText.Foreground = warns ? _chrome.HeaderWarning : _chrome.HeaderInkMuted;
    }

    private TeamBadges? _teamBadges;

    /// <summary>
    /// A sub-agent's model, shown once: while the header names the session's model (ShowContext), that name, with a tick once
    /// the session has reported the model it runs; before then, the profile's model in a badge of its own.
    /// </summary>
    private void RenderTeamModel()
    {
        var model = _teamBadges?.Model;
        var headerNamesIt = _contextWanted && _contextModelWanted;
        _contextVerifiedWanted = headerNamesIt && _teamBadges is { ModelVerified: true };
        var badge = headerNamesIt || model is null ? null : (_teamBadges!.ModelVerified ? "\u2713 " : "") + model;
        _teamModelWanted = badge is not null;
        ((TextBlock)_teamModel.Child).Text = badge ?? "";
        ToolTipService.SetToolTip(_teamModel, _teamBadges is { ModelVerified: true } ? "The model the session reports it runs" : "The model the profile asks for; not yet reported by the session");
        FitHeader();
    }

    /// <summary>Whether the window's keyboard focus is on this pane or inside it.</summary>
    internal bool HoldsFocus() => FocusWithin(this);

    private bool FocusWithin(DependencyObject part)
    {
        if (XamlRoot is null) return false;
        for (var element = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject; element is not null; element = VisualTreeHelper.GetParent(element))
            if (ReferenceEquals(element, part)) return true;
        return false;
    }

    /// <summary>
    /// Gives the pane the keyboard: its terminal when it has one, running or not, else the placeholder's first control (Resume
    /// conversation or Start terminal, so Enter starts it). Keys must not stay with a pane the accent ring has left. The panes of
    /// a tab just shown rejoin the window a layout pass later, and focus given before then is lost: a tab switched to with
    /// Ctrl+1…9 left the keyboard with nothing at all. Until the pane and its terminal have loaded, the focus waits for them,
    /// unless another pane is chosen first (<see cref="CancelFocus"/>).
    /// Whoever asks, the pane that has the keyboard is the one <see cref="KeyboardFor"/> names at that moment: for a sub-agent the user did
    /// not choose, another pane, or this one holding it.
    /// </summary>
    /// <param name="named">The user named the pane: a focus that waits for it then gives way only to what is given the keyboard after this. It ends no wait since a close: what chooses the pane does (<see cref="Chosen"/>).</param>
    internal void FocusInput(bool named = false)
    {
        var (to, hold) = KeyboardFor?.Invoke(this) ?? (this, false);
        if (to != this)
        {
            CancelFocus();
            KeyboardPassed?.Invoke(to);
            to.FocusInput(named);
            return;
        }
        _keyboardWait.Ask(waits: !IsLoaded || !_views.InputLoaded, named, KeyboardTakes?.Invoke() ?? 0);
        if (FocusWanted)
        {
            // Beside a sub-agent, or held, it waits here, not on whatever loses it meanwhile, from where it would fall to the next control.
            if (IsLoaded && (hold || BesideSubAgent?.Invoke(this) == true)) HoldKeyboard();
            return;
        }
        if (hold || _keepsForStart) HoldKeyboard();
        else if (KeyboardStop(hold: false) is not { } stop) return;
        else if (_views.Terminal is not null) _ = _views.FocusInputAsync();
        else stop.Focus(FocusState.Keyboard);
    }

    /// <summary>
    /// The terminal's browser has the keyboard and is taken out for a moment: the pane keeps it until the browser is back (<see cref="FocusWhenLoaded"/>), unless it goes
    /// elsewhere meanwhile. A pane that is closing, or that the keyboard goes on from, as with the zoom, is given nothing back. Where another is the active one only
    /// since a press on its header, it goes back to this one.
    /// </summary>
    private void KeepForBrowser()
    {
        if (CloseDecided?.Invoke(this) == true || KeyboardGoesOn?.Invoke(this) == true) return;
        if (IsInAnotherPane?.Invoke(this, false) == true) { Choice.Return(); _keyboardReturns = true; }
        _keyboardWait.Ask(waits: true, named: true, KeyboardTakes?.Invoke() ?? 0, returns: true);
        HoldKeyboard();
    }

    /// <summary>
    /// Gives <paramref name="terminal"/> back the keyboard that a menu, the find bar or a name box had, or a paste may have moved; another
    /// pane has it, or this one holds it, when the pane is a sub-agent the user did not choose (<see cref="FocusInput"/>).
    /// </summary>
    internal Task ReturnKeyboardAsync(TerminalView terminal)
    {
        if ((KeyboardFor?.Invoke(this) ?? (this, false)) == (this, false)) return ReferenceEquals(_views.Terminal, terminal) ? _views.FocusInputAsync() : terminal.FocusInputAsync();
        FocusInput();
        return Task.CompletedTask;
    }

    /// <summary>
    /// A press in the pane, on <paramref name="on"/>, that a control took for itself when <paramref name="handled"/>. One on a sub-agent's
    /// notice (its words, a button, its scroll bar) is no choice of the sub-agent: the keyboard and the tab's active pane stay as they are,
    /// or what is typed on would take it over from its lead.
    /// </summary>
    internal void TakePress(DependencyObject? on, bool handled)
    {
        if (on is not null && OnNotice(on) && IsSubAgent?.Invoke(this) == true) return;
        var held = Handover.Waits;
        Choice.Chosen = true;
        // Only there does it enter the pane: one on the header, for its menu, a new name or a button, or on the find bar leaves a wait as it was.
        if (on is not null && SendsKeysFrom(on)) { Handover.End(); TakeKeyboardAfterPress(); }
        // A control that took the press takes the keyboard itself.
        if (held && !handled && KeyboardWaits) FocusInput();
        if (!handled) Selected?.Invoke(this, true);
    }

    /// <summary>The user pressed the pointer in the terminal or the placeholder of a sub-agent, which now may have the keyboard; any other pane has it already.</summary>
    private void TakeKeyboardAfterPress()
    {
        if (IsSubAgent?.Invoke(this) == true && !HoldsKeys()) FocusInput();
    }

    /// <summary>
    /// Whether the user gave this pane the keyboard: a press in it, a key or a command that names it, or a resume of it alone. It stands
    /// until another pane of the tab is the active one (MainWindow.SetActivePane) or the pane is started by anything else. Only a sub-agent needs it.
    /// </summary>
    internal bool Chosen { get => Choice.Chosen; set { Choice.Chosen = value; if (value) Handover.End(); } }

    /// <summary>Whether the pane holds the keyboard since a close the user did not ask for brought it here (MainWindow.BringKeyboard).</summary>
    internal KeyboardHandover Handover { get; } = new();

    /// <summary>The choice itself, with how it stood when the user last left the pane: going back to a sub-agent gives it the keyboard only then (MainWindow.PaneSwitcher.cs).</summary>
    internal Sic.Core.Teams.KeyboardChoice Choice { get; } = new();

    /// <summary>
    /// This open pane, for as long as it is open and in whatever tab. The saved id is not it: a pinned tab opened again after its panes were moved
    /// into another has panes with the ids of those.
    /// </summary>
    internal string LiveId => Controller.LiveId;

    /// <summary>Whether a start is under way, from the request on (<see cref="ResumeOnceAsync"/>).</summary>
    internal bool Starting => _starting || Resuming;

    /// <summary>Set by the window as the keyboard comes to the pane: a start gave it or let it fall here, and the user did not (MainWindow.MarkStartFocus).</summary>
    internal bool FocusedByStart { get; set; }

    /// <summary>Which pane has the keyboard when it is meant for this one, and whether that pane only holds it (MainWindow.KeyboardFor).</summary>
    internal Func<SessionPane, (SessionPane Pane, bool Hold)>? KeyboardFor { get; set; }

    /// <summary>The keyboard meant for this pane goes to that one, which is the tab's active pane from now on.</summary>
    internal event Action<SessionPane>? KeyboardPassed;

    /// <summary>Whether the pane is a sub-agent, and whether its tab has one, itself included, at the moment of asking.</summary>
    internal Func<SessionPane, bool>? IsSubAgent { get; set; }
    internal Func<SessionPane, bool>? BesideSubAgent { get; set; }

    /// <summary>What takes the focus when the pane has the keyboard: its terminal, the app view over it, or the placeholder's first control; the pane itself when it holds it. Null when there is none, or it has yet to load.</summary>
    internal UIElement? KeyboardStop(bool hold)
    {
        if (!IsLoaded) return null;
        if (hold) { IsTabStop = true; return this; }
        return _views.KeyboardStop;
    }

    /// <summary>Whether <paramref name="part"/> is in the terminal or the placeholder, where a key reaches the pane's program or starts it; not the header, its name box, the find bar or a notice over the terminal.</summary>
    internal bool SendsKeysFrom(DependencyObject part) => Under(part, _frame) && !OnNotice(part);

    /// <summary>Whether <paramref name="part"/> is in the pane's own rows over its terminal, their scroll bar included.</summary>
    private bool OnNotice(DependencyObject part) => Under(part, _noticeScroll);

    private bool Under(DependencyObject part, UIElement holder)
    {
        for (var element = part; element is not null && !ReferenceEquals(element, this); element = VisualTreeHelper.GetParent(element))
            if (ReferenceEquals(element, holder)) return true;
        return false;
    }

    /// <summary>Whether the keyboard is in the terminal or the placeholder (<see cref="SendsKeysFrom"/>).</summary>
    internal bool HoldsKeys() => XamlRoot is { } root && FocusManager.GetFocusedElement(root) is DependencyObject focused && SendsKeysFrom(focused);

    /// <summary>Keeps the keyboard on the pane itself. It can be tabbed to only while it has it.</summary>
    private void HoldKeyboard()
    {
        IsTabStop = true;
        Focus(FocusState.Programmatic);
    }

    /// <summary>Whether the keyboard waits on the pane itself (<see cref="HoldKeyboard"/>), not in anything inside it.</summary>
    internal bool KeyboardWaits => XamlRoot is { } root && ReferenceEquals(FocusManager.GetFocusedElement(root), this);

    private readonly KeyboardWait _keyboardWait = new();

    /// <summary>How many times something in the window has been given the keyboard (MainWindow.TakesKeyboard).</summary>
    internal Func<long>? KeyboardTakes { get; set; }

    /// <summary>Whether the user is in another pane or tab than this pane's (MainWindow.UserIsInAnotherPane).</summary>
    internal Func<SessionPane, bool, bool>? IsInAnotherPane { get; set; }

    /// <summary>Whether the keyboard is in another pane than this one (MainWindow.KeyboardIsInAnotherPane).</summary>
    internal Func<SessionPane, bool>? KeyboardInAnotherPane { get; set; }

    // Set while this pane, not the active one, takes back the keyboard its browser had: the focus is told of later (GotFocus), and that once is no choice of the user's.
    private bool _keyboardReturns;

    /// <summary>SicTerm gave the pane back the keyboard it had, which makes it the active one though the user did not go there.</summary>
    internal event Action<SessionPane>? KeyboardReturned;

    /// <summary>Whether the keyboard goes on from this pane as its browser is taken out (MainWindow.KeyboardGoesOnFrom).</summary>
    internal Func<SessionPane, bool>? KeyboardGoesOn { get; set; }

    /// <summary>
    /// Whether the user went elsewhere since <paramref name="since"/> (<see cref="KeyboardTakes"/>), when something they asked of this pane began: to a search box, a name box or
    /// another pane. What gives the keyboard at its end then leaves it there.
    /// </summary>
    private bool UserWentElsewhere(long since) =>
        !HoldsKeys() && !KeyboardWaits && KeyboardWait.WentElsewhere(since, KeyboardTakes?.Invoke() ?? 0, IsInAnotherPane?.Invoke(this, false) == true);

    /// <summary>How often the user went to another control, SicTerm's own menus and dialogs left out (<see cref="Sic.Core.State.KeyboardMoves"/>).</summary>
    internal Func<long>? KeyboardMoves { get; set; }

    /// <summary>Whether a menu, a dialog or a flyout has the keyboard.</summary>
    internal Func<bool>? KeyboardInPopup { get; set; }

    // The count of KeyboardMoves as the start under way was asked for, which may be long before the terminal starts; null with none asked for.
    private long? _startAsked;

    /// <summary>A start of this pane was asked for, when the user's moves (<see cref="KeyboardMoves"/>) were at <paramref name="moves"/>. Asked for again while it is under way, the later one counts.</summary>
    internal void AskStart(long moves) => _startAsked = Math.Max(_startAsked ?? moves, moves);

    /// <summary>The start asked for is over, whatever came of it.</summary>
    internal void EndAsk() => _startAsked = null;

    /// <summary>Whether the user went elsewhere since they asked for the start under way, as <see cref="UserWentElsewhere"/> says of anything else.</summary>
    /// <param name="startedAlone">They asked for this pane alone.</param>
    internal bool UserWentSinceAsked(bool startedAlone) => WentSince(_startAsked ?? KeyboardMoves?.Invoke() ?? 0, startedAlone);

    private bool WentSince(long asked, bool startedAlone) =>
        !HoldsKeys() && !KeyboardWaits && KeyboardWait.WentElsewhere(asked, KeyboardMoves?.Invoke() ?? 0, IsInAnotherPane?.Invoke(this, startedAlone) == true);

    /// <summary>
    /// The pane started while a menu or a dialog had the keyboard, which is not taken from under it: the pane has it once that has closed, unless the
    /// user went elsewhere from there.
    /// </summary>
    private async Task TakeKeyboardAfterPopupAsync(TerminalView terminal, long asked, bool startedAlone)
    {
        bool Stands() => !_disposed && !Closing && CloseDecided?.Invoke(this) != true && terminal.IsRunning && ReferenceEquals(Terminal, terminal);
        while (KeyboardInPopup?.Invoke() == true && Stands()) await Task.Delay(50);
        // What closes may give the keyboard back a moment after it let go of it.
        await Task.Delay(50);
        if (Stands() && KeyboardInPopup?.Invoke() != true && !WentSince(asked, startedAlone)) FocusInput();
    }

    /// <summary>Verification: the pane's body, for a control that comes and goes in it.</summary>
    internal Panel BodyForCheck => _frame;

    // Set from the beginning of a start beside a sub-agent until the terminal runs: the pane holds the keyboard it is given meanwhile.
    private bool _keepsForStart;

    /// <summary>Whether a focus waits for the pane, or its terminal, to load (<see cref="FocusInput"/>).</summary>
    internal bool FocusWanted => _keyboardWait.Wanted;

    /// <summary>Drops a focus still waiting for the pane to load (<see cref="FocusInput"/>): another pane has been chosen.</summary>
    internal void CancelFocus() => _keyboardWait.Cancel();

    /// <summary>
    /// A focus waiting for the pane, or its terminal, to load is given once whichever loads last has; queued, so every element
    /// loading in the same pass has loaded, and checked again then, in case another pane was chosen meanwhile.
    /// </summary>
    private void FocusWhenLoaded(object sender, RoutedEventArgs args)
    {
        if (!FocusWanted) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!FocusWanted) return;
            // Something else took the keyboard while the pane loaded (a setting, a search box, a dialog): it keeps it. So does another pane, where this one only gets it back.
            if (_keyboardWait.GivesWay(KeyboardTakes?.Invoke() ?? 0, KeyboardHeldElsewhere?.Invoke() == true, KeyboardInAnotherPane?.Invoke(this) == true)) { CancelFocus(); return; }
            FocusInput();
        });
    }

    /// <summary>Whether the keyboard is held outside the panes and the tab strip, by something given it on purpose (MainWindow.Focus.cs): a focus waiting for the pane to load then gives way.</summary>
    internal Func<bool>? KeyboardHeldElsewhere { get; set; }

    /// <summary>The warning the placeholder shows, null when none, for verification.</summary>
    internal string? PreviewWarning { get; private set; }

    /// <summary>
    /// The placeholder page for the pane's conversation. With <paramref name="loadBody"/>, <paramref name="conversation"/> is the
    /// record without its transcript: the page goes up at once with the transcript's place marked, the text is read through the
    /// loader off the UI thread and filled in when it arrives, and kept for the page's next rebuild (<see cref="RefreshPreview"/>).
    /// </summary>
    internal void ShowPreview(Conversation? conversation, string? warning = null, Func<Task<string?>>? loadBody = null)
    {
        _previewed = conversation; PreviewWarning = warning;
        // A conversation removed in its agent is read here and never resumed; one deleted from SicTerm too has nothing to read or
        // resume; one that comes back (found back, or imported again after it was deleted) is resumable again, its warning gone.
        Record = RecordFor(conversation);
        // Back in the catalog (imported again): the descriptor no longer says deleted; the caller saves the layout.
        if (conversation is not null) ForgetDeletedFromSicTerm();
        var removedNotice = HistoryMissing is ResumeSource.RemovedInAgentText or ResumeSource.RemovedFromSicTermText;
        switch (Record)
        {
            case PlaceholderRecord.MarkedRemoved when HistoryMissing is null || removedNotice: HistoryMissing = ResumeSource.RemovedInAgentText; break;
            case PlaceholderRecord.DeletedFromSicTerm: HistoryMissing = ResumeSource.RemovedFromSicTermText; break;
            case PlaceholderRecord.Active or PlaceholderRecord.Unavailable when removedNotice: HistoryMissing = null; break;
        }
        var loading = conversation is not null && loadBody is not null;
        var page = new StackPanel { Spacing = 16, Padding = new Thickness(28, 24, 28, 24), MaxWidth = 900, HorizontalAlignment = HorizontalAlignment.Left };
        // The page takes the pane's menu on a right-click, as the header does; the transcript's own text keeps its copy menu.
        page.ContextRequested += (_, args) =>
        {
            if (args.OriginalSource is TextBlock { IsTextSelectionEnabled: true }) return;
            args.Handled = true;
            ShowPaneMenu(page, args.TryGetPosition(page, out var point) ? point : null);
        };
        var head = new Grid { ColumnSpacing = 14 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var tile = _theme.AgentTile(Descriptor.AgentId, 40); tile.VerticalAlignment = VerticalAlignment.Top;
        head.Children.Add(_pageWell = new IconWell(tile));
        var titles = new StackPanel { Spacing = 4 };
        var title = _theme.Heading(DisplayName, 18); title.TextWrapping = TextWrapping.Wrap; title.TextTrimming = TextTrimming.None;
        titles.Children.Add(title);
        var again = FreshStart.BeginsAgain(Descriptor);
        var detail = again ? "New " + AgentName + " session · nothing has been saved in it yet, so Start session begins it again in this folder."
            : Descriptor.SessionId is not null ? "Saved conversation · " + AgentName + " · " + Descriptor.SessionId
            : Descriptor is { AgentId: "shell", Host: { } on } ? AgentName + " · Start terminal starts it, and " + on.Name + " if that is stopped."
            : Descriptor.AgentId == "shell" ? "A PowerShell terminal starts only when you choose Start terminal."
            : "This pane is not linked to a saved conversation. Choose Link to attach the exact session.";
        var caption = _theme.Caption(detail); caption.TextWrapping = TextWrapping.Wrap; caption.TextTrimming = TextTrimming.None;
        titles.Children.Add(caption);
        SetColumn(titles, 1); head.Children.Add(titles);
        page.Children.Add(head);

        var folder = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        folder.Children.Add(Theme.Icon("", 14, _theme.TextTertiary));
        var folderText = _theme.MonoText(SeparateCopies.Label(Descriptor.FolderKey) ?? (Descriptor.WorkingDirectory.Length > 0 ? Descriptor.WorkingDirectory : "Working folder unknown"));
        ToolTipService.SetToolTip(folderText, Descriptor.WorkingDirectory);
        folderText.TextWrapping = TextWrapping.Wrap; folderText.TextTrimming = TextTrimming.None; folderText.Foreground = _theme.Text;
        folder.Children.Add(folderText);
        page.Children.Add(folder);

        if (warning is not null)
        {
            Button? download = null;
            if (WebViewRuntime.Mentions(warning))
            {
                download = Theme.TextButton(WebViewRuntime.DownloadButton, WebViewRuntime.Page.AbsoluteUri);
                download.Click += (_, _) => RuntimeDownloadRequested?.Invoke();
            }
            page.Children.Add(Banner(_theme.Danger, "\uE7BA", warning, trailing: download));
        }
        if (HistoryMissing is { } missing && !again)
            page.Children.Add(Banner(_theme.Danger, "\uE7BA", missing.Replace(" No replacement conversation has been started.", "", StringComparison.Ordinal)
                + " Start new session here begins a new conversation in this folder under a new ID, so the missing one is left alone should its history come back.", maxWidth: 760));
        if (LimitsRefused is { } refused)
            page.Children.Add(Banner(_theme.Danger, "\uE7BA", refused + " Start new session here begins an ordinary conversation in this folder, with the agent's own settings.", maxWidth: 760));
        // Resume opens nothing for a conversation removed in its agent, so the note does not say it does.
        if (conversation is { TextIndexed: false })
            page.Children.Add(Banner(_theme.Warning, "\uE946", (conversation.TextNote ?? "Only the first message was imported.")
                + (ShowsRemovedConversation ? "" : " Resume still opens the exact conversation."), maxWidth: 760));
        var agentOff = AgentOff;
        if (agentOff)
        {
            var name = AgentName;
            // A pane saved for an agent SicTerm no longer has keeps its place, with nothing to turn on.
            if (!_preferences.Agents.Any(agent => agent.Id == Descriptor.AgentId))
                page.Children.Add(Banner(_theme.Warning, "\uE7BA", "SicTerm has no agent " + name + ", so this conversation cannot be resumed here."));
            else
            {
                var turnOn = Theme.TextButton("Turn on " + name);
                turnOn.Click += (_, _) => TurnOnAgentRequested?.Invoke(Descriptor.AgentId);
                page.Children.Add(Banner(_theme.Warning, "\uE7BA", name + " is off in Settings → Agents, so this conversation cannot be resumed until it is on.", trailing: turnOn));
            }
        }
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var starts = Descriptor.AgentId == "shell" || again;
        var label = Descriptor.AgentId == "shell" ? "Start terminal" : again ? "Start session" : "Resume conversation";
        var busy = starts ? "Starting…" : "Resuming…";
        var launch = _theme.PrimaryButton(label);
        var launchable = !agentOff && ChildLink.MayResume(Descriptor, ShowsRemovedConversation) && (starts || Descriptor.SessionId is not null || Descriptor.Team is not null);
        launch.IsEnabled = launchable;
        // The click shows at once that it was taken: nothing else changes on screen until the terminal takes the placeholder's
        // place. A placeholder rebuilt while a resume is under way (a rename, a link, a failed start) shows it busy until then.
        async Task BusyUntilAsync(Task flight)
        {
            launch.IsEnabled = false; launch.Content = busy;
            try { await flight; }
            finally { launch.IsEnabled = launchable; launch.Content = label; }
        }
        if (_resuming.Current is { } underway) _ = BusyUntilAsync(underway);
        launch.Click += async (_, _) => await BusyUntilAsync(_resume(this));
        actions.Children.Add(launch);
        if (LinkOffered)
        {
            var link = Theme.TextButton("Link saved conversation…");
            link.Click += async (_, _) => await _link(this);
            actions.Children.Add(link);
        }
        if (FreshStart.Offered(Descriptor, HistoryMissing is not null, HistoryUnreadable, LimitsRefused is not null))
        {
            var freshTip = "A new " + AgentName + " session in " + Descriptor.WorkingDirectory + ", in this pane";
            var fresh = Theme.TextButton("Start new session here", freshTip);
            // Off while the pane starts, and from the click on: a second click would give the pane another identity mid-start.
            fresh.IsEnabled = !agentOff && _resuming.Current is null;
            if (_resuming.Current is { } starting) _ = EnabledAfterAsync(fresh, starting, !agentOff);
            fresh.Click += (_, _) => { fresh.IsEnabled = false; StartNewHereRequested?.Invoke(this); };
            actions.Children.Add(fresh);
        }
        if (Descriptor.AgentId != "shell" && Descriptor.SessionId is not null && !again && !ShowsRemovedConversation)
        {
            var copyReply = Theme.TextButton("Copy last reply", "The agent's last finished reply, from its own record of the conversation. Nothing is resumed.");
            copyReply.Click += (_, _) => CopyReplyRequested?.Invoke(this);
            actions.Children.Add(copyReply);
        }
        page.Children.Add(actions);
        page.Children.Add(_theme.Divider());

        var body = loading ? "Loading transcript…" : conversation?.Body ?? RemovedConversations.NoTranscriptText(Descriptor, HistoryMissing is not null, _preferences.Agents);
        if (body.Length > 0)
        {
            page.Children.Add(_theme.Eyebrow(conversation is { TextIndexed: false } ? "First message" : "Transcript"));
            var transcript = new TextBlock { Text = Bounded(body), IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap, Foreground = _theme.Text, FontFamily = Theme.Body, LineHeight = 20 }.Sized(13);
            page.Children.Add(transcript);
            if (loading) _ = FillTranscriptAsync(conversation!, transcript, loadBody!);
        }
        _views.ShowPreview(new ScrollViewer { Content = page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Background = _theme.PaneFill, Padding = new Thickness(0, _noticeScroll.ActualHeight, 0, 0) });
        // The terminal has gone, after a start that failed too, and with it the app view: nothing is read for it from here on.
        RefreshAppView();
    }

    /// <summary>A notice on the placeholder page: an icon in the given ink, the text beside it, and a control after the text when one is given, all inside a bordered band.</summary>
    private Border Banner(Microsoft.UI.Xaml.Media.Brush edge, string glyph, string message, double? maxWidth = null, FrameworkElement? trailing = null)
    {
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var icon = Theme.Icon(glyph, 14, edge); icon.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(icon);
        var text = _theme.BodyText(message, 13);
        text.TextWrapping = TextWrapping.Wrap; text.TextTrimming = TextTrimming.None; text.VerticalAlignment = VerticalAlignment.Center;
        if (maxWidth is { } width) text.MaxWidth = width;
        SetColumn(text, 1); row.Children.Add(text);
        if (trailing is not null)
        {
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            SetColumn(trailing, 2); row.Children.Add(trailing);
        }
        return new Border { Background = _theme.Layer, BorderBrush = edge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 8, trailing is null ? 12 : 8, 8), Child = row };
    }

    /// <summary>
    /// Says something of the running shell's host over its terminal: that the bridge to it is lost, with Reconnect while
    /// <paramref name="reconnect"/> is given. A null <paramref name="message"/> takes it away.
    /// </summary>
    internal void ShowHostNotice(string? message, Func<Task>? reconnect)
    {
        if (message is null)
        {
            if (_hostNotice.Content is null) return;
            _hostNotice.Content = null; _hostNotice.Visibility = Visibility.Collapsed;
            return;
        }
        var button = Theme.TextButton("Reconnect");
        button.IsEnabled = reconnect is not null;
        button.Click += async (_, _) => { button.IsEnabled = false; try { await reconnect!(); } finally { button.IsEnabled = true; } };
        var banner = Banner(_theme.Warning, "\uE7BA", message, trailing: button);
        banner.CornerRadius = new CornerRadius(0); banner.BorderThickness = new Thickness(0, 0, 0, 1);
        _hostNotice.Content = banner; _hostNotice.Visibility = Visibility.Visible;
    }

    /// <summary>How much of a transcript the placeholder page shows; the loader reads one character more, to know whether it was cut (MainWindow.ShowSavedPreview).</summary>
    internal const int TranscriptPreviewLimit = 120000;

    private static string Bounded(string body) =>
        body.Length > TranscriptPreviewLimit ? body[..TranscriptPreviewLimit] + "\n\n[Preview limited to 120,000 characters; the full imported text remains searchable.]" : body;

    /// <summary>Fills the transcript in once read. A page replaced meanwhile (a rename, a link, the terminal) is left to its own copy.</summary>
    private async Task FillTranscriptAsync(Conversation shown, TextBlock transcript, Func<Task<string?>> loadBody)
    {
        string? body;
        try { body = await loadBody(); }
        catch (Exception exception) { body = "The saved transcript could not be read: " + exception.Message; }
        if (!ReferenceEquals(_previewed, shown)) return;
        _previewed = shown with { Body = body ?? "" };
        // The page may have been rebuilt from the record alone in the meantime (an agent switch at launch); it is built again with the text.
        if (_views.Page is { Content: StackPanel page } && page.Children.Contains(transcript)) transcript.Text = Bounded(body ?? "");
        else RefreshPreview();
    }

    /// <summary>
    /// Runs <paramref name="resume"/>, or, while a resume of this pane is already under way, waits for that one instead. The
    /// start is held as in flight from the request, not only from <see cref="StartAsync"/>: a resume first checks the saved
    /// history, and a second request made meanwhile (a double-click on Resume, or Resume and then a double-click on the
    /// conversation in Sessions) passed the same checks and reached the pane as a second start, refused with a notice.
    /// </summary>
    internal Task<bool> ResumeOnceAsync(Func<Task<bool>> resume) => _resuming.RunAsync(resume);

    /// <summary>Why nothing starts in the pane's folder now, as while it is being removed; null when it may. Every start asks it, whoever's it is.</summary>
    internal Func<SavedPane, string?>? FolderProblem { get; init; }

    /// <summary>
    /// Starts a terminal for <paramref name="origin"/>. A pane that is running, or still starting for an earlier request,
    /// refuses with <see cref="PaneStartedException"/>. A second start used to be let through while the first waited for its
    /// page to load, because nothing runs yet at that point, and it disposed the first request's terminal under it. A start
    /// that fails before its process runs takes its empty terminal away again and puts back the saved conversation, with
    /// what went wrong and the button to try again.
    /// </summary>
    /// <param name="takeKeyboard">
    /// False for a start that leaves the keyboard where it is: in this pane, when it had it, unless it is a sub-agent, whose choice by the
    /// user ends with such a start. A sub-agent has the keyboard it was given when it was asked for, and takes none as it starts.
    /// </param>
    internal async Task StartAsync(TerminalLaunchRequest request, StartRequest origin, Func<bool>? mayStart = null, (int Columns, int Rows)? headless = null, Func<TerminalView?>? takeSpare = null,
        CancellationToken cancellationToken = default, Func<string?>? refusal = null, bool takeKeyboard = true)
    {
        if (IsRunning || _starting)
            throw new PaneStartedException(CurrentStart ?? new StartRequest("an earlier start", DateTimeOffset.UtcNow), IsRunning, Terminal?.ProcessId, Terminal?.ProcessStartedAt);
        // Before anything is made for it, and before the folder is asked about: the start of a pane that closed meanwhile ends without a word.
        Controller.RequireOpen(!_disposed && !Closing && mayStart?.Invoke() != false, request.Run);
        if (FolderProblem?.Invoke(Descriptor) is { } folderProblem)
        {
            // Refused before it began: the run it was prepared as is not left reserved.
            if (request.Run is { } prepared) AbandonRun(prepared);
            throw new InvalidOperationException(folderProblem);
        }
        _starting = true;
        // From here on, before anything is waited for, what was asked of the run before is of that one alone, should this start come to nothing too.
        // One prepared with something made for it is the run it was made under.
        var run = Controller.BeginRun(request.Run);
        var began = false;
        CurrentStart = origin;
        Choice.Start(asked: takeKeyboard);
        // Beside a sub-agent: what has the keyboard here, the placeholder's button or the terminal that exited, is about to go, and the
        // keyboard would fall to the next control. It waits on the pane itself, and goes to the terminal once that runs, unless it has
        // gone elsewhere meanwhile. The header's name box and the find bar stay, and keep it.
        _keepsForStart = BesideSubAgent?.Invoke(this) == true;
        if (_keepsForStart && HoldsKeys()) FocusInput();
        // In any other tab too it waits here, where nothing that goes lets it fall.
        var unasked = _startAsked is null;
        if (unasked) AskStart(KeyboardMoves?.Invoke() ?? 0);
        if (!_keepsForStart && takeKeyboard && HoldsKeys()) HoldKeyboard();
        // The tool started, which may differ from the pane's agent id for an agent the user defined to start one (AgentDefinition.ToolId).
        _launchedTool = request.Tool;
        _runsYolo = Descriptor.StartsYolo;
        var tool = request.Tool ?? AgentTool;
        AgentProcess = null;
        Proof.Began(tool, Descriptor.SessionId, DateTimeOffset.UtcNow);
        // A Claude Code or Antigravity pane's ID reaches the status line helper, so a reading names the pane it came from
        // (PaneOrigin); any other pane takes the variable away, should SicTerm itself have been started from a pane.
        // A pane given SicTerm's team tools gets its ID whatever its agent, with the pipe and its token (MainWindow.Teams.cs).
        var environment = new Dictionary<string, string?>(request.Environment ?? new Dictionary<string, string?>())
        {
            [PaneOrigin.PaneVariable] = tool is "claude" or "agy" || TeamEnvironment is not null ? Descriptor.Id : null
        };
        foreach (var (name, value) in TeamEnvironment ?? new Dictionary<string, string?>()) environment[name] = value;
        request = request with { Environment = environment, PathPrepend = PathPrepend ?? request.PathPrepend };
        try
        {
            if (Terminal is not null)
            {
                await Terminal.DisposeAsync();
                // The old terminal's teardown can take seconds; the pane may have been closed, or its start called off, meanwhile.
                if (_disposed || Closing || mayStart?.Invoke() == false) throw new OperationCanceledException("The pane closed before its terminal started.");
            }
            // Nothing of the run before is said of this one, its exit code included, however late it comes.
            Controller.Exits.Show();
            // A view made ahead of need (TerminalViewPool) when one is ready, for a pane that is not on a card; its own parts are set here.
            var spare = OnCard ? null : takeSpare?.Invoke();
            if (spare is not null) { spare.Neighbors = _neighbors; spare.FileDropCaption = Descriptor.AgentId == "shell" ? "Paste path" : "Add to prompt"; spare.ProgramOpensLinks = tool == "claude"; }
            var view = Terminal = spare ?? new TerminalView(_browserDirectory, request.Light)
            {
                Contrast = _theme.Needs.Text, Neighbors = _neighbors, FileDropCaption = Descriptor.AgentId == "shell" ? "Paste path" : "Add to prompt",
                FontFamily = _preferences.FontFamily, FontSize = _preferences.FontSize, Card = OnCard, ProgramOpensLinks = tool == "claude",
                BackgroundOpacity = OnCard ? Sic.Core.Appearance.TerminalOpacity.Max : Sic.Core.Appearance.TerminalOpacity.Effective(_preferences.Chrome, _preferences.TerminalOpacity)
            };
            // What a terminal still says once the pane has another, or is being started again, is of the run before and is dropped: it would land on the new one's record.
            // A start that is only being prepared leaves the terminal what it was, should nothing come of it.
            bool Its() => ReferenceEquals(Terminal, view) && Controller.Exits.IsLast(run);
            view.ConsumeFocusingClick = ConsumeFocusingClick;
            view.InputCount = UserInput;
            view.Pressed += () => { if (!Its()) return; Chosen = true; TakeKeyboardAfterPress(); };
            view.Loaded += FocusWhenLoaded;
            view.BrowserBack += FocusWhenLoaded;
            // It goes back to the browser once that has loaded, unless the user has gone elsewhere by then. Meanwhile it is here, where nothing lets it fall to another control.
            view.BrowserLeaving += () => { if (Its()) KeepForBrowser(); };
            ExitedOnRequest = EndedByHost = false;
            // A new process starts a new record; whether its tab is selected carries over.
            Presence = new PresenceTracker(tool, Presence.IsSelected);
            // And its terminal title: the old process's says nothing of what the new one does.
            LiveTitle.Reset();
            // Nor what the old one copied.
            _programCopy = null;
            _turnsHeard = 0;
            Heard = PromptSnapshot.None;
            HeardRun = run.Generation;
            RunInput = new();
            _exitFailed = false;
            void Feed(Action<PresenceTracker, DateTimeOffset> feed) { feed(Presence, DateTimeOffset.UtcNow); PresenceChanged?.Invoke(this); }
            var submissions = Submissions = new UserSubmissions(tool, AgySubmissionSource);
            // The input box's line as the user's own keys tell its shape, never its text (UserEntered); not followed in a shell.
            // Record even terminal replies for echo suppression. Only user input affects ownership.
            view.Input += input =>
            {
                if (!Its()) return;
                // Before the agent has it, so that nothing it writes on its account is earlier.
                var at = DateTimeOffset.UtcNow;
                if (input.CountsForPresence)
                {
                    Presence.Input(DateTimeOffset.UtcNow);
                    if (!TypedInto) { TypedInto = true; RenderPin(); }
                }
                else if (input.Data.Length > 0) Presence.Sent(DateTimeOffset.UtcNow);
                // Read once, for whose the sub-agent is and for whether an Enter sent a request: the program's own newest word, which may be on its way to this thread still.
                var key = new UserKey(submissions.MayAnswer(input), view.Watch?.Prompt, run.Generation, Descriptor.SessionId);
                var waits = key.Waits ?? Presence.Reported == ProgramState.Blocked;
                RecordUserInput(input, key);
                // Clicks, the wheel and mouse reports never touch the line; Escape and navigation keys are passed over by DraftLine. Nor does the answer to a prompt the program did not report.
                var submitted = submissions.Feed(input, waits || KeyOutcome == InputOutcome.BlockedAssist && key.MayAnswer);
                if (input.IsUserInput && input.Enter) UserEntered?.Invoke(this, new(submitted, key, KeyOutcome, waits, at, submissions.EnteredFrom, run));
            };
            // A terminal taken away after a failed start still reports its own closing; the pane has moved on.
            view.Exited += code =>
            {
                if (!ReferenceEquals(Terminal, view) || Controller.Exits.Ended(run, code) is var exit && exit == Sic.Core.Sessions.Runtime.RunExit.Stale) return;
                _exitFailed = Sic.Core.Alerts.AttentionWatch.FailedExit(code, Descriptor.AgentId == "shell",
                    asked: view.StopAsked || ExitedOnRequest || EndedByHost || Closing || _exit.Running, RunInput.Since);
                // Why its last output is missing stays said.
                SetStatus(PaneStatus.Exited, "Exited · " + code + (view.OutputFailure is { } lost ? " · Error: " + lost.Message : "")); Feed((tracker, now) => tracker.Exited(now));
                // Its last output can take until the pane is being started again to come through. The window goes by the pane, whose team record, turns and
                // wakes are the next run's by then: it is told only if that start comes to nothing. A record can be made before that start begins too, so
                // the window is told which run has ended (MainWindow.TeamEndedWith).
                if (exit == Sic.Core.Sessions.Runtime.RunExit.Told) ProcessExited?.Invoke(this, run);
            };
            view.Failed += exception => { if (Its()) SetStatus(PaneStatus.Failed, "Error: " + exception.Message); };
            view.Activity += (age, replayed, earlier) => { if (Its()) Feed((tracker, now) => tracker.Output(now, age, replayed, earlier)); };
            view.Resizing += () => { if (Its()) Presence.Resized(DateTimeOffset.UtcNow); };
            view.Bell += () => { if (Its()) Feed((tracker, now) => tracker.Bell(now)); };
            view.TitleChanged += title =>
            {
                if (!Its()) return;
                // The window puts it to the pane's team record, which is the next launch's once that is prepared.
                if (IsCurrentRun(run)) TitleReported?.Invoke(this, title);
                LiveTitle.Offer(title, DateTimeOffset.UtcNow);
                Feed((tracker, now) => tracker.Title(title, now));
            };
            view.StatusReported += body =>
            {
                if (!Its() || ProgramStatus.Parse(body) is not { } status) return;
                if (status.Id is null) Heard = Heard.After(status);
                Presence.Report(status, DateTimeOffset.UtcNow);
                // The team record first: a prompt after a turn's end begins a turn of the sub-agent's own, and what the window makes of the report is of that one (MainWindow.AttentionOf).
                if (IsCurrentRun(run)) ProgramReported?.Invoke(this, status);
                PresenceChanged?.Invoke(this);
            };
            view.ContextMenuRequested += request => { if (!Its()) return; Chosen = true; ShowContextMenu(request); };
            view.Shortcut += (name, text) => { if (Its()) HandleShortcut(name, text); };
            view.ProgramCopied += (text, sinceGesture) =>
            {
                if (!Its()) return;
                // Whatever comes of this one, an earlier copy is no longer what the user picked.
                _programCopy = null;
                // One that followed no key or click waits on its notice's Copy, unless Settings → Terminal lets programs copy unasked.
                var held = !_preferences.ProgramCopyUnasked && ClipboardText.Unasked(sinceGesture);
                if (!held)
                {
                    try { CopyToClipboard(text); }
                    catch (Exception exception) { SetStatus(Status, "Error: " + exception.Message); return; }
                }
                // The menus offer it as picked text only when the user asked for it, whatever Settings lets onto the clipboard.
                _programCopy = PickedText.OfProgram(text, sinceGesture, UserInput.Count);
                ProgramCopied?.Invoke(this, text, sinceGesture, held);
            };
            view.ProgramCopyRefused += length => { if (!Its()) return; _programCopy = null; ProgramCopyRefused?.Invoke(this, length); };
            view.TextTooLarge += copying => { if (Its()) TextTooLarge?.Invoke(this, copying); };
            // The user is in the pane they dropped it on, from the drop on: where they go while it is read, they stay.
            view.DropMade = () =>
            {
                if (!Its()) return 0;
                Chosen = true;
                Selected?.Invoke(this, true);
                FocusInput();
                return KeyboardTakes?.Invoke() ?? 0;
            };
            // A drop is pasted as the clipboard is, so a PowerShell pane asks before several lines run here too.
            view.Dropped += async (dropped, asked) =>
            {
                if (!Its()) return;
                try { await PasteTextAsync(dropped, dropped: true, asked: asked); }
                catch (Exception exception) { SetStatus(Status, "Error: " + exception.Message); }
            };
            view.SearchResults += (index, count) => { if (Its()) _find.SetResults(index, count); };
            _find.SetAlternateScreen(false);
            view.ScreenChanged += alternate => { if (Its()) _find.SetAlternateScreen(alternate); };
            view.FindPaused += () => { if (Its()) _find.SetPaused(); };
            _views.MountTerminal(view); PreviewWarning = null; LimitsRefused = null;
            RefreshLinkButton();
            SetStatus(PaneStatus.Starting, "Starting");
            // A cancellation means the pane is being closed, or its close was decided while the page loaded: there is nothing
            // to put back, and the close disposes the unstarted terminal.
            try
            {
                // Not shown and without its page, it has nothing to give the keyboard to.
                var shown = headless is null || view.Ready.IsCompleted;
                await view.StartAsync(request, mayStart, headless, cancellationToken, refusal);
                began = true;
                _keepsForStart = false;
                if (KeyboardWaits) FocusInput();
                else if (takeKeyboard && shown && IsSubAgent?.Invoke(this) != true && !UserWentSinceAsked(startedAlone: !origin.Together))
                {
                    if (KeyboardInPopup?.Invoke() == true) _ = TakeKeyboardAfterPopupAsync(view, _startAsked ?? 0, startedAlone: !origin.Together);
                    else await ReturnKeyboardAsync(view);
                }
                // Started before its page (a tab not showing): the settings reach the page when it loads.
                if (!view.Ready.IsCompleted) _ = AppearanceWhenReadyAsync(view);
                else await ApplyAppearanceAsync();
            }
            catch (Exception exception) when (!view.IsRunning && exception is not OperationCanceledException)
            {
                Terminal = null; CurrentStart = null;
                SetStatus(PaneStatus.Failed, "Error");
                RefreshLinkButton();
                ShowPreview(_previewed, "The terminal did not start: " + exception.Message);
                try { await view.DisposeAsync(); }
                catch (Exception disposal) when (disposal is not OutOfMemoryException) { /* The start's own error is the one to report. */ }
                throw;
            }
            finally
            {
                // A process that runs is shown running even when a step after its launch failed (the focus, the settings).
                if (view.IsRunning && ReferenceEquals(Terminal, view)) SetStatus(PaneStatus.Running, "Running");
            }
        }
        finally
        {
            _starting = _keepsForStart = false;
            if (unasked) EndAsk();
            // The run before is the pane's last after all.
            if (Controller.Exits.TakeUntold() is { } untold && !began && !IsRunning) ProcessExited?.Invoke(this, untold);
            // Still here: the start came to nothing, and the placeholder is back.
            if (!IsRunning && !_disposed && !Closing && KeyboardWaits) FocusInput();
        }
    }

    /// <summary>
    /// Re-reads the tracker, and shows "Working…" in the header while the agent works, and "Needs you" while it reports that it
    /// waits for the user (docs/decisions/program-status.md). Only the plain running words are replaced, so "Exiting…" and error
    /// notes stay until their own status clears them. A result unseen (Your turn, Done, Failed) shows here as on the tab: the
    /// window may be on another screen, seen but not the active one.
    /// </summary>
    internal PaneState RefreshPresence(DateTimeOffset now)
    {
        PresenceState = Presence.State(now);
        RefreshStateWords();
        RefreshStatusMark();
        RefreshAppView();
        return PresenceState;
    }

    private void RefreshStateWords()
    {
        if (Status == PaneStatus.Running && _state.Text is RunningWord or "Working…" or "Needs you" or "Your turn" or "Done" or "Failed" or QuotaSignals.HeaderBadge or SessionState.ResultsWaiting)
            _state.Text = Session.Words is var words && words == SidebarRows.Ready ? RunningWord : SidebarDetail.Brief(words);
    }

    // How many of the tracker's ended turns the window has heard about; a new process starts a new tracker, and the count again.
    private int _turnsHeard;

    /// <summary>
    /// True once for each turn the user started that has ended since the last call (<see cref="PresenceTracker.TurnsEnded"/>),
    /// as last read by <see cref="RefreshPresence"/>: what rings the ready chime.
    /// </summary>
    internal bool TakeEndedTurn()
    {
        var ended = Presence.TurnsEnded > _turnsHeard;
        _turnsHeard = Presence.TurnsEnded;
        return ended;
    }

    private async Task AppearanceWhenReadyAsync(TerminalView view)
    {
        try { await view.Ready; }
        catch { return; }
        if (!ReferenceEquals(Terminal, view) || _disposed) return;
        try { await ApplyAppearanceAsync(); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { if (ReferenceEquals(Terminal, view)) SetStatus(Status, "Error: " + exception.Message); }
    }

    /// <summary>
    /// A shown terminal's cell (its area over its grid) and the pane's own room around it (header, borders), for the grid a
    /// terminal started in a hidden tab is given (InitialGridEstimator); null while it has no measured page.
    /// </summary>
    internal (double CellWidth, double CellHeight, double ChromeWidth, double ChromeHeight)? Measure()
    {
        if (Terminal is not { } view || !view.Ready.IsCompletedSuccessfully || view.Headless) return null;
        var (columns, rows) = view.Grid;
        if (columns <= 0 || rows <= 0 || view.ActualWidth <= 0 || view.ActualHeight <= 0) return null;
        return (view.ActualWidth / columns, view.ActualHeight / rows, Math.Max(0, ActualWidth - view.ActualWidth), Math.Max(0, ActualHeight - view.ActualHeight));
    }

    internal async Task ApplyAppearanceAsync()
    {
        // A terminal still loading takes the settings as they are once it is ready (StartAsync applies them). Waiting for it
        // here held a Settings change for as long as the page took, and a page that never loaded threw from the switch.
        if (Terminal is not { } terminal || !terminal.Ready.IsCompletedSuccessfully) return;
        (terminal.FindColor, terminal.Contrast) = (Highlight, _theme.Needs.Text);
        await terminal.ApplyAppearanceAsync(_preferences);
    }

    /// <summary>Find's colors alone, after Settings → Highlight color or the theme changed, without the font and the options.</summary>
    internal async Task ApplyFindColorAsync()
    {
        if (Terminal is not { } terminal || !terminal.Ready.IsCompletedSuccessfully) return;
        (terminal.FindColor, terminal.Contrast) = (Highlight, _theme.Needs.Text);
        await terminal.ApplyFindColorAsync();
    }

    /// <summary>
    /// Shows the whole working folder when the header has room, and shortens it from the middle only as far as the width
    /// requires, so a narrow split pane still shows the folder's own name instead of end-trimming it away. The name comes
    /// first: it may take the whole name-and-folder area, trimmed with an ellipsis, and when what it leaves is under
    /// <see cref="HeaderFit.PathLeast"/> the folder is left to the tooltips rather than shown as a fragment.
    /// </summary>
    private void FitPath()
    {
        if (HeaderShows is not { } shown || Editor is not null) return;
        var room = _titleArea.ActualWidth;
        var available = _pathColumn.ActualWidth - PathGap;
        var full = System.IO.Path.TrimEndingDirectorySeparator(Descriptor.WorkingDirectory);
        // Several size events reach here per layout pass (the title area, the name, the header's own fit), and the panel's slide lays the
        // header out every frame; the same room and folder as last time is the same answer.
        if ((room, available, shown.Title, full) == _lastFit) return;
        _lastFit = (room, available, shown.Title, full);
        if (room > 0)
        {
            var nameRoom = Math.Max(HeaderFit.TitleLeast, Math.Min(Math.Max(shown.Title, HeaderFit.TitleLeast), room));
            if (_name.MaxWidth != nameRoom) _name.MaxWidth = nameRoom;
        }
        var text = SeparateCopies.Label(Descriptor.FolderKey) ?? (available > 0 ? Paths.Fit(full, candidate => PathWidth(candidate) <= available) : full);
        if (_path.Text != text) _path.Text = text;
        _path.Visibility = room > 0 && available < HeaderFit.PathLeast ? Visibility.Collapsed : Visibility.Visible;
    }

    private (double Room, double Available, double Title, string Path)? _lastFit;
    private const double PathGap = 8;
    /// <summary>The measured width of each form of the folder tried so far; emptied when the text takes another size.</summary>
    private readonly Dictionary<string, double> _pathWidths = new(StringComparer.Ordinal);

    private double PathWidth(string text)
    {
        if (_pathWidths.TryGetValue(text, out var width)) return width;
        _pathMeasure.Text = text;
        _pathMeasure.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        width = _pathMeasure.DesiredSize.Width;
        if (_pathWidths.Count > 256) _pathWidths.Clear();
        _pathWidths[text] = width;
        return width;
    }

    /// <summary>
    /// Verification: the header path is the whole folder if that fits, otherwise a shortened form that fits and ends in the
    /// folder's name; and it is hidden only when the name leaves it less room than <see cref="HeaderFit.PathLeast"/>.
    /// </summary>
    internal bool PathFitsBest()
    {
        var full = System.IO.Path.TrimEndingDirectorySeparator(Descriptor.WorkingDirectory);
        var available = _pathColumn.ActualWidth - PathGap;
        if (_titleArea.ActualWidth <= 0) return false;
        if (_path.Visibility == Visibility.Collapsed) return available < HeaderFit.PathLeast;
        if (available <= 0) return false;
        if (SeparateCopies.Label(Descriptor.FolderKey) is { } copy) return _path.Text == copy;
        if (PathWidth(full) <= available) return _path.Text == full;
        return _path.Text.EndsWith(Paths.Leaf(full), StringComparison.Ordinal) && (PathWidth(_path.Text) <= available || _path.Text == Paths.Shorten(full, 1));
    }

    /// <summary>The folder's tooltip: its whole path, after the words that stand for it in a separate copy.</summary>
    private void ShowFolderTip() =>
        ToolTipService.SetToolTip(_path, SeparateCopies.Label(Descriptor.FolderKey) is { } copy ? copy + "\n" + Descriptor.WorkingDirectory : Descriptor.WorkingDirectory);

    internal void UpdateIdentity(SavedPane descriptor)
    {
        descriptor = SavedTeam.Kept(Descriptor, descriptor);
        if (descriptor.SessionId != Descriptor.SessionId || descriptor.Team is null) LimitsRefused = null;
        if (descriptor.SessionId != Descriptor.SessionId) { HistoryMissing = null; HistoryUnreadable = false; descriptor = descriptor with { RemovedFromSicTerm = false }; }
        var sessionChanged = !string.Equals(descriptor.SessionId, Descriptor.SessionId, StringComparison.OrdinalIgnoreCase);
        // Before anyone reads the new one, on another thread too.
        Controller.InConversation(descriptor.SessionId);
        Descriptor = descriptor;
        _views.Show(descriptor.ViewMode);
        RefreshAppView();
        // Another conversation's count is not this one's.
        if (sessionChanged) ShowCompactions(null);
        if (sessionChanged) IdentityChanged?.Invoke(this);
        RefreshName();
        RefreshFolderMark();
        FitPath();
        ShowFolderTip();
        _tileHost.Child = _theme.AgentTile(descriptor.AgentId, 14);
        RefreshLinkButton();
        UpdateFolderButton();
        RenderPin();
    }

    /// <summary>The pane's working folder when it exists on this PC's disk, otherwise null; what the folder button opens.</summary>
    internal string? FolderToOpen => Descriptor is { Host: null, WorkingDirectory: { Length: > 0 } folder } && Directory.Exists(folder) ? folder : null;
    /// <summary>Whether File Explorer can be asked for the folder: false without one, and for one on another host. The button, the menus and the shortcut all go by it.</summary>
    internal bool CanOpenFolder => Descriptor is { Host: null, WorkingDirectory.Length: > 0 };
    /// <summary>Whether the header's folder button can be pressed, for verification.</summary>
    internal bool FolderButtonOn => _folderButton.IsEnabled;

    private void UpdateFolderButton()
    {
        // The glyph carries its own ink, which the button's disabled state does not dim.
        var on = CanOpenFolder;
        _folderButton.IsEnabled = on; _folderButton.Opacity = on ? 1 : 0.4;
    }

    /// <summary>Opens the working folder in File Explorer, so an agent's output files are one click away.</summary>
    internal async Task OpenFolderAsync()
    {
        // Off the UI thread: a folder on a share that has gone away can hold Directory.Exists for many seconds.
        var directory = Descriptor.WorkingDirectory;
        var folder = directory.Length > 0 && Descriptor.Host is null && await Task.Run(() => Directory.Exists(directory)) ? directory : null;
        if (folder is null) { SetStatus(Status, HeaderFit.FolderNotFound + directory); return; }
        try { Paths.OpenInExplorer(folder); }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException) { SetStatus(Status, "Error: " + exception.Message); }
    }

    internal void OpenFind()
    {
        if (Terminal is null || AppShown) return;
        _find.Open();
    }

    /// <summary>
    /// F3 and Shift+F3: with the find bar open on a query, the next or previous match, the keyboard left where it is; otherwise the
    /// bar opens, as Ctrl+Shift+F opens it, with the last query selected.
    /// </summary>
    internal void FindStep(bool backward)
    {
        if (Terminal is null || AppShown) return;
        if (_find.IsOpen && _find.Query.Length > 0) _find.Step(backward);
        else _find.Open();
    }

    private void RecordUserInput(TerminalInput input, UserKey key)
    {
        KeyOutcome = null;
        if (input.IsUserInput) RunInput.Record(input.Enter);
        UserInput.Record(input);
        if (input.TakesControl) UserTyped?.Invoke(this, input.Source, input.LogKind, key);
    }

    private async void HandleShortcut(string name, string? text)
    {
        try
        {
            switch (name)
            {
                case "find": OpenFind(); break;
                case "find-next": FindStep(backward: false); break;
                case "find-previous": FindStep(backward: true); break;
                case "copy": if (!string.IsNullOrEmpty(text)) CopyToClipboard(text); break;
                case "paste": await PasteFromClipboardAsync(asPath: false); break;
                case "paste-or-key":
                    var asked = PasteTargetNow;
                    // Only to the run the key was pressed in: the read may have taken seconds.
                    if (!await PasteFromClipboardAsync(asPath: false) && asked is not null && PasteTargetNow == asked && Terminal is { IsRunning: true } terminal)
                    {
                        // The clipboard key goes straight to the program, as before, outside presence and pinning.
                        RecordUserInput(new("\x16", FromUser: true, Source: InputSource.Paste), new(MayAnswer: false, terminal.Watch?.Prompt, CurrentRunKey.Generation, Descriptor.SessionId));
                        await terminal.WriteAsync("\x16");
                    }
                    break;
                default: Shortcut?.Invoke(name); break;
            }
        }
        catch (Exception exception) { SetStatus(Status, "Error: " + exception.Message); }
    }

    internal static (string Text, string Tip) TeamControlAction(bool userHasControl) => userHasControl
        ? ("Hand back", "The user has control of this sub-agent, and its lead cannot send to it or close it. Hand back returns it to its lead.")
        : ("Take over", "Work with this sub-agent directly; its lead cannot send to it or close it until it is handed back");

    internal void RequestTeamControl(bool takeOver) => TeamControlRequested?.Invoke(this, takeOver ? ChildControl.User : ChildControl.Lead);

    internal void AddTeamControlItem(MenuFlyout menu, bool userHasControl)
    {
        var (text, tip) = TeamControlAction(userHasControl);
        var item = AddItem(menu, text, userHasControl ? "\uE72B" : "\uE77B", true, () =>
        {
            RequestTeamControl(takeOver: !userHasControl);
            return Task.CompletedTask;
        });
        ToolTipService.SetToolTip(item, tip);
    }

    /// <summary>End turn, for a sub-agent whose turn is open: <paramref name="end"/> ends it with no reply.</summary>
    internal void AddTeamEndTurnItem(MenuFlyout menu, Action end)
    {
        var item = AddItem(menu, "End turn", "\uE711", true, () =>
        {
            end();
            return Task.CompletedTask;
        });
        ToolTipService.SetToolTip(item, "Ends the sub-agent's open turn with no reply, so its lead can send again. The pane stays open.");
    }

    internal MenuFlyout? ShowContextMenu(TerminalContextMenuRequest request)
    {
        if (Terminal is null) return null;
        var terminal = Terminal;
        var menu = new MenuFlyout();
        // A terminal selection first; else, after a drag the program took and copied itself (Claude Code, Codex), that copy. Read as
        // the menu opens, before a program at work draws over it (SessionPane.SendSelection.cs).
        var canCopy = HasPicked(request);
        var picked = canCopy ? PickedTextAsync(terminal, request) : Task.FromResult("");
        // A failure to read it is told of where the text is wanted; with neither item chosen it is nobody's.
        _ = picked.ContinueWith(static read => _ = read.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        // Another pane chosen for the text: the keyboard goes there, once this menu has closed.
        var closed = false;
        SendPlace? sendTo = null;
        void SendOnceClosed() { if (closed && sendTo is { } target) SendSelectionRequested?.Invoke(this, target, picked); }
        AddItem(menu, canCopy || !request.MouseReporting ? "Copy" : "Copy (Shift+drag to select)", "", canCopy, async () =>
        {
            var text = await picked;
            if (text.Length > 0) CopyToClipboard(text);
            await ReturnKeyboardAsync(terminal);
        });
        menu.Items.Add(SendSelectionItem(canCopy, target => { sendTo = target; SendOnceClosed(); }));
        AddItem(menu, "Paste", "", true, () => PasteFromClipboardAsync(asPath: false));
        AddItem(menu, "Paste as path", "", true, () => PasteFromClipboardAsync(asPath: true));
        menu.Items.Add(new MenuFlyoutSeparator());
        AddCopyGroup(menu);
        AddItem(menu, "Find…", "", true, () => { OpenFind(); return Task.CompletedTask; });
        AddItem(menu, "Clear scrollback", "", true, async () => { await terminal.ClearAsync(); await ReturnKeyboardAsync(terminal); });
        AddItem(menu, "Open folder in File Explorer", "", CanOpenFolder, OpenFolderAsync, "Ctrl+Shift+E");
        menu.Items.Add(new MenuFlyoutSeparator());
        AddPaneItems(menu);
        // The terminal the menu was opened over, still this pane's and running, takes the keyboard back, unless the rename editor
        // or the find bar (Find… on this menu) has it, or the picked text goes to another pane, which has it then. An event
        // handler, so nothing it throws may reach the dispatcher.
        menu.Closed += async (_, _) =>
        {
            try
            {
                closed = true;
                if (sendTo is not null) { SendOnceClosed(); return; }
                if (ReferenceEquals(Terminal, terminal) && terminal.IsRunning && Editor is null && (!_find.IsOpen || _findCovered)) await ReturnKeyboardAsync(terminal);
            }
            catch (Exception exception) { Diagnostics.Log("pane menu closed: " + exception.Message); }
        };
        menu.ShowAt(terminal, new FlyoutShowOptions { Position = new Windows.Foundation.Point(request.X, request.Y) });
        return menu;
    }

    /// <summary>
    /// The pane's menu from its header, or from the placeholder page while no terminal runs: the folder, then the items that act
    /// on the pane (<see cref="AddPaneItems"/>), so a pane that is not running has them too. A right-click in a live terminal gets
    /// the terminal's own menu, which carries the same items after its copy, paste and find.
    /// </summary>
    private void ShowPaneMenu(FrameworkElement at, Windows.Foundation.Point? position)
    {
        if (Editor is not null) return;
        var menu = new MenuFlyout();
        // All a narrow header leaves out (FitHeader), so nothing is out of reach there; first what is urgent, which a click copies.
        foreach (var words in _cutWords)
            ToolTipService.SetToolTip(AddItem(menu, TabLabels.Lines(words, 56), "\uE7BA", true, () => { CopyToClipboard(words); return Task.CompletedTask; }), "Copy");
        if (_cutWords.Count > 0) menu.Items.Add(new MenuFlyoutSeparator());
        AddViewItems(menu);
        if (Terminal is not null && !AppShown) AddItem(menu, "Find…", "\uE721", true, () => { OpenFind(); return Task.CompletedTask; }, "Ctrl+Shift+F");
        AddItem(menu, "Open folder in File Explorer", "", CanOpenFolder, OpenFolderAsync, "Ctrl+Shift+E");
        if (_linkWanted) AddItem(menu, "Link to a saved conversation…", "\uE71B", true, () => _link(this));
        if (_leadWanted) AddItem(menu, "Sub-agents…", PeopleGlyph, true, () => { LeadRosterRequested?.Invoke(this, _header); return Task.CompletedTask; });
        if (_teamBadges is { DirectShown: true })
        {
            var direct = new ToggleMenuFlyoutItem { Text = "Direct sub-agents", IsChecked = _direct.IsChecked == true };
            direct.Click += (_, _) => { _direct.IsChecked = direct.IsChecked; DirectToggled?.Invoke(this, direct.IsChecked); };
            menu.Items.Add(direct);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        AddCopyGroup(menu);
        AddPaneItems(menu);
        menu.ShowAt(at, position is { } point ? new FlyoutShowOptions { Position = point } : new FlyoutShowOptions());
    }

    /// <summary>The window's copy items and the separator after them; neither where it adds none. It follows a separator.</summary>
    private void AddCopyGroup(MenuFlyout menu)
    {
        var before = menu.Items.Count;
        AddingCopyItems?.Invoke(this, menu);
        if (menu.Items.Count > before) menu.Items.Add(new MenuFlyoutSeparator());
    }

    /// <summary>
    /// The items that act on the pane itself, on the terminal's menu and the header's alike: rename, the splits, the moves, a new
    /// session in the folder, the pins and the close. Pin pane puts the pane's conversation at the top of Sessions and reads Unpin
    /// pane while it is there; Pin and close pane does the same and closes this pane alone. Both are greyed for a pane with nothing
    /// saved to pin: a shell, an agent pane not yet linked, or a new session nothing has been typed into (<see cref="CanPin"/>).
    /// </summary>
    private void AddPaneItems(MenuFlyout menu)
    {
        AddItem(menu, "Rename pane…", "", true, () => { BeginRename(); return Task.CompletedTask; }, "F2");
        var right = SplitItem(PaneSplit.Columns);
        var down = SplitItem(PaneSplit.Rows);
        RefreshSplitItems(right, down);
        menu.Items.Add(right); menu.Items.Add(down); menu.Items.Add(KeepEvenItem());
        AddItem(menu, IsZoomed ? "Zoom out" : "Zoom pane", IsZoomed ? "" : "", true, () => { ZoomRequested?.Invoke(this); return Task.CompletedTask; }, "Ctrl+Shift+Z");
        AddItem(menu, "Move pane to new tab", "", CanMoveOut, () => { MoveOutRequested?.Invoke(this); return Task.CompletedTask; });
        if (CanConsult) AddItem(menu, "Consult another agent…", ConsultGlyph, true, () => { ConsultRequested?.Invoke(this, _tools.Visibility == Visibility.Visible ? _consultButton : _menuButton); return Task.CompletedTask; });
        ExtendingMenu?.Invoke(this, menu);
        if (!AgentOff) AddItem(menu, "New " + AgentName + " session in this folder", "", true, () => { DuplicateRequested?.Invoke(this); return Task.CompletedTask; });
        var pinnable = CanPin;
        var pinned = pinnable && IsPinned;
        AddItem(menu, pinned ? "Unpin pane" : "Pin pane", pinned ? Theme.UnpinGlyph : Theme.PinGlyph, pinnable, () => { PinRequested?.Invoke(this); return Task.CompletedTask; });
        AddItem(menu, "Pin and close pane", Theme.PinGlyph, pinnable, () => { PinAndCloseRequested?.Invoke(this); return Task.CompletedTask; });
        AddItem(menu, "Close pane", "", true, () => { CloseRequested?.Invoke(this); return Task.CompletedTask; }, "Ctrl+Shift+W");
    }

    /// <summary>A menu item whose click reports its own failure in the header, since an exception leaving a handler ends SicTerm.</summary>
    private MenuFlyoutItem AddItem(MenuFlyout menu, string text, string glyph, bool enabled, Func<Task> action, string? accelerator = null)
    {
        var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph, FontFamily = Theme.Icons }, IsEnabled = enabled };
        if (accelerator is not null) item.KeyboardAcceleratorTextOverride = accelerator;
        item.Click += async (_, _) => { try { await action(); } catch (Exception exception) { SetStatus(Status, "Error: " + exception.Message); } };
        menu.Items.Add(item);
        return item;
    }

    /// <summary>Puts the text on the clipboard, waiting out another program holding it (<see cref="ClipboardWrite"/>); only a copy that landed is recorded.</summary>
    private void CopyToClipboard(string text)
    {
        ClipboardWrite.SetText(text);
        LastCopied = text;
    }

    /// <summary>Whether the close of the pane, its tab or the window is decided (MainWindow.CloseDecided).</summary>
    internal Func<SessionPane, bool>? CloseDecided { get; set; }

    /// <summary>What a paste asked for now would go to; null when nothing here takes one any more (<see cref="PasteTarget.Of"/>).</summary>
    private PasteTarget? PasteTargetNow => PasteTarget.Of(Terminal, CurrentRunKey, IsRunning, closing: _disposed || Closing || CloseDecided?.Invoke(this) == true);

    /// <summary>
    /// False when the clipboard had no text or files to paste, or nothing here takes a paste. True, with nothing pasted and the keyboard left where
    /// it is, when the run ended, the pane was started again or its close was decided during the read, which can take seconds: the paste was meant
    /// for what was there before (<see cref="PasteTarget"/>). Read with the Win32 calls (<see cref="Win32Clipboard"/>), not the
    /// WinRT view: in a Remote Desktop session that view answered text copied on the local PC with nothing, until another program
    /// had fetched it. Throws, to the status line, when another program held the clipboard for seconds, or another part of SicTerm for a moment, or it changed meanwhile.
    /// </summary>
    private async Task<bool> PasteFromClipboardAsync(bool asPath)
    {
        if (Terminal is not { } terminal) return false;
        if (PasteTargetNow is null) { await ReturnKeyboardAsync(terminal); return false; }
        var since = KeyboardTakes?.Invoke() ?? 0;
        if (await PasteTarget.ReadAsync(() => PasteTargetNow, Win32Clipboard.ReadAsync) is not { } content)
        {
            Diagnostics.Log("Paste: dropped, since the pane's run ended, was closing or was started again before the clipboard was read.");
            return true;
        }
        string? text = null;
        if (content.Files.Count > 0) text = PathPaste.Join(content.Files);
        else if (content.Text is { } copied) text = asPath ? PathPaste.Quote(copied.Trim()) : copied;
        if (string.IsNullOrEmpty(text))
        {
            if (!UserWentElsewhere(since)) await ReturnKeyboardAsync(terminal);
            return false;
        }
        await PasteTextAsync(text, asked: since);
        return true;
    }

    /// <summary>
    /// Pastes text into the terminal, from the clipboard or a drop, and gives the terminal the keyboard, unless the user went elsewhere meanwhile. Control characters go
    /// (<see cref="ClipboardText.ForPaste"/>). A PowerShell pane runs each pasted line as it arrives, so there, as in Windows
    /// Terminal, one line loses its trailing whitespace and with it a line break that would run it, and text of several lines is
    /// shown first and sent only on Paste while Settings → Terminal → Confirm multi-line pastes into PowerShell is on. That is asked
    /// whatever the terminal's bracketed paste mode says, since anything a pane prints can switch the mode on in a shell that does
    /// not take it (Windows Terminal's GH#13014). An agent takes a paste into its prompt, and its pane is not asked.
    /// </summary>
    /// <param name="asked">The count of <see cref="KeyboardTakes"/> as the paste was asked for, when that was before this.</param>
    internal async Task PasteTextAsync(string text, bool dropped = false, long? asked = null)
    {
        if (Terminal is not { } terminal) return;
        var since = asked ?? KeyboardTakes?.Invoke() ?? 0;
        var paste = ClipboardText.ForPaste(text);
        // First: the size that counts is that of the text as it is sent.
        if (Descriptor.AgentId == "shell") paste = ClipboardText.TrimSingleLine(paste);
        if (ClipboardText.TooLargeToPaste(paste)) { TextTooLarge?.Invoke(this, false); paste = ""; }
        if (Descriptor.AgentId == "shell")
        {
            if (_preferences.ConfirmMultiLinePaste && ClipboardText.IsMultiLine(paste))
            {
                var went = UserWentElsewhere(since);
                if (!await _confirmPaste(paste, Descriptor.Host?.Name ?? AgentName)) paste = "";
                // The question was given the keyboard itself.
                if (!went) since = KeyboardTakes?.Invoke() ?? 0;
            }
        }
        // The dialog may have been open while the pane's terminal was replaced; a paste is for the terminal it was asked of.
        if (paste.Length > 0 && ReferenceEquals(Terminal, terminal)) await terminal.PasteAsync(paste, dropped);
        if (ReferenceEquals(Terminal, terminal) && !UserWentElsewhere(since)) await ReturnKeyboardAsync(terminal);
    }

    /// <summary>
    /// Asks the agent to end its own session and waits up to the budget. False when it is still running afterwards or has no
    /// exit command. True says that it has ended; whether by itself, <see cref="ExitedOnRequest"/> and <see cref="EndedByHost"/> say.
    /// A request made while one is under way (a Quit or a Windows logoff during a tab or pane close, or a tab closed while this pane is closing)
    /// waits for that one instead of typing the command again; a repeat close of the same tab or pane is turned away earlier, by the window's
    /// closing guards.
    /// </summary>
    internal Task<bool> TryExitAsync(TimeSpan budget)
    {
        // Before the first exit byte, whoever asked: nothing wakes a pane being asked to exit.
        ExitStarting?.Invoke(this);
        return _exit.RunAsync(() => SendExitAsync(budget));
    }

    /// <summary>Raised on the window's thread as the agent is asked to exit, before a byte of the exit command is typed.</summary>
    internal event Action<SessionPane>? ExitStarting;

    /// <summary>True once the agent, or the shell, ended within the budget after being asked to exit in its own words; a shell on another host is asked by its supervisor.</summary>
    internal bool ExitedOnRequest { get; private set; }

    /// <summary>True once an agent on another host that did not end when it was asked to was ended by its supervisor: in order, but not by itself.</summary>
    internal bool EndedByHost { get; private set; }

    /// <summary>The tool the last start launched (TerminalLaunchRequest.Tool); null for a shell or before any start.</summary>
    private string? _launchedTool;

    /// <summary>Set while a decided close of this pane waits for its agent; the layout no longer saves the pane.</summary>
    internal bool Closing { get; set; }

    private async Task<bool> SendExitAsync(TimeSpan budget)
    {
        if (Terminal is not { } terminal || !IsRunning) return true;
        var end = Descriptor.Host is null ? null : EndOnHost;
        if (end is not null && Descriptor.AgentId == "shell") return await EndShellAsync(terminal, end, budget);
        var since = System.Diagnostics.Stopwatch.StartNew();
        if (AgentExit.For(_launchedTool ?? AgentTool, Descriptor.Host) is not { } exit) return false;
        SetStatus(PaneStatus.Running, "Exiting…");
        bool exited;
        // An agent on another host is asked in its own words first; the end of the budget is its supervisor's, which ends in order whatever is left.
        var own = end is null || budget <= HostEndShare * 2 ? budget : budget - HostEndShare;
        var watch = terminal.Watch ?? new OutputWatch(Sic.Core.Appearance.ThemeCatalog.Terminal);
        var drawn = watch.Drawn = new DrawnText();
        var entered = 0;
        try
        {
            exited = await exit.SendAsync(terminal.WriteAsync, async guard =>
            {
                // With output behind that nothing has read, it is looked at again later.
                var written = await terminal.WriteGuardedAsync("\r", () => !watch.Held && guard());
                if (written != GuardedWrite.RejectedBeforeWrite) entered++;
                return written;
            }, terminal.WaitForExitAsync, own, drawn, () => watch.Waits);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException) { return !IsRunning; }
        finally { watch.Drawn = null; }
        if (!exited) Diagnostics.Log($"exit: {Descriptor.Id} did not end when it was asked to; its command was entered {entered} time(s)");
        if (!exited && end is not null && IsRunning && budget - since.Elapsed is var left && left > TimeSpan.Zero)
        {
            EndedByHost = await EndShellAsync(terminal, end, left);
            ExitedOnRequest = false;
            return EndedByHost;
        }
        if (!exited && IsRunning) SetStatus(PaneStatus.Running, "Running");
        ExitedOnRequest = exited;
        return exited;
    }

    /// <summary>
    /// For a shell or an agent on another host, has its supervisor end it and all it started, orderly or now, and waits for word that it has:
    /// false when there is nobody to ask, or no word in time. Nothing is typed into such a shell, whatever is in the front of it; an agent
    /// is asked in its own words first. Null for the rest.
    /// </summary>
    internal Func<bool, TimeSpan, Task<bool>>? EndOnHost { get; set; }

    /// <summary>What an agent's supervisor has of the time a clean exit may take, when the agent does not end by itself.</summary>
    private static readonly TimeSpan HostEndShare = TimeSpan.FromSeconds(3);

    /// <summary>The start under way of a shell or an agent on another host, one for the pane, whoever asks for it (MainWindow.Wsl.cs).</summary>
    internal SingleFlight<bool> HostStart { get; } = new();

    /// <summary>How long a pane on its way out waits for its shell's supervisor before it ends the terminal, which asks for the same.</summary>
    private static readonly TimeSpan EndNowBudget = TimeSpan.FromSeconds(3);

    private async Task<bool> EndShellAsync(TerminalView terminal, Func<bool, TimeSpan, Task<bool>> end, TimeSpan budget)
    {
        SetStatus(PaneStatus.Running, "Exiting…");
        var since = System.Diagnostics.Stopwatch.StartNew();
        var exited = await end(false, budget) && await terminal.WaitForExitAsync(budget - since.Elapsed is var left && left > TimeSpan.Zero ? left : TimeSpan.Zero);
        if (!exited && IsRunning) SetStatus(PaneStatus.Running, "Running");
        ExitedOnRequest = exited;
        return exited;
    }
    private void SetStatus(PaneStatus status, string text)
    {
        Status = status; _state.Text = text;
        // What it says is of a shell that runs.
        if (status != PaneStatus.Running) ShowHostNotice(null, null);
        RefreshConsultButton();
        RefreshStatusMark();
        RefreshAppView();
        StatusChanged?.Invoke();
    }

    /// <summary>The state's words the header was last fitted for.</summary>
    private string? _stateFitted;

    /// <summary>
    /// The header's status mark, as the sidebar and the tab show the pane's state (<see cref="StatusMarks"/>), in inks made for the
    /// header (docs/decisions/program-status.md).
    /// </summary>
    internal void RefreshStatusMark()
    {
        var session = Session;
        var mark = session.Mark;
        var changed = mark != _status.Shown || _state.Text != _stateFitted;
        // The mark speaks for words a narrow header leaves out, and for what a brief one drops, such as what is waited for.
        // While the agent works it says for how long, and when it last gave a sign of it. The header's own words stay as they are: they
        // are what it is fitted by.
        var words = session.State == PaneState.Working && Presence.Timing is { } timing ? timing.Words(DateTimeOffset.UtcNow) : session.Words;
        var tip = words + (_teamBadges?.Waiting is { Length: > 0 } waiting && waiting != session.Words ? "\n" + waiting : "");
        if (StatusTip != tip) _statusTip.Content = tip;
        _status.Show(mark, _chrome.HeaderMarks);
        _status.Visibility = mark == StatusMark.None ? Visibility.Collapsed : Visibility.Visible;
        if (!changed) return;
        _stateFitted = _state.Text;
        FitHeader();
    }

    /// <summary>The header's status mark and its dot's fill, null while it has none, for verification.</summary>
    internal StatusMark HeaderMark => _status.Shown;
    internal Brush? HeaderDotFill => _status.Dot.Visibility == Visibility.Visible ? _status.Dot.Fill : null;
    /// <summary>What the header's status mark says when pointed at, for verification.</summary>
    internal string? StatusTip => _statusTip.Content as string;

    private bool _disposed;

    /// <summary>Whether the pane is closed for good; its tab may hold it for a moment longer.</summary>
    internal bool IsGone => _disposed;

    public async ValueTask DisposeAsync()
    {
        var first = !_disposed;
        _disposed = true;
        CloseAppView();
        // Asked for now, while the terminal is still there; a shell that has ended has nothing left to end, and one whose supervisor
        // cannot be reached is ended by its terminal's end.
        if (first && IsRunning && Descriptor.Host is not null && EndOnHost is { } end)
        {
            try { await end(true, EndNowBudget); }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException) { }
        }
        if (Terminal is not null) await Terminal.DisposeAsync();
        if (first) Disposed?.Invoke(this);
    }
}
