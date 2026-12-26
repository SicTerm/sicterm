using Sic.App.Controls;
using Sic.Core.Appearance;
using Sic.Core.State;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace Sic.App;

/// <summary>
/// Settings as a drawer along the side panel's foot (December 18, 2026): the panel shown above it (Agent Workspaces, Folders or
/// Sessions) stays in view, so a change made in Settings shows there as it is made. The rail's Settings button slides it up and
/// down, opening the side panel too when it is shut, and its pill is lit while it is open beside the shown panel's own. The
/// drawer's top edge drags to resize it; that height and whether it is open are saved. Until it is dragged, and again after a
/// double-click on the edge, it takes the panel but for a strip at the top, whatever the window's size
/// (<see cref="PanelLayout.OpenSettingsHeight"/>).
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>Settings' own content (MainWindow.Settings.cs): its pages, and at its foot the title bar over the strip of categories over the search box.</summary>
    private UIElement _settingsRoot = null!;
    private readonly Border _settingsDrawer = new() { Height = 0, Visibility = Visibility.Collapsed };
    private PaneSplitter _settingsEdge = null!;
    private Storyboard? _settingsMotion;
    /// <summary>The drawer's height while open, clamped to the panel's room as it stands.</summary>
    private double _settingsHeight = PanelLayout.DefaultSettingsHeight;
    /// <summary>The drawer's height as its edge was pressed, which a drag is measured against (<see cref="PanelLayout.HeightDraggedTo"/>).</summary>
    private double _settingsDragFrom;
    /// <summary>
    /// Whether Settings opened the side panel from shut and holds it only for itself (never saved): closing Settings then shuts
    /// the panel too, in one slide, and hiding the panel closes Settings with it. A panel chosen on the rail claims the panel
    /// (<see cref="OpenPanel"/>), after which closing Settings leaves it open.
    /// </summary>
    private bool _settingsBorrowedPanel;

    /// <summary>Whether the Settings drawer is open (the side panel may be shut over it).</summary>
    internal bool SettingsOpen => _preferences.SettingsOpen;

    /// <summary>Verification: the drawer's height as laid out, and the panel above it.</summary>
    internal (double Drawer, double Above) SettingsDrawerHeights => (_settingsDrawer.ActualHeight, _panelContent.ActualHeight);

    /// <summary>The drawer and its edge, under the panel's content in rows 2 and 3 of the panel's body.</summary>
    private void BuildSettingsDrawer()
    {
        _settingsHeight = OpenSettingsHeight();
        _settingsEdge = new PaneSplitter(rows: true, () => _settingsDrawer.ActualHeight, ResizeSettings, _theme) { Reversed = true, Visibility = Visibility.Collapsed };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_settingsEdge, "Settings height: drag to resize, double-click to reset");
        _settingsEdge.DragStarted += () => _settingsDragFrom = _settingsDrawer.Height;
        _settingsEdge.Released += () => { if (PanelLayout.HeightDraggedTo(_settingsDragFrom, _settingsDrawer.Height) is { } height) SetSettingsHeight(height); };
        _settingsEdge.AddHandler(UIElement.DoubleTappedEvent, new DoubleTappedEventHandler((_, args) => { args.Handled = true; ResetSettingsHeight(); }), handledEventsToo: true);
        Grid.SetRow(_settingsEdge, 2); _panelBody.Children.Add(_settingsEdge);
        _settingsDrawer.Background = _theme.Panel;
        Grid.SetRow(_settingsDrawer, 3); _panelBody.Children.Add(_settingsDrawer);
        // Clipped to its height as it slides, so its pages never spill over the panel above.
        _settingsDrawer.SizeChanged += (_, args) => (_settingsDrawer.Clip ??= new RectangleGeometry()).Rect = new Windows.Foundation.Rect(0, 0, args.NewSize.Width, args.NewSize.Height);
        // The room changes with the window, and with the header's height, which follows the interface's text size.
        _panelBody.SizeChanged += (_, _) => FitSettingsDrawer();
        _panelHeader.SizeChanged += (_, _) => FitSettingsDrawer();
    }

    /// <summary>
    /// The open drawer at its height for the room as it is now. A height dragged in a taller window is fitted, and saved as it was.
    /// </summary>
    private void FitSettingsDrawer()
    {
        if (!SettingsOpen || _settingsMotion is not null || _settingsEdge.IsDragging) return;
        var fitted = OpenSettingsHeight();
        if (Math.Abs(_settingsDrawer.Height - fitted) >= 0.5) _settingsDrawer.Height = _settingsHeight = fitted;
    }

    /// <summary>The room the panel's content and the drawer share: the panel under its header; unknown before the first layout.</summary>
    private double SettingsRoom => _panelBody.ActualHeight > 0 ? _panelBody.ActualHeight - _panelHeader.ActualHeight : double.PositiveInfinity;

    /// <summary>The height the open drawer has now: the one dragged, fitted to the room, or else all of the room but the strip above it.</summary>
    private int OpenSettingsHeight() => PanelLayout.OpenSettingsHeight(SettingsRoom, _preferences.DraggedSettingsHeight, TextSizes.Scale * TextSizes.WindowsScale);

    /// <summary>A double-click on the drawer's edge: the dragged height forgotten, and the window's size followed again.</summary>
    internal void ResetSettingsHeight()
    {
        (_preferences.SettingsHeight, _preferences.SettingsHeightDragged) = (PanelLayout.DefaultSettingsHeight, false);
        // The second press of the double-click may not have been let go yet: from here it drags nothing.
        _settingsDragFrom = _settingsDrawer.Height = _settingsHeight = OpenSettingsHeight();
        SavePreferences();
    }

    /// <summary>A drag of the drawer's edge: the height asked for, clamped, applied at once.</summary>
    private void ResizeSettings(double requested)
    {
        _settingsHeight = PanelLayout.ClampSettingsHeight((int)Math.Round(requested), SettingsRoom);
        _settingsDrawer.Height = _settingsHeight;
    }

    /// <summary>
    /// Sets the drawer's height, clamped, and saves it as dragged: the end of a drag, and the smoke. It is the drawer's from then on.
    /// </summary>
    internal int SetSettingsHeight(int height)
    {
        ResizeSettings(height);
        (_preferences.SettingsHeight, _preferences.SettingsHeightDragged) = ((int)_settingsHeight, true);
        SavePreferences();
        return _preferences.SettingsHeight;
    }

    /// <summary>The rail's Settings button: shut while it shows; otherwise open, with the side panel when that is shut.</summary>
    private void ToggleSettings()
    {
        if (_panelOpen && SettingsOpen) CloseSettingsDrawer();
        else OpenSettings();
    }

    /// <summary>
    /// Opens the drawer, and the side panel with it when that is shut (the drawer then in place as the panel slides out), on the
    /// category it was left on; <paramref name="tab"/> opens it on that category's page.
    /// </summary>
    internal void OpenSettings(string? tab = null, bool persist = true, bool animate = true)
    {
        var panelShut = !_panelOpen;
        // Opened over a shut panel, Settings borrows it; opened beside a panel already open, it does not. Asked for another page
        // while open, it keeps what it had.
        if (panelShut) _settingsBorrowedPanel = true;
        else if (!SettingsOpen) _settingsBorrowedPanel = false;
        SetSettingsOpen(true, persist, animate && !panelShut);
        if (tab is not null) ShowSettingsTab(tab, persist);
        // An open panel that has autohidden comes out with it, or Settings would open out of sight.
        if (panelShut || SidebarOverlays && !_sidebarOut) _ = SetPanelOpen(true, persist, animate);
    }

    /// <summary>
    /// The drawer's ✕ and the rail's Settings button while it shows: the drawer slides down, the panel above takes the room. When
    /// Settings borrowed the panel, the panel slides shut with the drawer in place instead, which rests once the panel is shut
    /// (<see cref="SetPanelOpen"/>), so the panel above never shows on its own between the two.
    /// </summary>
    internal void CloseSettingsDrawer()
    {
        if (_settingsBorrowedPanel && _panelOpen) _ = SetPanelOpen(false);
        else SetSettingsOpen(false);
    }

    /// <summary>
    /// Opens or shuts the drawer, sliding it (80 ms up, 60 ms down, Settings → Motion permitting) unless asked not to; saved
    /// unless restoring. Its content joins once the window has loaded: Settings restored at launch on General or Agents ended SIC
    /// a second or two after its window appeared, in Microsoft.UI.Xaml.dll (0xC000027B, E_UNEXPECTED, no managed exception), and
    /// opened after launch it runs; why was not found.
    /// </summary>
    internal void SetSettingsOpen(bool open, bool persist = true, bool animate = true)
    {
        _preferences.SettingsOpen = open;
        if (!open) _settingsBorrowedPanel = false;
        if (!open) _themes?.Forget();
        if (persist) SavePreferences();
        PlacePanelFoot();
        RefreshRailPills();
        if (open)
        {
            AttachSettings();
            RefreshSettingsSummaries();
            if (_settingsCategory == SettingsTabs.Appearance) RefreshTerminalBackground();
            // Open already (another page asked for), it keeps the height it has. Restored at launch, it is fitted once laid out.
            if (_settingsDrawer.Visibility != Visibility.Visible || _settingsDrawer.Height <= 0) _settingsHeight = OpenSettingsHeight();
            _settingsDrawer.Visibility = _settingsEdge.Visibility = Visibility.Visible;
        }
        _ = SlideSettingsAsync(open, animate && PanelSlides);
    }

    private void AttachSettings()
    {
        if (_settingsDrawer.Child is not null) return;
        if (_root.IsLoaded) { _settingsDrawer.Child = _settingsRoot; return; }
        void Attach(object sender, RoutedEventArgs args)
        {
            _root.Loaded -= Attach;
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { if (_settingsDrawer.Child is null) _settingsDrawer.Child = _settingsRoot; });
        }
        _root.Loaded += Attach;
    }

    /// <summary>The drawer's height animated up or down; one interrupted carries on from where it is. At rest shut, it is collapsed and takes no input.</summary>
    private async Task SlideSettingsAsync(bool open, bool animate)
    {
        var target = open ? _settingsHeight : 0;
        var from = _settingsDrawer.Visibility == Visibility.Collapsed ? 0 : double.IsNaN(_settingsDrawer.Height) ? _settingsDrawer.ActualHeight : _settingsDrawer.Height;
        if (_settingsMotion is { } running) { _settingsMotion = null; running.Stop(); }
        if (!animate || Math.Abs(target - from) < 0.5) { RestSettings(target); return; }
        _settingsDrawer.Height = from;
        var whole = open ? PanelOpenDuration : PanelCloseDuration;
        var duration = TimeSpan.FromMilliseconds(Math.Max(1, whole.TotalMilliseconds * Math.Abs(target - from) / Math.Max(1, _settingsHeight)));
        var animation = new DoubleAnimation
        {
            From = from, To = target, Duration = new Duration(duration), EnableDependentAnimation = true,
            EasingFunction = new ExponentialEase { EasingMode = open ? EasingMode.EaseOut : EasingMode.EaseIn, Exponent = open ? 5 : 4 }
        };
        Storyboard.SetTarget(animation, _settingsDrawer);
        Storyboard.SetTargetProperty(animation, "Height");
        var motion = new Storyboard();
        motion.Children.Add(animation);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        motion.Completed += (_, _) => completed.TrySetResult();
        _settingsMotion = motion;
        motion.Begin();
        // The compositor does not tick while the window is hidden; a slide that never completes must not leave the drawer half-way.
        await Task.WhenAny(completed.Task, Task.Delay(duration + TimeSpan.FromSeconds(1)));
        if (!ReferenceEquals(_settingsMotion, motion)) return;
        _settingsMotion = null;
        motion.Stop();
        RestSettings(target);
    }

    private void RestSettings(double height)
    {
        // A resize during the slide was skipped by FitSettingsDrawer, so the target may be stale: fitted again to the room now,
        // as that would have.
        if (height > 0 && SettingsOpen && !_settingsEdge.IsDragging && double.IsFinite(SettingsRoom))
            height = _settingsHeight = OpenSettingsHeight();
        _settingsDrawer.Height = height;
        if (height != 0) return;
        _settingsDrawer.Visibility = _settingsEdge.Visibility = Visibility.Collapsed;
    }

    /// <summary>The rail's pills: the shown panel's while the side panel is open, and Settings' beside it while the drawer is open too.</summary>
    private void RefreshRailPills()
    {
        foreach (var (id, item) in _railItems)
        {
            var lit = _panelOpen && (id == _preferences.ActivePanel || id == "settings" && SettingsOpen);
            item.Pill.Visibility = lit ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>Verification: which rail pills are lit.</summary>
    internal IReadOnlyList<string> RailPillsLit => _railItems.Where(item => item.Value.Pill.Visibility == Visibility.Visible).Select(item => item.Key).ToList();
}
