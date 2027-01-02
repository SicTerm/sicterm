using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Sic.Core.Sessions.Live;
using Sic.Core.Sessions.Runtime;
using Sic.Core.State;
using Sic.Core.Teams;

namespace Sic.App;

/// <summary>
/// The pane's session as an app, over its terminal (<see cref="AppSessionView"/>): which panes have that, the change between the two, and what is read for it. The
/// conversation is read only while the view is seen and the pane is in that conversation for certain (<see cref="Proof"/>); at any other time nothing is. With the gate
/// off (<see cref="AppModeGate"/>), as users have it, no pane has any of it.
/// </summary>
internal sealed partial class SessionPane
{
    internal const string ToAppWords = "Switch to App view", ToTerminalWords = "Switch to Terminal view";
    private const string AppGlyph = "\uECAA", TerminalGlyph = "\uE756";

    private Button? _viewButton, _findButton;
    private AppSessionView? _app;
    private AppFeedFollower? _follower;
    private bool _inSight, _refreshingApp, _findCovered;

    /// <summary>The user chose another view for the pane, which is to be saved.</summary>
    internal event Action<SessionPane>? ViewModeChanged;

    /// <summary>The app view the pane has; null until it was first shown so.</summary>
    internal AppSessionView? AppView => _app;

    /// <summary>The app view lies over the terminal, which takes nothing the user does.</summary>
    internal bool AppShown => _views is { Terminal: not null, Mode: ViewMode.App };

    /// <summary>The tool the pane's session is of, as it was started.</summary>
    private string AppTool => _launchedTool ?? AgentTool;

    /// <summary>
    /// Whether the pane can be shown as an app: an agent's session on this PC, once it has its terminal. A shell and a session on another host are terminals, and with the
    /// gate off every session is: the button, the menu's items, the view itself and all reading for it depend on this alone.
    /// </summary>
    internal bool CanShowApp => AppModeGate.IsOn && _views.Terminal is not null && Descriptor is { AgentId: not "shell", Host: null } && HybridLiveSourceFactory.Offers(AppTool);

    /// <summary>The header's button from one view to the other shows, for verification.</summary>
    internal Button? ViewButton => _viewButton;

    private Button MakeViewButton()
    {
        var button = _theme.IconButton(AppGlyph, ToAppWords, 22, 11, _chrome.HeaderInk);
        AutomationProperties.SetName(button, ToAppWords);
        button.Visibility = Visibility.Collapsed;
        button.Click += (_, _) => ChooseView(AppShown ? ViewMode.Terminal : ViewMode.App);
        return button;
    }

    /// <summary>
    /// Shows the pane's session so from now on, and has it saved so (<see cref="ViewModeChanged"/>). The session runs on as it is, in the same run and the same
    /// terminal, whose size and page stay. A shell is a terminal whatever is asked for.
    /// </summary>
    internal void ShowAs(ViewMode mode)
    {
        var before = Descriptor.ViewMode;
        Descriptor = Descriptor with { ViewMode = mode };
        var finding = _find.HasKeyboard;
        RefreshAppView();
        _views.Show(Descriptor.ViewMode);
        // The find bar is covered along with the terminal, and is not to be typed in there.
        if (finding && AppShown) FocusInput(named: true);
        RefreshAppView();
        if (Descriptor.ViewMode != before) ViewModeChanged?.Invoke(this);
    }

    /// <summary>The user asked for the view: it has the keyboard, too.</summary>
    private void ChooseView(ViewMode mode)
    {
        Choice.Chosen = true;
        ShowAs(mode);
        FocusInput(named: true);
    }

    /// <summary>The pane's tab is the selected one, in a window that is shown and not minimized; or no longer.</summary>
    internal void InSight(bool seen)
    {
        if (_inSight == seen) return;
        _inSight = seen;
        RefreshAppView();
    }

    /// <summary>The pane's menu's items for the two views; none where there is only the terminal.</summary>
    internal void AddViewItems(MenuFlyout menu)
    {
        if (!CanShowApp) return;
        foreach (var (text, mode) in new[] { ("Terminal view", ViewMode.Terminal), ("App view", ViewMode.App) })
        {
            var item = new ToggleMenuFlyoutItem { Text = text, IsChecked = AppShown == (mode == ViewMode.App) };
            item.Click += (_, _) => { if (AppShown != (mode == ViewMode.App)) ChooseView(mode); };
            menu.Items.Add(item);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
    }

    /// <summary>The conversation the pane is linked to, certain or not; null for none, or for one that is not read.</summary>
    private HybridLiveTarget? LinkedTarget => CanShowApp && HybridLiveSourceFactory.Reads(AppTool) && Descriptor is { SessionId: { Length: > 0 } session, HistoryDirectory: { Length: > 0 } home }
        ? new(AppTool, home, session, CurrentStamp) : null;

    /// <summary>The app view is what the user sees of the pane.</summary>
    private bool AppSeen => AppShown && _inSight && !_disposed && !Closing && _app?.Element.IsLoaded == true;

    /// <summary>
    /// Brings the app view in line with the pane: made when it is first to be shown, told how the session stands, and given a reading of the conversation, or none. Run at
    /// every change of the pane's status, identity, view and sight, and with each look at its agent; it does nothing where nothing has changed.
    /// </summary>
    private void RefreshAppView()
    {
        if (_refreshingApp || _disposed) return;
        _refreshingApp = true;
        try
        {
            var can = CanShowApp;
            if (can && Descriptor.ViewMode == ViewMode.App && _app is null) OfferAppView();
            // Another start may be of another agent, or on another host. A pane without a terminal keeps the view for the next one.
            else if (!can && _views.Terminal is not null) DropAppView();
            RefreshViewButton(can);
            CoverFind();
            if (_app is not { } app) { Controller.ReleaseFeed(); return; }
            _follower!.Follow();
            app.Stand(Situation, Session);
        }
        finally { _refreshingApp = false; }
    }

    private AppSituation Situation => new(HybridLiveSourceFactory.Reads(AppTool), Descriptor.SessionId is { Length: > 0 }, Proof.Holds(Descriptor.SessionId), Proof.IsEmpty, SessionEnded);

    /// <summary>The pane, as what follows its conversation knows it.</summary>
    private sealed class FeedPane(SessionPane pane) : IAppFeedPane
    {
        public HybridLiveTarget? Seen => pane.AppSeen ? pane.LinkedTarget : null;
        public bool Holds(string session) => pane.Proof.Holds(session);
        public bool Names(string session) => pane.Proof.Names(session);
        public bool Ended => pane.SessionEnded;
        public bool Voided => pane._app?.Voided == true;
        public void Read(HybridFeedLease? lease) => pane._app?.Read(lease);
        public void Refresh() => pane.RefreshAppView();

        public async Task<bool> ProvesAsync(HybridLiveTarget target)
        {
            IReadOnlyList<TranscriptMessage> prompts = [];
            try { prompts = await Task.Run(() => HybridLiveSourceFactory.Prompts(target)); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { Diagnostics.Log("app view: whether the pane is in its conversation could not be told: " + exception.Message); }
            // Read of the pane as it was: in another run or conversation since, they prove nothing.
            return pane.LinkedTarget == target && pane.Proof.Holds(target.Session, prompts, TimeSpan.Zero);
        }
    }

    /// <summary>The run has ended, with its exit told or by a failure.</summary>
    private bool SessionEnded => Status == PaneStatus.Exited || Status == PaneStatus.Failed && !IsRunning;

    /// <summary>The open find bar lies under the app view, for verification.</summary>
    internal bool FindCovered => _findCovered;

    /// <summary>
    /// Lays the app view over the open find bar as over the terminal, or lets both be seen again. The bar is not closed for it: its row would go to the terminal, and the
    /// program in it be given another size.
    /// </summary>
    private void CoverFind()
    {
        var covered = AppShown && _find.IsOpen;
        if (_findCovered == covered) return;
        _findCovered = covered;
        _find.Cover(covered);
        PlaceFrame();
    }

    private void OfferAppView()
    {
        _follower ??= new AppFeedFollower(Controller, new FeedPane(this));
        var app = _app = new AppSessionView(_theme, () => ChooseView(ViewMode.Terminal), LinkFromApp, CopyFromApp);
        app.Element.Loaded += (_, _) => RefreshAppView();
        app.Element.Unloaded += (_, _) => RefreshAppView();
        app.Stand(Situation, Session);
        _views.UseAppSurface(app);
    }

    private void DropAppView()
    {
        if (_app is not { } gone) return;
        Controller.ReleaseFeed();
        _app = null;
        _views.UseAppSurface(null);
        gone.Dispose();
    }

    private void CloseAppView()
    {
        Controller.ReleaseFeed();
        _app?.Dispose();
    }

    private void RefreshViewButton(bool can)
    {
        // Not while the header is still being made.
        if (_viewButton is not { } button) return;
        var (glyph, words) = AppShown ? (TerminalGlyph, ToTerminalWords) : (AppGlyph, ToAppWords);
        if (AutomationProperties.GetName(button) != words)
        {
            if (button.Content is FontIcon icon) icon.Glyph = glyph;
            ToolTipService.SetToolTip(button, words);
            AutomationProperties.SetName(button, words);
        }
        if (_findButton is { } find && find.IsEnabled == AppShown) (find.IsEnabled, find.Opacity) = (!AppShown, AppShown ? 0.4 : 1);
        var to = can ? Visibility.Visible : Visibility.Collapsed;
        if (button.Visibility == to) return;
        button.Visibility = to;
        FitHeader();
    }

    private async void LinkFromApp()
    {
        try { await _link(this); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { SetStatus(Status, "Error: " + exception.Message); }
    }

    private void CopyFromApp(string text)
    {
        try { CopyToClipboard(text); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { SetStatus(Status, "Error: " + exception.Message); }
    }
}
