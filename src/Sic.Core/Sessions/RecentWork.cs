using Sic.Core.Hosts;
using Sic.Core.Teams;

namespace Sic.Core.Sessions;

/// <summary>
/// Home's Continue recent work: the last sessions worked in that can be opened. It is chosen from the records the Sessions list has, no
/// transcript among them, and choosing opens and starts nothing.
/// </summary>
public static class RecentWork
{
    public const int Count = 3;

    /// <summary>
    /// The first <see cref="Count"/> of <paramref name="saved"/>, which come newest first, leaving out those removed in their agent, those
    /// open in a pane (<paramref name="open"/>, by <see cref="Conversation.Key"/>), those of an agent that is off
    /// (<paramref name="hiddenAgents"/>), and those <paramref name="opens"/> refuses. No more are read than it takes to find them.
    /// </summary>
    public static IReadOnlyList<Conversation> Choose(IEnumerable<Conversation> saved, IReadOnlyCollection<string> open, IReadOnlyCollection<string>? hiddenAgents = null, Func<Conversation, bool>? opens = null)
    {
        ArgumentNullException.ThrowIfNull(saved);
        ArgumentNullException.ThrowIfNull(open);
        return saved.Where(item => !item.RemovedInAgent && !open.Contains(item.Key) && hiddenAgents?.Contains(item.AgentId) != true)
            .DistinctBy(item => item.Key).Where(item => opens?.Invoke(item) != false).Take(Count).ToList();
    }

    /// <summary>Whether a session's host is there to open it on: this PC, or a distribution that is on (<paramref name="on"/>).</summary>
    public static bool HostIsOn(Conversation item, IReadOnlyCollection<HostTarget> on)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(on);
        return HostPath.TrySplit(item.HistoryDirectory, out var host, out _) && (host is null || on.Contains(host));
    }

    /// <summary>
    /// A listed session as it is saved now, which is what is opened: it may have gone on in another folder since the list was drawn. It keeps the title
    /// it is listed by. Null once it is not saved, or removed in its agent.
    /// </summary>
    public static Conversation? AsSaved(Conversation listed, Conversation? saved)
    {
        ArgumentNullException.ThrowIfNull(listed);
        return saved is { RemovedInAgent: false } ? saved with { Title = listed.Title, TitleFromPrompt = listed.TitleFromPrompt } : null;
    }

    /// <summary>
    /// Whether a session's folder is known to be gone. One that is not known, that is on another host, in a distribution or on a network share,
    /// or that does not answer within <paramref name="limit"/>, is not; nor is one behind a link, which could lead to any of those and is not
    /// followed unasked. Its session is listed as theirs are.
    /// </summary>
    public static async Task<bool> FolderGoneAsync(string? folder, FolderFinder finder, TimeSpan limit)
    {
        ArgumentNullException.ThrowIfNull(finder);
        if (!CanProbe(folder)) return false;
        // Not on the caller's thread, which may be the window's, and not for longer than the look itself may take: a drive can be slow to wake.
        try { if (await Task.Run(() => FolderLinks.OnTheWayTo(folder)).WaitAsync(limit).ConfigureAwait(false)) return false; }
        catch (TimeoutException) { return false; }
        return await finder.FindAsync(folder, limit).ConfigureAwait(false) == LaunchFolder.Missing;
    }

    /// <summary>Whether Home may look at a session's folder unasked (<see cref="WindowsFolders.CanProbe"/>): never one on a network share, which could reach another PC.</summary>
    public static bool CanProbe([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? folder) => WindowsFolders.CanProbe(folder) && !WindowsFolders.IsNetwork(folder);

    /// <summary>What a row is called: the session's title, or while titles are hidden no more than whose session it is.</summary>
    public static string Title(string title, string agent, bool hidden) => hidden || string.IsNullOrWhiteSpace(title) ? agent + " session" : title;
}
