using System.Collections.Concurrent;
using System.Diagnostics;
using Sic.Core.Sessions;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>A folder is looked for without holding up whoever types it or another folder, and never in a distribution unasked.</summary>
public sealed class FolderFinderTests
{
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(20);

    [Theory]
    [InlineData(@"\\wsl.localhost\Ubuntu\home\ann")]
    [InlineData(@"\\wsl$\Ubuntu\home\ann")]
    [InlineData(@"//wsl.localhost/Ubuntu")]
    [InlineData(@"\\?\UNC\wsl.localhost\Ubuntu\home")]
    public async Task AFolderInADistributionIsNotLookedForUntilStartAsks(string folder)
    {
        var asked = new ConcurrentQueue<string>();
        var finder = new FolderFinder(path => { asked.Enqueue(path); return true; });
        Assert.Equal(LaunchFolder.Unchecked, await finder.FindUnaskedAsync(folder, TimeSpan.Zero, default));
        Assert.False(await RecentWork.FolderGoneAsync(folder, new FolderFinder(path => { asked.Enqueue(path); return false; }), Long));
        Assert.Empty(asked);
        Assert.Equal(LaunchFolder.Stands, await finder.FindAsync(folder, Long));
        Assert.Equal([folder], asked);
        Assert.True(FolderFinder.PatienceFor(folder) > FolderFinder.PatienceFor(@"\\server\share"));
    }

    [Fact]
    public async Task TypingAsksOnce_ForTheFolderItEndsWith()
    {
        var asked = new ConcurrentQueue<string>();
        var finder = new FolderFinder(path => { asked.Enqueue(path); return true; });
        CancellationTokenSource? last = null;
        var keys = new List<Task<LaunchFolder>>();
        foreach (var typed in new[] { @"C:\w", @"C:\wo", @"C:\wor", @"C:\work" })
        {
            last?.Cancel();
            last = new CancellationTokenSource();
            keys.Add(finder.FindUnaskedAsync(typed, TimeSpan.FromMilliseconds(300), last.Token));
        }
        Assert.Equal(LaunchFolder.Stands, await keys[^1]);
        Assert.All(keys.SkipLast(1), key => Assert.True(key.IsCanceled));
        Assert.Equal([@"C:\work"], asked);
    }

    [Fact]
    public async Task AFolderThatDoesNotAnswer_DelaysItselfAlone()
    {
        using var answers = new ManualResetEventSlim();
        var asked = new ConcurrentQueue<string>();
        var finder = new FolderFinder(path => { asked.Enqueue(path); if (path.Contains("slow", StringComparison.Ordinal)) answers.Wait(Long); return true; });
        string[] slow = [@"\\gone\slow", @"Z:\slow"];
        foreach (var folder in slow) Assert.Equal(LaunchFolder.Looking, await finder.FindAsync(folder, TimeSpan.FromMilliseconds(100)));
        // Beside it, on another server however it is written, and on another drive.
        foreach (var folder in new[] { @"\\gone\share\work", @"\\files\share\work", @"\\?\UNC\files\share\work", @"//files/share/work", @"Z:\work", @"C:\work" })
            Assert.Equal(LaunchFolder.Stands, await finder.FindAsync(folder, TimeSpan.FromSeconds(5)));
        // The same folder is asked for once, however often it is wanted.
        Assert.Equal(LaunchFolder.Looking, await finder.FindAsync(slow[0], TimeSpan.FromMilliseconds(100)));
        Assert.Equal(1, asked.Count(path => path == slow[0]));
        answers.Set();
        Assert.Equal(LaunchFolder.Stands, await finder.FindAsync(slow[0], Long));
    }

    [Fact]
    public async Task AServerThatDoesNotAnswerIsAskedForAFewFoldersAtOnce_AndHoldsUpNeitherTheCallerNorADrive()
    {
        using var answers = new ManualResetEventSlim();
        var (asked, atOnce, most) = (new ConcurrentQueue<string>(), 0, 0);
        var finder = new FolderFinder(path =>
        {
            asked.Enqueue(path);
            if (!path.StartsWith(@"\\", StringComparison.Ordinal)) return true;
            lock (asked) most = Math.Max(most, ++atOnce);
            answers.Wait(Long);
            lock (asked) atOnce--;
            return path.EndsWith("last", StringComparison.Ordinal);
        });
        var took = Stopwatch.StartNew();
        using var superseded = new CancellationTokenSource();
        var first = finder.FindUnaskedAsync(@"\\gone\one", TimeSpan.Zero, superseded.Token);
        var others = Enumerable.Range(2, FolderFinder.MostAtOnce - 1).Select(at => finder.FindUnaskedAsync(@"\\gone\" + at, TimeSpan.Zero, superseded.Token)).ToList();
        Assert.True(took.Elapsed < TimeSpan.FromSeconds(5), "The caller waited for the server.");
        // Start gives up in its own time, asks for the same folder no second time, and a drive answers meanwhile.
        Assert.Equal(LaunchFolder.Looking, await finder.FindAsync(@"\\gone\one", TimeSpan.FromMilliseconds(100)));
        Assert.Equal(LaunchFolder.Stands, await finder.FindAsync(@"C:\work", Long));
        superseded.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        foreach (var other in others) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => other);
        var last = finder.FindUnaskedAsync(@"\\gone\last", TimeSpan.Zero, default);
        await Task.Delay(100);
        Assert.Equal(1, asked.Count(path => path == @"\\gone\one"));
        Assert.DoesNotContain(@"\\gone\last", asked);
        answers.Set();
        Assert.Equal(LaunchFolder.Stands, await last);
        Assert.Equal(FolderFinder.MostAtOnce, most);
    }
}
