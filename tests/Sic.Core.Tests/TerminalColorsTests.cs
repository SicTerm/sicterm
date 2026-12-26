using Sic.Core.Appearance;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

public sealed class TerminalColorsTests
{
    private TerminalPalette _theme = ThemeCatalog.Terminal with { Foreground = "E3EBF0", Background = "011726" };

    private TerminalColors Colors() => new(() => _theme);

    private static string Said(int color, string parts) => "\u001b]" + color + ";rgb:" + parts + "\u001b\\";

    /// <summary>A program sets a background of its own: what asks after that is told that one, and the theme's again once it is taken back.</summary>
    [Fact]
    public void AProgramsOwnColor_IsWhatAQuestionIsAnsweredWith_UntilItIsTakenBack()
    {
        var colors = Colors();
        Assert.Equal([Said(10, "e3e3/ebeb/f0f0")], colors.Take("10;?"));
        Assert.Equal([Said(11, "0101/1717/2626")], colors.Take("11;?"));
        Assert.Empty(colors.Take("11;#203040"));
        Assert.Equal([Said(11, "2020/3030/4040")], colors.Take("11;?"));
        Assert.Equal([Said(10, "e3e3/ebeb/f0f0")], colors.Take("10;?"));
        // Another terminal's are its own, and a new theme changes what no program set.
        Assert.Equal([Said(11, "0101/1717/2626")], Colors().Take("11;?"));
        _theme = _theme with { Foreground = "FFFFFF", Background = "000000" };
        Assert.Equal([Said(10, "ffff/ffff/ffff"), Said(11, "2020/3030/4040")], colors.Take("10;?;?"));
        Assert.Empty(colors.Take("110;"));
        Assert.Equal([Said(11, "2020/3030/4040")], colors.Take("11;?"));
        Assert.Empty(colors.Take("111;"));
        Assert.Equal([Said(11, "0000/0000/0000")], colors.Take("11;?"));
    }

    /// <summary>In one report the second part is the background's, and what comes after it the cursor's, which is not kept here.</summary>
    [Fact]
    public void AReportOfSeveral_IsTakenPartByPart()
    {
        var colors = Colors();
        Assert.Equal([Said(10, "e3e3/ebeb/f0f0")], colors.Take("10;?;#203040"));
        Assert.Equal([Said(11, "2020/3030/4040")], colors.Take("10;#ffffff;?;?"));
        Assert.Equal([Said(10, "ffff/ffff/ffff"), Said(11, "2020/3030/4040")], colors.Take("10;?;?;?"));
        Assert.Equal([Said(11, "2020/3030/4040")], colors.Take("11;?;?"));
        Assert.Equal([Said(11, "2020/3030/4040")], colors.Take("10;;?"));
    }

    /// <summary>As xterm reads them; one it does not read leaves the color that shows, there and here.</summary>
    [Theory]
    [InlineData("#203040", "2020/3030/4040")]
    [InlineData("#abc", "a0a0/b0b0/c0c0")]
    [InlineData("#20f30f40f", "2020/3030/4040")]
    [InlineData("#20ff30ff40ff", "2020/3030/4040")]
    [InlineData("RGB:20/30/4F", "2020/3030/4f4f")]
    [InlineData("rgb:f/0/8", "ffff/0000/8888")]
    [InlineData("rgb:800/fff/000", "8080/ffff/0000")]
    [InlineData("rgb:2020/3030/4040", "2020/3030/4040")]
    [InlineData("red", null)]
    [InlineData("", null)]
    [InlineData("#2030", null)]
    [InlineData("#20304g", null)]
    [InlineData("rgb:2/30/40", null)]
    [InlineData("rgb:20/30", null)]
    [InlineData("rgba:20/30/40/ff", null)]
    public void AColor_IsReadAsThePageReadsIt(string spelling, string? parts)
    {
        var colors = Colors();
        colors.Take("11;#102030");
        Assert.Empty(colors.Take("11;" + spelling));
        Assert.Equal([Said(11, parts ?? "1010/2020/3030")], colors.Take("11;?"));
    }
}
