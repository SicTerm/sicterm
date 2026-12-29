using Sic.App;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>The gate before the app view (src\Sic.App\AppMode\AppModeGate.cs, compiled in here): off unless a launch asks for it.</summary>
public sealed class AppModeGateTests
{
    [Theory]
    [InlineData(false, null, false)]
    [InlineData(false, "", false)]
    [InlineData(false, "0", false)]
    [InlineData(false, "true", false)]
    [InlineData(false, "11", false)]
    [InlineData(false, "1", true)]
    [InlineData(false, " 1 ", true)]
    [InlineData(true, null, true)]
    [InlineData(true, "0", true)]
    public void OnlyALaunchThatAsksForItHasIt(bool option, string? variable, bool on)
    {
        Assert.Equal(on, AppModeGate.Asked(option, variable, smoke: false));
        Assert.False(AppModeGate.Asked(option, variable, smoke: true));
    }

    [Fact]
    public void TheOptionIsReadAndLeftOutIsOff()
    {
        Assert.False(StartupOptions.Parse([]).AppMode);
        Assert.True(StartupOptions.Parse([AppModeGate.Option]).AppMode);
    }

    [Fact]
    public void ItIsOffUntilHeld_AndAsItWasAfterwards()
    {
        Assert.False(AppModeGate.IsOn);
        var on = AppModeGate.Hold(true);
        Assert.True(AppModeGate.IsOn);
        using (AppModeGate.Hold(false)) Assert.False(AppModeGate.IsOn);
        Assert.True(AppModeGate.IsOn);
        on.Dispose();
        Assert.False(AppModeGate.IsOn);
        // Over once, it changes nothing any more.
        using (AppModeGate.Hold(true))
        {
            on.Dispose();
            Assert.True(AppModeGate.IsOn);
        }
        Assert.False(AppModeGate.IsOn);
    }
}
