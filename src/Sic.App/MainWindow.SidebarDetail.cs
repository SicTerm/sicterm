using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sic.Core.Agents;
using Sic.Core.Appearance;
using Sic.Core.Hosts;
using Sic.Core.State;
using Sic.Core.Teams;

namespace Sic.App;

/// <summary>
/// What the Agent Workspaces panel's rows say beside a session's name (Settings → Layout → Sidebar details): the rules are
/// <see cref="SidebarDetail"/>'s, the facts are read here, and each is said once, on the highest line it is true of: the host on the
/// workspace's row, a folder on a group's.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>What a workspace's rows say: the host for its own row, the folder for each group's header, and each session's items in order.</summary>
    private (string? Host, Dictionary<TabHost, string> Groups, Dictionary<SessionPane, IReadOnlyList<string>> Rows) RowDetails(WorkspaceRowView view)
    {
        var home = view.Workspace.Home;
        var homeName = home is null ? null : Paths.Leaf(System.IO.Path.TrimEndingDirectorySeparator(home));
        var smart = SidebarDetail.Normalize(_preferences.SidebarDetail) == SidebarDetail.Smart;
        var groups = new Dictionary<TabHost, string>();
        var folders = new Dictionary<SessionPane, string?>();
        var tops = view.TabRows.Where(row => row.Host.Panes.Count > 0).ToList();
        // A folder most of a group's sessions work in goes on its header; any other session's row names its own (SidebarDetail.Named).
        var panes = tops.Select(row => row.Group ? view.PaneRows.Where(pane => ReferenceEquals(pane.Group, row.Host)).Select(pane => pane.Pane).ToList() : [row.Host.Panes[0]]).ToList();
        var named = SidebarDetail.Named(tops.Zip(panes, (row, own) => (row.Group, (IReadOnlyList<string?>)own.Select(pane => SubfolderOf(pane, home)).ToList())).ToList(), homeName, smart);
        for (var top = 0; top < tops.Count; top++)
        {
            if (named[top].Line is { } folder) groups[tops[top].Host] = folder;
            for (var index = 0; index < panes[top].Count; index++) folders[panes[top][index]] = named[top].Rows[index];
        }
        var host = SidebarDetail.SharedHost(folders.Keys.Select(pane => HostLabels.Badge(pane.Descriptor.Host)).ToList());
        return (host, groups, folders.ToDictionary(entry => entry.Key, entry => RowItems(entry.Key, entry.Value, host)));
    }

    /// <summary>The folder a session's row names, when it is not its workspace's own and Show subfolder names is on: a separate copy by its repository, any other by its own name.</summary>
    private string? SubfolderOf(SessionPane pane, string? home) =>
        SidebarRows.Subfolder(home, pane.Descriptor.FolderKey, _preferences.ShowSubfolderNames) is { } leaf ? SeparateCopies.Label(pane.Descriptor.FolderKey) ?? leaf : null;

    /// <summary>A row's items, given the folder it is to name and the host its workspace's row already does.</summary>
    private IReadOnlyList<string> RowItems(SessionPane pane, string? folder, string? sharedHost)
    {
        var team = pane.TeamShown;
        // Whether it is urgent is the session's one state's to say; its team only names the prompt, and says who has it while nothing is.
        var wanted = StatusMarks.Wanted(MarkOf([pane]));
        var held = wanted ? team.Waiting is { Length: > 0 } ? team.Waiting : null : team.Control == "Hand back" ? "You have it" : null;
        var state = held ?? SidebarRows.State(PaneStateText(pane));
        var two = InterfaceDensity.TwoLines(_preferences.InterfaceDensity);
        if (!two) state = SidebarDetail.Brief(state);
        var facts = new SidebarDetail.Facts(state, wanted || held is not null,
            sharedHost is null ? HostLabels.Badge(pane.Descriptor.Host) : null, folder, ModelOf(pane), Theme.PaneAgentName(pane.Descriptor, _preferences.Agents),
            // On one line it would take the name's room; the hover card says it there, and with it why.
            two && pane.NotJoinedTip is not null ? TeamRejoin.NotJoined : null);
        return SidebarDetail.Items(_preferences.SidebarDetail, facts, _preferences.ShowAgentNames);
    }

    /// <summary>Verification: what a session's row would say on its own, with nothing said above it.</summary>
    private IReadOnlyList<string> RowItems(SessionPane pane, Workspace workspace) => RowItems(pane, SubfolderOf(pane, workspace.Home), null);

    /// <summary>
    /// A session's items on its row: on a second line, joined by " · "; or, on the one line of the compact density, the first of them
    /// at the right. A sub-agent in a tab of its own is marked ↗ there either way.
    /// </summary>
    private void ShowRowDetails(SessionRowParts parts, IReadOnlyList<string> items, bool elsewhere)
    {
        var two = InterfaceDensity.TwoLines(_preferences.InterfaceDensity);
        var right = two || items.Count == 0 ? "" : items[0];
        ShowDetail(parts, (elsewhere ? "↗" + (right.Length > 0 ? " " : "") : "") + right, two ? string.Join(" · ", items) : "");
    }

    /// <summary>Sets a row's detail at the right and its second line, each collapsed while it is empty, so no row keeps a blank line.</summary>
    private static void ShowDetail(SessionRowParts parts, string right, string line)
    {
        foreach (var (text, words) in new[] { (parts.Detail, right), (parts.Meta, line) })
        {
            if (text.Text != words) text.Text = words;
            var visibility = words.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (text.Visibility != visibility) text.Visibility = visibility;
        }
    }

    /// <summary>For the name a screen reader speaks: the host a session runs on, nothing for this PC, and that a sub-agent is not joined to its lead.</summary>
    private static string SpokenAbout(SessionPane pane) => (HostLabels.Badge(pane.Descriptor.Host) is { } host ? ", " + HostLabels.Spoken(host) : "") + (pane.NotJoinedTip is null ? "" : ", " + TeamRejoin.NotJoined);
}
