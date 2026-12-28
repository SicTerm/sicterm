using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

public sealed class OutputCreditsTests
{
    private static readonly TimeSpan Never = TimeSpan.FromMinutes(5), Budget = TimeSpan.FromSeconds(30);

    private static async Task<OutputCredits> SpentAsync(TimeSpan patience)
    {
        var credits = new OutputCredits(patience);
        for (var taken = 0; taken < OutputCredits.Most; taken++) await credits.TakeAsync(() => true).WaitAsync(Budget);
        return credits;
    }

    [Fact]
    public void AShownPageIsFourMessagesBehindAtMostAndWaitedForAQuarterOfASecond() =>
        Assert.Equal((4, TimeSpan.FromMilliseconds(250)), (OutputCredits.Most, OutputCredits.Patience));

    [Fact]
    public async Task OnceTheyAreSpentOneIsWaitedForUntilThePageHasParsedAnother()
    {
        var credits = await SpentAsync(Never);
        var next = credits.TakeAsync(() => true);
        Assert.False(next.IsCompleted);
        credits.Acknowledge();
        await next.WaitAsync(Budget);
        Assert.Equal((1, 0), (credits.Acknowledgements, credits.Timeouts));
        // That one was taken by it.
        var another = credits.TakeAsync(() => true);
        Assert.False(another.IsCompleted);
        credits.Acknowledge();
        await another.WaitAsync(Budget);
    }

    [Fact]
    public async Task AHiddenPageIsNotWaitedFor()
    {
        var credits = await SpentAsync(Never);
        for (var more = 0; more < 20; more++) Assert.True(credits.TakeAsync(() => false).IsCompletedSuccessfully);
        Assert.Equal(0, credits.Timeouts);
    }

    [Fact]
    public async Task APageShownAgainOrNewOwesNothing()
    {
        var credits = await SpentAsync(Never);
        var next = credits.TakeAsync(() => true);
        credits.Reset();
        await next.WaitAsync(Budget);
        Assert.Equal((0, 0), (credits.Acknowledgements, credits.Timeouts));
    }

    [Fact]
    public async Task APageThatDoesNotAnswerIsTakenToHaveLostTheCount()
    {
        var credits = await SpentAsync(TimeSpan.FromMilliseconds(20));
        await credits.TakeAsync(() => true).WaitAsync(Budget);
        Assert.Equal(1, credits.Timeouts);
        // The count began again with that one, so there is room for three more.
        for (var taken = 1; taken < OutputCredits.Most; taken++) await credits.TakeAsync(() => true).WaitAsync(Budget);
        Assert.Equal(1, credits.Timeouts);
    }

    [Fact]
    public async Task AnAcknowledgementTooManyGivesNoCreditBeyondTheFour()
    {
        var credits = new OutputCredits(Never);
        for (var extra = 0; extra < 3; extra++) credits.Acknowledge();
        for (var taken = 0; taken < OutputCredits.Most; taken++) await credits.TakeAsync(() => true).WaitAsync(Budget);
        var next = credits.TakeAsync(() => true);
        await Task.Delay(50);
        Assert.False(next.IsCompleted);
        credits.Acknowledge();
        await next.WaitAsync(Budget);
    }
}
