using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Sic.App.Controls;
using Sic.Core.Agents;
using Sic.Core.Appearance;
using Sic.Core.Hosts;
using Sic.Core.State;

namespace Sic.App;

/// <summary>The smoke test's checks of the window's own look: its text size, narrow pane headers, the theme cards' preview, and Match Windows.</summary>
internal sealed partial class MainWindow
{
    private async Task CheckInterfaceAsync()
    {
        var wrong = new List<string>();
        void Check(string what, bool right) { if (!right) wrong.Add(what); }

        // Interface text size: the bars, the rows and the headers are drawn at it, their heights follow, the terminal's font does
        // not, and going back to 100 % leaves everything as it was.
        var pane = AllPanes.First(item => item.IsRunning && ReferenceEquals(HostOf(item), SelectedHost));
        var terminalFont = _preferences.FontSize;
        (double Tab, double Row, double Header, double Title, double Strip) Sizes() =>
            (SelectedHost!.Title.FontSize, _workspaceRows.Values.SelectMany(view => view.TabRows).First().Parts.Name.FontSize, pane.Header.ActualHeight, pane.HeaderTitleSize, _rail.RowDefinitions[0].Height.Value);
        await Task.Delay(100);
        var usual = Sizes();
        var cardColumns = new HashSet<int> { _themes.Columns };
        foreach (var size in InterfaceText.Choices.Where(size => InterfaceText.Percent(size) != 100))
        {
            var share = InterfaceText.Percent(size) / 100d;
            SetInterfaceText(size);
            await Task.Delay(150);
            var now = Sizes();
            Check($"{size}: {now} of {usual}", Math.Abs(now.Tab - usual.Tab * share) <= 0.5 && Math.Abs(now.Row - usual.Row * share) <= 0.5 && Math.Abs(now.Title - usual.Title * share) <= 0.5
                && (share < 1 || now.Header >= usual.Header && now.Strip >= usual.Strip));
            Check(size + " not saved", SavedPreferences(() => new AppPreferences()).InterfaceText == size);
            Check(size + " changed the terminal's font", _preferences.FontSize == terminalFont);
            Check(size + ": a header is cut off", AllPanes.Where(item => item.Header.IsLoaded && item.Header.ActualWidth > 0).All(item => item.HeaderFits()));
            // The theme cards' columns go by the text's size as well as by the width.
            var columns = (int)Math.Clamp(Math.Floor((_themes.ActualWidth + 8) / (124 * Math.Max(1, TextSizes.Scale) + 8)), 1, 3);
            cardColumns.Add(columns);
            Check($"{size}: the theme cards lie in {_themes.Columns} columns, not {columns}", _themes.Columns == columns);
            Check(size + ": the drop list shows " + ((_choiceBoxes["Interface text size"].Box.SelectedItem as ComboBoxItem)?.Tag as string), (_choiceBoxes["Interface text size"].Box.SelectedItem as ComboBoxItem)?.Tag as string == size);
        }
        SetInterfaceText(InterfaceText.Default);
        await Task.Delay(150);
        Check($"back at 100 %: {Sizes()}, not {usual}", Sizes() == usual);
        Check("no text size changes the theme cards' columns, so theirs was not checked", cardColumns.Count > 1);

        // A pane's header at the widths of a narrow split: the name, the state that wants the user and Close are there and whole,
        // and what the header has no room for is in its menu.
        var header = pane.Header;
        foreach (var width in new[] { 160d, 200, 240, 280, 360, 520 })
        {
            header.Width = width;
            header.HorizontalAlignment = HorizontalAlignment.Left;
            await Task.Delay(60);
            Check($"a header {width} wide does not fit: {pane.HeaderShows}", pane.HeaderFits());
            Check($"neither its buttons nor their menu in a header {width} wide", pane.HeaderToolsShown.Buttons != pane.HeaderToolsShown.Menu && (width > 200 || pane.HeaderToolsShown.Menu));
        }
        // What an action could not do has a mark there while its words are cut, with all of them in its tooltip; and none once they are whole.
        const string failed = @"Folder not found: C:\Repos\Harbor Website\Gone";
        header.Width = 170;
        pane.SayState(failed);
        await Task.Delay(60);
        Check($"an error has no mark in a narrow header: {pane.HeaderAlert}", pane.HeaderAlert is { Marked: true } alert && alert.Cut.SequenceEqual([failed]) && alert.Tip == failed && pane.HeaderFits());
        pane.SayState("Running");
        await Task.Delay(60);
        Check("an error's mark stayed", pane.HeaderAlert is { Marked: false, Cut.Count: 0 });
        // An error while a sub-agent waits: each is in the header, or in its mark's words and its menu.
        pane.Presence.Report(new ProgramStatus(ProgramState.Blocked, Kind: "permission"), DateTimeOffset.UtcNow);
        RefreshPresence(HostOf(pane)!);
        const string waits = "Waiting on prompt";
        pane.ShowTeam(new SessionPane.TeamBadges(false, false, "Reviewer", null, null, false, false, waits, Sic.Core.Teams.SpineState.Blocked));
        pane.SayState(failed);
        foreach (var width in new[] { 180d, 280, 640 })
        {
            header.Width = width;
            await Task.Delay(60);
            var (cut, shows) = (pane.HeaderAlert, pane.HeaderShows!);
            Check($"in a header {width} wide an error beside a wait is not told: {shows}, {cut}", (cut.Marked && cut.Cut.Contains(failed) && cut.Tip.Contains(failed, StringComparison.Ordinal) || width == 640 && shows.State > 0 && !cut.Cut.Contains(failed))
                && (shows.Waiting > 0 || cut.Cut.Contains(waits)) && pane.HeaderFits());
        }
        pane.ShowTeam(null);
        pane.SayState("Running");
        pane.Presence.Report(new ProgramStatus(ProgramState.Clear), DateTimeOffset.UtcNow);
        RefreshPresence(HostOf(pane)!);
        header.Width = double.NaN;
        header.HorizontalAlignment = HorizontalAlignment.Stretch;
        await Task.Delay(60);
        // It measures a workspace's row, which is laid out only while its panel shows; the theme cards after it are in Settings.
        OpenPanel("workspaces", animate: false);
        await EventuallyAsync(() => _workspaceRows.GetValueOrDefault(_workspace!.Id) is { Row: { IsLoaded: true, ActualWidth: > 0 } });
        await CheckStatesAsync(pane, Check);
        OpenSettings(SettingsTabs.Appearance, animate: false);
        await EventuallyAsync(() => _themes.IsLoaded && _themes.ActualWidth > 0);
        await CheckConsultLooksAsync(pane, Check);

        // A theme card's preview: shown after a rest, saved nowhere, and gone with everything as it was once the pointer leaves, the
        // page turns or the window is no longer in front; a click chooses.
        var chosen = _preferences.Theme;
        var other = _themes.Ids.First(id => ThemeCatalog.Find(id).Light != ThemeCatalog.Find(chosen).Light);
        var third = _themes.Ids.Last();
        var fileBefore = SavedPreferences(() => new AppPreferences()).Theme;
        string Colors() => string.Join(" ", new[] { _theme.Base, _theme.Panel, _theme.Accent, _theme.Text, _theme.Rail, SelectedHost!.Paint.HeaderInk }.Select(brush => brush.Color)) + " " + _root.RequestedTheme;
        var colors = Colors();
        // Its window is not in front in every run; a preview asks that it is.
        var active = _windowActive;
        _windowActive = true;
        // Nor has the real pointer a say. Another window that comes in front ends a preview, as it should: then it is waited for again.
        _themes.IsHitTestVisible = false;
        // It may be in front again by the time it is looked at, so what counts is whether it was away.
        var away = 0;
        void Left(object sender, WindowActivatedEventArgs args) { if (args.WindowActivationState == WindowActivationState.Deactivated) away++; }
        Activated += Left;
        async Task<bool> PreviewedAsync(string id)
        {
            for (var tries = 0; tries < 3; tries++)
            {
                _windowActive = true;
                var before = away;
                _themes.Enter(id);
                if (await EventuallyAsync(() => _theme.Definition.Id == id)) return true;
                if (_windowActive && away == before) break;
            }
            return false;
        }
        string Preview() => $" (in front {_windowActive}, away {away} times, the page in sight {ThemePageInSight}, shown {_theme.Definition.Id})";
        _themes.Enter(other);
        await Task.Delay(100);
        Check("a preview before a rest", _theme.Definition.Id == chosen);
        Check("no preview after a rest" + Preview(), await EventuallyAsync(() => _theme.Definition.Id == other) || (!_windowActive || away > 0) && await PreviewedAsync(other));
        Check("a preview was chosen or saved", _preferences.Theme == chosen && _themes.SelectedId == chosen && SavedPreferences(() => new AppPreferences()).Theme == fileBefore);
        _themes.Exit();
        Check("a preview did not go", await EventuallyAsync(() => _theme.Definition.Id == chosen));
        Check("a preview left colors behind: " + Colors() + ", not " + colors, Colors() == colors);
        foreach (var (how, leave) in new (string, Action)[]
        {
            ("the page turned", () => ShowSettingsTab(SettingsTabs.Layout)), ("the picker let go", () => _themes.Forget()),
            ("the panel was shut by its shortcut", () => _ = HandleShortcutAsync("toggle-panel")), ("a terminal's shortcut was pressed", () => _ = HandleShortcutAsync("find-next")),
            ("another panel was chosen", () => OpenPanel("workspaces")), ("Settings was closed", () => TogglePanel(SettingsPanel))
        })
        {
            OpenSettings(SettingsTabs.Appearance, animate: false);
            await EventuallyAsync(() => _themes.IsLoaded);
            await Task.Delay(100);
            var previewed = await PreviewedAsync(third);
            Check("no preview before " + how + Preview(), previewed);
            leave();
            Check("a preview stayed when " + how, await EventuallyAsync(() => _theme.Definition.Id == chosen) && Colors() == colors);
        }
        // One waited for as its page goes is not shown after all, though the pointer is told of nothing.
        OpenSettings(SettingsTabs.Appearance, animate: false);
        await EventuallyAsync(() => _themes.IsLoaded);
        _themes.Enter(third);
        await SetPanelOpen(false, persist: false, animate: false);
        PreviewTheme(third);
        await Task.Delay(ThemePreview.Rest + TimeSpan.FromMilliseconds(200));
        Check("a preview was shown behind a shut panel", _theme.Definition.Id == chosen && Colors() == colors);
        // The pointer on another card while the keyboard presses Export: the chosen theme is copied, and the preview is gone.
        OpenSettings(SettingsTabs.Appearance, animate: false);
        await EventuallyAsync(() => _themes.IsLoaded);
        var toCopy = await PreviewedAsync(third);
        Check("no preview before the copy" + Preview(), toCopy);
        CopyThemeToFile();
        var copied = SavedPreferences(() => new AppPreferences()).Theme;
        Check($"the copy is of {copied}, the theme chosen being {chosen}", copied == chosen + "-copy" && _theme.Definition.Id == copied && Colors() == colors);
        File.Delete(Path.Combine(ThemesFolder, copied + ThemeFiles.Extension));
        ReloadThemes(notify: false);
        Check("a copy whose file is gone stayed", _theme.Definition.Id == ThemeCatalog.Default.Id);
        ApplyTheme(chosen);
        await Task.Delay(100);
        Activated -= Left;
        _windowActive = active;
        _themes.IsHitTestVisible = true;

        // Match Windows is off until turned on; then the theme's family stays and its light or dark one follows Windows' apps; a
        // theme of the other mode chosen by hand turns it off.
        Check("Match Windows is on by itself", !_preferences.MatchWindows);
        FollowWindowsMode(!ThemeCatalog.Find(chosen).Light);
        Check("Windows' mode was followed with Match Windows off", _preferences.Theme == chosen);
        ApplyTheme("navy-dark");
        SetMatchWindows(true);
        FollowWindowsMode(light: true);
        Check("light: " + _preferences.Theme, _preferences.Theme == "navy-light");
        FollowWindowsMode(light: false);
        Check("dark: " + _preferences.Theme, _preferences.Theme == "navy-dark");
        ChooseTheme(WindowsAppsLight() ? "sic-dark" : "sic-light");
        Check("Match Windows stayed on over a choice of the other mode", !_preferences.MatchWindows && _matchWindows is { IsOn: false });
        ApplyTheme(chosen);
        Check("the theme was not put back", Colors() == colors);
        if (wrong.Count > 0) throw new InvalidOperationException("The window's text size, narrow headers or theme cards were not as expected: " + string.Join("; ", wrong) + ".");
    }

    /// <summary>A session's state where a window alone shows it: fitted anew after a change out of view, said again when only its words change, and drawn once for a change of many.</summary>
    private async Task CheckStatesAsync(SessionPane pane, Action<string, bool> check)
    {
        // A header out of view as its team's words come and go is right once its tab is back.
        var home = HostOf(pane)!;
        var elsewhere = StripHosts.First(host => !ReferenceEquals(host, home));
        async Task AwayAsync(Action change)
        {
            _tabs.SelectedItem = elsewhere.Item;
            await EventuallyAsync(() => !pane.Header.IsLoaded);
            change();
            await Task.Delay(60);
            _tabs.SelectedItem = home.Item;
            await EventuallyAsync(() => pane.Header.IsLoaded);
            await Task.Delay(100);
        }
        await AwayAsync(() => pane.ShowTeam(new SessionPane.TeamBadges(false, false, "Reviewer", null, null, false, false, "Waiting on prompt", Sic.Core.Teams.SpineState.Blocked)));
        check($"a header does not show what came while its tab was away: {pane.HeaderShows}", pane.HeaderShows is { Waiting: > 0 } && pane.HeaderFits());
        await AwayAsync(() => pane.ShowTeam(null));
        check($"a header shows a team that is gone: {pane.HeaderShows}", pane.HeaderShows is { Waiting: 0 } && pane.TeamShown is { Shown: false, Waiting: "", Role: "" });

        // Blocked for a permission, then for a sign-in: the same state with other words.
        string Said() => (home.Card?.Facts?.State ?? "") + " / " + Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(home.Item);
        foreach (var (kind, words) in new[] { ("permission", "Needs you (permission)"), ("auth", "Needs you (sign-in)") })
        {
            pane.Presence.Report(new ProgramStatus(ProgramState.Blocked, Kind: kind), DateTimeOffset.UtcNow);
            RefreshPresence(home);
            check($"waiting for {kind} is said as {Said()}", Said().Split(words).Length == 3);
        }
        pane.Presence.Report(new ProgramStatus(ProgramState.Clear), DateTimeOffset.UtcNow);
        RefreshPresence(home);

        // A layout change draws every tab's row once, however many tabs there are.
        var drawn = WorkspaceStatesDrawn;
        SetShowAgentNames(!_preferences.ShowAgentNames);
        var once = WorkspaceStatesDrawn - drawn;
        SetShowAgentNames(!_preferences.ShowAgentNames);
        check($"a layout change drew the rows {once} times with {_open.Count} tabs", once == 1 && _open.Count > 1);

        // A host's badge gives way to its workspace's name, and never pushes out what waits there.
        var view = _workspaceRows[_workspace!.Id];
        var width = view.Row.Width;
        double Named() { view.Row.UpdateLayout(); return view.Name.ActualWidth; }
        (view.Exception.Text, view.Exception.Visibility) = ("1 waiting", Visibility.Visible);
        foreach (var row in new[] { 200d, 240, 640 })
        {
            view.Row.Width = row;
            view.Host.Visibility = Visibility.Collapsed;
            var alone = Named();
            (view.Host.Tag, view.Host.Child, view.Host.Visibility) = ("smoke", HostBadge("Ubuntu-24.04-LTS"), Visibility.Visible);
            var beside = Named();
            var end = view.Exception.TransformToVisual(view.Row).TransformPoint(default).X + view.Exception.ActualWidth;
            var badge = ((NameAndBadge)view.Host.Parent).BadgeWidth;
            var over = badge > 0 && view.Host.TransformToVisual(view.Name).TransformPoint(default).X < Math.Min(alone, view.Name.DesiredSize.Width);
            check($"in a row {row} wide the name has {beside} of {alone} beside a badge of {badge}{(over ? " over it" : "")}, and what waits ends at {end}", Math.Abs(beside - alone) < 1 && !over && end <= row && (row < 640 || badge > 0));
        }
        view.Row.Width = width;
        RefreshWorkspaceStates();
        check("the badge stayed", view.Host.Visibility == Visibility.Collapsed);

        // A folder in a distribution is not File Explorer's to open: not by the button, the menus or the shortcut.
        var placeholder = AllPanes.First(item => !item.IsRunning && item.Descriptor.WorkingDirectory.Length > 0);
        var (own, said) = (placeholder.Descriptor, placeholder.StatusText);
        check("a folder here cannot be opened", placeholder is { CanOpenFolder: true, FolderButtonOn: true });
        placeholder.UpdateIdentity(own with { Host = HostTarget.Wsl("Ubuntu"), WorkingDirectory = "/home/me/site" });
        LastExplorerFolder = "none";
        await OpenPaneFolderAsync(placeholder);
        check($"a folder in a distribution can be opened: {LastExplorerFolder}, '{placeholder.StatusText}'", placeholder is { CanOpenFolder: false, FolderButtonOn: false } && LastExplorerFolder == "none" && placeholder.StatusText == said);
        placeholder.UpdateIdentity(own);
        ShowTeamBadges(pane);
    }
}
