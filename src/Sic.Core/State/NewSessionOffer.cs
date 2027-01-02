using Sic.Core.Hosts;
using Sic.Core.Teams;

namespace Sic.Core.State;

/// <summary>
/// What decides the folder a new session is offered, all of it as it was when the session was asked for: the look at a separate copy the focused pane is in may take a while
/// (<see cref="CopyLooks"/>), and a click on another pane or a switch of workspace meanwhile changes nothing of what was asked.
/// </summary>
/// <param name="Named">The folder the session was asked for in, which goes first; null for none.</param>
/// <param name="Chosen">The folder chosen in a folder tree, which goes next; null for none.</param>
/// <param name="Focused">The focused pane.</param>
/// <param name="Home">The current workspace's folder.</param>
/// <param name="Listed">The listed folders.</param>
/// <param name="Hosts">The hosts to choose from (<see cref="HostPicker.Choices"/>).</param>
public sealed record NewSessionOffer(string? Named, string? Chosen, SavedPane? Focused, string? Home, IReadOnlyList<string> Listed, IReadOnlyList<HostTarget> Hosts)
{
    /// <summary>The folder the session was asked for in, or the one chosen; null for nothing in particular.</summary>
    public string? Opened => Named ?? Chosen;

    /// <summary>Whether the focused pane's folder is the one offered on a host, so that what it gives has to be known: it runs there, and no folder named or chosen goes first.</summary>
    /// <param name="there">Null for this PC's Windows.</param>
    public bool GoesByPane(SavedWslHost? there) => Focused is not null && Focused.Host == there?.Host && First(there) is null;

    /// <summary>Whether any host that can be chosen goes by the focused pane; this PC's Windows always can be.</summary>
    public bool MayGoByPane(IEnumerable<SavedWslHost?> choices) => choices.Append(null).Any(GoesByPane);

    /// <summary>
    /// The folder offered on a host, as that writes it: the one named, else the one chosen, else the focused pane's when it runs there. Else on this PC the current workspace's, the first
    /// listed one or the user's profile, and in a distribution the one named or chosen where it has the Windows drives, or its home. One that is no Windows path is passed over on this PC.
    /// </summary>
    /// <param name="there">Null for this PC's Windows.</param>
    /// <param name="given">What the focused pane gives on its own host (<see cref="CopyLooks.FolderBesideAsync(SavedPane?, IReadOnlyCollection{string}, string, WorktreeFolders, TimeSpan)"/>); null for nothing.</param>
    public string On(SavedWslHost? there, string? given) => First(there) ?? (GoesByPane(there) ? given : null)
        ?? (there is not null ? HostPicker.FolderOn(there, Opened) ?? there.Home
            : WindowsFolders.CanOpen(Home) ? Home : Listed.FirstOrDefault(WindowsFolders.CanOpen) ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    private string? First(SavedWslHost? there) => there is null ? new[] { Named, Chosen }.FirstOrDefault(WindowsFolders.CanOpen)
        : HostPicker.HostOfFolder(Opened, Hosts) == there.Host ? HostPicker.FolderOn(there, Opened) : null;
}

/// <summary>
/// The looks at separate copies that new sessions wait for (<see cref="Workspaces.NewSessionFolder"/>), never on the caller's thread, one at a time for a folder and no more than
/// <see cref="MostAtOnce"/> at all: one at a drive that does not answer goes on for as long as the drive is silent.
/// </summary>
public sealed class CopyLooks
{
    /// <summary>The looks under way before a pane in another copy is offered its own folder at once.</summary>
    public const int MostAtOnce = 4;
    private readonly Dictionary<string, Task> _looks = new(FolderKeyComparer.Instance);

    /// <summary>
    /// <see cref="Workspaces.NewSessionFolder"/> on the pane's own host: at once for a pane in no copy, and the pane's own folder when there is no answer within <paramref name="limit"/>,
    /// as on a drive that sleeps, or too many looks are under way.
    /// </summary>
    public Task<string?> FolderBesideAsync(SavedPane? focused, IReadOnlyCollection<string> folders, string dataDirectory, WorktreeFolders copies, TimeSpan limit) =>
        FolderBesideAsync(focused, folders, () => Workspaces.NewSessionFolder(focused, focused?.Host, folders, dataDirectory, copies), limit);

    /// <param name="look">Looks at the copy, however long that takes.</param>
    internal async Task<string?> FolderBesideAsync(SavedPane? focused, IReadOnlyCollection<string> folders, Func<string?> look, TimeSpan limit)
    {
        if (focused is null || !Workspaces.GivesFolder(focused)) return null;
        var folder = focused.FolderKey;
        if (SeparateCopies.ShownFolder(folder, folders) == folder) return focused.WorkingDirectory;
        using var patience = new CancellationTokenSource(limit);
        try
        {
            while (true)
            {
                Task<string?>? own = null;
                Task? before;
                lock (_looks)
                {
                    foreach (var (at, underway) in _looks) if (underway.IsCompleted) _looks.Remove(at);
                    if (!_looks.TryGetValue(folder, out before))
                    {
                        if (_looks.Count >= MostAtOnce) return focused.WorkingDirectory;
                        // On a thread of its own: one of the pool's, kept for long, would be missed by everything else that runs there.
                        _looks[folder] = own = Task.Factory.StartNew(look, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    }
                }
                // Whoever waits may give up; the look goes on, and its place stays taken until it ends.
                if (own is not null) return await own.WaitAsync(patience.Token).ConfigureAwait(false);
                // One that began before this was asked for may have seen what has changed since: its end is waited for, and its answer is not taken.
                await before!.WaitAsync(patience.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                patience.Token.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) when (patience.IsCancellationRequested) { return focused.WorkingDirectory; }
    }
}
