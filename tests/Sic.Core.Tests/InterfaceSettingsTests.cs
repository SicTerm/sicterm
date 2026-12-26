using System.Text.Json;
using Sic.Core.Appearance;
using Sic.Core.State;
using Xunit;

namespace Sic.Core.Tests;

public sealed class InterfaceSettingsTests
{
    [Theory]
    [InlineData("small", 90)]
    [InlineData("default", 100)]
    [InlineData("Large ", 115)]
    [InlineData("extra-large", 130)]
    [InlineData("huge", 100)]
    [InlineData(null, 100)]
    public void TextSize_IsOneOfFour(string? word, int percent) => Assert.Equal(percent, InterfaceText.Percent(word));

    [Theory]
    [InlineData("compact", false)]
    [InlineData("comfortable", true)]
    [InlineData("spacious", true)]
    [InlineData("other", true)]
    public void OnlyCompactRowsHaveOneLine(string density, bool twoLines) => Assert.Equal(twoLines, InterfaceDensity.TwoLines(density));

    [Fact]
    public void EachDensityGivesARowMoreRoomThanTheLast_AndTheSameText()
    {
        var sizes = InterfaceDensity.Choices.Select(InterfaceSizes.For).ToList();
        Func<InterfaceSizes, double>[] heights = [size => size.WorkspaceRowHeight, size => size.SessionRowHeight, size => size.GroupRowHeight, size => size.HeaderHeight, size => size.WorkspaceGap];
        foreach (var height in heights) Assert.True(height(sizes[0]) < height(sizes[1]) && height(sizes[1]) < height(sizes[2]));
        Assert.All(sizes, size => Assert.Equal((13d, 12d), (size.SessionTitle, size.HeaderTitle)));
        Assert.InRange(sizes[1].HeaderHeight, 26, 28);
    }

    [Theory]
    [InlineData("""{"TwoLineSidebar":false}""", "compact")]
    [InlineData("""{"TwoLineSidebar":true}""", "comfortable")]
    [InlineData("""{}""", "comfortable")]
    [InlineData("""{"TwoLineSidebar":false,"InterfaceDensity":"spacious"}""", "spacious")]
    public void TheDensityTakesOverTheTwoLineSwitch(string saved, string expected)
    {
        var preferences = JsonSerializer.Deserialize<AppPreferences>(saved)!;
        using var document = JsonDocument.Parse(saved);
        ((IJsonStateMigration)preferences).Migrate(document.RootElement);
        Assert.Equal(expected, preferences.InterfaceDensity);
        // Still written, for an earlier SicTerm that reads the file.
        Assert.Contains("\"TwoLineSidebar\":" + (expected == "compact" ? "false" : "true"), JsonSerializer.Serialize(preferences), StringComparison.Ordinal);
    }
}
