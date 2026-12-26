using Sic.Core.Hosts;

namespace Sic.Core.Sessions;

/// <summary>
/// Whether folders of this PC are there, found out without holding anything up: never on the caller's thread, one look at a time for a
/// folder, and no more than <see cref="MostAtOnce"/> for a drive or a server, since one that does not answer keeps a look waiting for many
/// seconds. A folder that does not answer so delays itself, not another beside it, nor any elsewhere. A look unasked never goes into a
/// WSL distribution, which it would start (<see cref="WindowsFolders.CanProbe"/>).
/// </summary>
/// <param name="exists">Looks for a folder, however long that takes.</param>
public sealed class FolderFinder(Func<string, bool> exists)
{
    /// <summary>How long typing rests before the folder typed is looked for.</summary>
    public static readonly TimeSpan TypingPause = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10), StartPatience = TimeSpan.FromSeconds(30);
    /// <summary>The looks under way at one drive or server before another folder there waits for one of them to end.</summary>
    public const int MostAtOnce = 4;
    private readonly Dictionary<string, List<(string Folder, Task<bool> Answer)>> _looks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How long Start waits for a folder: longer for one in a distribution, which may have to start first.</summary>
    public static TimeSpan PatienceFor(string folder) => WslShares.IsShare(folder) ? StartPatience : Patience;

    /// <summary>A look nobody asked for, after <paramref name="pause"/>: whether the folder stands or is missing, or at once that it is not checked.</summary>
    /// <exception cref="OperationCanceledException">Another folder took its place (<paramref name="superseded"/>).</exception>
    public async Task<LaunchFolder> FindUnaskedAsync(string folder, TimeSpan pause, CancellationToken superseded)
    {
        if (!WindowsFolders.CanProbe(folder)) return LaunchFolder.Unchecked;
        if (pause > TimeSpan.Zero) await Task.Delay(pause, superseded).ConfigureAwait(false);
        return await LookAsync(folder, superseded).ConfigureAwait(false) ? LaunchFolder.Stands : LaunchFolder.Missing;
    }

    /// <summary>The look Start asks for, wherever the folder is: whether it stands or is missing, or <see cref="LaunchFolder.Looking"/> when it has not answered within <paramref name="limit"/>.</summary>
    public async Task<LaunchFolder> FindAsync(string folder, TimeSpan limit, CancellationToken stop = default)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(stop);
        patience.CancelAfter(limit);
        try { return await LookAsync(folder, patience.Token).ConfigureAwait(false) ? LaunchFolder.Stands : LaunchFolder.Missing; }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { return LaunchFolder.Looking; }
    }

    /// <summary>The answer of the look under way for this folder; else a look of its own, at once, or when as many as may be are under way at its place, once one has ended.</summary>
    private async Task<bool> LookAsync(string folder, CancellationToken stop)
    {
        var place = PlaceOf(folder);
        while (true)
        {
            stop.ThrowIfCancellationRequested();
            Task<bool>? own = null;
            Task ended = Task.CompletedTask;
            lock (_looks)
            {
                if (!_looks.TryGetValue(place, out var there)) _looks[place] = there = [];
                there.RemoveAll(look => look.Answer.IsCompleted);
                if (there.Find(look => look.Folder == folder).Answer is { } underway) own = underway;
                // On a thread of its own: one of the pool's, kept for long, would be missed by everything else that runs there.
                else if (there.Count < MostAtOnce) there.Add((folder, own = Task.Factory.StartNew(() => exists(folder), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)));
                else ended = Task.WhenAny(there.Select(look => look.Answer));
            }
            // Whoever waits may give up; the look goes on, and its place stays taken until it ends.
            if (own is not null) return await own.WaitAsync(stop).ConfigureAwait(false);
            await ended.WaitAsync(stop).ConfigureAwait(false);
        }
    }

    /// <summary>The drive or the server a folder is on, however its path is written.</summary>
    private static string PlaceOf(string folder)
    {
        var path = folder.Replace('/', '\\');
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            path = path[4..].StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + path[8..] : path[4..];
        if (!path.StartsWith(@"\\", StringComparison.Ordinal)) return path.Length > 1 ? path[..2] : path;
        var end = path.IndexOf('\\', 2);
        return end < 0 ? path : path[..end];
    }
}
