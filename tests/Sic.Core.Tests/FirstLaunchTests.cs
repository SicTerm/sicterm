using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>Whether a sub-agent's first request may have run, as SicTerm quits while its first launch is under way.</summary>
public sealed class FirstLaunchTests
{
    [Fact]
    public void AQuitBeforeTheProcess_MeansTheRequestNeverRan_AndNoneIsMade()
    {
        var launch = new FirstLaunch();
        Assert.True(launch.Hold());
        Assert.True(launch.Hold());
        Assert.False(launch.TryBegin());
        // SicTerm stays open after all.
        launch.Release();
        Assert.True(launch.TryBegin());
    }

    [Fact]
    public void AQuitAfterIt_KeepsTheRequest()
    {
        var launch = new FirstLaunch();
        Assert.True(launch.TryBegin());
        Assert.False(launch.Hold());
        launch.Release();
        Assert.False(launch.Hold());
    }

    [Fact]
    public async Task OfTheTwoAtOnce_ExactlyOneComesFirst()
    {
        for (var round = 0; round < 2000; round++)
        {
            var launch = new FirstLaunch();
            var begins = Task.Run(launch.TryBegin);
            var dropped = launch.Hold();
            Assert.NotEqual(dropped, await begins);
        }
    }
}
