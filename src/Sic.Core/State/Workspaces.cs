using Sic.Core.Hosts;
using Sic.Core.Teams;

namespace Sic.Core.State;

/// <summary>
/// Workspaces: groups of tabs, each with a tab strip of its own, one for each folder in the Folders panel and, while a session
/// runs outside every one of them, Scratch (docs/decisions/workspaces.md). Since November 8, 2026 nobody makes, names or moves
/// a workspace: a tab belongs to the workspace of the deepest folder in the list that holds its first pane's working folder
/// (<see cref="RootFor"/>), the workspace is named after that folder, and a layout read back is regrouped by the same rule
/// (<see cref="Regroup"/>), so the file keeps the tabs and the list keeps the folders.
/// </summary>
public static class Workspaces
{
    /// <summary>A bound for the folder list and the saved file, as <see cref="PaneLayout.MaxPanes"/> is for a tab; nothing legitimate reaches it.</summary>
    public const int MaxWorkspaces = 32;
    /// <summary>Tabs a workspace may hold, the bound the flat layout had.</summary>
    public const int MaxTabs = 64;
    /// <summary>The id and the name of the workspace for sessions outside every folder in the list; it exists while there is one, or while the list is empty.</summary>
    public const string ScratchId = "scratch";
    public const string ScratchName = "Scratch";

    public static string NewId() => Guid.NewGuid().ToString("N");

    /// <summary>The id a folder's workspace has: the folder as the list keeps it (<see cref="PinnedFolders.Normalize"/>).</summary>
    public static string IdFor(string folder) => PinnedFolders.Normalize(folder);

    /// <summary>
    /// The saved workspaces as the file gives them, each cleaned, or, for a file from before there were workspaces, one workspace
    /// holding the file's tabs with its selected tab. Always one at least, and never more than <see cref="MaxWorkspaces"/>
    /// listed folders plus <see cref="ScratchName"/>: the rest are refused as the other corruptions are, rather than dropped.
    /// With them, the id of the current one: the saved choice when it names a workspace in the list, else the first. What comes
    /// back is regrouped by <see cref="Regroup"/> before it is shown.
    /// </summary>
    public static (List<SavedWorkspace> Workspaces, string SelectedId) Read(WorkspaceLayout layout)
    {
        List<SavedWorkspace> workspaces;
        if (layout.Workspaces is null) workspaces = [new SavedWorkspace(NewId(), layout.Tabs ?? [], SelectedTabId: layout.SelectedTabId)];
        else
        {
            var limit = layout.Workspaces.Count <= MaxWorkspaces + 1 && layout.Workspaces.Any(saved => saved?.Id == ScratchId)
                ? MaxWorkspaces + 1
                : MaxWorkspaces;
            if (layout.Workspaces.Count > limit) throw new InvalidDataException($"A layout holds up to {MaxWorkspaces} workspaces plus {ScratchName}. It has not been changed.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            workspaces = [];
            foreach (var saved in layout.Workspaces)
            {
                if (saved is null || string.IsNullOrWhiteSpace(saved.Id) || !seen.Add(saved.Id)) throw new InvalidDataException("A saved workspace must have an id of its own. The layout has not been changed.");
                if (saved.Tabs is null || saved.Tabs.Count > MaxTabs) throw new InvalidDataException($"A saved workspace holds up to {MaxTabs} tabs. The layout has not been changed.");
                workspaces.Add(saved with { Home = NormalizeHome(saved.Home) });
            }
            if (workspaces.Count == 0) workspaces.Add(new SavedWorkspace(NewId(), []));
        }
        var selected = workspaces.FirstOrDefault(workspace => workspace.Id == layout.SelectedWorkspaceId) ?? workspaces[0];
        return (workspaces, selected.Id);
    }

    /// <summary>
    /// The folder in the list a working folder belongs to: the deepest one that is the folder or holds it (<see cref="FolderMarks.IsUnder"/>),
    /// so a folder listed inside another takes what is under it. Null for no folder, or one outside every folder in the list.
    /// </summary>
    public static string? RootFor(IEnumerable<string> folders, string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        string? best = null;
        foreach (var candidate in PinnedFolders.Clean(folders))
            if (FolderMarks.IsUnder(candidate, folder) && (best is null || candidate.Length > best.Length)) best = candidate;
        return best;
    }

    /// <summary>
    /// The folder in the list whose workspace a session in <paramref name="folder"/> is shown in: <see cref="RootFor"/>, but a separate copy
    /// made for a sub-agent counts as the repository it was made of (<see cref="SeparateCopies.ShownFolder"/>). What a session may
    /// do goes by <see cref="RootFor"/>, never by this.
    /// </summary>
    public static string? ShownRootFor(IReadOnlyCollection<string> folders, string? folder) => RootFor(folders, SeparateCopies.ShownFolder(folder, folders));

    /// <summary>
    /// The folder a new session on <paramref name="host"/> starts in by default while <paramref name="focused"/> is the focused pane, as that host writes it: the pane's own, but for
    /// one in a separate copy made for a sub-agent the same folder of the repository it was made of, while the copy is still what stands there (<see cref="SeparateCopies.ProjectFolder"/>).
    /// Null when the pane gives none there. It looks at the copy: see <see cref="NewSessionFolderAsync(SavedPane?, IReadOnlyCollection{string}, string, WorktreeFolders, TimeSpan)"/> for the window.
    /// </summary>
    /// <param name="host">Null for this PC's Windows.</param>
    /// <param name="folders">The listed folders: a copy the user listed is a project of its own.</param>
    /// <param name="copies">The folders this PC's copies may be in besides the default one.</param>
    public static string? NewSessionFolder(SavedPane? focused, HostTarget? host, IReadOnlyCollection<string> folders, string dataDirectory, WorktreeFolders copies)
    {
        if (focused is null || focused.Host != host || !GivesFolder(focused)) return null;
        var own = focused.FolderKey;
        var project = SeparateCopies.ProjectFolder(own, folders, dataDirectory, copies);
        // Any other folder exactly as the pane has it, which its key may not be.
        return project != own && HostPath.TrySplit(project, out _, out var repository) && repository.Length > 0 ? repository : focused.WorkingDirectory;
    }

    private static bool GivesFolder(SavedPane pane) => pane.WorkingDirectory.Length > 0 && (pane.Host is not null || WindowsFolders.CanOpen(pane.WorkingDirectory));

    /// <summary>
    /// <see cref="NewSessionFolder"/> on the pane's own host, found out without holding the caller's thread: at once for a pane in no copy, and the pane's own folder when the look at a
    /// copy has not ended within <paramref name="limit"/>, as on a drive that sleeps.
    /// </summary>
    public static Task<string?> NewSessionFolderAsync(SavedPane? focused, IReadOnlyCollection<string> folders, string dataDirectory, WorktreeFolders copies, TimeSpan limit) =>
        NewSessionFolderAsync(focused, folders, () => NewSessionFolder(focused, focused?.Host, folders, dataDirectory, copies), limit);

    /// <param name="look">Looks at the copy, however long that takes.</param>
    internal static async Task<string?> NewSessionFolderAsync(SavedPane? focused, IReadOnlyCollection<string> folders, Func<string?> look, TimeSpan limit)
    {
        if (focused is null || !GivesFolder(focused)) return null;
        if (SeparateCopies.ShownFolder(focused.FolderKey, folders) == focused.FolderKey) return focused.WorkingDirectory;
        // On a thread of its own: one of the pool's, kept for long, would be missed by everything else that runs there.
        try { return await Task.Factory.StartNew(look, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).WaitAsync(limit).ConfigureAwait(false); }
        catch (TimeoutException) { return focused.WorkingDirectory; }
    }

    /// <summary>
    /// Fills the folder list of a settings file from before November 8, 2026, once: the saved workspaces' home folders in their
    /// order, then the pinned folders and the Workplaces list (or the older Workspaces list) that an even older file kept, each
    /// folder once, so nothing set up before the rule is lost. The old lists are cleared, so the next save drops them. Stops at
    /// <see cref="MaxWorkspaces"/> folders. Returns whether anything changed.
    /// </summary>
    public static bool AdoptFolders(IReadOnlyList<SavedWorkspace> saved, AppPreferences preferences)
    {
        var legacy = (preferences.PinnedFolders ?? []).Concat(preferences.Workplaces ?? preferences.LegacyWorkspaces ?? []).ToList();
        var had = preferences.PinnedFolders is not null || preferences.Workplaces is not null || preferences.LegacyWorkspaces is not null;
        preferences.PinnedFolders = null; preferences.Workplaces = null; preferences.LegacyWorkspaces = null;
        if (preferences.Folders is not null && !had) return false;
        var homes = preferences.Folders is null ? saved.Select(workspace => workspace.Home).Where(home => home is not null).Cast<string>() : [];
        preferences.Folders = PinnedFolders.Clean((preferences.Folders ?? []).Concat(homes).Concat(legacy)).Take(MaxWorkspaces).ToList();
        return true;
    }

    /// <summary>
    /// The saved tabs grouped by the rule: one workspace per folder in the list, in the list's order, holding the tabs whose
    /// first pane works in the folder or under it and in no deeper listed folder (<see cref="ShownRootFor"/>), in their saved order; and Scratch, last,
    /// holding the tabs outside every folder (a tab without a folder among them), present while it holds one or the list is
    /// empty. Each workspace shows the first of its tabs that was showing in its saved workspace, else its first. The current
    /// workspace is where the saved current one's showing tab landed, else the workspace of its home, else the first.
    /// No workspace is given more than <see cref="MaxTabs"/>, which would not be read back: the tabs working in the folder itself come
    /// before those of separate copies, and one there is no room for goes where its own folder puts it, else to Scratch, else to the first with room.
    /// </summary>
    public static (List<SavedWorkspace> Workspaces, string SelectedId) Regroup(IReadOnlyList<SavedWorkspace> saved, string selectedId, IEnumerable<string> folders)
    {
        var roots = PinnedFolders.Clean(folders).Take(MaxWorkspaces).ToList();
        // First what the sub-agents' records say of their separate copies, which decides where those tabs go.
        foreach (var pane in saved.SelectMany(workspace => workspace.Tabs).SelectMany(tab => tab.Panes ?? [])) SeparateCopies.Remember(pane?.Team?.Worktree, pane?.Host);
        var tabs = new Dictionary<string, List<SavedTab>>(FolderKeyComparer.Instance);
        var showing = new Dictionary<string, string>(FolderKeyComparer.Instance);
        foreach (var root in roots) tabs[IdFor(root)] = [];
        tabs[ScratchId] = [];
        string? selectedLanded = null;
        var places = Places(saved.SelectMany(workspace => workspace.Tabs).ToList(), roots);
        var next = 0;
        foreach (var workspace in saved)
            foreach (var tab in workspace.Tabs)
            {
                var id = places[next++];
                tabs[id].Add(tab);
                if (tab.Id == workspace.SelectedTabId)
                {
                    showing.TryAdd(id, tab.Id);
                    if (workspace.Id == selectedId) selectedLanded = id;
                }
            }
        var result = roots.Select(root => new SavedWorkspace(IdFor(root), tabs[IdFor(root)], Home: root, SelectedTabId: showing.GetValueOrDefault(IdFor(root)) ?? tabs[IdFor(root)].FirstOrDefault()?.Id)).ToList();
        if (tabs[ScratchId].Count > 0 || roots.Count == 0) result.Add(new SavedWorkspace(ScratchId, tabs[ScratchId], SelectedTabId: showing.GetValueOrDefault(ScratchId) ?? tabs[ScratchId].FirstOrDefault()?.Id));
        var current = saved.FirstOrDefault(workspace => workspace.Id == selectedId);
        var selected = selectedLanded ?? (current?.Home is { } home && RootFor(roots, home) is { } under ? IdFor(under) : null);
        return (result, selected is not null && result.Any(workspace => workspace.Id == selected) ? selected : result[0].Id);
    }

    /// <summary>The id of the workspace each tab goes to, in the tabs' order (<see cref="Regroup"/>). Only tabs that no arrangement has room for take Scratch past its limit: none is dropped.</summary>
    private static string[] Places(IReadOnlyList<SavedTab> tabs, IReadOnlyList<string> roots)
    {
        var places = new string[tabs.Count];
        var held = new Dictionary<string, int>(FolderKeyComparer.Instance);
        bool HasRoom(string id) => held.GetValueOrDefault(id) < MaxTabs;
        var wanted = tabs.Select(FolderOf).Select(folder => (Folder: folder, Copy: !PinnedFolders.Same(ShownRootFor(roots, folder), RootFor(roots, folder)))).ToList();
        foreach (var copies in (bool[])[false, true])
            for (var index = 0; index < tabs.Count; index++)
            {
                if (wanted[index].Copy != copies) continue;
                var id = PlaceFor(wanted[index].Folder, roots, HasRoom) ?? ScratchId;
                places[index] = id;
                held[id] = held.GetValueOrDefault(id) + 1;
            }
        return places;
    }

    /// <summary>
    /// The id of the workspace a tab working in <paramref name="folder"/> goes to: its folder's (<see cref="ShownRootFor"/>); while that is full, the one
    /// its own folder is under (<see cref="RootFor"/>), which is another for a separate copy, then Scratch, then the first in the list with room. Null when none has any.
    /// </summary>
    /// <param name="hasRoom">Whether a workspace, by its id, has room for the tab: fewer than <see cref="MaxTabs"/> tabs, the tab itself not counted where it is in one already.</param>
    /// <param name="scratch">The user chose Scratch for it: it goes there or nowhere.</param>
    public static string? PlaceFor(string? folder, IReadOnlyCollection<string> folders, Func<string, bool> hasRoom, bool scratch = false)
    {
        IEnumerable<string> places = scratch ? [ScratchId] : [Id(ShownRootFor(folders, folder)), Id(RootFor(folders, folder)), ScratchId, .. folders.Select(IdFor)];
        return places.FirstOrDefault(hasRoom);

        static string Id(string? root) => root is null ? ScratchId : IdFor(root);
    }

    /// <summary><see cref="PlaceFor"/> for a tab about to be made, asked before it is: a tab there is no room for would be one too many wherever it was put, and the saved layout would not be read back.</summary>
    /// <exception cref="InvalidOperationException">No workspace it may go to has room; the message says so to the user.</exception>
    public static string RequirePlace(string? folder, IReadOnlyCollection<string> folders, Func<string, bool> hasRoom, bool scratch = false) =>
        PlaceFor(folder, folders, hasRoom, scratch) ?? throw new InvalidOperationException((scratch ? ScratchName : "Every workspace") + $" has {MaxTabs} tabs, the limit. No tab was opened.");

    /// <summary>
    /// The tabs that move to a folder's new workspace, in their order: every one of the folder's own, be they too many, and as many of the
    /// separate copies' as there is then room for, the first first.
    /// </summary>
    /// <param name="own">Whether a tab works in the folder itself, not in a copy shown there.</param>
    public static List<T> Fitting<T>(IReadOnlyCollection<T> tabs, Func<T, bool> own)
    {
        var room = MaxTabs - tabs.Count(own);
        return tabs.Where(tab => own(tab) || room-- > 0).ToList();
    }

    /// <summary>A folder as the list keeps it (<see cref="PinnedFolders.Normalize"/>), and null for blank.</summary>
    public static string? NormalizeHome(string? home) => PinnedFolders.Normalize(home) is { Length: > 0 } folder ? folder : null;

    /// <summary>What the workspace is called: its folder's own name, or Scratch for the workspace without one.</summary>
    public static string Name(SavedWorkspace workspace) => workspace.Home is { Length: > 0 } home ? Leaf(home) : ScratchName;

    /// <summary>The folder a tab counts as working in: its first pane's, the rule consolidation and grouping use; null for none.</summary>
    public static string? FolderOf(SavedTab? tab) => tab is { Panes.Count: > 0 } && tab.Panes[0].FolderKey is { Length: > 0 } folder ? folder : null;

    /// <summary>How many tabs a workspace has, in words, for its row's tooltip and accessibility name: "3 tabs", "1 tab", "No tabs".</summary>
    public static string TabCount(SavedWorkspace workspace) => workspace.Tabs.Count switch { 0 => "No tabs", 1 => "1 tab", var count => count + " tabs" };

    /// <summary>
    /// What tells a workspace apart from the others of its name, for the line under it: the folder that holds its folder, or its
    /// whole path when that is the same too. Null while no other workspace has its name, which is nearly always, so a row is one line.
    /// Scratch counts among the names: a listed folder called Scratch says where it is, and Scratch, which is nowhere, says nothing.
    /// </summary>
    /// <param name="homes">Every workspace's folder, null for Scratch.</param>
    public static string? Where(string? home, IReadOnlyCollection<string?> homes)
    {
        if (home is not { Length: > 0 }) return null;
        var namesakes = homes.OfType<string>().Where(other => !PinnedFolders.Same(other, home) && Leaf(other).Equals(Leaf(home), StringComparison.OrdinalIgnoreCase)).ToList();
        var scratchToo = homes.Any(other => other is not { Length: > 0 }) && Leaf(home).Equals(ScratchName, StringComparison.OrdinalIgnoreCase);
        if (namesakes.Count == 0 && !scratchToo) return null;
        return Holder(home) is { } holder && !namesakes.Any(other => holder.Equals(Holder(other), StringComparison.OrdinalIgnoreCase)) ? holder : home;
    }

    /// <summary>The name of the folder a folder is in; null for a drive's root and a folder on another host, whose path says where it is.</summary>
    private static string? Holder(string directory)
    {
        if (HostPath.TryParseHostKey(directory, out _)) return null;
        return Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(directory.Replace('/', '\\'))) is { Length: > 0 } parent ? Leaf(parent) : null;
    }

    /// <summary>The folder's own name; a drive root is its drive.</summary>
    public static string Leaf(string directory)
    {
        if (HostPath.TryParseHostKey(directory, out var elsewhere)) return elsewhere.Leaf;
        var trimmed = Path.TrimEndingDirectorySeparator(directory.Replace('/', '\\'));
        var name = Path.GetFileName(trimmed);
        return name.Length > 0 ? name : trimmed;
    }

    /// <summary>The index a workspace's shortcut names, 1 to 9, for its place in the list; the last workspace for 9 when there are more.</summary>
    public static int IndexForDigit(int digit, int count) => count == 0 ? -1 : digit >= 9 ? count - 1 : Math.Min(digit - 1, count - 1);
}
