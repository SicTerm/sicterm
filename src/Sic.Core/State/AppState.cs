using System.Text.Json.Serialization;
using Sic.Core.Agents;
using Sic.Core.Appearance;
using Sic.Core.Hosts;
using Sic.Core.Sessions.Runtime;
using Sic.Core.Terminals;

namespace Sic.Core.State;

/// <summary>
/// One pane of a tab. <see cref="Title"/> is the conversation's own title as it was when the pane opened; <see cref="CustomTitle"/>
/// is a name given to the pane while it has no saved conversation to keep the name against (a shell, or an agent pane not yet
/// linked), and is carried over to <see cref="AppPreferences.ConversationNames"/> once it is linked. What the pane shows is
/// <see cref="Appearance.TabLabels.PaneTitle"/>. <see cref="Unsaved"/> marks a session SIC started whose conversation the agent
/// has not yet saved: nothing was sent in it as far as SIC knows, so it starts again in its folder when there is no history
/// to resume (<see cref="Sessions.FreshStart"/>). <see cref="TitleFromPrompt"/> marks a <see cref="Title"/> taken from its
/// conversation's first request rather than given by the agent (<see cref="Sessions.Conversation.TitleFromPrompt"/>): such a
/// title gives way to the agent's live terminal title, and shows with its polite opening trimmed
/// (<see cref="Appearance.TabLabels.ShortenPromptTitle"/>); written only when true, and read false from an older file.
/// <see cref="RemovedFromSicTerm"/> marks a pane whose conversation, removed in its agent, was then removed from SicTerm too: its
/// placeholder keeps Resume off after a restart, and Resume all passes it over, until the conversation is imported again;
/// written only when true. <see cref="Team"/> is a sub-agent's: whose it is and what it was started with, which every later start of the
/// pane goes by (<see cref="Teams.TeamResume"/>).
/// </summary>
public sealed record SavedPane(string Id, string AgentId, string Title, string WorkingDirectory,
    string HistoryDirectory, string? SessionId = null, string? CustomTitle = null, bool Unsaved = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool TitleFromPrompt = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool RemovedFromSicTerm = false, HostTarget? Host = null)
{
    /// <summary>Where the pane runs, its folder and its history home being that host's own paths; null, and not written, for this PC's Windows.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HostTarget? Host { get; init => field = HostTarget.OrNull(value); } = HostTarget.OrNull(Host);

    /// <summary>
    /// The user started this session in YOLO (<see cref="Agents.YoloLaunch"/>), and it is resumed so, or not at all while YOLO is off in Settings. Never a sub-agent's, whose
    /// profile says it. Written only when true.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Yolo { get; init; }

    /// <summary>Whether a start of this pane is one of YOLO, which its header says: the session's own (<see cref="Yolo"/>), or a sub-agent's under a YOLO profile as SicTerm defines it.</summary>
    [JsonIgnore]
    public bool StartsYolo => Team is { Problem: null } team ? team.Start.StartsYolo(AgentId, team.Child.Tool) : Yolo;

    /// <summary>Whether this pane starts only while YOLO mode is on: one of YOLO (<see cref="StartsYolo"/>), or a sub-agent's under a YOLO profile the user changed, which is there only then too.</summary>
    [JsonIgnore]
    public bool NeedsYolo => Team is { Problem: null } team ? Teams.TeamProfiles.IsYolo(team.Start.ProfileId) : Yolo;

    /// <summary>
    /// The pane's team record; null, and not written, for a pane that is no sub-agent's, as every pane of an older file. A null in the file is no
    /// such pane's: it is read as a damaged record.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(Teams.SavedTeam.Converter))]
    public Teams.SavedTeam? Team { get; init; }

    /// <summary>The tasks the lead of this pane noted; null, and not written, for one that noted none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(Teams.PaneNoteConverter<Teams.LeadTaskList>))]
    public Teams.LeadTaskList? Tasks { get; init; }

    /// <summary>The rules the pane's agent was last given, for a lead's or a sub-agent's (<see cref="Teams.RulesDelivery"/>); null, and not written, without any.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(Teams.PaneNoteConverter<Teams.SavedRules>))]
    public Teams.SavedRules? Rules { get; init; }

    /// <summary>Set for the pane of an agent asked for a second opinion, which is started with its safest options while it has this; null, and not written, for any other.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(Consult.SavedConsult.Converter))]
    public Consult.SavedConsult? Consult { get; init; }

    /// <summary>
    /// How the pane shows its session: a terminal for a shell, whatever was saved, and for any word this SicTerm does not know. Written only when it is another
    /// than that. The agent id stands for the tool: an agent the user defined is no shell.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault), JsonConverter(typeof(ViewModeConverter))]
    public ViewMode ViewMode { get => ViewModes.Normalize(field, AgentId); init => field = ViewModes.Normalize(value, AgentId); }

    /// <summary><see cref="Host"/>, this PC's Windows said outright.</summary>
    [JsonIgnore] public HostTarget RunsOn => Host ?? HostTarget.Local;

    /// <summary><see cref="WorkingDirectory"/> as folders are kept and compared across hosts (<see cref="HostPath.KeyOf"/>); itself on this PC's Windows, "" when unknown.</summary>
    [JsonIgnore] public string FolderKey => HostPath.KeyOf(Host, WorkingDirectory);

    /// <summary><see cref="FolderKey"/> when the folder is a full path on the pane's host; null otherwise.</summary>
    [JsonIgnore] public string? FullFolderKey => Host is null ? Path.IsPathFullyQualified(WorkingDirectory) ? WorkingDirectory : null : FolderKey is { Length: > 0 } key ? key : null;
}
/// <summary>
/// A tab holds one to <see cref="PaneLayout.MaxPanes"/> panes, listed in the order of <see cref="Layout"/>, the split tree that
/// tiles them (<see cref="PaneLayout"/>). <see cref="SplitRatio"/> and <see cref="RowRatio"/> are how a tab saved before there
/// were trees recorded its one column and one row divider; they are read when <see cref="Layout"/> is missing and no longer
/// written. <see cref="CustomTitle"/> is the tab's own name; without one the tab shows its first pane's name
/// (<see cref="Appearance.TabLabels.TabTitle"/>). <see cref="Color"/> is a <see cref="Appearance.TabColors"/> preset id or
/// custom RRGGBB, or null for none. <see cref="KeepEven"/> is whether the tab keeps its columns equally wide and its rows equally high
/// (<see cref="PaneLayout.Even"/>) through splits and closes: on for a new tab, off once a divider is dragged, and either way
/// from the tab's menu. A tab saved before the choice existed (null) keeps even when none of its dividers has been dragged
/// (<see cref="PaneLayout.Untouched"/>), and keeps its own ratios otherwise; the answer is written from then on.
/// <see cref="Zoomed"/> is the <see cref="SavedPane.Id"/> of the pane shown as a card over the others (<see cref="Appearance.PaneZoom"/>),
/// or null, not written, while none is; an id the tab no longer holds reads as none. The zoom is the window's: while any tab has
/// a zoomed pane, every tab shown zooms its focused pane, so a layout with one comes back zoomed.
/// </summary>
public sealed record SavedTab(string Id, string Title, List<SavedPane> Panes, string? CustomTitle = null, double? SplitRatio = null, string? Color = null,
    double? RowRatio = null, PaneNode? Layout = null, bool? KeepEven = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Zoomed = null);

/// <summary>
/// A workspace: a group of tabs with a tab strip of its own, one per folder in the Folders
/// list (docs/decisions/workspaces.md). <see cref="Home"/> is that folder, which names it (<see cref="Workspaces.Name"/>) and
/// decides which tabs are its (<see cref="Workspaces.RootFor"/>); null for Scratch, the workspace of sessions outside every
/// listed folder. <see cref="SelectedTabId"/> is the tab showing in it. <see cref="Tabs"/> is in strip order and may be empty.
/// <see cref="Name"/> was a name given by hand, until November 8, 2026; it is read and no longer written or shown.
/// </summary>
public sealed record SavedWorkspace(string Id, List<SavedTab> Tabs, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name = null, string? Home = null, string? SelectedTabId = null);

/// <summary>
/// layout.json: what is open. Since November 7, 2026 the tabs are grouped in <see cref="Workspaces"/>, and <see cref="Tabs"/> and
/// <see cref="SelectedTabId"/> are the current workspace's, still written so a build from before restores that workspace at
/// least; a file without <see cref="Workspaces"/> is read as one workspace holding <see cref="Tabs"/> (<see cref="State.Workspaces.Read"/>).
/// </summary>
public sealed class WorkspaceLayout
{
    public int Version { get; set; } = 1;
    public string? SelectedTabId { get; set; }
    public List<SavedTab> Tabs { get; set; } = [];
    /// <summary>Every workspace with its tabs, in the Workspaces panel's order; null in a file from before there were workspaces.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<SavedWorkspace>? Workspaces { get; set; }
    /// <summary>The workspace whose tabs the strip shows.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SelectedWorkspaceId { get; set; }
}

public sealed class AppPreferences : IJsonStateMigration
{
    /// <summary>Held as a setting that lets a sub-agent start is changed, and as one's launch begins by those settings on the worker that makes its process.</summary>
    private readonly System.Threading.Lock _starts = new();

    /// <summary>
    /// Runs <paramref name="look"/> with <see cref="AllowAgentTeams"/>, <see cref="AllowYoloMode"/>, <see cref="TeamSpawnPrompt"/>, <see cref="TeamDefaultCeiling"/>, <see cref="Agents"/> and <see cref="TeamProfiles"/> as they are:
    /// none of them changes until it is done, on whichever thread it is set. Only for a look that waits for nothing.
    /// </summary>
    internal T WhileStartsStand<T>(Func<T> look) { lock (_starts) return look(); }

    void IJsonStateMigration.Migrate(System.Text.Json.JsonElement saved)
    {
        // A saved switch counts even if it is off. Files predating SicTeams use the new default.
        var keys = saved.EnumerateObject().Select(item => item.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!keys.Contains(nameof(TeamAskEverySpawn)) && (keys.Contains(nameof(AllowAgentTeams))
            || keys.Any(key => key.StartsWith("Team", StringComparison.OrdinalIgnoreCase)))) TeamAskEverySpawn = false;
        // The three-way choice counts over the older switch saved beside it, whichever of the two comes first in the file.
        foreach (var item in saved.EnumerateObject())
            if (item.Name.Equals(nameof(TeamSpawnPrompt), StringComparison.OrdinalIgnoreCase) && item.Value.ValueKind == System.Text.Json.JsonValueKind.String)
                TeamSpawnPrompt = item.Value.GetString()!;
        // SicTeams is on in a new install alone. A file from before it had the switch is an upgrade, where it stays off until it is turned on.
        if (!keys.Contains(nameof(AllowAgentTeams))) AllowAgentTeams = false;
        // Both on by default since 0.9.84, and turned on once in a file from before that, whose off was mostly nobody's choice. An off saved since is one.
        if (!keys.Contains(nameof(OnDefaultsTaken))) TeamAutoWake = ReadyChime = true;
        // The density took the place of the two-line switch, whose off it keeps.
        if (!keys.Contains(nameof(InterfaceDensity)) && saved.EnumerateObject().Any(item =>
            item.Name.Equals(nameof(TwoLineSidebar), StringComparison.OrdinalIgnoreCase) && item.Value.ValueKind == System.Text.Json.JsonValueKind.False))
            InterfaceDensity = Appearance.InterfaceDensity.FromSwitch(false);
        // A file with the autohide switch and no mode is from before the mode; a mode saved beside it wins, an unknown word or a null as off.
        SidebarAutoHideMode = keys.Contains(nameof(SidebarAutoHideMode)) ? Appearance.SidebarAutoHideMode.Normalize(SidebarAutoHideMode)
            : Appearance.SidebarAutoHideMode.FromSwitch(saved.EnumerateObject().Any(item =>
                item.Name.Equals(nameof(SidebarAutoHide), StringComparison.OrdinalIgnoreCase) && item.Value.ValueKind == System.Text.Json.JsonValueKind.True));
        // Settings was a drawer under the panel shown from December 18 to 28, 2026, kept as SettingsOpen with a height of its own. One open in an
        // open panel comes back as the panel shown; in a shut one, the panel above it does. The three are not written again.
        if (PanelOpen && saved.EnumerateObject().Any(item => item.Name.Equals("SettingsOpen", StringComparison.OrdinalIgnoreCase) && item.Value.ValueKind == System.Text.Json.JsonValueKind.True))
            ActivePanel = "settings";
    }

    public int Version { get; set; } = 1;
    /// <summary>
    /// Written with every save and never read for its value: a file without it is from before 0.9.84, and <see cref="TeamAutoWake"/> and
    /// <see cref="ReadyChime"/> are turned on as it is read. A choice of off is saved together with this, so it stays.
    /// </summary>
    public bool OnDefaultsTaken => true;
    /// <summary>A <see cref="Appearance.ThemeCatalog"/> identifier. The original "Dark"/"Light" values are still accepted.</summary>
    public string Theme { get; set; } = "sic-dark";
    /// <summary>Whether the rail's panel is open, and which panel it shows: workspaces, folders, sessions, or settings.</summary>
    public bool PanelOpen { get; set; } = true;
    public string ActivePanel { get; set; } = "sessions";
    /// <summary>The panel's width in pixels when open, as last dragged. Clamped by <see cref="PanelLayout.ClampWidth"/> on load.</summary>
    public int PanelWidth { get; set; } = PanelLayout.DefaultWidth;
    /// <summary>
    /// A <see cref="Shell.CloseAndMinimize"/> word: whether closing and minimizing the window hide it to the tray, or close quits.
    /// Normalized on load. It replaces <c>MinimizeToTray</c>, which is no longer read, so every copy starts with both going to the tray.
    /// </summary>
    public string CloseAndMinimize { get; set; } = Shell.CloseAndMinimize.Tray;
    /// <summary>
    /// When true, closing a tab, a pane or the app sends each live agent its exit command without asking first. On by default
    /// since October 16, 2026, at Chris's request, so a new install never asks the Exit cleanly / Force / Cancel question; a
    /// settings file that records the value keeps it, off unless it was turned on, and one from before the switch existed reads as on.
    /// </summary>
    public bool AlwaysExitCleanly { get; set; } = true;
    /// <summary>
    /// When true, the placeholders a launch restores are resumed at once, tab by tab (Sessions.ResumeAll), instead of a notice
    /// offering Resume all. Off by default: restoring never started an agent, and a launch that starts thirty-two is a choice.
    /// </summary>
    public bool ResumeAllOnLaunch { get; set; }
    /// <summary>
    /// A <see cref="MotionSetting"/> word, "on" or "off": whether the panel slides open and shut (Settings → Menu Animation),
    /// whatever Windows says. Normalized on load.
    /// </summary>
    public string Motion { get; set; } = MotionSetting.On;
    /// <summary>A <see cref="SidebarSide"/> word: which side of the window the rail and its panel sit on (Settings → Side Panel). Normalized on load.</summary>
    public string Sidebar { get; set; } = SidebarSide.Left;
    /// <summary>
    /// A <see cref="Appearance.SidebarAutoHideMode"/> word: whether the rail, or the rail and an open panel, are put away in the
    /// window and come out over the terminals while the pointer is at their edge, as in full screen (Settings → Autohide
    /// sidebar). Off by default. Normalized on load; a file from before December 21, 2026 has only the switch below, whose on
    /// reads as "rail".
    /// </summary>
    public string SidebarAutoHideMode { get; set; } = Appearance.SidebarAutoHideMode.Off;
    /// <summary>
    /// Whether anything autohides: the switch as earlier versions saved it. Still written, so an earlier SicTerm reading this
    /// file keeps its autohide, and never set: <see cref="SidebarAutoHideMode"/> decides it.
    /// </summary>
    public bool SidebarAutoHide => Appearance.SidebarAutoHideMode.Normalize(SidebarAutoHideMode) != Appearance.SidebarAutoHideMode.Off;
    /// <summary>
    /// The frosted chrome as an early build (0.9.52-trial.1) saved it, a switch. Read once into <see cref="Chrome"/>,
    /// then cleared, and a null is not written.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? FrostedChrome { get; set; }
    /// <summary>
    /// A <see cref="Appearance.ChromeStyle"/> word: whether the rail, the panel, the tab strip and the status bar are solid,
    /// frosted or clear (Settings → Chrome). Normalized on load. Solid by default (November 12, 2026).
    /// </summary>
    public string Chrome { get; set; } = Appearance.ChromeStyle.Solid;
    /// <summary>
    /// A <see cref="Appearance.TerminalBackground"/> word: the background of the terminals started from now on, dark or light
    /// (Settings → Terminal background). Normalized on load; a file from before the setting has dark.
    /// </summary>
    public string TerminalBackground { get; set; } = Appearance.TerminalBackground.Dark;
    /// <summary>
    /// Settings → Window opacity as 0.9.63 and 0.9.64 saved it: how solid the whole window was, its text included, in percent.
    /// Read once by <see cref="FoldWindowOpacity"/> into the chrome and the two opacities that replaced it (December 3, 2026),
    /// then cleared, and a null is not written.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? WindowOpacity { get; set; }
    /// <summary>
    /// How solid the bars and the panel are under a frosted or clear chrome, in percent (<see cref="Appearance.BarOpacity"/>;
    /// Settings → Bar and panel opacity). Clamped on load. Since December 3, 2026.
    /// </summary>
    public int BarOpacity { get; set; } = Appearance.BarOpacity.Default;
    /// <summary>
    /// How solid the terminals' background is, in percent (<see cref="Appearance.TerminalOpacity"/>). 100 is solid; less lets
    /// what is behind SicTerm show through the terminals while their text stays solid (Settings → Terminal opacity). Clamped
    /// on load. Since December 3, 2026.
    /// </summary>
    public int TerminalOpacity { get; set; } = 100;

    /// <summary>
    /// A window opacity below 100 saved by an earlier SicTerm becomes the see-through it gave, with the text solid now: the
    /// clear chrome where the chrome was solid, and the terminals and the bars no more solid than the window was. Then it is
    /// cleared, so this runs once.
    /// </summary>
    public void FoldWindowOpacity()
    {
        if (WindowOpacity is not { } window) return;
        WindowOpacity = null;
        if (window >= 100) return;
        // Solid bars faded with the window were at its share; frosted or clear ones were already less solid than their own.
        var solid = !Appearance.ChromeStyle.SeeThrough(Chrome);
        if (solid) Chrome = Appearance.ChromeStyle.Clear;
        TerminalOpacity = Appearance.TerminalOpacity.Clamp(Math.Min(TerminalOpacity, window));
        BarOpacity = Appearance.BarOpacity.Clamp(solid ? window : Math.Min(BarOpacity, window));
    }
    /// <summary>A <see cref="TabBarSide"/> word: which edge of the terminal area the tab bar runs along. Normalized on load.</summary>
    public string TabBar { get; set; } = TabBarSide.Top;
    /// <summary>
    /// How wide the accent border is round the pane with the keyboard, in DIPs (Settings → Session Indicator Width). Clamped on
    /// load by <see cref="Appearance.PaneBorder.Clamp"/>.
    /// </summary>
    public int PaneBorderWidth { get; set; } = Appearance.PaneBorder.Default;
    /// <summary>
    /// The border's color (Settings → Highlight color): null, not written, for the theme's accent; else a tab color
    /// preset id or RRGGBB. Normalized on load by <see cref="Appearance.PaneBorder.NormalizeColor"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PaneBorderColor { get; set; }
    /// <summary>
    /// The width as 0.9.26 and 0.9.27 saved it, a word: "thin", "medium" or "thick". Read once into <see cref="PaneBorderWidth"/>
    /// (<see cref="Appearance.PaneBorder.FromWord"/>), then cleared, and a null is not written.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PaneBorder { get; set; }
    /// <summary>The zoomed pane's card, in percent of the terminal area's width and height (Settings → Zoomed pane size). Clamped on load by <see cref="Appearance.PaneZoom.Clamp"/>.</summary>
    public int PaneZoomPercent { get; set; } = Appearance.PaneZoom.DefaultPercent;
    /// <summary>
    /// When true, un-renamed sessions automatically adopt titles from each agent's local read-only history metadata and fenced
    /// live OSC 0/2 window titles (Settings → Layout → Auto-name sessions). On by default; user custom names always win.
    /// </summary>
    public bool AutoNameSessions { get; set; } = true;
    /// <summary>An <see cref="Appearance.InterfaceText"/> word: how large the window's own text is, the terminals' apart. Normalized on load.</summary>
    public string InterfaceText { get; set; } = Appearance.InterfaceText.Default;
    /// <summary>An <see cref="Appearance.InterfaceDensity"/> word: how closely the sidebar's rows and the pane headers are set. Normalized on load.</summary>
    public string InterfaceDensity { get; set; } = Appearance.InterfaceDensity.Comfortable;
    /// <summary>
    /// Whether a session's row has a second line: the switch as earlier versions saved it. Still written, so an earlier SicTerm
    /// reading this file keeps its rows, and never set: <see cref="InterfaceDensity"/> decides it.
    /// </summary>
    public bool TwoLineSidebar => Appearance.InterfaceDensity.TwoLines(InterfaceDensity);
    /// <summary>A <see cref="Appearance.SidebarDetail"/> word: how much a session's row says beside its name. Normalized on load.</summary>
    public string SidebarDetail { get; set; } = Appearance.SidebarDetail.Smart;
    /// <summary>When true, a session's row names its agent too, beside its icon (Settings → Layout → Show agent names). Off by default.</summary>
    public bool ShowAgentNames { get; set; }
    /// <summary>When true, the theme turns to its family's light or dark one as Windows' apps do (Settings → Appearance → Match Windows). Off by default.</summary>
    public bool MatchWindows { get; set; }
    /// <summary>The theme last used in the other mode than <see cref="Theme"/>'s while matching Windows, which it goes back to; null for none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OtherModeTheme { get; set; }
    /// <summary>
    /// The switch before Show subfolder names (December 18, 2026): rows always leave out their workspace's own folder now, so it
    /// is no longer read, and a settings file that holds it still loads.
    /// </summary>
    public bool HideRedundantFolders { get; set; } = true;
    /// <summary>
    /// When true, a session row in Agent Workspaces names the subfolder it works in when that is not its workspace's own folder:
    /// on its second line, or at its right where rows have one line (Settings → Layout → Show subfolder names). On by default.
    /// </summary>
    public bool ShowSubfolderNames { get; set; } = true;
    /// <summary>
    /// When true, Agent Workspaces leaves out workspaces with no open tabs, but for the one shown, and lists them all when none has
    /// any; a line at the list's foot counts those left out (Settings → Layout → Hide inactive workspaces). On by default.
    /// </summary>
    public bool HideEmptyWorkspaces { get; set; } = true;
    /// <summary>Set once a theme of the user's own, chosen by an id that has since become a built-in theme's, has been kept (<see cref="Appearance.ThemeCatalog.KeepOwnChoices"/>).</summary>
    public bool OwnThemesKept { get; set; }
    /// <summary>When true, the dot of a session that waits or is done holds still instead of blinking (Settings → Alerts → Steady dots). Off by default.</summary>
    public bool SteadyDots { get; set; }
    /// <summary>When true, Home lists the last sessions worked in (<see cref="Sessions.RecentWork"/>; Settings → Layout → Continue recent work); its close button turns it off. On by default.</summary>
    public bool ShowRecentWork { get; set; } = true;
    /// <summary>When true, those are listed by agent, folder and time, without their titles (the list's own Hide titles). Off by default.</summary>
    public bool HideRecentTitles { get; set; }
    /// <summary>
    /// When true, the selected tab expands to show more of its title while the others keep the usual width
    /// (Settings → Layout → Expand selected tab; <see cref="Appearance.TabFit"/>). On by default.
    /// </summary>
    public bool ExpandSelectedTab { get; set; } = true;
    /// <summary>A <see cref="SettingsTabs"/> word: the Settings category last shown. Normalized on load.</summary>
    public string SettingsTab { get; set; } = SettingsTabs.General;
    /// <summary>An <see cref="Appearance.AppIcon"/> option: the icon on the taskbar, the title bar and the tray. Normalized on load.</summary>
    public string AppIcon { get; set; } = Appearance.AppIcon.Default;
    /// <summary>
    /// When true, a soft chime sounds when an agent comes to rest after a turn the user started (<see cref="PresenceTracker.TurnsEnded"/>).
    /// Off is None in Settings → Alerts → Sound when an agent is ready, and turns off no other sound. <see cref="Sound"/> is which one it is.
    /// On by default, and turned on once in a file from before that (<see cref="OnDefaultsTaken"/>).
    /// </summary>
    public bool ReadyChime { get; set; } = true;
    /// <summary>
    /// When true, an agent that needs the user (a prompt, a stop at its usage limit, a failure) sounds <see cref="AttentionSound"/>, also while SicTerm is the
    /// active window (<see cref="Alerts.AttentionWatch"/>). On by default; off is None in Settings → Alerts → Sound when an agent needs input, and turns off no other sound.
    /// </summary>
    public bool AttentionChime { get; set; } = true;
    /// <summary>The window's last restored bounds and maximized state; null until the first launch has placed it. Fitted to the display on load.</summary>
    public WindowPlacement? Window { get; set; }
    public string FontFamily { get; set; } = "Cascadia Mono, Consolas, monospace";
    public int FontSize { get; set; } = 14;
    /// <summary>A <see cref="TerminalOptions.CursorStyles"/> value; normalized on load.</summary>
    public string CursorStyle { get; set; } = TerminalOptions.DefaultCursorStyle;
    public bool CursorBlink { get; set; } = true;
    /// <summary>Lines of scrollback per pane; clamped by <see cref="TerminalOptions.ClampScrollback"/> on load.</summary>
    public int Scrollback { get; set; } = TerminalOptions.DefaultScrollback;
    /// <summary>
    /// When true, releasing the mouse after selecting terminal text copies it. Off by default: with it on, every selection
    /// replaces the clipboard, which surprises anyone who selects only to read.
    /// </summary>
    public bool CopyOnSelect { get; set; }
    /// <summary>
    /// When true, a program's own copy (OSC 52) that follows no key or click in its pane goes to the clipboard at once, with a
    /// notice that stays. Off by default (December 13, 2026, after the December 4 scan): such a copy waits on its notice's Copy
    /// button, so output alone cannot replace the clipboard. A copy within two seconds of a key or click lands either way.
    /// </summary>
    public bool ProgramCopyUnasked { get; set; }
    /// <summary>
    /// When true, text of several lines pasted into a PowerShell pane, which runs each line as it arrives, is shown first and sent
    /// only on Paste (Settings → Terminal; docs/decisions/clipboard.md). On by default, as Windows Terminal's warning is; agent
    /// panes take a paste into their prompt and are never asked. A file without it, older than the switch, reads as on.
    /// </summary>
    public bool ConfirmMultiLinePaste { get; set; } = true;
    /// <summary>What New session offers first: the agent last started or filtered by; the first one offered while that is none, or one no longer there.</summary>
    public string PreferredAgent { get; set; } = "";
    /// <summary>Agent filter for the conversation list; null shows every agent.</summary>
    public string? AgentFilter { get; set; }
    /// <summary>Folder scope for the conversation list; null shows every folder.</summary>
    public string? ScopeFolder { get; set; }
    /// <summary>
    /// A <see cref="Sessions.ConversationListing"/> grouping word: how the conversation list is sectioned, by folder unless
    /// chosen otherwise (docs/decisions/sessions-groups.md). Normalized on load; a file from before the choice reads as by folder.
    /// </summary>
    public string GroupBy { get; set; } = Sessions.ConversationListing.ByFolder;
    /// <summary>A <see cref="Sessions.ConversationListing"/> sort word: newest first, or by name. Normalized on load.</summary>
    public string SortBy { get; set; } = Sessions.ConversationListing.Newest;
    /// <summary>The sections folded down to their headers, by key (<see cref="State.SectionFolds"/>); cleaned on load.</summary>
    public HashSet<string> FoldedSections { get; set; } = new(FolderKeyComparer.Instance);
    public List<AgentDefinition> Agents { get; set { lock (_starts) field = value; } } = [];
    /// <summary>
    /// Whether an agent that is off was switched off by the user. False in settings saved before October 19, 2026, whose offs
    /// may be detection's; those are made undecided once at launch (<see cref="BuiltInAgents.ForgetDetectedOffs"/>).
    /// </summary>
    public bool AgentOffsAreChoices { get; set; }
    /// <summary>
    /// The Folders panel's list: the folders you work in, first added first, each the root of a workspace of the same name whose
    /// tabs are the sessions in it or under it (docs/decisions/workspaces.md; <see cref="Workspaces.RootFor"/>). Cleaned as
    /// <see cref="State.PinnedFolders"/> are on load. Null in a file from before November 8, 2026, which <see cref="Workspaces.AdoptFolders"/>
    /// fills once from the saved workspaces' homes and the older lists below.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Folders { get; set; }
    /// <summary>
    /// The Workplaces list a file from before November 8, 2026 kept: the folders the user added to the panel of that name. Read
    /// once into <see cref="Folders"/> by <see cref="Workspaces.AdoptFolders"/> and then cleared, so it is never written again.
    /// </summary>
    [JsonConverter(typeof(WorkplaceFolders.ListConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Workplaces { get; set; }
    /// <summary>
    /// The same list as a file from before November 7, 2026 kept it, under the key <c>Workspaces</c>: folder paths, or the named
    /// groups of folders an older file still kept. Read by <see cref="Workspaces.AdoptFolders"/> after <see cref="Workplaces"/> and then cleared.
    /// </summary>
    [JsonPropertyName("Workspaces")]
    [JsonConverter(typeof(WorkplaceFolders.ListConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? LegacyWorkspaces { get; set; }
    /// <summary>
    /// Conversations pinned to the top of the list, keyed like <see cref="ConversationNames"/>. Replaces the unused
    /// <c>Favorites</c> set, which nothing could fill; an old file's empty <c>Favorites</c> is ignored.
    /// </summary>
    public HashSet<string> PinnedConversations { get; set; } = new(StringComparer.Ordinal);
    /// <summary>
    /// Tabs of two or more panes pinned whole (docs/decisions/tab-groups.md): each as layout.json would save it, under the tab's
    /// own id, listed under Pinned in Sessions and brought back as a tab from there; cleaned by <see cref="State.TabGroups.Clean"/> on load.
    /// </summary>
    public List<SavedTab> TabGroups { get; set; } = [];
    /// <summary>
    /// The folders a file from before November 8, 2026 kept pinned at the top of the Workplaces panel, first pin first. Read once
    /// into <see cref="Folders"/> (<see cref="Workspaces.AdoptFolders"/>), ahead of the Workplaces list, and the list is cleared.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? PinnedFolders { get; set; }
    /// <summary>
    /// Every folder <see cref="AutoPins"/> has added to <see cref="Folders"/> (a pin, before November 8, 2026), kept after the folder is
    /// removed so a later run from the history does not add it again; cleaned as the folders are on load. The key keeps its old name.
    /// </summary>
    public List<string> AutoPinnedFolders { get; set; } = [];
    /// <summary>
    /// Whether the first run of <see cref="AutoPins"/>, after the first history refresh, had happened. Not read since November 27,
    /// 2026, when Add folders took over offering those folders; kept so settings files that have it load and keep it.
    /// </summary>
    public bool AutoPinsDone { get; set; }
    /// <summary>
    /// The version of the welcome (the first-run film and card, docs/decisions/first-run.md) last shown on this PC; 0 before any.
    /// A launch whose number is below the app's shows it once more, so a release with a new chapter can show it again.
    /// </summary>
    public int WelcomeSeen { get; set; }
    /// <summary>
    /// The version of the two-step Get set up guide (<see cref="Shell.SetupGuide"/>) last finished, skipped or closed on this PC; 0 before any. A file
    /// that had shown the welcome before the guide existed is marked seen on load (<see cref="Shell.SetupGuide.Adopt"/>), so an
    /// upgrade never opens it on its own.
    /// </summary>
    public int SetupGuideSeen { get; set; }
    /// <summary>
    /// The guide was opened and gave way before it was finished, skipped or closed, as to the tab of an install begun in step 1, or ended with SicTerm: Continue Get set up is offered
    /// until one of these (<see cref="Shell.SetupGuide.End"/>).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool SetupGuideUnfinished { get; set; }
    /// <summary>
    /// The one notice on SicTeams an upgrade gets (<see cref="Shell.SetupGuide.Adopt"/>) has not been shown yet. Cleared when it is
    /// shown, when SicTeams is turned on, and when the setup guide opens.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool SicTeamsNoticeDue { get; set; }
    /// <summary>
    /// The version of SicTerm whose What's new was last shown on this PC, or that was installed new (<see cref="Shell.WhatsNew.DueAtLaunch"/>); null in a file from
    /// 0.9.82 or earlier.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? LastSeenVersion { get; set; }
    /// <summary>The conversation files that could not be read and were told of, as they were then (<see cref="Sessions.SkippedHistory"/>); null for none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<Sessions.HistoryFileStamp>? SkippedHistoryTold { get; set; }
    /// <summary>
    /// The setup notice's gaps (<see cref="Shell.SetupAdvisor"/>) closed at launch: a launch shows only the others, so a closed
    /// notice never comes back at launch, and one left open shows again at the next.
    /// </summary>
    public Shell.SetupGap SetupClosedAtLaunch { get; set; }
    /// <summary>The gaps the Get set up panel showed on the home screen when its X closed it there: it comes back only for a gap that was not among them.</summary>
    public Shell.SetupGap SetupClosedOnHome { get; set; }
    /// <summary>
    /// Settings → Agents → PowerShell's extra arguments, for PowerShell tabs only (<see cref="Shell.ShellStatus.Arguments"/>):
    /// agents start through a script of SicTerm's own, and an argument such as -NoProfile there would hide an agent kept in a
    /// profile function from detection.
    /// </summary>
    public string[] ShellArguments { get; set; } = [];
    /// <summary>The home screen's Folders card was closed with its X: it shows no more, and Add folders stays on the Folders panel.</summary>
    public bool FoldersCardClosed { get; set; }
    /// <summary>
    /// Whether the status bar shows the plan limits of Claude and Codex while one of their panes runs (docs/decisions/usage-limits.md),
    /// and Claude Code is started with SIC as its status line command to report them. On by default.
    /// </summary>
    public bool ShowUsageLimits { get; set; } = true;
    /// <summary>
    /// Settings → Agents → Let agents direct other panes: Claude Code and Codex panes started while it is on get SicTerm's tools,
    /// and a pane whose header's Direct switch is also on may start and direct sub-agents (<see cref="Teams.TeamPolicy"/>). On in a new
    /// install since 0.9.82; Direct is off in every pane until it is switched on there. A saved off stays off, so it is written whatever it is.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public bool AllowAgentTeams { get; set { lock (_starts) field = value; } } = true;
    /// <summary>
    /// The choice before there were three (<see cref="TeamSpawnPrompt"/>), written beside it for an earlier SicTerm: ask for each later sub-agent as well as
    /// the first. Never is written as on, so that one asks every time. Earlier SicTeams settings keep once per conversation.
    /// </summary>
    public bool TeamAskEverySpawn { get => TeamSpawnPrompt != Teams.SpawnPrompts.Once; set => TeamSpawnPrompt = value ? Teams.SpawnPrompts.Every : Teams.SpawnPrompts.Once; }
    /// <summary>
    /// Settings → SicTeams → Ask before each sub-agent starts: a <see cref="Teams.SpawnPrompts"/> word, every time by default. A file without it, or with a word
    /// that is none of them, has what <see cref="TeamAskEverySpawn"/> says.
    /// </summary>
    public string TeamSpawnPrompt { get; set { if (Teams.SpawnPrompts.Choices.Contains(value)) lock (_starts) field = value; } } = Teams.SpawnPrompts.Every;
    /// <summary>
    /// The named profiles agents may ask for by id (<see cref="Teams.TeamProfile"/>): the user's, kept as edited in this file, and
    /// the defaults (<see cref="Teams.TeamProfiles.Merge"/>). Null, which reads as the defaults, while they are all there is
    /// (<see cref="Teams.TeamProfiles.ToSave"/>). The list is replaced, never changed in place, so a start on another thread reads one or the other.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<Teams.TeamProfile>? TeamProfiles { get; set { lock (_starts) field = value; } }
    /// <summary>
    /// Settings → SicTeams → Mode: the default permission ceiling, read-only, ask, auto-edit or auto (<see cref="Teams.TeamTiers.DefaultCeiling"/>), which a
    /// conversation's first question opens on, and which built-ins start under unasked with Never (<see cref="TeamSpawnPrompt"/>); Ask by default. It is apart from the
    /// profiles' switches. Null only in a file from 0.9.81 or earlier, which is taken up once on load (<see cref="Teams.TeamProfiles.Adopt"/>). YOLO is one only while
    /// <see cref="AllowYoloMode"/> is on; read it through <see cref="Teams.TeamTiers.DefaultCeiling"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TeamDefaultCeiling { get; set { lock (_starts) field = value; } }
    /// <summary>
    /// Settings → SicTeams → Allow YOLO (unrestricted) mode, off by default: while it is on, the YOLO level and profiles are there (<see cref="Teams.TeamProfiles.Yolo"/>) and New session
    /// offers YOLO (<see cref="Agents.YoloLaunch"/>). Off, no agent is started so, whatever was approved, saved or is on its way: every such launch looks here in the moment its
    /// process is made. Turning it off takes a default ceiling of YOLO to Ask in the same moment.
    /// </summary>
    public bool AllowYoloMode
    {
        get { lock (_starts) return field; }
        set
        {
            lock (_starts)
            {
                field = value;
                if (!value && TeamDefaultCeiling == Teams.TeamTiers.Yolo) TeamDefaultCeiling = Teams.TeamTiers.Ask;
            }
        }
    }
    /// <summary>Team Comms is shown beside a tab whose agents direct others; the status bar's Team Comms button hides it and shows it again.</summary>
    public bool TeamCommsOpen { get; set; } = true;
    /// <summary>Where Team Comms is docked: "right" of the panes (the default) or "bottom" under them.</summary>
    public string TeamCommsDock { get; set; } = "right";
    /// <summary>Team Comms' width docked right and height docked at the bottom, in pixels, as its edge was last dragged.</summary>
    public int TeamCommsWidth { get; set; } = 340;
    public int TeamCommsHeight { get; set; } = 240;
    /// <summary>Whether Team Comms shows how each message travelled: the profile, the turn, a Stop hook or the transcript, the model.</summary>
    public bool TeamCommsDetails { get; set; }
    /// <summary>A Windows notification when a sub-agent waits on a prompt only the user answers while SicTerm is not in front. On by default.</summary>
    public bool TeamNotifications { get; set; } = true;
    /// <summary>
    /// Settings → SicTeams → Before spawning: a <see cref="Teams.TeamNarration"/> word, what a lead says or asks before it starts,
    /// follows up with or closes a sub-agent. Narrate, ask on questions by default; normalized on load.
    /// </summary>
    public string TeamLeadNarration { get; set; } = Teams.TeamNarration.AskOnQuestions;
    /// <summary>Settings → SicTeams → Your name: what leads and sub-agents call the user; none by default, and a null is not written.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TeamUserName { get; set; }
    /// <summary>Settings → Agents → WSL2: the distributions SicTerm has its helper in (<see cref="Hosts.SavedWslHost"/>); null, and not written, while there is none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<Hosts.SavedWslHost>? WslHosts { get; set; }
    /// <summary>Settings → SicTeams → Communication style: a <see cref="Teams.TeamStyle"/> word, human teammates by default; normalized on load.</summary>
    public string TeamStyle { get; set; } = Teams.TeamStyle.Human;
    /// <summary>Settings → SicTeams → Opening acknowledgment: a sub-agent's brief asks it to open with a line acknowledging its task. On by default.</summary>
    public bool TeamSubAgentGreeting { get; set; } = true;
    /// <summary>Settings → SicTeams → Custom orchestrator instructions: added to every lead's rules; none by default, and a null is not written.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TeamLeadCustomRules { get; set; }
    /// <summary>Settings → SicTeams → Custom teammate instructions: added to every sub-agent's brief; none by default, and a null is not written.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TeamChildCustomRules { get; set; }
    /// <summary>Settings → SicTeams → Sub-agents running at once, per lead (<see cref="Teams.TeamLimits"/>): 6 by default, clamped 1 to 32 on load.</summary>
    public int TeamRunningLimit { get; set; } = Teams.TeamLimits.DefaultRunning;
    /// <summary>Settings → SicTeams → Sub-agent requests per hour, per lead (<see cref="Teams.TeamLimits"/>): 60 by default, clamped 1 to 10,000 on load.</summary>
    public int TeamHourlyLimit { get; set; } = Teams.TeamLimits.DefaultHourly;
    /// <summary>Settings → SicTeams → Messages to sub-agents per hour, per lead (<see cref="Teams.TeamLimits"/>): 200 by default, clamped 1 to 10,000 on load.</summary>
    public int TeamSendLimit { get; set; } = Teams.TeamLimits.DefaultSends;
    /// <summary>Settings → SicTeams → Wakes per hour, per lead, while <see cref="TeamAutoWake"/> is on (<see cref="Teams.TeamLimits"/>): 120 by default, a file without it included, clamped 1 to 10,000 on load.</summary>
    public int TeamWakeLimit { get; set; } = Teams.TeamLimits.DefaultWakes;
    /// <summary>
    /// Settings → SicTeams → Wake leads when teammates finish (<see cref="Teams.TeamWake"/>): a lead at rest is
    /// woken to collect the results of its sub-agents as they are ready, for every lead agent at once. On by default, and turned on once
    /// in a file from before that (<see cref="OnDefaultsTaken"/>).
    /// </summary>
    public bool TeamAutoWake { get; set; } = Teams.TeamWake.DefaultEnabled;
    /// <summary>
    /// Settings → SicTeams → Budget: per plan (claude, chatgpt, gemini, grok), the share of its usage at which spawn and send to a
    /// sub-agent on it are refused (<see cref="Teams.TeamBudget"/>). None set, every plan off, by default; cleaned on load.
    /// </summary>
    public Dictionary<string, int> TeamBudgets { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Settings → SicTeams → Folder for agents' copies: where new worktrees are made (<see cref="Teams.CopiesFolder"/>); null, and not written, for the default folder.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WorktreeFolder { get; set; }
    /// <summary>Every folder ever chosen there, where worktrees made before may still be. The list is replaced, never changed in place; null, and not written, while there is none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? WorktreeFoldersUsed { get; set; }
    /// <summary>
    /// The view a new agent session, or a conversation opened, starts in (<see cref="SavedPane.ViewMode"/>): a terminal by default, and for any word this SicTerm
    /// does not know. Settings → Terminal &amp; Shell → Default pane view; written only when it is another.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault), JsonConverter(typeof(ViewModeConverter))]
    public ViewMode DefaultPaneView { get; set => field = value == ViewMode.App ? ViewMode.App : ViewMode.Terminal; }
    /// <summary>The agent last asked for a second opinion, per host (<see cref="HostTarget"/> as written): it is offered first there (<see cref="Consult.ConsultProfiles.Offered"/>).</summary>
    public Dictionary<string, string> ConsultLast { get; set => field = value ?? new(StringComparer.Ordinal); } = new(StringComparer.Ordinal);
    /// <summary>The effort last picked for a second opinion (<see cref="Teams.SpawnEffort.Levels"/>); null, and not written, for the agent's default, which any other word becomes.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(Consult.SavedConsult.WordConverter))]
    public string? ConsultEffort { get; set => field = value is not null && Teams.SpawnEffort.Levels.Contains(value) ? value : null; }
    /// <summary>
    /// An emoji per folder, keyed as <see cref="State.PinnedFolders"/> keys a folder and shown, for a folder in <see cref="Folders"/>,
    /// on its rows and on its workspace's indicator at the head of the tab strip; cleaned by <see cref="FolderMarks.Clean"/> on load,
    /// which also restores the case-insensitive keys. Given to pinned folders until November 8, 2026; the key stays with the folder.
    /// </summary>
    public Dictionary<string, string> FolderEmoji { get; set; } = new(FolderKeyComparer.Instance);
    /// <summary>
    /// The sound of an agent that is ready (Settings → Alerts): a <see cref="Alerts.SoundCatalog"/> id, a built-in recipe's word or a file name from
    /// the sounds folder; the chime by default, normalized on load. A listed folder's own sound (<see cref="FolderSound"/>) wins for panes in it or under it.
    /// </summary>
    public string Sound { get; set; } = "chime";
    /// <summary>The sound of an agent that needs the user, chosen from the same ones: the Two-note by default, a file without it included, normalized on load. No folder has its own.</summary>
    public string AttentionSound { get; set; } = Alerts.SoundCatalog.DefaultAttentionId;
    /// <summary>A sound per folder for an agent that is ready there, keyed as <see cref="FolderEmoji"/> is and read for the listed folders; cleaned by <see cref="FolderSounds.Clean"/> on load.</summary>
    public Dictionary<string, string> FolderSound { get; set; } = new(FolderKeyComparer.Instance);
    /// <summary>
    /// A color per folder, keyed as <see cref="FolderEmoji"/> is and read for the listed folders: the line under its workspace's indicator
    /// and the swatch on its Sessions group (on every tab in it until November 8, 2026); cleaned by <see cref="FolderColors.Clean"/> on load.
    /// </summary>
    public Dictionary<string, string> FolderColor { get; set; } = new(FolderKeyComparer.Instance);
    // Local display names keyed by exact agent and session ID; agent histories stay authoritative.
    public Dictionary<string, string> ConversationNames { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Tab colors keyed the same way as <see cref="ConversationNames"/>, so reopening a conversation brings its color back.</summary>
    public Dictionary<string, string> ConversationColors { get; set; } = new(StringComparer.Ordinal);
    /// <summary>
    /// The folder SIC started or linked each conversation in, keyed the same way as <see cref="ConversationNames"/>. The agent's
    /// own history comes first; this answers when it records none.
    /// </summary>
    public Dictionary<string, string> ConversationFolders { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Recently chosen custom tab colors as RRGGBB, newest first, offered as extra swatches.</summary>
    public List<string> RecentTabColors { get; set; } = [];
}
