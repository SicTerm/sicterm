using Sic.App.Controls;
using Sic.Core.Agents;
using Sic.Core.Appearance;
using Sic.Core.Hosts;
using Sic.Core.State;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace Sic.App;

/// <summary>
/// A workspace as the window holds it: the group of tabs of one folder in the Folders list, or Scratch for the tabs outside every
/// listed folder, with a strip of its own (docs/decisions/workspaces.md). The current workspace's tabs are the tab view's items;
/// every other workspace keeps its tabs in <see cref="Parked"/>, in strip order, their panes and terminals alive and out of view
/// as an unselected tab's are. <see cref="Id"/> is the folder as the list keeps it, or <see cref="Workspaces.ScratchId"/>;
/// <see cref="Home"/> is the folder, null for Scratch. <see cref="SelectedTabId"/> is the tab the strip shows when the workspace
/// is switched to, kept while it is parked.
/// </summary>
internal sealed class Workspace
{
    internal required string Id { get; init; }
    internal string? Home { get; init; }
    internal List<TabViewItem> Parked { get; } = [];
    internal string? SelectedTabId { get; set; }
    internal bool IsScratch => Home is null;
}

/// <summary>
/// Workspaces: groups of tabs, each with a tab strip of its own, one per folder in the Folders list and Scratch for the rest
/// (docs/decisions/workspaces.md). Since November 8, 2026 the folder decides: a tab belongs to the workspace of the deepest
/// listed folder holding its first pane's working folder (<see cref="Workspaces.RootFor"/>), a new tab is placed there as it
/// opens (<see cref="PlaceTab"/>), the tabs regroup when a folder is added or removed, and a layout read back regroups by the
/// same rule, so nothing about a workspace is made, named or moved by hand. Switching swaps the strip whole (<see cref="SwitchWorkspace"/>);
/// the Workspaces panel lists them, each open to its sessions until its chevron folds it to a row with a second line; the
/// indicator at the head of the strip names the current one and lists them all on a right-click.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>The rail's glyph for the Agent Workspaces panel (Workspaces, then Agents, until November 9, 2026): a robot (E99A), for the agents open in
    /// each workspace; four tiles (E8A9) until Chris chose it from a page of candidates that day.</summary>
    internal const string WorkspaceGlyph = "\uE99A";

    /// <summary>The rail's glyph for Sessions, and the empty window's Open Sessions: a magnifier (E721), since the panel searches every
    /// conversation; a three-line list (EA37) until November 9, 2026.</summary>
    internal const string SearchGlyph = "\uE721";
    /// <summary>The rail's glyph for Folders, and a workspace's while its folder has no emoji.</summary>
    internal const string FolderGlyph = "";
    /// <summary>Scratch's glyph: a note, for the sessions outside every listed folder.</summary>
    internal const string ScratchGlyph = "";
    private readonly List<Workspace> _workspaces = [];
    private Workspace _workspace = null!;
    // Set while the strip's items are swapped for another workspace's, so the selection changes on the way are not acted on.
    private bool _switchingWorkspace;
    // Set while a tab is between workspaces (MoveTabToWorkspace): a Scratch just made for it is empty until the tab lands, and must not be trimmed on the way.
    private bool _movingTab;
    private StackPanel _workspaceList = null!;
    private readonly Dictionary<string, WorkspaceRowView> _workspaceRows = new(FolderKeyComparer.Instance);
    private string _workspacePanelSignature = "";
    private Border _workspaceBadge = null!;
    private Button _workspaceChip = null!;
    private TextBlock _workspaceChipText = null!;
    private TextBlock _workspaceChipMark = null!;
    private FontIcon _workspaceChipGlyph = null!;
    /// <summary>The indicator's live brushes, recolored for the workspace's folder color and the theme (<see cref="RefreshWorkspaceChip"/>).</summary>
    private readonly SolidColorBrush _chipFill = new(Microsoft.UI.Colors.Transparent), _chipHover = new(Microsoft.UI.Colors.Transparent),
        _chipPressed = new(Microsoft.UI.Colors.Transparent), _chipInk = new(Microsoft.UI.Colors.Transparent);
    // How strongly a folder's color washes the tab strip, and the indicator on it under the pointer and pressed.
    private const double StripWash = 0.4, ChipHoverWash = 0.52, ChipPressedWash = 0.46;
    /// <summary>The strip's surface while the workspace has a color (<see cref="PaintWorkspaceChip"/>); the theme's rail brush otherwise.</summary>
    private readonly SolidColorBrush _stripTint = new(Microsoft.UI.Colors.Transparent);
    /// <summary>Set by the strip's layout (FitTabList) while the strip has no room for the indicator and <see cref="MinTabRoom"/> of tabs; and the indicator's last measured width.</summary>
    private bool _chipCramped;
    private double _chipWidth = 110;
    private const double MinTabRoom = 120;

    /// <summary>Verification: the workspaces in the panel's order, and the current one.</summary>
    internal IReadOnlyList<Workspace> WorkspaceList => _workspaces;
    internal Workspace CurrentWorkspace => _workspace;

    /// <summary>
    /// The Folders list: the folders you work in, in the panel's order, each a workspace's root; what the pinned folders and the
    /// Workplaces list were until November 8, 2026 (<see cref="AppPreferences.Folders"/>). Cleaned on load, so it is read as it is.
    /// </summary>
    internal List<string> Folders => _preferences.Folders ?? [];

    /// <summary>Whether a folder is in the list, however it is written.</summary>
    internal bool IsFolder(string? folder) => folder is not null && PinnedFolders.Contains(Folders, folder);

    /// <summary>The listed folder a working folder belongs to, the deepest that holds it (<see cref="Workspaces.RootFor"/>); null outside them all.</summary>
    internal string? RootFor(string? folder) => Workspaces.RootFor(Folders, folder);

    /// <summary>
    /// The folder a session's own counts as in the panels, the workspaces and the chimes: a sub-agent's separate copy is its repository
    /// (<see cref="Sic.Core.Teams.SeparateCopies.ShownFolder"/>). Never where anything resumes or opens, nor what a lead may start in (<see cref="RootFor"/>).
    /// </summary>
    internal string? ShownFolder(string? folder) => Sic.Core.Teams.SeparateCopies.ShownFolder(folder, Folders);

    /// <summary>The workspace of a listed folder, however it is written; null for a folder that is not listed.</summary>
    internal Workspace? WorkspaceOfFolder(string? folder) => folder is null ? null : _workspaces.FirstOrDefault(workspace => workspace.Home is not null && PinnedFolders.Same(workspace.Home, folder));

    /// <summary>The workspace a session in <paramref name="folder"/> belongs to: its listed folder's, else Scratch, made if there is none.</summary>
    internal Workspace WorkspaceFor(string? folder) => WorkspaceOfFolder(Workspaces.ShownRootFor(Folders, folder)) ?? EnsureScratch();

    private Workspace? Scratch => _workspaces.FirstOrDefault(workspace => workspace.IsScratch);

    /// <summary>Scratch, made at the end of the list when there is none: for a tab that belongs to no listed folder.</summary>
    private Workspace EnsureScratch()
    {
        if (Scratch is { } scratch) return scratch;
        var made = new Workspace { Id = Workspaces.ScratchId };
        _workspaces.Add(made);
        return made;
    }

    /// <summary>Scratch goes once it holds no tab, is not the workspace showing, and there is a listed folder to stand in its place.</summary>
    private void TrimScratch()
    {
        if (_movingTab || Scratch is not { } scratch || ReferenceEquals(scratch, _workspace) || Folders.Count == 0 || ItemsOf(scratch).Any(_open.ContainsKey)) return;
        _workspaces.Remove(scratch);
    }

    /// <summary>The tabs of a workspace, in strip order: the tab view's items for the current one, the parked list for any other.</summary>
    private IEnumerable<TabViewItem> ItemsOf(Workspace workspace) => ReferenceEquals(workspace, _workspace) ? _tabs.TabItems.OfType<TabViewItem>() : workspace.Parked;

    /// <summary>The open tabs of a workspace, in strip order.</summary>
    internal IEnumerable<TabHost> HostsOf(Workspace workspace) => ItemsOf(workspace).Where(_open.ContainsKey).Select(item => _open[item]);

    /// <summary>The open tabs the strip shows, in its order: the current workspace's.</summary>
    private IEnumerable<TabHost> StripHosts => _tabs.TabItems.OfType<TabViewItem>().Where(_open.ContainsKey).Select(item => _open[item]);

    /// <summary>
    /// Whether a workspace's row shows its sessions: every row does until its chevron folds it, and nothing else folds or opens
    /// one, a switch least of all (asked for by Chris on November 8, 2026: "Workspaces should only be expanded or closed if the
    /// arrow is clicked"). The fold is saved by key (<see cref="SectionFolds.Tabs"/>), so a row folded stays folded at the next launch.
    /// </summary>
    internal bool WorkspaceExpanded(Workspace workspace) => !_preferences.FoldedSections.Contains(SectionFolds.Tabs(workspace.Id));

    /// <summary>The chevron's click: folds the workspace's sessions under its row, or shows them again; saved.</summary>
    internal void ToggleWorkspaceFold(Workspace workspace)
    {
        _preferences.FoldedSections = SectionFolds.With(_preferences.FoldedSections, SectionFolds.Tabs(workspace.Id), WorkspaceExpanded(workspace));
        SavePreferences();
        RefreshWorkspacePanel();
    }

    /// <summary>The workspace a tab is in, by its item; null for a tab that is in none (gone).</summary>
    internal Workspace? WorkspaceOf(TabHost host) => _workspaces.FirstOrDefault(workspace => ItemsOf(workspace).Contains(host.Item));

    /// <summary>The workspace as its row and its name read it: its tabs as they stand, without the closing ones.</summary>
    private SavedWorkspace Describe(Workspace workspace) => new(workspace.Id, HostsOf(workspace).Where(host => !host.Closing).Select(host => host.Saved).ToList(),
        Home: workspace.Home, SelectedTabId: ReferenceEquals(workspace, _workspace) ? SelectedHost?.Saved.Id : workspace.SelectedTabId);

    /// <summary>What the workspace is called: its folder's own name, or Scratch (<see cref="Workspaces.Name"/>).</summary>
    internal string WorkspaceName(Workspace workspace) => Workspaces.Name(Describe(workspace));

    /// <summary>The workspace as layout.json saves it: each tab as it would be saved now, less the tabs and panes whose close is decided.</summary>
    private SavedWorkspace SavedWorkspaceOf(Workspace workspace) => new(workspace.Id,
        HostsOf(workspace).Where(open => !open.Closing && open.Panes.Any(pane => !pane.Closing)).Select(SavedNow).ToList(),
        Home: workspace.Home, SelectedTabId: ReferenceEquals(workspace, _workspace) ? SelectedHost?.Saved.Id : workspace.SelectedTabId);

    /// <summary>
    /// The open workspaces, tabs and panes as layout.json records them; what <see cref="SaveLayout"/> writes when its quiet period
    /// runs out. The current workspace's tabs are written as Tabs too, so a build from before there were workspaces restores them.
    /// </summary>
    private WorkspaceLayout CurrentLayout()
    {
        var workspaces = _workspaces.Select(SavedWorkspaceOf).ToList();
        var current = workspaces.First(workspace => workspace.Id == _workspace.Id);
        return new WorkspaceLayout { SelectedWorkspaceId = _workspace.Id, Workspaces = workspaces, SelectedTabId = current.SelectedTabId, Tabs = current.Tabs };
    }

    /// <summary>Set while a launch restores its tabs: the status bar and the rail are brought up to date once at the end rather than tab by tab.</summary>
    private bool _restoring;

    /// <summary>
    /// Brings the saved layout back: the saved tabs regrouped by the rule into a workspace per listed folder and Scratch
    /// (<see cref="Workspaces.Regroup"/>; a settings file from before the list fills it from the saved homes first,
    /// <see cref="Workspaces.AdoptFolders"/>), each tab made as it was saved and the tabs of every workspace but the current one
    /// parked out of the strip, then the current workspace and its tab selected.
    /// </summary>
    private void RestoreLayout(WorkspaceLayout layout)
    {
        if (layout.Version != 1 || layout.Tabs is null || layout.Tabs.Count > Workspaces.MaxTabs)
            throw new InvalidDataException("Unsupported or oversized tab layout. It has not been changed.");
        var (read, readSelected) = Workspaces.Read(layout);
        var adopted = Workspaces.AdoptFolders(read, _preferences);
        if (adopted) SavePreferences();
        var (saved, selectedId) = Workspaces.Regroup(read, readSelected, Folders);
        foreach (var tab in saved.SelectMany(workspace => workspace.Tabs))
            if (tab.Panes is null || tab.Panes.Count is < 1 or > PaneLayout.MaxPanes) throw new InvalidDataException($"A saved tab must contain one to {PaneLayout.MaxPanes} panes.");
        // Every restored pane's record in one query, before the first frame, where each pane used to open the catalog for its own.
        var keys = saved.SelectMany(workspace => workspace.Tabs).SelectMany(tab => tab.Panes).Where(pane => pane.SessionId is not null)
            .Select(pane => TabLabels.Key(pane.AgentId, pane.SessionId!)).Distinct(StringComparer.Ordinal).ToList();
        // A restore starts from nothing: the launch's, and the verification's, which empties the strip and restores what it saved.
        _workspaces.Clear();
        // A layout with a zoomed tab comes back with the zoom on (MainWindow.Zoom.cs).
        _zoomOn = saved.SelectMany(workspace => workspace.Tabs).Any(tab => tab.Zoomed is not null);
        try
        {
            _restoring = true; _switchingWorkspace = true;
            var records = _restoredRecords = keys.Count == 0 ? [] : _catalog.Find(keys).ToDictionary(record => record.Key, StringComparer.Ordinal);
            foreach (var record in saved)
            {
                var workspace = new Workspace { Id = record.Id, Home = record.Home, SelectedTabId = record.SelectedTabId };
                _workspaces.Add(workspace);
                var items = new List<TabViewItem>();
                foreach (var tab in record.Tabs)
                {
                    // A new session the history has saved since the layout was written is a saved conversation from the start, as the
                    // first refresh would find it (NoteSavedSessionsAsync): its pin answers at once and its page is built once.
                    var panes = tab.Panes.Select(pane => pane is { Unsaved: true, SessionId: { } id } && records.ContainsKey(TabLabels.Key(pane.AgentId, id)) ? pane with { Unsaved = false } : pane).ToList();
                    items.Add(CreateTab(tab with { Panes = panes }, select: false).Item);
                }
                if (record.Id == selectedId) continue;
                foreach (var item in items) _tabs.TabItems.Remove(item);
                workspace.Parked.AddRange(items);
            }
        }
        finally { _restoring = false; _switchingWorkspace = false; _restoredRecords = null; }
        _workspace = _workspaces.First(workspace => workspace.Id == selectedId);
        var selected = StripHosts.FirstOrDefault(host => host.Saved.Id == _workspace.SelectedTabId)?.Item;
        _tabs.SelectedItem = selected ?? _tabs.TabItems.OfType<TabViewItem>().FirstOrDefault();
        // The tab's focused pane, its first unless one was restored zoomed (CreateTab), which keeps the zoom. For a sub-agent, the pane that gets the keyboard in its place.
        SetActivePane(SelectedHost is { Panes.Count: > 0 } shown ? KeyboardPaneOf(shown) : null);
        RefreshFolderMarks();
        RefreshFoldersPanel();
        RefreshWorkspacePanel();
        if (adopted) SaveLayout();
    }

    /// <summary>
    /// Shows another workspace: the strip's tabs are parked with the tab that was showing remembered, the other workspace's tabs
    /// take the strip in their order, and its remembered tab is selected. The panes are moved as elements and keep running, as a
    /// tab switch leaves an unselected tab's panes running. Nothing happens for the current workspace.
    /// </summary>
    internal void SwitchWorkspace(Workspace target, bool chosen = true)
    {
        if (ReferenceEquals(target, _workspace) || !_workspaces.Contains(target)) return;
        // A workspace switched to names the next New session's folder, over a folder chosen in the Folders panel before it; a
        // switch SicTerm makes on its own (Resume all going round the workspaces) leaves the choice alone.
        if (chosen) ForgetSelectedFolder();
        var leaving = _workspace;
        leaving.Parked.Clear();
        leaving.Parked.AddRange(_tabs.TabItems.OfType<TabViewItem>());
        leaving.SelectedTabId = SelectedHost?.Saved.Id;
        if (SelectedHost is { Editor: not null } renaming) _ = EndRenameAsync(renaming, commit: true, refocus: false);
        _switchingWorkspace = true;
        try
        {
            // One at a time from the end, the path a close takes; the selection changes on the way are not acted on.
            while (_tabs.TabItems.Count > 0) _tabs.TabItems.RemoveAt(_tabs.TabItems.Count - 1);
            _workspace = target;
            foreach (var item in target.Parked) _tabs.TabItems.Add(item);
            target.Parked.Clear();
            var selected = StripHosts.FirstOrDefault(host => host.Saved.Id == target.SelectedTabId)?.Item;
            _tabs.SelectedItem = selected ?? _tabs.TabItems.OfType<TabViewItem>().FirstOrDefault();
        }
        finally { _switchingWorkspace = false; }
        FadeInStrip();
        Diagnostics.Log("workspace: switched to “" + WorkspaceName(target) + "” from “" + WorkspaceName(leaving) + "”: strip " + _tabs.TabItems.Count
            + ", parked " + string.Join(", ", _workspaces.Select(workspace => WorkspaceName(workspace) + "=" + workspace.Parked.Count)));
        OnTabSelected();
        if (_tabs.TabItems.Count == 0) SetActivePane(null);
        RefreshWorkspacePanel();
        UpdateStatus();
    }

    /// <summary>How long the other workspace's tabs take to fade in: half of what WinUI's own entrance for a new tab takes.</summary>
    internal static TimeSpan StripFade { get; set; } = TimeSpan.FromMilliseconds(85);
    /// <summary>What is fading in now; for verification, and the smoke's leave to fade at all.</summary>
    private IReadOnlyList<UIElement> _stripFading = [];
    internal bool FadesInSmoke { get; set; }

    /// <summary>
    /// The tabs of the workspace switched to fade in together, at once. WinUI's own transitions for tabs added to the strip waited
    /// for the old tabs to go before the new ones began, a pause that made the switch feel slow (Chris, November 12, 2026); the strip
    /// has none of them (<see cref="Theme.IconRowMotion"/>).
    /// An agent's icon does not fade: what fades is every part of the strip that holds none.
    /// </summary>
    private void FadeInStrip()
    {
        if ((_options.SmokeTest && !FadesInSmoke) || FindNamed<ListView>(_tabs, "TabListView") is not { } list) return;
        // The tabs just put in the strip have their parts once it is laid out. Without an icon found, nothing fades: it might come to hold one.
        list.UpdateLayout();
        var parts = new List<UIElement>();
        if (!WithoutIcons(list, parts)) return;
        var motion = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        foreach (var part in parts)
        {
            // Back to its own opacity, which a dot's blinking and a close button's hiding go on setting.
            var fade = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation { From = 0, To = part.Opacity, Duration = new Duration(StripFade), FillBehavior = Microsoft.UI.Xaml.Media.Animation.FillBehavior.Stop };
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(fade, part);
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(fade, "Opacity");
            motion.Children.Add(fade);
        }
        _stripFading = parts;
        motion.Completed += (_, _) => { if (ReferenceEquals(_stripFading, parts)) _stripFading = []; };
        motion.Begin();
    }

    /// <summary>The largest parts of <paramref name="element"/> that show and hold no agent's icon, into <paramref name="parts"/>. Whether it holds one.</summary>
    private static bool WithoutIcons(DependencyObject element, List<UIElement> parts)
    {
        if (Theme.IsAgentTile(element)) return true;
        var (from, holds) = (parts.Count, false);
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(element); index++) holds |= WithoutIcons(VisualTreeHelper.GetChild(element, index), parts);
        if (holds || element is not UIElement whole) return holds;
        // None in it: it goes as one, in place of its parts.
        parts.RemoveRange(from, parts.Count - from);
        if (whole.Opacity > 0 && whole.Visibility == Visibility.Visible) parts.Add(whole);
        return false;
    }

    /// <summary>Shows the tab, switching to its workspace first when it is in another; the tab's focused pane takes the keyboard as a tab switch gives it.</summary>
    internal void ShowHost(TabHost host)
    {
        if (!_open.ContainsKey(host.Item)) return;
        if (WorkspaceOf(host) is { } workspace && !ReferenceEquals(workspace, _workspace)) SwitchWorkspace(workspace);
        if (_tabs.TabItems.Contains(host.Item)) _tabs.SelectedItem = host.Item;
    }

    /// <summary>Takes a tab's item out of wherever it is listed: the strip, or the parked list of the workspace it is in.</summary>
    private void RemoveTabItem(TabViewItem item)
    {
        if (_tabs.TabItems.Remove(item)) return;
        foreach (var workspace in _workspaces) if (workspace.Parked.Remove(item)) return;
        Diagnostics.Log("workspace: a tab's item was listed nowhere when it was taken out");
    }

    /// <summary>
    /// Puts a tab that has just opened in the strip where the rule says it belongs: the workspace of its first pane's folder
    /// (<see cref="WorkspaceFor"/>), the strip following it there, so a session started from a folder row or resumed from Sessions
    /// shows in its own workspace. A tab already in its workspace stays, unless it is one too many there: a full workspace's goes on as
    /// <see cref="Workspaces.PlaceFor"/> says. Returns the workspace.
    /// </summary>
    /// <param name="scratch">The user chose Open in Scratch for it (<see cref="OfferFolderAsync"/>).</param>
    internal Workspace PlaceTab(TabHost host, bool follow = true, bool scratch = false)
    {
        // The tab was put in the strip before it is placed, so it is not counted where it is.
        var id = RequirePlace(Workspaces.FolderOf(host.Saved), scratch, host);
        var target = (id == Workspaces.ScratchId ? null : WorkspaceOfFolder(id)) ?? EnsureScratch();
        if (WorkspaceOf(host) is { } from && !ReferenceEquals(from, target)) MoveTabToWorkspace(host, target, follow: follow, remember: follow);
        return target;
    }

    /// <summary>
    /// The id of the workspace a tab working in <paramref name="folder"/> goes to (<see cref="Workspaces.RequirePlace"/>). Asked before the tab is
    /// made, with nothing awaited between the two, so that a start there is no room for leaves the workspaces as they were.
    /// </summary>
    /// <param name="made">The tab, once it is in a workspace, where it is not counted.</param>
    private string RequirePlace(string? folder, bool scratch = false, TabHost? made = null) => Workspaces.RequirePlace(folder, Folders,
        id => (id == Workspaces.ScratchId ? Scratch : WorkspaceOfFolder(id)) is not { } workspace || ItemsOf(workspace).Count(item => item != made?.Item) < Workspaces.MaxTabs, scratch);

    /// <summary>
    /// Adds a folder to the Folders list, at the end: a workspace of its name appears before Scratch, and every open tab working in
    /// the folder or under it (and under no deeper listed folder) moves there from Scratch or from the folder above, the strip
    /// staying where it is. A folder already listed is returned as it is. Refused past <see cref="Workspaces.MaxWorkspaces"/>.
    /// </summary>
    internal Workspace AddFolder(string folder)
    {
        var key = Workspaces.NormalizeHome(folder) ?? throw new ArgumentException("A folder is needed.");
        if (WorkspaceOfFolder(key) is { } listed) return listed;
        if (Folders.Count >= Workspaces.MaxWorkspaces) throw new InvalidOperationException($"The limit is {Workspaces.MaxWorkspaces} folders.");
        // The tabs that will move, found and checked before anything changes, so a refusal leaves the list, the workspaces and
        // the settings file as they were. A closing tab stays where it is, on its way out.
        var folders = PinnedFolders.Clean(Folders.Append(key));
        var moving = _open.Values.Where(host => !TabClosing(host) && Workspaces.ShownRootFor(folders, Workspaces.FolderOf(host.Saved)) is { } root && PinnedFolders.Same(root, key)).ToArray();
        // The tabs of separate copies there is no room for beside the folder's own stay where they are.
        moving = [.. Workspaces.Fitting(moving, host => PinnedFolders.Same(Workspaces.RootFor(folders, Workspaces.FolderOf(host.Saved)), key))];
        if (moving.Length > Workspaces.MaxTabs) throw new InvalidOperationException($"A workspace holds up to {Workspaces.MaxTabs} tabs, and {moving.Length} are open in that folder.");
        _preferences.Folders = folders;
        SavePreferences();
        var workspace = new Workspace { Id = Workspaces.IdFor(key), Home = key };
        _workspaces.Insert(Scratch is { } scratch ? _workspaces.IndexOf(scratch) : _workspaces.Count, workspace);
        foreach (var host in moving) MoveTabToWorkspace(host, workspace);
        Diagnostics.Log("folders: added " + key + ", " + HostsOf(workspace).Count() + " tabs");
        FoldersChanged();
        return workspace;
    }

    /// <summary>
    /// Takes a folder out of the Folders list. Its tabs stay open and go where the rule now puts them, the folder above or Scratch,
    /// and the strip follows them when the folder's workspace was showing. Its fold, its tree and its workspace go; its emoji,
    /// color and sound stay in the file for the day it is listed again.
    /// </summary>
    internal void RemoveFolder(string folder)
    {
        if (WorkspaceOfFolder(folder) is not { } workspace) return;
        var name = WorkspaceName(workspace);
        // Where each tab will go, checked before anything changes: a closing tab cannot move, and no workspace may pass its tab
        // limit, so a refusal leaves the list, the workspaces and the settings file as they were.
        var remaining = Folders.Where(listed => !PinnedFolders.Same(listed, folder)).ToList();
        var leaving = HostsOf(workspace).ToArray();
        if (leaving.Any(TabClosing)) throw new InvalidOperationException("A tab of that folder is closing. The folder stays listed.");
        foreach (var group in leaving.GroupBy(host => Workspaces.ShownRootFor(remaining, Workspaces.FolderOf(host.Saved)) is { } root ? PinnedFolders.Normalize(root) : ""))
        {
            var already = group.Key.Length > 0 ? WorkspaceOfFolder(group.Key) is { } listed ? ItemsOf(listed).Count() : 0 : Scratch is { } scratch ? ItemsOf(scratch).Count() : 0;
            if (already + group.Count() > Workspaces.MaxTabs)
                throw new InvalidOperationException($"A workspace holds up to {Workspaces.MaxTabs} tabs; {(group.Key.Length > 0 ? Workspaces.Leaf(group.Key) : Workspaces.ScratchName)} would have {already + group.Count()}. The folder stays listed.");
        }
        _preferences.Folders = remaining;
        _preferences.FoldedSections = SectionFolds.Prune(_preferences.FoldedSections, Folders);
        SavePreferences();
        var hosts = HostsOf(workspace).ToArray();
        var showing = ReferenceEquals(workspace, _workspace);
        // The tabs as they go, and the one shown in the workspace the strip follows them to.
        using var moving = MovingTabs();
        foreach (var host in hosts) MoveTabToWorkspace(host, WorkspaceFor(Workspaces.FolderOf(host.Saved)));
        if (showing)
        {
            var next = hosts.Length > 0 ? WorkspaceOf(hosts[0]) : null;
            SwitchWorkspace(next ?? _workspaces.FirstOrDefault(other => !ReferenceEquals(other, workspace)) ?? EnsureScratch());
        }
        _workspaces.Remove(workspace);
        Diagnostics.Log("folders: removed " + folder + ", " + hosts.Length + " tabs regrouped");
        FoldersChanged();
        NotifyBriefly("Removed from Folders", name + (hosts.Length == 0 ? "" : hosts.Length == 1 ? ". Its tab stays open." : $". Its {hosts.Length} tabs stay open."));
    }

    /// <summary>Moves a folder up or down the list by <paramref name="offset"/> places, its workspace with it; Scratch stays last.</summary>
    internal void MoveFolder(string folder, int offset)
    {
        var index = Folders.FindIndex(listed => PinnedFolders.Same(listed, folder));
        if (index >= 0) MoveFolderTo(folder, index + offset);
    }

    /// <summary>Moves a folder to place <paramref name="index"/> in the list (clamped), its workspace with it: a drag's drop, and Move up and down.</summary>
    internal void MoveFolderTo(string folder, int index)
    {
        var folders = Folders.ToList();
        var from = folders.FindIndex(listed => PinnedFolders.Same(listed, folder));
        if (from < 0) return;
        var target = Math.Clamp(index, 0, folders.Count - 1);
        if (target == from) return;
        var moved = folders[from];
        folders.RemoveAt(from); folders.Insert(target, moved);
        SetFolderOrder(folders);
    }

    /// <summary>
    /// Puts the Folders list in <paramref name="ordered"/>'s order, which holds the same folders, and the workspaces with it, Scratch
    /// staying last: one order for both panels, the indicator's list and Ctrl+Alt+1 to 9. Saved; nothing happens for the order there is.
    /// </summary>
    private void SetFolderOrder(List<string> ordered)
    {
        if (ordered.SequenceEqual(Folders, FolderKeyComparer.Instance)) return;
        _preferences.Folders = ordered;
        SavePreferences();
        var workspaces = ordered.Select(WorkspaceOfFolder).Where(workspace => workspace is not null).Cast<Workspace>().ToList();
        if (Scratch is { } scratch) workspaces.Add(scratch);
        _workspaces.Clear(); _workspaces.AddRange(workspaces);
        Diagnostics.Log("folders: reordered to " + string.Join(", ", ordered.Select(Paths.Leaf)));
        FoldersChanged();
    }

    /// <summary>
    /// The list changed, or a folder's emoji or color did: both panels follow, the indicator and the Sessions list's folder groups
    /// read the list again, and the layout is saved with the workspaces as they now stand.
    /// </summary>
    private void FoldersChanged()
    {
        RefreshFolderMarks();
        RefreshFoldersCard();
        RefreshFoldersPanel();
        RefreshWorkspacePanel();
        SaveLayout(); UpdateStatus();
        if (_history is not null && _root.IsLoaded) _ = SearchAsync();
    }

    /// <summary>
    /// Moves a tab, with its panes tiled as they are and their terminals running, to another workspace: at <paramref name="at"/>
    /// in that workspace's strip, or at the end. Into the current workspace it is selected; into a parked one it becomes the
    /// tab shown when that workspace is switched to, and the strip is switched there too with <paramref name="follow"/>. A tab
    /// moved to its own workspace is only shown. Refused for a closing tab and past <see cref="Workspaces.MaxTabs"/> tabs.
    /// The rule's own plumbing (<see cref="PlaceTab"/>, <see cref="AddFolder"/>, <see cref="RemoveFolder"/>): nothing offers it by hand.
    /// </summary>
    /// <summary>Whether the tab, or any pane of it, is on its way out.</summary>
    private bool TabClosing(TabHost host) => host.Closing || _closingTabs.Contains(host.Item) || host.Panes.Any(pane => pane.Closing || _closingPanes.Contains(pane));

    /// <param name="remember">Whether a workspace not shown shows this tab when it is next switched to. False for a tab SicTerm opened in the background, a sub-agent's: the user finds the tab they left, and the keyboard goes there.</param>
    private void MoveTabToWorkspace(TabHost host, Workspace target, int? at = null, bool follow = false, bool remember = true)
    {
        if (!_open.ContainsKey(host.Item)) throw new InvalidOperationException("That tab is no longer open.");
        if (host.Closing || _closingTabs.Contains(host.Item) || host.Panes.Any(pane => pane.Closing || _closingPanes.Contains(pane))) throw new InvalidOperationException("That tab is closing.");
        if (!_workspaces.Contains(target)) throw new InvalidOperationException("That workspace is gone.");
        var from = WorkspaceOf(host) ?? throw new InvalidOperationException("That tab is in no workspace.");
        // A tab just made in the strip is in its workspace already, and may be one too many there.
        if (ItemsOf(target).Count(item => item != host.Item) >= Workspaces.MaxTabs) throw new InvalidOperationException($"A workspace holds up to {Workspaces.MaxTabs} tabs.");
        if (ReferenceEquals(from, target)) { if (follow) ShowHost(host); return; }
        if (host.Editor is not null) _ = EndRenameAsync(host, commit: false, refocus: false);
        var now = DateTimeOffset.UtcNow;
        // Of the tabs selected from here on the user chose none.
        using var moving = MovingTabs(settles: true);
        _movingTab = true;
        try
        {
            // Taking the item out of the strip changes the selection, which saves and refreshes the panel on the way; the flag keeps a Scratch made for this tab until it lands.
            RemoveTabItem(host.Item);
            if (ReferenceEquals(target, _workspace))
            {
                _tabs.TabItems.Insert(at is { } place ? Math.Clamp(place, 0, _tabs.TabItems.Count) : _tabs.TabItems.Count, host.Item);
                _tabs.SelectedItem = host.Item;
            }
            else
            {
                target.Parked.Insert(at is { } place ? Math.Clamp(place, 0, target.Parked.Count) : target.Parked.Count, host.Item);
                if (remember) target.SelectedTabId = host.Saved.Id;
                foreach (var pane in host.Panes) pane.Presence.Selected(false, now);
                RefreshPresence(host);
            }
        }
        finally { _movingTab = false; }
        if (follow && !ReferenceEquals(target, _workspace)) SwitchWorkspace(target);
        Diagnostics.Log("workspace: “" + DisplayTitle(host.Saved) + "” moved from “" + WorkspaceName(from) + "” to “" + WorkspaceName(target) + "”" + (follow ? ", followed" : ""));
        RefreshWorkspacePanel(); SaveLayout(); UpdateStatus(); RefreshConversationRows();
    }

    /// <summary>The workspace <paramref name="offset"/> places along from the current one, round the ends; the current one alone when there is one.</summary>
    private Workspace NeighbourWorkspace(int offset)
    {
        var count = _workspaces.Count;
        return _workspaces[((_workspaces.IndexOf(_workspace) + offset) % count + count) % count];
    }

    /// <summary>Ctrl+Alt+Left and Right: the previous or next workspace.</summary>
    private void StepWorkspace(int offset) { if (_workspaces.Count > 1) SwitchWorkspace(NeighbourWorkspace(offset)); }

    /// <summary>Ctrl+Alt+1 to 9: the workspace at that place in the list, 9 for the last.</summary>
    private void SelectWorkspaceByDigit(int digit)
    {
        var index = Workspaces.IndexForDigit(digit, _workspaces.Count);
        if (index >= 0) SwitchWorkspace(_workspaces[index]);
    }

    /// <summary>The mark that stands for these sessions together, as the sidebar, a tab and the workspace switcher show it (<see cref="StatusMarks"/>).</summary>
    private StatusMark MarkOf(IReadOnlyCollection<SessionPane> panes) => panes.Count == 0 ? StatusMark.None : SessionOf(panes).Mark;

    /// <summary>The one state of these sessions together (<see cref="SessionState.Together"/>).</summary>
    private static SessionState SessionOf(IEnumerable<SessionPane> panes) => SessionState.Together(panes.Select(pane => pane.Session).ToList());

    /// <summary>A workspace's sessions, without those on their way out.</summary>
    private IEnumerable<SessionPane> SessionsOf(Workspace workspace) => HostsOf(workspace).Where(host => !host.Closing).SelectMany(host => host.Panes.Where(pane => !pane.Closing));

    /// <summary>A workspace's sessions' states, as its row counts them.</summary>
    private List<PaneState> SessionStates(Workspace workspace) => SessionsOf(workspace).Select(pane => pane.Session.State).ToList();

    /// <summary>The most urgent state among a workspace's sessions, a failure above a finished turn; idle for an empty one.</summary>
    private PaneState WorkspacePresence(Workspace workspace) => StatusMarks.MostUrgent(SessionStates(workspace));

    /// <summary>Whether a workspace out of view wants the user: an agent in it waits (Your turn, Needs you) or failed.</summary>
    private bool WorkspaceWantsUser(Workspace workspace) => !ReferenceEquals(workspace, _workspace)
        && SessionStates(workspace).Any(state => state is PaneState.Attention or PaneState.Blocked or PaneState.Error);

    /// <summary>The emoji of a workspace's folder, or null for Scratch and a folder without one.</summary>
    private string? WorkspaceMark(Workspace workspace) => workspace.Home is { } home ? _preferences.FolderEmoji.GetValueOrDefault(PinnedFolders.Normalize(home)) : null;

    /// <summary>
    /// A workspace's color: its home folder's own, as its emoji is, never a listed folder's above it (until November 11, 2026 a
    /// workspace without one took the nearest such folder's, so clearing a nested workspace's color showed its parent's instead).
    /// Null for none, and for Scratch.
    /// </summary>
    private string? WorkspaceColor(Workspace workspace) => workspace.Home is { } home ? FolderColors.Normalize(_preferences.FolderColor.GetValueOrDefault(PinnedFolders.Normalize(home))) : null;

    /// <summary>
    /// A switcher row tinted with its workspace's color, as the indicator is: a wash of it, stronger under the pointer, in the
    /// shade for the menu's surface (the theme's, unlike the strip's). The wash is translucent, so it lies over whatever the
    /// menu is drawn on. A workspace without a color keeps the menu's plain row.
    /// </summary>
    private void TintSwitcherRow(MenuFlyoutItem item, Workspace workspace)
    {
        if (ResolveColor(WorkspaceColor(workspace), !_theme.Light) is not { } hex) return;
        var color = Theme.Parse(hex);
        var (rest, hover, pressed) = _theme.Light ? (0.14, 0.22, 0.11) : (0.22, 0.32, 0.18);
        item.Background = new SolidColorBrush(Theme.WithAlpha(color, rest));
        Theme.Override(item.Resources, "MenuFlyoutItemBackgroundPointerOver", new SolidColorBrush(Theme.WithAlpha(color, hover)));
        Theme.Override(item.Resources, "MenuFlyoutItemBackgroundPressed", new SolidColorBrush(Theme.WithAlpha(color, pressed)));
    }

    /// <summary>The font a menu's icon draws an emoji in: an icon is drawn in the symbol font unless told otherwise, which has no emoji.</summary>
    private static readonly FontFamily EmojiFont = new("Segoe UI Emoji");

    /// <summary>A menu item's icon for a workspace: its folder's emoji, else the folder glyph, or Scratch's note.</summary>
    private IconElement WorkspaceIcon(Workspace workspace) => WorkspaceMark(workspace) is { } mark ? new FontIcon { Glyph = mark, FontFamily = EmojiFont } : new FontIcon { Glyph = workspace.IsScratch ? ScratchGlyph : FolderGlyph, FontFamily = Theme.Icons };

    // ---- the rail's badge and the strip's indicator ----

    /// <summary>The dot on the rail's Workspaces button while a workspace out of view wants the user; refreshed with the tabs' dots.</summary>
    private void RefreshWorkspaceBadge()
    {
        if (_workspaceBadge is null) return;
        var wanted = _workspaces.Any(WorkspaceWantsUser);
        _workspaceBadge.Visibility = wanted ? Visibility.Visible : Visibility.Collapsed;
        var says = wanted ? "Agent Workspaces · an agent in another workspace needs attention" : "Agent Workspaces";
        ToolTipService.SetToolTip(_railItems["workspaces"].Button, says);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_railItems["workspaces"].Button, says);
    }

    /// <summary>
    /// The indicator at the head of the tab strip naming the current workspace: its folder's emoji, else the folder glyph (Scratch's
    /// note for Scratch), the name and a chevron: the name in bold when the workspace has a color, which the strip wears (the
    /// indicator alone did from November 10, 2026, a 2px line under the name before), a rounded hover inset from the strip's
    /// edges, and a divider before the tabs (docs/decisions/folder-colors.md). Shown while there is a listed
    /// folder or more than one workspace, and the strip has room for it (FitTabList). A click lists every workspace to switch to
    /// (<see cref="WorkspaceSwitcher"/>; a right-click opened it until November 9, 2026, when Chris had the click do it, since a
    /// switch is what the indicator is for), and so does Ctrl+Shift+A. The strip's head is a drag area, less the indicator (MainWindow.DragRegions.cs).
    /// </summary>
    private FrameworkElement BuildWorkspaceChip()
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        _workspaceChipGlyph = Theme.Icon(FolderGlyph, 12, _chipInk);
        content.Children.Add(_workspaceChipGlyph);
        _workspaceChipMark = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed }.Sized(12);
        content.Children.Add(_workspaceChipMark);
        _workspaceChipText = new TextBlock { FontFamily = Theme.Body, Foreground = _chipInk, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 140, TextTrimming = TextTrimming.CharacterEllipsis }.Sized(12);
        content.Children.Add(_workspaceChipText);
        // The chevron says the indicator opens a list; it turns up while the list is open.
        _workspaceChipChevron = Theme.Icon(ChevronDownGlyph, 9, _chipInk);
        _workspaceChipChevron.Opacity = _theme.Faded(ChevronRest);
        _workspaceChipChevron.Margin = new Thickness(-1, 1, 0, 0);
        content.Children.Add(_workspaceChipChevron);
        // The other workspaces' state after the chevron while the Agent Workspaces list is not on screen (RefreshElsewhereMark),
        // outside the spaced row so it takes no room while it is collapsed.
        var inside = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        inside.Children.Add(content);
        inside.Children.Add(BuildElsewhereMark());
        // Option C of the Workspace selector polish mockup (November 11, 2026, Chris's pick): the hover is a 24 px rounded shape
        // set 4 px in from the strip's edges, so its edge lies on the strip and never against the first tab (the strip-high
        // square fill before met the darker inactive tab in a hard line), and a thin divider sets the workspace apart from the
        // tabs. The button itself still spans the strip's full height, so the whole head is a click target; only the pill paints.
        _workspaceChipPill = new Border
        {
            Child = inside, Height = TabContentHeight, CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 0, 10, 0),
            Background = _chipFill, VerticalAlignment = VerticalAlignment.Center
        };
        _workspaceChipDivider = new Border { Width = 1, Height = 16, Background = _chipDivider, Margin = new Thickness(4, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        var face = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        face.Children.Add(_workspaceChipPill);
        face.Children.Add(_workspaceChipDivider);
        _workspaceChip = new Button
        {
            Content = face, Padding = new Thickness(6, 0, 0, 0), CornerRadius = new CornerRadius(0), HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalContentAlignment = VerticalAlignment.Center, Background = _theme.Transparent, BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Stretch, Visibility = Visibility.Collapsed
        };
        foreach (var key in new[] { "ButtonBackgroundPointerOver", "ButtonBackgroundPressed", "ButtonBorderBrushPointerOver", "ButtonBorderBrushPressed" })
            Theme.Override(_workspaceChip.Resources, key, _theme.Transparent);
        // The pill follows the pointer and the list: brighter under the pointer and while the list is open, deeper pressed.
        _workspaceChip.PointerEntered += (_, _) => { _chipHovered = true; PaintChipPill(); };
        _workspaceChip.PointerExited += (_, _) => { _chipHovered = _chipHeld = false; PaintChipPill(); };
        _workspaceChip.PointerCaptureLost += (_, _) => { _chipHeld = false; PaintChipPill(); };
        _workspaceChip.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => { _chipHeld = true; PaintChipPill(); }), handledEventsToo: true);
        _workspaceChip.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => { _chipHeld = false; PaintChipPill(); }), handledEventsToo: true);
        ToolTipService.SetToolTip(_workspaceChip, "The current agent workspace. Click to switch (Ctrl+Shift+A); Ctrl+Alt+1 to 9 and Ctrl+Alt+Left and Right switch too.");
        _workspaceChip.Flyout = WorkspaceSwitcher();
        _workspaceChip.Flyout.Opened += (_, _) => { _chipOpen = true; PaintChipPill(); };
        _workspaceChip.Flyout.Closed += (_, _) => { _chipOpen = false; PaintChipPill(); };
        return _workspaceChip;
    }

    private Border _workspaceChipPill = null!, _workspaceChipDivider = null!;
    private FontIcon _workspaceChipChevron = null!;
    private bool _chipHovered, _chipHeld, _chipOpen;
    private const string ChevronDownGlyph = "", ChevronUpGlyph = "";
    /// <summary>The chevron's opacity at rest; full under the pointer and while the list is open.</summary>
    private const double ChevronRest = 0.7;
    /// <summary>The divider between the indicator and the tabs: the strip's ink, faint (<see cref="PaintWorkspaceChip"/>).</summary>
    private readonly SolidColorBrush _chipDivider = new(Microsoft.UI.Colors.Transparent);

    /// <summary>The indicator's pill and chevron as the pointer and the list stand: pressed, lit (pointer or list open), or at rest.</summary>
    private void PaintChipPill()
    {
        if (_workspaceChipPill is null) return;
        var lit = _chipHovered || _chipOpen;
        var brush = _chipHeld ? _chipPressed : lit ? _chipHover : _chipFill;
        if (!ReferenceEquals(_workspaceChipPill.Background, brush)) _workspaceChipPill.Background = brush;
        _workspaceChipChevron.Glyph = _chipOpen ? ChevronUpGlyph : ChevronDownGlyph;
        _workspaceChipChevron.Opacity = lit ? 1 : _theme.Faded(ChevronRest);
    }

    /// <summary>Verification: the indicator's pill (its corner and height), whether the chevron shows and which way, and whether the divider shows.</summary>
    internal (CornerRadius Corner, double Height, bool ChevronUp, bool Divider, Brush Fill) WorkspaceChipFace =>
        (_workspaceChipPill.CornerRadius, _workspaceChipPill.Height, _workspaceChipChevron.Glyph == ChevronUpGlyph,
            _workspaceChipDivider.Visibility == Visibility.Visible, _workspaceChipPill.Background);

    /// <summary>
    /// Ctrl+Shift+A: the indicator's list, with the keyboard in it. With the indicator hidden (the strip too cramped for it) the
    /// Agent Workspaces panel opens instead; with one workspace and no folder there is nothing to switch to.
    /// </summary>
    private void ShowWorkspaceSwitcher()
    {
        if (_workspaceChip is null) return;
        if (_workspaceChip.Visibility == Visibility.Visible)
        {
            // The focus moves off a terminal (its WebView2) first, so the list takes the keys and hands them back to the indicator.
            _workspaceChip.Focus(FocusState.Keyboard);
            _workspaceChip.Flyout.ShowAt(_workspaceChip);
        }
        else if (_workspaces.Count > 1) OpenPanel("workspaces");
    }

    /// <summary>
    /// The indicator's list: every workspace by its mark and name with its tab count, tinted with its color as the indicator is
    /// (<see cref="TintSwitcherRow"/>, since November 11, 2026), the current one in bold, each switching the
    /// strip, and nothing else (Add folder… and Folders sat under them until November 9, 2026; the Folders panel has both). Built
    /// as it opens, so it reads the workspaces as they stand. Each row ends in its workspace's state as a tab shows its own
    /// (<see cref="AddSwitcherState"/>, since November 11, 2026), so where to go next shows with the sidebar closed.
    /// </summary>
    private MenuFlyout WorkspaceSwitcher()
    {
        var menu = new MenuFlyout();
        menu.Opening += (_, _) =>
        {
            menu.Items.Clear();
            _switcherStates.Clear();
            foreach (var workspace in _workspaces)
            {
                var target = workspace;
                var described = Describe(workspace);
                var count = described.Tabs.Count;
                // A plain item, not a toggle: a toggle's check takes the column the icon shows in, which hid the emoji. The current one is in bold.
                var item = new MenuFlyoutItem
                {
                    Text = Workspaces.Name(described), Icon = WorkspaceIcon(workspace), KeyboardAcceleratorTextOverride = count == 0 ? "" : count == 1 ? "1 tab" : count + " tabs",
                    FontWeight = new Windows.UI.Text.FontWeight { Weight = (ushort)(ReferenceEquals(workspace, _workspace) ? 700 : 400) }
                };
                TintSwitcherRow(item, workspace);
                AddSwitcherState(item, workspace);
                item.Click += (_, _) => SwitchWorkspace(target);
                menu.Items.Add(item);
            }
            RefreshSwitcherStates();
        };
        // Its marks stop following the tabs once it closes; it is built afresh when it opens again.
        menu.Closed += (_, _) => _switcherStates.Clear();
        return menu;
    }

    /// <summary>The open switcher's rows and their state marks, kept current with the tabs (<see cref="RefreshSwitcherStates"/>); empty while it is closed.</summary>
    private readonly List<SwitcherState> _switcherStates = [];

    private sealed record SwitcherState(Workspace Workspace, MenuFlyoutItem Item, StatusMarkView Mark);

    /// <summary>
    /// A switcher row's state mark, a dot or the working ring after the tab count: the menu item has no place for one, so a column
    /// is added to its template's grid once it is laid out. A template without that grid shows the row without the mark.
    /// </summary>
    private void AddSwitcherState(MenuFlyoutItem item, Workspace workspace)
    {
        var holder = StatusMarkView.ForRow();
        holder.Margin = new Thickness(12, 0, 0, 0);
        _switcherStates.Add(new SwitcherState(workspace, item, holder));
        item.Loaded += (_, _) =>
        {
            if (holder.Parent is not null || FindNamed<Grid>(item, "LayoutRoot") is not { } root) return;
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(holder, root.ColumnDefinitions.Count - 1);
            root.Children.Add(holder);
        };
    }

    /// <summary>
    /// The open switcher's marks as the workspaces' tabs stand, as a tab paints its own (RefreshTabStatus): the ring while an agent
    /// works and nothing wants the user; else red for Needs you or Failed, yellow for Your turn or Done, hollow while nothing in it
    /// runs, and none while all is ready; blinking on the tabs' beat while a tab in it blinks. The row's tooltip and name carry the state in words.
    /// </summary>
    private void RefreshSwitcherStates()
    {
        foreach (var state in _switcherStates)
        {
            var hosts = HostsOf(state.Workspace).ToList();
            var panes = SessionsOf(state.Workspace).ToList();
            var session = SessionOf(panes);
            state.Mark.Show(MarkOf(panes), _theme.PanelMarks);
            state.Mark.Dot.Opacity = _blinkOffBeat && hosts.Any(Blinks) && state.Mark.Dot.Fill is SolidColorBrush lit ? _theme.DimOn(lit.Color, Theme.Over(_theme.Panel.Color, _theme.Base.Color)) : 1;
            var words = session.State != PaneState.Idle ? SidebarDetail.Brief(session.Words) : session.Running ? "Running" : null;
            var where = state.Workspace.Home ?? "Sessions outside every folder in Folders";
            var tip = words is null ? where : where + "\n" + words;
            // Only when it changed: the blink repaints these every beat, and a tooltip set again closes while it is read.
            if (ToolTipService.GetToolTip(state.Item) as string != tip) ToolTipService.SetToolTip(state.Item, tip);
            var spoken = words is null ? state.Item.Text : state.Item.Text + ", " + words;
            if (AutomationProperties.GetName(state.Item) != spoken) AutomationProperties.SetName(state.Item, spoken);
        }
    }

    /// <summary>Verification: the open switcher's rows, whether each one's mark is in its row, and what it shows (ring, dot or none, and the dot's brush).</summary>
    internal IReadOnlyList<(string Name, bool Placed, string Shown, Brush? Fill)> SwitcherStates => _switcherStates.Select(state =>
        (state.Item.Text, state.Mark.Parent is not null, state.Mark.Shown switch { StatusMark.None => "none", StatusMark.Working => "ring", StatusMark.NotRunning => "hollow", _ => "dot" },
            state.Mark.Dot.Visibility == Visibility.Visible ? state.Mark.Dot.Fill : null)).ToList();

    /// <summary>Verification: the indicator's list, opened and read.</summary>
    internal IReadOnlyList<MenuFlyoutItemBase> WorkspaceSwitcherItems()
    {
        var menu = (MenuFlyout)_workspaceChip.Flyout;
        menu.ShowAt(_workspaceChip);
        var items = menu.Items.ToList();
        menu.Hide();
        return items;
    }

    private void RefreshWorkspaceChip()
    {
        if (_workspaceChip is null || _workspace is null) return;
        var described = Describe(_workspace);
        _workspaceChipText.Text = Workspaces.Name(described);
        var mark = WorkspaceMark(_workspace);
        _workspaceChipMark.Text = mark ?? "";
        _workspaceChipMark.Visibility = mark is null ? Visibility.Collapsed : Visibility.Visible;
        _workspaceChipGlyph.Glyph = _workspace.IsScratch ? ScratchGlyph : FolderGlyph;
        _workspaceChipGlyph.Visibility = mark is null ? Visibility.Visible : Visibility.Collapsed;
        PaintWorkspaceChip(ResolveColor(WorkspaceColor(_workspace), _theme.StripDark));
        _workspaceChip.Visibility = !_chipCramped && (_workspaces.Count > 1 || Folders.Count > 0) ? Visibility.Visible : Visibility.Collapsed;
        // The other workspaces' mark, and the indicator's name with it.
        RefreshElsewhereMark();
    }

    // ---- the other workspaces' mark on the indicator ----

    private Grid? _elsewhere;
    private Ellipse _elsewhereDot = null!;
    private ProgressRing _elsewhereRing = null!;

    /// <summary>The indicator's mark for the other workspaces: the switcher rows' dot and ring, at their size, collapsed until wanted.</summary>
    private Grid BuildElsewhereMark()
    {
        _elsewhereDot = Theme.Dot(_theme.WarningDot, 8);
        _elsewhereDot.Visibility = Visibility.Collapsed;
        _elsewhereRing = new ProgressRing
        {
            Width = 12, Height = 12, MinWidth = 0, MinHeight = 0, IsIndeterminate = true, IsActive = false, Foreground = _theme.StripRing,
            VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed
        };
        _elsewhere = new Grid
        {
            Width = 12, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false, Visibility = Visibility.Collapsed
        };
        _elsewhere.Children.Add(_elsewhereDot);
        _elsewhere.Children.Add(_elsewhereRing);
        return _elsewhere;
    }

    /// <summary>Whether the Agent Workspaces list is on screen: its panel open and the sidebar out (not slid away in full screen).</summary>
    private bool WorkspaceListOnScreen => WorkspacePanelShown && _sidebarOut;

    /// <summary>
    /// The mark after the indicator's chevron (December 20, 2026, at Chris's request): while the Agent Workspaces list is not on
    /// screen, the most urgent state among the other workspaces' tabs (<see cref="OtherWorkspaces"/>), as their switcher rows
    /// show it: the red dot for Needs you or Failed, else the yellow for Your turn or Done, both blinking on the tabs' beat, else
    /// the ring while an agent works; nothing otherwise. The current workspace's tabs are on the strip beside it and left out.
    /// The indicator's tooltip stays as it is; its name carries the state in words. Refreshed with the indicators, on the blink's
    /// beat, and as the panel and the sidebar come and go.
    /// </summary>
    private void RefreshElsewhereMark()
    {
        if (_elsewhere is null || _workspace is null) return;
        var current = -1;
        var states = new List<IEnumerable<PaneState>>(_workspaces.Count);
        for (var index = 0; index < _workspaces.Count; index++)
        {
            if (ReferenceEquals(_workspaces[index], _workspace)) current = index;
            states.Add(SessionsOf(_workspaces[index]).Where(pane => !_closingPanes.Contains(pane)).Select(pane => pane.Session.State));
        }
        var mark = OtherWorkspaces.Mark(states, current, WorkspaceListOnScreen);
        var spinning = mark == OtherWorkspacesState.Working;
        var dotted = mark is OtherWorkspacesState.NeedsYou or OtherWorkspacesState.YourTurn;
        if (_elsewhereRing.IsActive != spinning) _elsewhereRing.IsActive = spinning;
        _elsewhereRing.Visibility = spinning ? Visibility.Visible : Visibility.Collapsed;
        _elsewhereDot.Visibility = dotted ? Visibility.Visible : Visibility.Collapsed;
        var fill = mark == OtherWorkspacesState.NeedsYou ? _theme.DangerDot : _theme.WarningDot;
        if (!ReferenceEquals(_elsewhereDot.Fill, fill)) _elsewhereDot.Fill = fill;
        if (!ReferenceEquals(_elsewhereRing.Foreground, _theme.StripRing)) _elsewhereRing.Foreground = _theme.StripRing;
        _elsewhereDot.Opacity = dotted && _blinkOffBeat && _workspaces.Where(workspace => !ReferenceEquals(workspace, _workspace)).SelectMany(HostsOf).Any(Blinks) ? _theme.DimOn(fill.Color, StripTint ?? _theme.StripSurface) : 1;
        _elsewhere.Visibility = mark == OtherWorkspacesState.None ? Visibility.Collapsed : Visibility.Visible;
        var words = mark switch
        {
            OtherWorkspacesState.NeedsYou => ", attention required in another workspace",
            OtherWorkspacesState.YourTurn => ", unseen activity in another workspace",
            OtherWorkspacesState.Working => ", working in another workspace",
            _ => ""
        };
        var name = "Workspace " + _workspaceChipText.Text + words;
        if (AutomationProperties.GetName(_workspaceChip) != name) AutomationProperties.SetName(_workspaceChip, name);
    }

    /// <summary>Verification: the other workspaces' mark on the indicator, what it shows (ring, dot or none) and the dot's brush.</summary>
    internal (string Shown, Brush? Fill) WorkspaceChipElsewhere => _elsewhere is not { Visibility: Visibility.Visible } ? ("none", null)
        : _elsewhereRing.Visibility == Visibility.Visible ? ("ring", null) : ("dot", _elsewhereDot.Fill);

    /// <summary>
    /// Recolors the tab strip and the indicator for the workspace's folder color as RRGGBB, or null for none: with one, the whole
    /// strip behind and around the tabs takes a wash of it over the strip's surface (since November 11, 2026, at Chris's request;
    /// the indicator alone wore it before), the indicator stays clear on it, stronger under the pointer, its name in bold in the
    /// strip's ink, or dark ink should the wash be light, and the inactive tabs a darker shade of it (PaintTab); without, the
    /// strip's own surface and the plain button, its name in the
    /// strip's secondary ink.
    /// </summary>
    private void PaintWorkspaceChip(string? hex)
    {
        // A high contrast theme keeps its strip free of any wash; the folder's name keeps the color.
        if (_theme.Definition.HighContrast) hex = null;
        var strip = _theme.StripSurface;
        _chipDivider.Color = Theme.WithAlpha(_theme.StripText.Color, 0.28);
        _chipFill.Color = Microsoft.UI.Colors.Transparent;
        Windows.UI.Color? tint = null;
        if (hex is null)
        {
            if (!ReferenceEquals(_stripBackdrop.Background, _theme.Rail)) _stripBackdrop.Background = _theme.Rail;
            _chipHover.Color = _theme.StripHover.Color;
            _chipPressed.Color = _theme.StripPressed.Color;
            _chipInk.Color = _theme.StripTextSecondary.Color;
            _workspaceChipText.FontWeight = Microsoft.UI.Text.FontWeights.Normal;
        }
        else
        {
            var color = Theme.Parse(hex);
            tint = Theme.Over(Theme.WithAlpha(color, StripWash), strip);
            // Frosted, the strip in the workspace's color is part-clear as the rail is; inks are still chosen against the solid tint.
            _stripTint.Color = _theme.Frosted ? Theme.WithAlpha(tint.Value, Sic.Core.Appearance.BarOpacity.RailAlpha(_theme.BarOpacity)) : tint.Value;
            if (!ReferenceEquals(_stripBackdrop.Background, _stripTint)) _stripBackdrop.Background = _stripTint;
            _chipHover.Color = Theme.Over(Theme.WithAlpha(color, ChipHoverWash), strip);
            _chipPressed.Color = Theme.Over(Theme.WithAlpha(color, ChipPressedWash), strip);
            _chipInk.Color = Theme.Readable(_chipHover.Color, _theme.StripText.Color, Theme.Ink(_chipHover.Color));
            _workspaceChipText.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        }
        // The inactive tabs take a darker shade of the strip's color (PaintTab), so they are repainted when it changes.
        if (tint == StripTint) return;
        StripTint = tint;
        PaintTabs();
    }

    /// <summary>The tab strip's surface while the current workspace has a color, which the inactive tabs darken (PaintTab); null for the theme's own strip.</summary>
    private Windows.UI.Color? StripTint { get; set; }

    /// <summary>Verification: the strip's surface, and the indicator's fill and ink, as they are painted.</summary>
    internal (Windows.UI.Color Strip, Windows.UI.Color Fill, Windows.UI.Color Ink) WorkspaceChipPaint =>
        ((_stripBackdrop.Background as SolidColorBrush)?.Color ?? default, _chipFill.Color, _chipInk.Color);

    // ---- the panel ----

    /// <summary>
    /// The Workspaces panel: a row per workspace, in the Folders list's order with Scratch last. Each row is open to its sessions,
    /// a row apiece, until its chevron folds it; a row is one line either way, its name and its tab count, and folded it also says
    /// what is out of the ordinary inside ("2 waiting"). Only the chevron folds or opens a row, and the fold is saved. One with nothing open
    /// is dimmed. A click switches; the row's menu has New session here, the folder's emoji, color and sound, Consolidate tabs, Close all
    /// tabs and Remove from Folders. The panel's own title names it, so the list carries no header of its own, and no words under it: a description sat there until Chris had it out on November 8, 2026.
    /// </summary>
    private UIElement BuildWorkspacesPanel()
    {
        // View, the sidebar's switches from Settings → Layout, is in the panel's header beside Hide panel (BuildWorkspaceViewButton).
        var grid = new Grid { Padding = new Thickness(12, 4, 12, 12) };
        // One stop for Tab; the arrow keys go from row to row (RowKey).
        _workspaceList = new StackPanel { TabFocusNavigation = KeyboardNavigationMode.Once };
        _workspaceScroll = new ScrollViewer { Content = WithDropLine(_workspaceList, _workspaceDropLine), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Margin = new Thickness(-6, 0, -6, 0) };
        grid.Children.Add(_workspaceScroll);
        return grid;
    }

    private Button _workspaceViewButton = null!;

    /// <summary>The panel header's View button, beside Hide panel, shown with the Agent Workspaces panel (<see cref="OpenPanel"/>).</summary>
    private Button BuildWorkspaceViewButton()
    {
        _workspaceViewButton = _theme.IconButton("\uE712", "Sidebar view options", 32, 14);
        AutomationProperties.SetName(_workspaceViewButton, "View");
        _workspaceViewButton.Flyout = WorkspaceViewMenu();
        return _workspaceViewButton;
    }

    /// <summary>The View menu's switches, by the preference each turns; read again each time the menu opens.</summary>
    private readonly Dictionary<string, (ToggleMenuFlyoutItem Item, Action<bool> Set)> _workspaceViewItems = new(StringComparer.Ordinal);

    /// <summary>
    /// The Agent Workspaces panel's View menu: Settings → Layout's Sidebar &amp; tabs switches, through the same setters, so
    /// either place shows the other's change (the items are read as the menu opens, the page's switches as a setter runs), and
    /// More layout settings…, which opens that page.
    /// </summary>
    private MenuFlyout WorkspaceViewMenu()
    {
        var menu = new MenuFlyout();
        void Item(string key, string text, Action<bool> set)
        {
            var item = new ToggleMenuFlyoutItem { Text = text };
            item.Click += (_, _) => set(item.IsChecked);
            _workspaceViewItems[key] = (item, set);
            menu.Items.Add(item);
        }
        // One of several, in a list of its own; read again as the menu opens.
        void Choice(string text, IReadOnlyList<string> words, Func<string, string> label, Func<string> now, Action<string> set)
        {
            var list = new MenuFlyoutSubItem { Text = text };
            foreach (var word in words)
            {
                var item = new RadioMenuFlyoutItem { Text = label(word), GroupName = text, Tag = word };
                item.Click += (_, _) => set(word);
                list.Items.Add(item);
            }
            menu.Opening += (_, _) => { foreach (var item in list.Items.OfType<RadioMenuFlyoutItem>()) item.IsChecked = item.Tag as string == now(); };
            menu.Items.Add(list);
        }
        Choice("Interface density", InterfaceDensity.Choices, InterfaceDensity.Label, () => _preferences.InterfaceDensity, SetInterfaceDensity);
        Choice("Sidebar details", SidebarDetail.Choices, SidebarDetail.Label, () => _preferences.SidebarDetail, SetSidebarDetail);
        menu.Items.Add(new MenuFlyoutSeparator());
        Item(nameof(AppPreferences.ShowAgentNames), "Show agent names", SetShowAgentNames);
        Item(nameof(AppPreferences.ShowSubfolderNames), "Show subfolder names", SetShowSubfolderNames);
        Item(nameof(AppPreferences.HideEmptyWorkspaces), "Hide inactive workspaces", SetHideEmptyWorkspaces);
        Item(nameof(AppPreferences.AutoNameSessions), "Auto-name sessions", SetAutoNameSessions);
        Item(nameof(AppPreferences.ExpandSelectedTab), "Expand selected tab", SetExpandSelectedTab);
        menu.Items.Add(new MenuFlyoutSeparator());
        var more = new MenuFlyoutItem { Text = "More layout settings…", Icon = new FontIcon { Glyph = "\uE713", FontFamily = Theme.Icons } };
        more.Click += (_, _) => OpenSettings(SettingsTabs.Layout);
        menu.Items.Add(more);
        menu.Opening += (_, _) => SyncWorkspaceViewItems();
        return menu;
    }

    /// <summary>The View menu's switches set from the preferences.</summary>
    private void SyncWorkspaceViewItems()
    {
        foreach (var (key, (item, _)) in _workspaceViewItems) item.IsChecked = LayoutPreference(key);
    }

    /// <summary>Verification: a View menu switch turned as a click turns it, the menu read as it opens first; its check flips, then its setter runs.</summary>
    internal void ClickWorkspaceViewItem(string key)
    {
        SyncWorkspaceViewItems();
        var (item, set) = _workspaceViewItems[key];
        item.IsChecked = !item.IsChecked;
        set(item.IsChecked);
    }

    /// <summary>Verification: the View menu's switches as they read on opening, by the preference each turns.</summary>
    internal IReadOnlyDictionary<string, bool> WorkspaceViewItemsShown
    {
        get { SyncWorkspaceViewItems(); return _workspaceViewItems.ToDictionary(entry => entry.Key, entry => entry.Value.Item.IsChecked, StringComparer.Ordinal); }
    }

    private ScrollViewer _workspaceScroll = null!;
    private readonly Border _workspaceDropLine = new() { Height = 2, CornerRadius = new CornerRadius(1), Visibility = Visibility.Collapsed, IsHitTestVisible = false };

    /// <summary>The listed folders' rows in the Agent Workspaces panel, in the list's order, Scratch's left out: where a dragged row may land.</summary>
    private IReadOnlyList<(string Folder, FrameworkElement Container, FrameworkElement Row)> WorkspaceDragRows() => _workspaces
        .Where(workspace => workspace.Home is not null && _workspaceRows.ContainsKey(workspace.Id))
        .Select(workspace => (workspace.Home!, (FrameworkElement)_workspaceRows[workspace.Id].Container, (FrameworkElement)_workspaceRows[workspace.Id].Row)).ToList();

    /// <summary>A workspace's row and the rows of its tabs under it, with the parts that change as the tabs do.</summary>
    private sealed class WorkspaceRowView
    {
        internal required Workspace Workspace { get; init; }
        internal required StackPanel Container { get; init; }
        internal required Grid Row { get; init; }
        internal required Border Bar { get; init; }
        internal required FontIcon Chevron { get; init; }
        internal required TextBlock Mark { get; init; }
        internal required FontIcon Glyph { get; init; }
        internal required TextBlock Name { get; init; }
        /// <summary>Which of two workspaces of one name this is; collapsed for a name that stands alone (<see cref="Workspaces.Where"/>).</summary>
        internal required TextBlock Where { get; init; }
        /// <summary>What is out of the ordinary in it while it is folded, and its mark.</summary>
        internal required TextBlock Exception { get; init; }
        internal required StatusMarkView State { get; init; }
        internal required TextBlock Count { get; init; }
        /// <summary>Holds the host's name while every session in it runs on one that is not this PC.</summary>
        internal required Border Host { get; init; }
        internal required StackPanel Tabs { get; init; }
        internal required Button Fold { get; init; }
        /// <summary>The line the session rows hang from, under the workspace's row; shown with <see cref="Tabs"/>.</summary>
        internal required Border Guide { get; init; }
        /// <summary>A row per tab listed: a tab of one pane's own row, or a group's header (AddWorkspaceTabRows).</summary>
        internal List<TabRowView> TabRows { get; } = [];
        /// <summary>The rows of a group's panes, every one of them, under its header.</summary>
        internal List<PaneRowView> PaneRows { get; } = [];
        internal bool Hovered { get; set; }
    }

    /// <summary>A tab's row in the Agent Workspaces panel: its own (<paramref name="Group"/> false) or its group's header.</summary>
    private sealed record TabRowView(TabHost Host, SessionRowParts Parts, HoverCard Card, bool Group);

    /// <summary>A pane's row under its group's header; <paramref name="Host"/> is the pane's own tab, another for a sub-agent in a tab of its own (<paramref name="Elsewhere"/>), and <paramref name="Group"/> the one the header is of.</summary>
    private sealed record PaneRowView(TabHost Host, SessionPane Pane, SessionRowParts Parts, HoverCard Card, TabHost Group, bool Elsewhere);

    /// <summary>Everything the rows are built from, the tabs and their panes: a change rebuilds them (<see cref="RefreshWorkspacePanel"/>); otherwise only their states are brought up to date.</summary>
    private string WorkspacePanelSignature() => _preferences.InterfaceDensity + TextSizes.Scale.ToString(System.Globalization.CultureInfo.InvariantCulture) + (_preferences.HideEmptyWorkspaces ? "h" : "") + '\u001e' + string.Join('\u001e', _workspaces.Select(workspace =>
        workspace.Id + '\u001f' + (ReferenceEquals(workspace, _workspace) ? "*" : "") + (WorkspaceExpanded(workspace) ? "+" : "")
        + '\u001f' + string.Join('\u001d', HostsOf(workspace).Where(host => !host.Closing).Select(host => host.Saved.Id + ":" + string.Join(',', host.Panes.Where(pane => !pane.Closing).Select(pane => pane.Descriptor.Id + (_paneTeams.GetValueOrDefault(pane.Descriptor.Id)?.LeadId is { } lead ? "<" + lead : "")))))));

    /// <summary>Brings the panel in line with the workspaces: Scratch trimmed when it is empty and out of view, rows rebuilt when a workspace or a tab came, went or moved, and their states refreshed either way.</summary>
    internal void RefreshWorkspacePanel()
    {
        if (_workspaceList is null || _workspace is null) return;
        if (!_restoring && !_switchingWorkspace) TrimScratch();
        if (WorkspaceRowsWait()) return;
        var signature = WorkspacePanelSignature();
        if (signature != _workspacePanelSignature)
        {
            _workspacePanelSignature = signature;
            var focused = _openingRow ? null : _rowStops.FirstOrDefault(stop => stop.Row.FocusState != FocusState.Unfocused).Key;
            _workspaceList.Children.Clear();
            _workspaceRows.Clear();
            _rowStops.Clear();
            // No footer counts the workspaces left out: View and Settings → Layout hold the switch that lists them again.
            var (listed, _) = ListedWorkspaces();
            for (var index = 0; index < _workspaces.Count; index++)
            {
                if (!listed[index]) continue;
                var workspace = _workspaces[index];
                var view = BuildWorkspaceRow(workspace);
                _workspaceRows[workspace.Id] = view;
                _workspaceList.Children.Add(view.Container);
            }
            if (focused is not null) ReturnToRow(focused);
        }
        RefreshWorkspaceStates();
    }

    /// <summary>
    /// Which workspaces the panel lists (<see cref="SidebarRows.Listed"/>): with Settings → Layout → Hide inactive workspaces on,
    /// those with a tab open and the one shown, even once its last tab has closed, until another is chosen; every one when none
    /// has a tab. Folders and the workspace switcher list every folder whatever this says.
    /// </summary>
    private (bool[] Listed, int Hidden) ListedWorkspaces() =>
        SidebarRows.Listed(_workspaces.Select(workspace => (HostsOf(workspace).Count(host => !host.Closing), ReferenceEquals(workspace, _workspace))).ToList(), _preferences.HideEmptyWorkspaces);

    /// <summary>Verification: the names of the workspaces the panel lists, in its order, and how many it leaves out.</summary>
    internal (IReadOnlyList<string> Listed, int Hidden) WorkspacesListed
    {
        get
        {
            var (listed, hidden) = ListedWorkspaces();
            return (_workspaces.Where((_, index) => listed[index]).Select(WorkspaceName).ToList(), hidden);
        }
    }

    /// <summary>How many times every row was drawn again, for verification.</summary>
    internal int WorkspaceStatesDrawn { get; private set; }

    /// <summary>The rows' names, second lines, counts and marks, the tab rows' names and dots and which is selected, the indicator, the badge, and the Folders panel's badges.</summary>
    private void RefreshWorkspaceStates()
    {
        if (_workspaceList is null || _workspace is null) return;
        if (WorkspaceRowsWait()) return;
        WorkspaceStatesDrawn++;
        var homes = _workspaces.Select(workspace => workspace.Home).ToList();
        foreach (var view in _workspaceRows.Values)
        {
            var workspace = view.Workspace;
            var described = Describe(workspace);
            var current = ReferenceEquals(workspace, _workspace);
            var expanded = WorkspaceExpanded(workspace);
            var empty = described.Tabs.Count == 0;
            var name = Workspaces.Name(described);
            if (view.Name.Text != name) view.Name.Text = name;
            // A workspace with nothing open is dimmed: a place to go rather than a thing that is happening.
            view.Name.Foreground = empty && !current ? _theme.TextSecondary : _theme.Text;
            // One line: the name and the tab count. The folder is in the tooltip, and under the name only where two workspaces share it.
            var where = Workspaces.Where(workspace.Home, homes) ?? "";
            if (view.Where.Text != where) view.Where.Text = where;
            view.Where.Visibility = where.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            view.Count.Text = described.Tabs.Count > 0 ? described.Tabs.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
            var mark = WorkspaceMark(workspace);
            view.Mark.Text = mark ?? "";
            view.Mark.Visibility = mark is null ? Visibility.Collapsed : Visibility.Visible;
            view.Glyph.Visibility = mark is null ? Visibility.Visible : Visibility.Collapsed;
            view.Glyph.Opacity = view.Mark.Opacity = empty && !current ? _theme.Faded(0.6) : 1;
            view.Chevron.Glyph = expanded ? "" : "";
            // Nothing to fold, so no chevron; its place is kept so the workspaces' marks stay in a column.
            view.Fold.Opacity = empty ? 0 : 1;
            view.Fold.IsHitTestVisible = view.Fold.IsTabStop = !empty;
            // Folded, the row says what is out of the ordinary inside; open, its sessions' own rows do.
            var sessions = SessionStates(workspace);
            var exception = expanded ? null : StatusMarks.Exception(sessions);
            view.Exception.Text = exception?.Text ?? "";
            view.Exception.Visibility = view.State.Visibility = exception is null ? Visibility.Collapsed : Visibility.Visible;
            view.State.Show(exception?.Mark ?? StatusMark.None, _theme.PanelMarks);
            view.Bar.Visibility = current ? Visibility.Visible : Visibility.Collapsed;
            // A workspace with a color has its name and its folder glyph in it, and its bar while current; nothing is filled.
            var rowColor = RowColor(workspace.Home);
            view.Bar.Background = rowColor is { } barColor ? RowBar(barColor) : _theme.PanelAccent;
            if (rowColor is { } rowInk) view.Name.Foreground = RowBar(rowInk);
            view.Glyph.Foreground = rowColor is { } glyphInk ? RowBar(glyphInk) : _theme.TextSecondary;
            // The selected session's row is lit; the workspace's own only while that row is not there to be seen.
            view.Row.Background = current && (!expanded || empty) ? _theme.SelectedRow : view.Hovered ? _theme.Hover : _theme.Transparent;
            // Put away during a row drag, the fold unchanged (BeginFolderDrag).
            view.Tabs.Visibility = view.Guide.Visibility = expanded && !empty && !FolderDragging ? Visibility.Visible : Visibility.Collapsed;
            var inside = StatusMarks.Summary(sessions);
            var counted = empty ? "" : Workspaces.TabCount(described) + (inside.Length > 0 ? ": " + inside : "");
            var details = RowDetails(view);
            var tip = name + "\n" + (workspace.Home ?? "Sessions outside every folder in Folders") + (details.Host is { } shared ? "\n" + HostLabels.Spoken(shared) : "") + (empty ? "" : "\n" + counted);
            if (ToolTipService.GetToolTip(view.Row) as string != tip) ToolTipService.SetToolTip(view.Row, tip);
            SayRow(view.Row, "Workspace " + name + (where.Length > 0 ? ", " + where : "") + (empty ? "" : ", " + counted) + (current ? ", current" : ""));
            // The host once, on the workspace's own row, where it is every session's.
            if (view.Host.Tag as string != (details.Host ?? "")) { view.Host.Tag = details.Host ?? ""; view.Host.Child = HostBadge(details.Host); view.Host.Visibility = details.Host is null ? Visibility.Collapsed : Visibility.Visible; }
            foreach (var (host, parts, card, group) in view.TabRows)
            {
                if (host.Panes.Count == 0) continue;
                var label = HostLabel(host);
                if (parts.Name.Text != label) parts.Name.Text = label;
                // A group's count is at the right and the folder its sessions share under its name, so neither takes the name's room; on one line the count alone, the folder being on the hover card.
                if (group) ShowDetail(parts, parts.Count, InterfaceDensity.TwoLines(_preferences.InterfaceDensity) ? details.Groups.GetValueOrDefault(host) ?? "" : "");
                else ShowRowDetails(parts, details.Rows.GetValueOrDefault(host.Panes[0]) ?? [], elsewhere: false);
                if (host.Card?.Facts is { } facts) card.Show(facts);
                // A tab's own row is lit while the tab shows; a group's header never is, its panes' rows are instead.
                var selected = !group && current && ReferenceEquals(_tabs.SelectedItem, host.Item);
                PaintSessionRow(parts, MarkOf(host.Panes), selected, group);
                SayRow(parts.Row, (parts.Spoken?.Invoke() ?? "Tab " + HostTitle(host)) + ", " + (host.Card?.Facts?.State ?? "") + (group ? "" : SpokenAbout(host.Panes[0])) + (selected ? ", selected" : ""));
            }
            foreach (var (host, pane, parts, card, _, elsewhere) in view.PaneRows)
            {
                if (parts.Name.Text != pane.Label) parts.Name.Text = pane.Label;
                ShowRowDetails(parts, details.Rows.GetValueOrDefault(pane) ?? [], elsewhere);
                var facts = PaneFacts(pane);
                card.Show(facts);
                var selected = current && ReferenceEquals(_tabs.SelectedItem, host.Item) && ReferenceEquals(_activePane, pane);
                PaintSessionRow(parts, MarkOf([pane]), selected, group: false);
                SayRow(parts.Row, "Pane " + pane.Label + (elsewhere ? ", in a tab of its own" : "") + ", " + facts.State + SpokenAbout(pane) + (selected ? ", selected" : ""));
            }
        }
        RefreshWorkspaceIndicators();
    }

    /// <summary>
    /// A session's row as its state and the selection have it: its mark; its name bold while it waits for the user or failed, somewhat
    /// heavier while selected, and quieter while it is not running, the agent's icon left as it is; and, selected, the accented
    /// fill with the marker at its leading edge.
    /// </summary>
    private void PaintSessionRow(SessionRowParts parts, StatusMark mark, bool selected, bool group)
    {
        var wanted = StatusMarks.Wanted(mark);
        parts.Mark.Show(mark, _theme.PanelMarks);
        var weight = (ushort)(wanted ? 700 : selected ? 600 : 400);
        if (parts.Name.FontWeight.Weight != weight) parts.Name.FontWeight = new Windows.UI.Text.FontWeight { Weight = weight };
        parts.Name.Foreground = !selected && !wanted && (group || mark == StatusMark.NotRunning) ? _theme.TextSecondary : _theme.Text;
        parts.Marker.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        if (selected) parts.Row.Background = _theme.SelectedRow;
        else if (!ReferenceEquals(parts.Row.Background, _theme.Hover)) parts.Row.Background = _theme.Transparent;
    }

    /// <summary>Gives a row the name a screen reader speaks, when it has changed.</summary>
    private static void SayRow(FrameworkElement row, string words)
    {
        if (AutomationProperties.GetName(row) != words) AutomationProperties.SetName(row, words);
    }

    // ---- the rows from the keyboard ----

    /// <summary>The panel's rows in the order they are listed, each with the workspace it is of, whether it is that workspace's own row, and a key that outlives a rebuild of the rows.</summary>
    private readonly List<(Grid Row, Workspace Workspace, bool Head, string Key)> _rowStops = [];

    /// <summary>The stops that can be seen: a folded workspace's sessions are built with its row, but the keyboard passes over them.</summary>
    private List<(Grid Row, Workspace Workspace, bool Head, string Key)> SeenStops => _rowStops.Where(stop => stop.Head || WorkspaceExpanded(stop.Workspace)).ToList();

    /// <summary>Set while Enter on a row opens what it stands for, whose pane then has the keyboard.</summary>
    private bool _openingRow;

    /// <summary>
    /// Gives the keyboard back to the row it was on once the rows built in its place are laid out, or to its workspace's own when it
    /// is gone: a session opened or closed elsewhere rebuilds the list. A pane or a dialog that took the keyboard meanwhile keeps it.
    /// </summary>
    private void ReturnToRow(string key) => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
    {
        if (_closing || !WorkspacePanelShown) return;
        if (FocusManager.GetFocusedElement(_root.XamlRoot) is DependencyObject now && (now is SessionPane || Ancestor<SessionPane>(now) is not null)
            || VisualTreeHelper.GetOpenPopupsForXamlRoot(_root.XamlRoot).Count > 0) return;
        var stop = SeenStops.FirstOrDefault(stop => stop.Key == key);
        if (stop.Row is null) stop = _rowStops.FirstOrDefault(stop => stop.Head && key.StartsWith(stop.Workspace.Id + '\u001f', StringComparison.Ordinal));
        GiveBack(stop.Row, FocusState.Keyboard);
    });

    /// <summary>
    /// Makes a row a stop for the keyboard, with a focus ring that stands off every theme's panel: Enter and Space do what a click
    /// does, the arrow keys go from row to row, and Left and Right fold and open a workspace. A click does not move the keyboard here.
    /// </summary>
    private void MakeRowStop(Grid row, Workspace workspace, bool head, string id, Action activate)
    {
        row.IsTabStop = true;
        row.UseSystemFocusVisuals = true;
        row.FocusVisualPrimaryBrush = _theme.PanelAccent;
        row.FocusVisualSecondaryBrush = _theme.Transparent;
        row.FocusVisualPrimaryThickness = new Thickness(2);
        row.FocusVisualSecondaryThickness = new Thickness(0);
        row.FocusVisualMargin = new Thickness(0);
        _rowStops.Add((row, workspace, head, workspace.Id + '\u001f' + id));
        row.KeyDown += (_, args) =>
        {
            if (!ReferenceEquals(args.OriginalSource, row)) return;
            args.Handled = RowKey(row, args.Key, activate);
        };
    }

    /// <summary>A key pressed on a row; true when it was one of the rows' keys.</summary>
    internal bool RowKey(Grid row, Windows.System.VirtualKey key, Action activate)
    {
        var stops = SeenStops;
        var index = stops.FindIndex(stop => ReferenceEquals(stop.Row, row));
        if (index < 0) return false;
        var (_, workspace, head, _) = stops[index];
        bool Go(int to) { if (to >= 0 && to < stops.Count) { stops[to].Row.Focus(FocusState.Keyboard); stops[to].Row.StartBringIntoView(); } return true; }
        switch (key)
        {
            case Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.Space:
                _openingRow = true;
                try { activate(); }
                finally { _openingRow = false; }
                return true;
            case Windows.System.VirtualKey.Down: return Go(index + 1);
            case Windows.System.VirtualKey.Up: return Go(index - 1);
            case Windows.System.VirtualKey.Home: return Go(0);
            case Windows.System.VirtualKey.End: return Go(stops.Count - 1);
            case Windows.System.VirtualKey.Left when !head: return Go(stops.FindIndex(stop => stop.Head && ReferenceEquals(stop.Workspace, workspace)));
            case Windows.System.VirtualKey.Left or Windows.System.VirtualKey.Right when head:
                if (HostsOf(workspace).Any() && WorkspaceExpanded(workspace) == (key == Windows.System.VirtualKey.Left))
                    ToggleWorkspaceFold(workspace);
                return true;
            default: return false;
        }
    }

    /// <summary>Verification: whether the row of a tab of one pane shows this mark, and its name this weight (null for either of the plain ones).</summary>
    internal bool RowShows(TabHost host, StatusMark mark, int? weight) => _workspaceRows.Values.SelectMany(view => view.TabRows).FirstOrDefault(row => ReferenceEquals(row.Host, host)) is { Parts: var parts }
        && parts.Mark.Shown == mark && (weight is { } bold ? parts.Name.FontWeight.Weight == bold : parts.Name.FontWeight.Weight < 700);

    /// <summary>Verification: every row, each of which can take the keyboard while it is seen and has its focus ring's brush.</summary>
    internal IReadOnlyList<(Grid Row, Workspace Workspace, bool Head, string Key)> RowStops => _rowStops;

    /// <summary>What shows of the workspaces outside their panel: the indicator, the rail's badge, the switcher and the Folders panel's badges.</summary>
    private void RefreshWorkspaceIndicators()
    {
        RefreshWorkspaceChip();
        RefreshWorkspaceBadge();
        RefreshSwitcherStates();
        RefreshFolderStates();
    }

    /// <summary>Set when the Workspaces panel's rows are behind because the panel was not showing; its opening brings them up to date.</summary>
    private bool _workspacePanelDirty;
    /// <summary>Verification: the rows kept current while the panel is not showing, as the smoke reads them under other panels.</summary>
    internal bool WorkspaceRowsAlwaysFresh;
    private bool WorkspacePanelShown => _panelOpen && _preferences.ActivePanel == "workspaces";

    /// <summary>
    /// Whether the rows wait (December 13, 2026): every layout save (a tab switch, a focus change, a rename) and every presence
    /// change rebuilt or repainted them, panel showing or not. While it is not showing only what shows elsewhere is updated, and
    /// the rows are marked behind.
    /// </summary>
    private bool WorkspaceRowsWait()
    {
        if (WorkspacePanelShown || WorkspaceRowsAlwaysFresh) { _workspacePanelDirty = false; return false; }
        _workspacePanelDirty = true;
        RefreshWorkspaceIndicators();
        return true;
    }

    private WorkspaceRowView BuildWorkspaceRow(Workspace workspace)
    {
        var sizes = _theme.Sizes;
        var row = new Grid { ColumnSpacing = 6, MinHeight = sizes.WorkspaceRowHeight, Padding = new Thickness(4, 3, 10, 3), CornerRadius = new CornerRadius(4), Background = _theme.Transparent };
        for (var column = 0; column < 7; column++) row.ColumnDefinitions.Add(new ColumnDefinition { Width = column == 2 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        var bar = new Border { Width = 3, CornerRadius = new CornerRadius(1.5), Background = _theme.Accent, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Stretch, Margin = new Thickness(-4, 4, 0, 4), Visibility = Visibility.Collapsed };
        Grid.SetColumnSpan(bar, 7); row.Children.Add(bar);
        var chevron = Theme.Icon("", 9, _theme.TextSecondary);
        var fold = new Button { Content = chevron, Width = 20, Height = 20, Padding = new Thickness(0), Background = _theme.Transparent, BorderThickness = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
        ToolTipService.SetToolTip(fold, "Show or hide this workspace's tabs");
        AutomationProperties.SetName(fold, "Show or hide the tabs");
        fold.Click += (_, _) => ToggleWorkspaceFold(workspace);
        row.Children.Add(fold);
        var markHost = new Grid { Width = 18, VerticalAlignment = VerticalAlignment.Center };
        var mark = new TextBlock { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed }.Sized(14);
        var glyph = Theme.Icon(workspace.IsScratch ? ScratchGlyph : FolderGlyph, sizes.RowIcon, _theme.TextSecondary);
        glyph.HorizontalAlignment = HorizontalAlignment.Center;
        markHost.Children.Add(mark); markHost.Children.Add(glyph);
        Grid.SetColumn(markHost, 1); row.Children.Add(markHost);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, MinWidth = 0 };
        var name = _theme.BodyText("", sizes.WorkspaceTitle, 600); name.TextTrimming = TextTrimming.CharacterEllipsis;
        var where = _theme.Tertiary(""); where.Sized(sizes.Detail); where.TextTrimming = TextTrimming.CharacterEllipsis; where.Visibility = Visibility.Collapsed;
        text.Children.Add(name); text.Children.Add(where);
        var on = new Border { VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed, Tag = "" };
        // The host has only what the name leaves; what the sessions are waiting for, in the columns after, comes before both.
        var named = new NameAndBadge(text, on);
        Grid.SetColumn(named, 2); row.Children.Add(named);
        var state = StatusMarkView.ForRow(); state.Visibility = Visibility.Collapsed;
        Grid.SetColumn(state, 4); row.Children.Add(state);
        var exception = _theme.BodyText("", sizes.Detail, 600); exception.Visibility = Visibility.Collapsed;
        Grid.SetColumn(exception, 5); row.Children.Add(exception);
        // Over the sessions' marks: as wide as their slot, and centered in it while it is one digit.
        var count = _theme.Tertiary(""); count.Sized(sizes.Detail); count.MinWidth = sizes.StatusSlot; count.TextAlignment = TextAlignment.Center;
        Grid.SetColumn(count, 6); row.Children.Add(count);
        // The sessions hang from a line under the workspace's chevron and start past the edge of its name, so the folders read as
        // the list's headings and their sessions as what is under them; the same air after every workspace sets the next apart.
        var tabs = new StackPanel { Visibility = Visibility.Collapsed };
        var guide = new Border { Child = tabs, BorderBrush = _theme.Stroke, BorderThickness = new Thickness(1, 0, 0, 0), Margin = new Thickness(14, 0, 0, 0), Visibility = Visibility.Collapsed };
        var container = new StackPanel { Margin = new Thickness(0, 0, 0, sizes.WorkspaceGap) };
        container.Children.Add(row); container.Children.Add(guide);
        var view = new WorkspaceRowView { Workspace = workspace, Container = container, Row = row, Bar = bar, Chevron = chevron, Mark = mark, Glyph = glyph, Name = name, Where = where, Exception = exception, State = state, Count = count, Host = on, Tabs = tabs, Guide = guide, Fold = fold };
        row.Tapped += (_, args) =>
        {
            if (FolderDragJustEnded || args.OriginalSource is DependencyObject source && Ancestor<Button>(source) is not null) return;
            ForgetSelectedFolder();
            SwitchWorkspace(workspace);
            // The row clicked is the folder Ctrl+Shift+E opens, until a pane is clicked.
            _explorerFolder = workspace.Home;
        };
        MakeRowStop(row, workspace, head: true, "", () =>
        {
            ForgetSelectedFolder();
            SwitchWorkspace(workspace);
            _explorerFolder = workspace.Home;
        });
        // A folder's row drags to another place in the list, which both panels share; Scratch stays last, so its row does not.
        if (workspace.Home is { } home) MakeFolderRowDraggable(row, home, _workspaceList, _workspaceScroll, _workspaceDropLine, WorkspaceDragRows);
        row.ContextFlyout = WorkspaceMenu(view);
        row.PointerEntered += (_, _) => { view.Hovered = true; RefreshWorkspaceStates(); };
        row.PointerExited += (_, _) => { view.Hovered = false; RefreshWorkspaceStates(); };
        foreach (var host in HostsOf(workspace).Where(host => !host.Closing)) AddWorkspaceTabRows(view, host);
        return view;
    }

    /// <summary>
    /// The parts of a row under a workspace that change with its session: its name, its second line, its status mark, the marker it
    /// wears while selected and its hover card. <paramref name="Spoken"/> is a group header's name for a screen reader, less its state, and <paramref name="Count"/> how many it heads.
    /// </summary>
    private sealed record SessionRowParts(Grid Row, TextBlock Name, TextBlock Meta, TextBlock Detail, StatusMarkView Mark, Border Marker, HoverCard Card, Func<string>? Spoken = null, string Count = "");

    /// <summary>
    /// A row under a workspace: an agent's tile (or, for a group's header, a muted glyph), a name with a quieter second line
    /// under it unless Settings → Layout → Interface density is Compact, a detail at the right (the first of what the line would
    /// say then, or a group's count) and a status mark, indented by <paramref name="indent"/> from the guide line, with a hover card for its tooltip.
    /// </summary>
    private SessionRowParts SessionRow(double indent, string? agentId, string? glyph, string title)
    {
        var header = agentId is null;
        var sizes = _theme.Sizes;
        // The least a row is tall: a second line, or larger text, makes it taller.
        var row = new Grid { ColumnSpacing = 8, MinHeight = header ? sizes.GroupRowHeight : sizes.SessionRowHeight, Padding = new Thickness(indent, sizes.SessionRowPadding, 10, sizes.SessionRowPadding), CornerRadius = new CornerRadius(4), Background = _theme.Transparent };
        for (var column = 0; column < 4; column++) row.ColumnDefinitions.Add(new ColumnDefinition { Width = column == 1 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        FrameworkElement icon = agentId is not null ? _theme.AgentTile(agentId, sizes.RowIcon) : Theme.Icon(glyph ?? SplitGlyph, 14, _theme.TextTertiary);
        icon.VerticalAlignment = VerticalAlignment.Center;
        if (header) icon.Width = sizes.RowIcon;
        row.Children.Add(icon);
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, MinWidth = 0 };
        var name = _theme.BodyText(title, header ? sizes.GroupTitle : sizes.SessionTitle); name.TextTrimming = TextTrimming.CharacterEllipsis;
        // Each shown once it has something to say (ShowDetail).
        var meta = _theme.Tertiary(""); meta.Sized(sizes.Detail); meta.Visibility = Visibility.Collapsed; meta.TextTrimming = TextTrimming.CharacterEllipsis;
        words.Children.Add(name); words.Children.Add(meta);
        Grid.SetColumn(words, 1); row.Children.Add(words);
        // The detail takes the width it needs, up to two fifths of the row, so the session's name always keeps the more of it; none
        // at all when there is nothing to show, so the name has the row.
        var detail = _theme.Tertiary(""); detail.Sized(sizes.Detail); detail.VerticalAlignment = VerticalAlignment.Center; detail.Visibility = Visibility.Collapsed;
        Grid.SetColumn(detail, 2); row.Children.Add(detail);
        row.SizeChanged += (_, args) => detail.MaxWidth = Math.Max(0, args.NewSize.Width * 0.4);
        var state = StatusMarkView.ForRow();
        Grid.SetColumn(state, 3); row.Children.Add(state);
        var marker = new Border
        {
            Width = sizes.SelectionMarker, CornerRadius = new CornerRadius(sizes.SelectionMarker / 2), Background = _theme.PanelAccent, HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Stretch, Margin = new Thickness(-indent + 2, 4, 0, 4), IsHitTestVisible = false, Visibility = Visibility.Collapsed
        };
        Grid.SetColumnSpan(marker, row.ColumnDefinitions.Count); row.Children.Add(marker);
        row.PointerEntered += (_, _) => { if (row.Background == _theme.Transparent) row.Background = _theme.Hover; };
        row.PointerExited += (_, _) => { if (row.Background == _theme.Hover) row.Background = _theme.Transparent; };
        return new SessionRowParts(row, name, meta, detail, state, marker, HoverCardOn(row));
    }

    /// <summary>A people glyph over an agent team's group, and a split one over an ordinary tab of several panes.</summary>
    private const string PeopleGlyph = "\uE716", SplitGlyph = "\uE8A9";

    /// <summary>
    /// Whether a tab is left out of the list because its lead's group lists it: every pane in it is an active sub-agent whose
    /// lead is open in another tab of the same workspace (a sub-agent that did not fit beside its lead).
    /// </summary>
    private bool ListedByLead(Workspace workspace, TabHost host)
    {
        var panes = host.Panes.Where(pane => !pane.Closing).ToList();
        if (panes.Count == 0) return false;
        foreach (var pane in panes)
        {
            if (_paneTeams.GetValueOrDefault(pane.Descriptor.Id) is not { LeadId: { } leadId } || PaneById(leadId) is not { } lead) return false;
            if (HostOf(lead) is not { } leadHost || ReferenceEquals(leadHost, host) || leadHost.Closing || !ReferenceEquals(WorkspaceOf(leadHost), workspace)) return false;
        }
        return true;
    }

    /// <summary>The tab's own menu on a right-click of one of its rows.</summary>
    private static void AttachTabMenu(Grid row, TabHost host) => row.ContextRequested += (_, args) =>
    {
        args.Handled = true;
        if (host.Item.ContextFlyout is not MenuFlyout menu) return;
        if (args.TryGetPosition(row, out var point)) menu.ShowAt(row, new FlyoutShowOptions { Position = point });
        else menu.ShowAt(row);
    };

    /// <summary>What Enter on a session's row does: a click's part, and the keyboard goes into the pane.</summary>
    private void OpenRow(TabHost host, SessionPane? pane)
    {
        ShowHost(host);
        if (pane is not null && host.Panes.Contains(pane)) ChoosePane(pane);
        else if (host.Panes.Count > 0) pane = FocusedPane(host);
        pane?.Handover.End();
        pane?.FocusInput();
    }

    /// <summary>
    /// A tab's rows under its workspace. A tab of one pane that leads no team is one row: its tile, its name, its folder and the
    /// tab's dot. A tab of several panes, or one whose pane leads an agent team, is a group (D2): a light header with a
    /// muted glyph (people for a team, a split for the rest), the tab's name, the count and the tab's dot, and every pane on a
    /// row of its own under it, the first included, on a line of their own, an agent team's at half the accent. A team lists
    /// its lead first and then its sub-agents in the order they started, those in tabs of their own too (marked ↗), whose tabs
    /// are then not listed again. A click shows the row's tab and gives the keyboard to its pane; the tab's menu opens on a
    /// right-click of any row.
    /// </summary>
    private void AddWorkspaceTabRows(WorkspaceRowView view, TabHost host)
    {
        if (ListedByLead(view.Workspace, host)) return;
        var panes = host.Panes.Where(pane => !pane.Closing).ToList();
        if (panes.Count == 0) return;
        var sizes = _theme.Sizes;
        var leads = panes.Where(pane => !IsActiveChild(pane) && FollowersOf(pane).Count > 0).ToList();
        if (panes.Count == 1 && leads.Count == 0)
        {
            var only = panes[0];
            var single = SessionRow(sizes.SessionIndent, only.Descriptor.AgentId, null, HostLabel(host));
            single.Row.Tapped += (_, _) => ShowHost(host);
            AttachTabMenu(single.Row, host);
            MakeRowStop(single.Row, view.Workspace, head: false, host.Saved.Id, () => OpenRow(host, null));
            view.TabRows.Add(new TabRowView(host, single, single.Card, Group: false));
            view.Tabs.Children.Add(single.Row);
            return;
        }
        var team = leads.Count > 0;
        var listed = new List<(SessionPane Pane, bool Elsewhere)>();
        foreach (var lead in leads)
        {
            if (!listed.Any(item => ReferenceEquals(item.Pane, lead))) listed.Add((lead, false));
            foreach (var follower in FollowersOf(lead))
                if (!listed.Any(item => ReferenceEquals(item.Pane, follower))) listed.Add((follower, !ReferenceEquals(HostOf(follower), host)));
        }
        foreach (var pane in panes) if (!listed.Any(item => ReferenceEquals(item.Pane, pane))) listed.Add((pane, false));
        var count = team ? (listed.Count == 1 ? "1 member" : listed.Count + " members") : listed.Count + " panes";
        var head = SessionRow(sizes.SessionIndent, null, team ? PeopleGlyph : SplitGlyph, HostLabel(host)) with { Spoken = () => (team ? "Agent team " : "Tab ") + HostTitle(host) + ", " + count, Count = count };
        head.Row.Tapped += (_, _) => ShowHost(host);
        AttachTabMenu(head.Row, host);
        MakeRowStop(head.Row, view.Workspace, head: false, host.Saved.Id, () => OpenRow(host, null));
        view.TabRows.Add(new TabRowView(host, head, head.Card, Group: true));
        view.Tabs.Children.Add(head.Row);
        // The panes hang from a line of their own under the header; an agent team's is tinted, at half the accent.
        var rows = new StackPanel();
        var line = new Rectangle { Width = 1, Fill = team ? _theme.Accent : _theme.Stroke, Opacity = team ? 0.5 : 1, HorizontalAlignment = HorizontalAlignment.Left };
        // The line stands under the middle of the header's glyph.
        var group = new Grid { Margin = new Thickness(sizes.SessionIndent + sizes.RowIcon / 2, 0, 0, 2) };
        group.Children.Add(line); group.Children.Add(rows);
        foreach (var (pane, elsewhere) in listed)
        {
            var shown = pane;
            var paneHost = HostOf(pane) ?? host;
            var parts = SessionRow(sizes.NestedIndent, pane.Descriptor.AgentId, null, pane.Label);
            parts.Row.Tapped += (_, _) => { ShowHost(paneHost); if (paneHost.Panes.Contains(shown)) { ChoosePane(shown); shown.FocusInput(); } };
            AttachTabMenu(parts.Row, paneHost);
            MakeRowStop(parts.Row, view.Workspace, head: false, pane.Descriptor.Id, () => OpenRow(paneHost, shown));
            view.PaneRows.Add(new PaneRowView(paneHost, pane, parts, parts.Card, host, elsewhere));
            rows.Children.Add(parts.Row);
        }
        view.Tabs.Children.Add(group);
    }

    /// <summary>
    /// The items a listed folder's menus share, in the Workspaces panel and the Folders panel: Emoji… (Windows' emoji panel over
    /// the unseen box; docs/decisions/folder-emoji.md), Remove emoji, Color… (the swatch flyout at <paramref name="anchor"/>;
    /// folder-colors.md), Sound… (the picker flyout; completion-sounds.md) and Open in File Explorer.
    /// </summary>
    private void AddFolderDressing(MenuFlyout menu, string folder, FrameworkElement anchor)
    {
        var mark = _preferences.FolderEmoji.GetValueOrDefault(PinnedFolders.Normalize(folder));
        var emoji = new MenuFlyoutItem { Text = mark is null ? "Emoji…" : "Change emoji…", Icon = mark is null ? new FontIcon { Glyph = "", FontFamily = Theme.Icons } : new FontIcon { Glyph = mark, FontFamily = EmojiFont } };
        ToolTipService.SetToolTip(emoji, "Opens Windows' emoji panel; the emoji chosen stands for this folder on its rows and at the head of the tab strip.");
        emoji.Click += async (_, _) => await OpenEmojiPanelAsync(folder);
        menu.Items.Add(emoji);
        if (mark is not null)
        {
            var remove = new MenuFlyoutItem { Text = "Remove emoji", Icon = new FontIcon { Glyph = "", FontFamily = Theme.Icons } };
            remove.Click += (_, _) => SetFolderEmoji(folder, null);
            menu.Items.Add(remove);
        }
        var color = new MenuFlyoutItem { Text = "Color…", Icon = new FontIcon { Glyph = "", FontFamily = Theme.Icons } };
        ToolTipService.SetToolTip(color, "Tints the workspace's indicator at the head of the tab strip, and the swatch on its Sessions group.");
        color.Click += (_, _) => ShowFolderColorFlyout(anchor, folder);
        menu.Items.Add(color);
        var sound = new MenuFlyoutItem { Text = "Sound…", Icon = new FontIcon { Glyph = SpeakerGlyph, FontFamily = Theme.Icons } };
        ToolTipService.SetToolTip(sound, "Plays when an agent in this folder, or under it, is ready, instead of the sound in Settings.");
        sound.Click += (_, _) => ShowFolderSoundFlyout(anchor, folder);
        menu.Items.Add(sound);
        var explorer = new MenuFlyoutItem { Text = "Open in File Explorer", Icon = new FontIcon { Glyph = ExplorerGlyph, FontFamily = Theme.Icons } };
        explorer.Click += async (_, _) => await OpenInExplorerAsync(folder);
        menu.Items.Add(explorer);
    }

    /// <summary>The Move up and Move down items for a listed folder, in either panel; a drag of the row does the same.</summary>
    private void AddFolderOrder(MenuFlyout menu, string folder)
    {
        var index = Folders.FindIndex(listed => PinnedFolders.Same(listed, folder));
        var up = new MenuFlyoutItem { Text = "Move up", IsEnabled = index > 0, Icon = new FontIcon { Glyph = "", FontFamily = Theme.Icons } };
        up.Click += (_, _) => MoveFolder(folder, -1);
        menu.Items.Add(up);
        var down = new MenuFlyoutItem { Text = "Move down", IsEnabled = index >= 0 && index < Folders.Count - 1, Icon = new FontIcon { Glyph = "", FontFamily = Theme.Icons } };
        down.Click += (_, _) => MoveFolder(folder, 1);
        menu.Items.Add(down);
    }

    /// <summary>Remove from Folders, in either panel: the folder leaves the list, its tabs staying open where the rule now puts them.</summary>
    private MenuFlyoutItem RemoveFolderItem(string folder)
    {
        var remove = new MenuFlyoutItem { Text = "Remove from Folders", Icon = new FontIcon { Glyph = "", FontFamily = Theme.Icons } };
        ToolTipService.SetToolTip(remove, "Its tabs stay open and move to the folder above it in the list, or to Scratch. Its emoji, color and sound are kept for the day it is listed again.");
        remove.Click += (_, _) => { try { RemoveFolder(folder); } catch (Exception exception) { ShowError(exception.Message); } };
        return remove;
    }

    /// <summary>
    /// The workspace row's menu: New session here, Conversations in this workspace; its folder's emoji, color, sound and Explorer,
    /// and its place in the list; Resume workspace tabs (Ctrl+F5), Consolidate tabs (F6, the tabs of this workspace that
    /// share a folder) and Close all tabs; and
    /// Remove from Folders. Scratch has the session items alone. Built as it opens so the items read the state then.
    /// </summary>
    private MenuFlyout WorkspaceMenu(WorkspaceRowView view)
    {
        var workspace = view.Workspace;
        var menu = new MenuFlyout();
        menu.Opening += (_, _) =>
        {
            menu.Items.Clear();
            var start = new MenuFlyoutItem { Text = "New session here", Icon = new FontIcon { Glyph = "", FontFamily = Theme.Icons } };
            start.Click += async (_, _) => { SwitchWorkspace(workspace); await ShowNewSessionAsync(WindowsFolders.CanOpen(workspace.Home) || HostPath.IsHostKey(workspace.Home) ? workspace.Home : null, besidePane: true); };
            menu.Items.Add(start);
            if (workspace.Home is { } home)
            {
                var conversations = new MenuFlyoutItem { Text = "Conversations in this workspace", Icon = new FontIcon { Glyph = "", FontFamily = Theme.Icons } };
                ToolTipService.SetToolTip(conversations, "Show only conversations from the folder and its subfolders");
                conversations.Click += async (_, _) => { await SetScopeAsync(home); OpenPanel("sessions"); };
                menu.Items.Add(conversations);
                menu.Items.Add(new MenuFlyoutSeparator());
                AddFolderDressing(menu, home, view.Row);
                menu.Items.Add(new MenuFlyoutSeparator());
                AddFolderOrder(menu, home);
            }
            menu.Items.Add(new MenuFlyoutSeparator());
            var hosts = HostsOf(workspace).Where(host => !host.Closing).ToList();
            var resume = new MenuFlyoutItem { Text = "Resume workspace tabs", KeyboardAcceleratorTextOverride = "Ctrl+F5", Icon = ResumeAllMark.Icon() };
            ToolTipService.SetToolTip(resume, "Starts the sessions waiting in this workspace's tabs and leaves other workspaces' waiting.");
            resume.IsEnabled = !ResumingAll && HasResumable(workspace);
            resume.Click += async (_, _) => await ResumeWorkspaceFromUserAsync(workspace, new("Resume workspace tabs on the workspace's right-click menu", DateTimeOffset.UtcNow));
            menu.Items.Add(resume);
            var consolidate = new MenuFlyoutItem { Text = "Consolidate tabs", KeyboardAcceleratorTextOverride = "F6", Icon = new FontIcon { Glyph = ConsolidateGlyph, FontFamily = Theme.Icons } };
            ToolTipService.SetToolTip(consolidate, "Every tab of this workspace that shares a folder with another joins the first of them, as panes.");
            consolidate.IsEnabled = TabConsolidation.Groups(hosts, host => host.Panes.Count > 0 ? host.Panes[0].Descriptor.FolderKey : null).Count > 0;
            consolidate.Click += (_, _) => { using var moving = MovingTabs(); SwitchWorkspace(workspace); ConsolidateTabsFromUser(); };
            menu.Items.Add(consolidate);
            var closeAll = new MenuFlyoutItem { Text = "Close all tabs", IsEnabled = hosts.Count > 0, Icon = new FontIcon { Glyph = "", FontFamily = Theme.Icons } };
            ToolTipService.SetToolTip(closeAll, "Closes this workspace's tabs, asking about live agents as a tab close does.");
            closeAll.Click += async (_, _) => { try { await CloseTabsAsync(ItemsOf(workspace).ToList()); } catch (Exception exception) { ShowError(exception.Message); } };
            menu.Items.Add(closeAll);
            if (workspace.Home is { } listed)
            {
                menu.Items.Add(new MenuFlyoutSeparator());
                menu.Items.Add(RemoveFolderItem(listed));
            }
        };
        return menu;
    }

    /// <summary>How long a new session waits for the look at the separate copy the focused pane is in before it is offered the pane's own folder.</summary>
    private static readonly TimeSpan CopyPatience = TimeSpan.FromSeconds(2);

    /// <summary>The folder a new session is offered by the focused pane, as the pane's own host writes it (<see cref="Workspaces.NewSessionFolder"/>). The look at a copy is not on the window's thread.</summary>
    private Task<string?> FolderBesideAsync() => Workspaces.NewSessionFolderAsync(_activePane?.Descriptor, [.. Folders], _options.DataDirectory, CopiesFolders, CopyPatience);

    /// <summary>
    /// The folder a new session starts in by default: the focused pane's, or the repository's for one in a sub-agent's separate copy (<see cref="FolderBesideAsync"/>), else the
    /// current workspace's folder, else the first listed folder, else the user's profile. Only this PC's own, where new sessions start.
    /// </summary>
    /// <param name="beside">What the focused pane gives; null when it gives none on this PC.</param>
    private string NewSessionFolder(string? beside) => beside
        ?? (_workspace?.Home is { } home && WindowsFolders.CanOpen(home) ? home : Folders.FirstOrDefault(WindowsFolders.CanOpen) ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    /// <summary>
    /// A new session asked for in a folder outside every listed one, by the New session dialog: the folder may join Folders, so
    /// this session and later ones there have a workspace of their own, or the session opens in Scratch. Cancel starts nothing.
    /// Under the smoke, which cannot answer a dialog, the session goes to Scratch. Returns what was chosen, for the start.
    /// </summary>
    private async Task<FolderOffer> OfferFolderAsync(string folder)
    {
        if (!AsksAboutFolder(folder)) return FolderOffer.ByFolder;
        var leaf = Paths.Leaf(folder);
        var shown = HostPath.TrySplit(folder, out var on, out var there) && on is not null ? HostLabels.Named(there, on) : folder;
        var text = _theme.BodyText(shown + " is not in Folders. Adding it creates a workspace for this session and later ones in that folder. Open in Scratch keeps the session with others from unlisted folders.", 14);
        text.TextWrapping = TextWrapping.Wrap; text.MaxWidth = 460;
        var (look, content) = LookFor(folder, text);
        var dialog = Dialog("Add this folder to Folders?", content, "Add " + leaf);
        _folderOffer = (dialog, look);
        dialog.SecondaryButtonText = "Open in Scratch";
        dialog.CloseButtonText = "Cancel";
        var answer = await dialog.ShowAsync();
        _folderOffer = null;
        if (answer == ContentDialogResult.Primary) { AddFolder(folder); look.GiveTo(folder); return FolderOffer.ByFolder; }
        return answer == ContentDialogResult.Secondary ? FolderOffer.Scratch : FolderOffer.Cancel;
    }

    /// <summary>What comes of a new session's folder (<see cref="OfferFolderAsync"/>): nothing starts, its folder decides the workspace, or the user chose Scratch, which a separate copy's folder alone would not.</summary>
    private enum FolderOffer { Cancel, ByFolder, Scratch }

    /// <summary>Whether a new session in this folder asks first: it is in none of Folders. Not under the smoke, which cannot answer.</summary>
    private bool AsksAboutFolder(string folder) => RootFor(folder) is null && !_options.SmokeTest;
}
