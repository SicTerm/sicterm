using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sic.Core.Appearance;
using Sic.Core.State;

namespace Sic.App;

/// <summary>
/// The window's own look as the user sets it, apart from the terminals': its text size (Settings → Appearance → Interface text
/// size, <see cref="TextSizes"/>), its density and what the sidebar's rows say (Settings → Layout), and the theme, with the
/// picker's preview and Match Windows.
/// </summary>
internal sealed partial class MainWindow
{
    // ---- Text size and density ----

    internal void SetInterfaceText(string size)
    {
        size = InterfaceText.Normalize(size);
        if (_preferences.InterfaceText == size) return;
        _preferences.InterfaceText = size;
        SavePreferences();
        ApplyInterface();
        SyncLayoutSwitches();
    }

    internal void SetInterfaceDensity(string density)
    {
        SetLayoutPreference(preferences => preferences.InterfaceDensity = InterfaceDensity.Normalize(density));
        ApplyDensity();
    }

    internal void SetSidebarDetail(string detail) => SetLayoutPreference(preferences => preferences.SidebarDetail = SidebarDetail.Normalize(detail));
    internal void SetShowAgentNames(bool on) => SetLayoutPreference(preferences => preferences.ShowAgentNames = on);

    private void ApplyDensity()
    {
        _theme.Sizes = InterfaceSizes.For(_preferences.InterfaceDensity);
        foreach (var pane in AllPanes) pane.ApplyInterface();
        _workspacePanelSignature = "";
        RefreshWorkspacePanel();
    }

    /// <summary>
    /// Draws the window's text at the size chosen, everywhere at once: what shows, the panels and pages that do not, and the tabs of
    /// the other workspaces. The terminals keep their own font size. Run on a change of the setting, and of Windows' text size, by
    /// which Windows scales the text itself but not the room the bars and the strip leave for it.
    /// </summary>
    private void ApplyInterface()
    {
        TextSizes.Use(_preferences.InterfaceText);
        _themes?.Refit();
        TextSizes.Redraw(_root);
        foreach (var (_, content) in _panels.Values) TextSizes.Redraw(content);
        TextSizes.Redraw(_settingsRoot);
        foreach (var page in _settingsPages.Values) TextSizes.Redraw(page);
        _tabNameWidths.Clear();
        foreach (var host in _open.Values)
        {
            TextSizes.Redraw(host.Header);
            TextSizes.Redraw(host.Item);
            host.Header.Height = TabContentHeight;
            FitCloseButton(host.Item);
            host.TeamMarkKey = "\0";
            RefreshTeamMark(host);
        }
        // The bars that are as tall as the strip.
        _rail.RowDefinitions[0].Height = new GridLength(StripHeight);
        _railMark.Height = _panelHeader.Height = StripHeight;
        FitSettingsDrawer();
        _stripHeader.MinHeight = TabContentHeight;
        _workspaceChipPill.Height = TabContentHeight;
        ApplyTabBarSide();
        // WinUI's own controls read their size again when their theme changes: to the other mode and back.
        var mode = _root.RequestedTheme;
        _root.RequestedTheme = mode == ElementTheme.Light ? ElementTheme.Dark : ElementTheme.Light;
        _root.RequestedTheme = mode;
        ApplyDensity();
        QueueTabFit();
        RenderLimits();
        FitStatusBar(_root.ActualWidth);
        QueueCommsRefresh();
    }

    /// <summary>Windows' own settings the window follows: its text size, and, with Match Windows on, whether apps are light or dark.</summary>
    private readonly Windows.UI.ViewManagement.UISettings _windowsSettings = new();

    private void WatchWindowsSettings()
    {
        // Both are raised on a thread of Windows' own, and the second for a new accent color too, which leaves the mode as it was.
        _windowsSettings.TextScaleFactorChanged += (_, _) => DispatcherQueue.TryEnqueue(() => { if (!_closing) ApplyInterface(); });
        _windowsSettings.ColorValuesChanged += (_, _) => DispatcherQueue.TryEnqueue(() => { if (!_closing) FollowWindowsMode(WindowsAppsLight()); });
    }

    // ---- The theme ----

    /// <summary>Between a high contrast theme and any other: the text and marks drawn quieter by fading are at full strength there, and faded again after.</summary>
    private void RefreshFaded()
    {
        foreach (var host in _open.Values)
        {
            if (host.TeamMark is { } mark) mark.Opacity = TeamMarkOpacity;
            foreach (var pane in host.Panes) pane.RefreshFaded();
        }
        PaintChipPill();
        RefreshAgentRows();
        RenderLimits();
        RenderCommsRoster(_commsRosterLead);
    }

    /// <summary>The theme chosen and the one shown, which differ only while the pointer rests on a card of the picker.</summary>
    private ThemePreview _themePreview = new(ThemeCatalog.Default.Id);

    /// <summary>The theme in use, whatever a preview shows: the saved one, or what stands in for one whose file cannot be used.</summary>
    private ThemeDefinition ChosenTheme => ThemeCatalog.Find(_themePreview.Chosen);

    /// <summary>What a saved theme comes to at startup and at Reload, by the themes there are then and by Match Windows (<see cref="ThemeGroups.Settle"/>).</summary>
    private ThemeDefinition SettledTheme(string? id) => ThemeGroups.Settle(id, _preferences.MatchWindows, WindowsAppsLight(), _preferences.OtherModeTheme, ThemeCatalog.All);

    /// <summary>Makes a theme the one to save. The one left behind, when it is of the other mode, is what Match Windows goes back to (<see cref="ThemeGroups.ForMode"/>).</summary>
    private void TakeTheme(ThemeDefinition theme)
    {
        if (ThemeCatalog.Has(_preferences.Theme) && ThemeCatalog.Find(_preferences.Theme) is var before && before.Light != theme.Light) _preferences.OtherModeTheme = before.Id;
        _preferences.Theme = theme.Id;
    }

    /// <summary>Chooses a theme and saves it; <paramref name="standsIn"/> for a saved one that is away (<see cref="ThemeCatalog.IsAway"/>), it is shown and the saved one kept.</summary>
    private void ApplyTheme(string id, bool standsIn = false)
    {
        _terminalPool?.Invalidate();
        var definition = ThemeCatalog.Find(id);
        if (!standsIn) TakeTheme(definition);
        _themePreview.Choose(definition.Id);
        PaintTheme(definition);
        SavePreferences();
        // The terminals keep their own palette (ThemeCatalog.Terminal): recoloring under a running agent broke its interface.
        RefreshThemePicker();
        RefreshSettingsSummaries();
    }

    /// <summary>A theme chosen in the picker. One of the other mode than Windows' turns Match Windows off, which would turn it back.</summary>
    internal void ChooseTheme(string id)
    {
        if (_preferences.MatchWindows && ThemeCatalog.Find(id).Light != WindowsAppsLight()) _preferences.MatchWindows = false;
        ApplyTheme(id);
        SyncMatchWindows();
    }

    /// <summary>Shows the window in a theme without choosing it: nothing is saved, and <see cref="EndThemePreview"/> takes it all back.</summary>
    internal void PreviewTheme(string id)
    {
        if (!_closing && _windowActive && ThemePageInSight && _themePreview.Show(id) is { } shown) PaintTheme(ThemeCatalog.Find(shown));
    }

    /// <summary>Whether the page with the theme cards can be seen: a rest that ends as the panel or the sidebar goes shows nothing.</summary>
    private bool ThemePageInSight => SettingsOpen && _panelOpen && (!SidebarOverlays || _sidebarOut) && _themes.IsLoaded;

    /// <summary>Any key ends a preview, Escape and the ones that leave the page among them: it belongs to the pointer at rest.</summary>
    private void WatchPreviewKeys() =>
        _root.AddHandler(UIElement.PreviewKeyDownEvent, new Microsoft.UI.Xaml.Input.KeyEventHandler((_, _) => _themes?.Forget()), handledEventsToo: true);

    internal void EndThemePreview()
    {
        if (_themePreview.End() is { } chosen && !_closing) PaintTheme(ThemeCatalog.Find(chosen));
    }

    /// <summary>Settings → Appearance → Match Windows: the theme's family stays, and its light or dark one follows Windows' apps.</summary>
    internal void SetMatchWindows(bool on)
    {
        if (_preferences.MatchWindows == on) return;
        _preferences.MatchWindows = on;
        SavePreferences();
        if (on) FollowWindowsMode(WindowsAppsLight());
        SyncMatchWindows();
    }

    /// <summary>With Match Windows on, turns to the family's theme for the mode; nothing when it is that already, or has none.</summary>
    internal void FollowWindowsMode(bool light)
    {
        if (!_preferences.MatchWindows) return;
        var next = ThemeGroups.ForMode(ChosenTheme, light, _preferences.OtherModeTheme, ThemeCatalog.All);
        if (next.Id != ChosenTheme.Id) ApplyTheme(next.Id, ThemeCatalog.IsAway(_preferences.Theme));
    }

    private ToggleSwitch? _matchWindows;

    private void SyncMatchWindows()
    {
        if (_matchWindows is { } toggle && toggle.IsOn != _preferences.MatchWindows) toggle.IsOn = _preferences.MatchWindows;
    }
}
