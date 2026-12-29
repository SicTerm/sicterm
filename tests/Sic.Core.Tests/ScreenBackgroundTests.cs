using System.Text.Json;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

public sealed class ScreenBackgroundTests
{
    private static string? Read(string json)
    {
        using var message = JsonDocument.Parse(json);
        return ScreenBackground.Read(message.RootElement, "141414");
    }

    [Theory]
    [InlineData("#203040", "203040")]
    [InlineData("#aBcDeF", "aBcDeF")]
    public void AProgramsColorIsTaken(string color, string expected) => Assert.Equal(expected, Read($$"""{"type":"background","color":"{{color}}"}"""));

    [Fact]
    public void AnExplicitNullGivesThePaletteBack() => Assert.Equal("141414", Read("""{"type":"background","color":null}"""));

    [Theory]
    [InlineData("""{"type":"background"}""")]
    [InlineData("""{"type":"background","color":""}""")]
    [InlineData("""{"type":"background","color":"#20304"}""")]
    [InlineData("""{"type":"background","color":"#2030405"}""")]
    [InlineData("""{"type":"background","color":"#20304g"}""")]
    [InlineData("""{"type":"background","color":"#２03040"}""")]
    [InlineData("""{"type":"background","color":"2030405"}""")]
    [InlineData("""{"type":"background","color":"203040"}""")]
    [InlineData("""{"type":"background","color":"#20304080"}""")]
    [InlineData("""{"type":"background","color":2109504}""")]
    [InlineData("""{"type":"background","color":true}""")]
    [InlineData("""{"type":"background","color":["#203040"]}""")]
    [InlineData("""{"type":"background","color":{"hex":"#203040"}}""")]
    [InlineData("\"#203040\"")]
    public void AnythingElseChangesNothing(string json) => Assert.Null(Read(json));
}
