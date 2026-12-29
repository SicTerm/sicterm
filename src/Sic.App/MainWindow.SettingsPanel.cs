using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sic.Core.Appearance;

namespace Sic.App;

/// <summary>
/// Settings as a panel of the rail like Agent Workspaces, Folders and Sessions, the side panel's whole height (a drawer under the
/// panel shown from December 18 to 28, 2026): its rail button opens it, shuts the side panel while it shows, and goes to it from another
/// panel, and one rail pill is lit at a time. What is in it is in MainWindow.Settings.cs.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>The name Settings has among the panels (<see cref="_panels"/>), and in the settings file as the one shown.</summary>
    private const string SettingsPanel = "settings";

    /// <summary>Settings' own content: its pages, and at its foot the category's title over the strip of categories over the search box.</summary>
    private Grid _settingsRoot = null!;
    /// <summary>What the side panel shows for Settings: empty until <see cref="AttachSettings"/> puts its content in.</summary>
    private readonly Border _settingsHost = new();

    /// <summary>Whether the open side panel shows Settings (one that autohides may be out of view).</summary>
    internal bool SettingsOpen => _panelOpen && _preferences.ActivePanel == SettingsPanel;

    /// <summary>
    /// Shows Settings in the side panel, opening it if it is shut, on the category it was left on; <paramref name="tab"/> opens it on
    /// that category's page.
    /// </summary>
    internal void OpenSettings(string? tab = null, bool persist = true, bool animate = true)
    {
        // The page first, so the one left is not seen on the way.
        if (tab is not null) ShowSettingsTab(tab, persist);
        OpenPanel(SettingsPanel, persist, animate);
    }

    /// <summary>Settings comes into view (<see cref="SetPanelOpen"/>): its content is there, and what may have changed since is read again.</summary>
    private void SettingsComeIntoView()
    {
        AttachSettings();
        RefreshSettingsSummaries();
        if (_settingsCategory == SettingsTabs.Appearance) RefreshTerminalBackground();
    }

    /// <summary>Another panel takes Settings' place: a theme's preview and a search's mark go with it.</summary>
    private void SettingsLeaveView()
    {
        _themes.Forget();
        _settingsMarks.Children.Clear();
    }

    /// <summary>
    /// Puts Settings' content in its panel, once the window has loaded: Settings restored at launch on General or Agents ended SIC
    /// a second or two after its window appeared, in Microsoft.UI.Xaml.dll (0xC000027B, E_UNEXPECTED, no managed exception), and
    /// opened after launch it runs; why was not found.
    /// </summary>
    private void AttachSettings()
    {
        if (_settingsHost.Child is not null) return;
        if (_root.IsLoaded) { _settingsHost.Child = _settingsRoot; return; }
        void Attach(object sender, RoutedEventArgs args)
        {
            _root.Loaded -= Attach;
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { if (_settingsHost.Child is null) _settingsHost.Child = _settingsRoot; });
        }
        _root.Loaded += Attach;
    }

    /// <summary>The rail's pills: the shown panel's while the side panel is open, and no other.</summary>
    private void RefreshRailPills()
    {
        foreach (var (id, item) in _railItems) item.Pill.Visibility = _panelOpen && id == _preferences.ActivePanel ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Verification: which rail pills are lit.</summary>
    internal IReadOnlyList<string> RailPillsLit => _railItems.Where(item => item.Value.Pill.Visibility == Visibility.Visible).Select(item => item.Key).ToList();
}
