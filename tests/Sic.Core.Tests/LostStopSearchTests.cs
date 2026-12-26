using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>A Stop whose report was lost is looked for a few times each time there is a reason to, and never on and on.</summary>
public sealed class LostStopSearchTests
{
    private readonly ManualTime _time = new();
    private int _looks;

    private Task<bool> Look(bool settled = false) { _looks++; return Task.FromResult(settled); }

    [Fact]
    public async Task ItLooksTwice_AndNoMore()
    {
        var search = new LostStopSearch(_time);
        var asked = search.AskAsync(() => Look(), now: true);
        Assert.Equal(1, _looks);
        _time.Advance(LostStopSearch.Between);
        await asked.WaitAsync(Bridges.Plumbing);
        _time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(2, _looks);
        // Asked again, as by the lead's next wait, it looks again.
        var again = search.AskAsync(() => Look(settled: true), now: true);
        await again.WaitAsync(Bridges.Plumbing);
        Assert.Equal(3, _looks);
    }

    [Fact]
    public async Task AtRest_TheReportIsGivenTimeFirst()
    {
        var asked = new LostStopSearch(_time).AskAsync(() => Look(settled: true), now: false);
        _time.Advance(LostStopSearch.Between - TimeSpan.FromMilliseconds(1));
        Assert.Equal(0, _looks);
        _time.Advance(TimeSpan.FromMilliseconds(1));
        await asked.WaitAsync(Bridges.Plumbing);
        Assert.Equal(1, _looks);
    }

    [Fact]
    public async Task AskedForDuringTheLastLook_ItGoesOn_OneLookAtATime()
    {
        var search = new LostStopSearch(_time);
        var last = new TaskCompletionSource<bool>();
        var asked = search.AskAsync(() => ++_looks == 2 ? last.Task : Task.FromResult(false), now: true);
        _time.Advance(LostStopSearch.Between);
        await Bridges.UntilAsync(() => _looks == 2, "The last look");
        // The agent came to rest as the transcript was read: that look is of no use, and the next one is.
        Assert.True(search.AskAsync(() => throw new InvalidOperationException("A second search."), now: false).IsCompletedSuccessfully);
        last.SetResult(true);
        await Bridges.UntilAsync(() => { _time.Advance(LostStopSearch.Between); return asked.IsCompleted; }, "The looks after it");
        await asked;
        Assert.Equal(4, _looks);
    }

    [Fact]
    public async Task Stopped_ItLeavesNothingBehind()
    {
        using var stop = new CancellationTokenSource();
        var search = new LostStopSearch(_time);
        var asked = search.AskAsync(() => Look(), now: false, stop.Token);
        await stop.CancelAsync();
        await asked.WaitAsync(Bridges.Plumbing);
        await search.AskAsync(() => Look(settled: true), now: true).WaitAsync(Bridges.Plumbing);
        Assert.Equal(1, _looks);
    }
}
