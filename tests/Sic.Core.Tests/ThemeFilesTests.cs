using Sic.Core.Appearance;
using Sic.Core.State;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>Shares a collection with <see cref="ThemeCatalogTests"/>: <see cref="ThemeCatalog.Reload"/> changes the catalog every test reads.</summary>
[Collection("Theme catalog")]
public sealed class ThemeFilesTests
{
    private static TerminalPalette Fallback(bool light) => ThemeCatalog.TerminalFor(light);

    [Fact]
    public void BuiltInThemesAreTheEmbeddedFilesInTheirOrder()
    {
        Assert.Equal(["sic-dark", "sic-light", "lagoon-dark", "lagoon-light", "fluent-dark", "fluent-light", "navy-dark", "navy-light",
            "garnet-dark", "garnet-light", "aurora", "outrun",
            "catppuccin-mocha", "catppuccin-macchiato", "catppuccin-frappe", "catppuccin-latte", "nord", "dracula", "solarized-dark", "solarized-light",
            "gruvbox-dark", "gruvbox-light", "tokyo-night", "tokyo-night-storm", "tokyo-night-moon", "tokyo-night-day",
            "rose-pine", "rose-pine-moon", "rose-pine-dawn", "one-half-dark", "one-half-light",
            "high-contrast-dark", "high-contrast-light", "paper"], ThemeCatalog.BuiltIn.Select(theme => theme.Id));
        Assert.All(ThemeCatalog.BuiltIn, theme => Assert.True(ThemeCatalog.IsBuiltIn(theme.Id)));
        Assert.False(ThemeCatalog.IsBuiltIn("ocean-dark"));
        Assert.Equal(ThemeCatalog.BuiltIn[0].Terminal, ThemeCatalog.Terminal);
        Assert.Equal("011726", ThemeCatalog.TerminalFor(false).Background);
        // Every live terminal is drawn in these, whatever becomes of the window's own colors.
        var palette = ThemeCatalog.Terminal;
        Assert.Equal("E3EBF0 88CADF 003C55 01263E E5342B 2E9E4F E0A526 3E699A B07AC4 009AAD E6E7E4 6C7C85 F0736A 5FC27A F2C55E 6F97C8 CFA3DE 88D7DF FFFFFF", string.Join(" ",
            palette.Foreground, palette.Cursor, palette.Selection, palette.Black, palette.Red, palette.Green, palette.Yellow, palette.Blue, palette.Magenta, palette.Cyan, palette.White,
            palette.BrightBlack, palette.BrightRed, palette.BrightGreen, palette.BrightYellow, palette.BrightBlue, palette.BrightMagenta, palette.BrightCyan, palette.BrightWhite));
        Assert.Equal("FFFFFF", ThemeCatalog.TerminalFor(true).Background);
    }

    [Fact]
    public void Write_ThenParse_RoundTripsEveryBuiltInTheme()
    {
        foreach (var theme in ThemeCatalog.BuiltIn)
        {
            var text = ThemeFiles.Write(theme);
            Assert.Contains("\"id\": \"" + theme.Id + "\"", text);
            Assert.Contains("\"brightPurple\": \"#" + theme.Terminal.BrightMagenta + "\"", text);
            var parsed = ThemeFiles.Parse(text, out var errors);
            Assert.Empty(errors);
            Assert.Equal(theme, parsed);
        }
    }

    [Fact]
    public void Parse_AMinimalDarkFileDerivesTheRest()
    {
        const string json = """{ "id": "ocean-dark", "name": "Ocean dark", "light": false, "chrome": { "base": "#101820", "text": "#e8f0f8", "accent": "#4cc2ff" } }""";
        var theme = ThemeFiles.Parse(json, out var errors, Fallback);
        Assert.Empty(errors);
        Assert.NotNull(theme);
        Assert.Equal("ocean-dark", theme!.Id);
        Assert.Equal("Ocean dark", theme.Family);
        Assert.Equal("101820", theme.Base); Assert.Equal("101820", theme.Rail); Assert.Equal("101820", theme.Panel);
        Assert.Equal("E8F0F8", theme.Text); Assert.Equal("E8F0F8C5", theme.TextSecondary); Assert.Equal("E8F0F887", theme.TextTertiary); Assert.Equal("E8F0F8B3", theme.RailText);
        Assert.Equal("4CC2FF", theme.Accent); Assert.Equal("000000", theme.AccentText); Assert.Equal("4CC2FF33", theme.AccentSoft);
        Assert.Equal("FFFFFF0F", theme.Layer); Assert.Equal("FFFFFF14", theme.Hover); Assert.Equal("6CCB5F", theme.Success); Assert.Equal("E8F0F887", theme.Neutral);
        Assert.False(theme.Mica); Assert.False(theme.SystemAccent); Assert.Equal(ThemeFiles.DefaultDisplayFont, theme.DisplayFont);
        Assert.Equal(ThemeCatalog.TerminalFor(false), theme.Terminal);
    }

    [Fact]
    public void Parse_AMinimalLightFileTakesLightDefaultsAndWhiteInkOnADarkAccent()
    {
        const string json = """{ "id": "paper", "name": "Paper", "family": "Paper", "light": true, "mica": true, "systemAccent": true, "displayFont": "Georgia", "chrome": { "base": "#FAFAFA", "text": "#202020", "accent": "#005FB8" } }""";
        var theme = ThemeFiles.Parse(json, out var errors, Fallback);
        Assert.Empty(errors);
        Assert.Equal("FFFFFF", theme!.Panel); Assert.Equal("FFFFFF", theme.Layer); Assert.Equal("00000009", theme.Hover); Assert.Equal("0000000F", theme.Stroke);
        Assert.Equal("FFFFFF", theme.AccentText); Assert.Equal("005FB826", theme.AccentSoft); Assert.Equal("0F7B0F", theme.Success); Assert.Equal("2020209E", theme.TextSecondary);
        Assert.True(theme.Mica); Assert.True(theme.SystemAccent); Assert.Equal("Georgia", theme.DisplayFont);
        Assert.Equal(ThemeCatalog.TerminalFor(true), theme.Terminal);
    }

    [Fact]
    public void Parse_TakesAWindowsTerminalSchemeAsItIsPasted()
    {
        const string json = """
            {
              // Campbell, from Windows Terminal's settings, with a trailing comma and this comment.
              "id": "campbell-dark", "name": "Campbell", "light": false,
              "chrome": { "base": "#0C0C0C", "text": "#CCCCCC", "accent": "#3A96DD" },
              "terminal": {
                "name": "Campbell", "background": "#0c0c0c", "foreground": "#cccccc", "cursorColor": "#ffffff", "selectionBackground": "#ffffff",
                "black": "#0C0C0C", "red": "#C50F1F", "green": "#13A10E", "yellow": "#C19C00", "blue": "#0037DA", "purple": "#881798", "cyan": "#3A96DD", "white": "#CCCCCC",
                "brightBlack": "#767676", "brightRed": "#E74856", "brightGreen": "#16C60C", "brightYellow": "#F9F1A5", "brightBlue": "#3B78FF", "brightPurple": "#B4009E", "brightCyan": "#61D6D6", "brightWhite": "#F2F2F2",
              },
            }
            """;
        var theme = ThemeFiles.Parse(json, out var errors);
        Assert.Empty(errors);
        Assert.Equal("0C0C0C", theme!.Terminal.Background); Assert.Equal("CCCCCC", theme.Terminal.Foreground); Assert.Equal("FFFFFF", theme.Terminal.Cursor);
        Assert.Equal("881798", theme.Terminal.Magenta); Assert.Equal("B4009E", theme.Terminal.BrightMagenta); Assert.Equal("F2F2F2", theme.Terminal.BrightWhite);
    }

    [Fact]
    public void Parse_TakesAWindowsTerminalSchemeWithoutCursorOrSelectionColors()
    {
        // Windows Terminal's own Solarized Dark, from its defaults.json, has no selectionBackground; without a cursorColor
        // either, the cursor takes the foreground and the selection brightBlack (Solarized's base02, its highlight tone).
        const string json = """
            {
              "id": "solarized-dark", "name": "Solarized Dark", "light": false,
              "chrome": { "base": "#002B36", "text": "#93A1A1", "accent": "#268BD2" },
              "terminal": {
                "name": "Solarized Dark", "foreground": "#839496", "background": "#002B36",
                "black": "#002B36", "red": "#DC322F", "green": "#859900", "yellow": "#B58900", "blue": "#268BD2", "purple": "#D33682", "cyan": "#2AA198", "white": "#EEE8D5",
                "brightBlack": "#073642", "brightRed": "#CB4B16", "brightGreen": "#586E75", "brightYellow": "#657B83", "brightBlue": "#839496", "brightPurple": "#6C71C4", "brightCyan": "#93A1A1", "brightWhite": "#FDF6E3"
              }
            }
            """;
        var theme = ThemeFiles.Parse(json, out var errors);
        Assert.Empty(errors);
        Assert.Equal("839496", theme!.Terminal.Cursor);
        Assert.Equal("073642", theme.Terminal.Selection);
        Assert.Equal("D33682", theme.Terminal.Magenta);
    }
    [Theory]
    [InlineData("{}", "id is missing", "name is missing", "light is missing", "chrome is missing")]
    [InlineData("""{ "id": "x", "name": "X", "light": false, "chrome": { "base": "#101010", "text": "#EEEEEE", "accent": "#12345" } }""", "chrome.accent '#12345'")]
    [InlineData("""{ "id": "x", "name": "X", "light": false, "chrome": { "base": "#101010", "text": "#EEEEEE", "accent": "#4CC2FF", "hover": "grey" } }""", "chrome.hover 'grey'")]
    [InlineData("""{ "id": "my theme", "name": "X", "light": false, "chrome": { "base": "#101010", "text": "#EEEEEE", "accent": "#4CC2FF" } }""", "id 'my theme'")]
    [InlineData("""{ "id": "x", "name": "X", "light": false, "chrome": { "base": "#101010", "text": "#EEEEEE", "accent": "#4CC2FF" }, "terminal": { "background": "#000000" } }""", "terminal.foreground is missing", "terminal.brightWhite is missing")]
    [InlineData("""{ "id": "x", "name": "X", "light": false, "displayFont": "", "chrome": { "base": "#101010", "text": "#EEEEEE", "accent": "#4CC2FF" } }""", "displayFont is empty")]
    [InlineData("""{ "id": "x", "name": "X", "light": false, "displayFont": "   ", "chrome": { "base": "#101010", "text": "#EEEEEE", "accent": "#4CC2FF" } }""", "displayFont is empty")]
    [InlineData("""{ "id": "x", "name": "X", "light": false, "displayFont": "file:///C:/evil.ttf#Font", "chrome": { "base": "#101010", "text": "#EEEEEE", "accent": "#4CC2FF" } }""", "displayFont 'file:///C:/evil.ttf#Font'")]
    [InlineData("""{ "id": "x", "name": "X", "light": false, "displayFont": "ms-appx:///Assets/font.ttf#Sora", "chrome": { "base": "#101010", "text": "#EEEEEE", "accent": "#4CC2FF" } }""", "displayFont 'ms-appx:///Assets/font.ttf#Sora'")]
    [InlineData("""{ "id": "x", "name": "X", "light": false, "displayFont": "Sora, Arial", "chrome": { "base": "#101010", "text": "#EEEEEE", "accent": "#4CC2FF" } }""", "displayFont 'Sora, Arial'")]
    [InlineData("{ nope", "not valid JSON")]
    [InlineData("null", "holds no theme")]
    public void Parse_NamesEveryFault(string json, params string[] expected)
    {
        Assert.Null(ThemeFiles.Parse(json, out var errors, Fallback));
        foreach (var fault in expected) Assert.Contains(errors, error => error.Contains(fault, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Segoe UI Variable Display")]
    [InlineData("IBM Plex_Sans-1.0")]
    [InlineData("  Sora  ")]
    public void Parse_AcceptsSafeDisplayFontNames(string font)
    {
        var json = $$"""{ "id": "x", "name": "X", "light": false, "displayFont": "{{font}}", "chrome": { "base": "#101010", "text": "#EEEEEE", "accent": "#4CC2FF" } }""";
        var theme = ThemeFiles.Parse(json, out var errors, Fallback);
        Assert.Empty(errors);
        Assert.Equal(font.Trim(), theme!.DisplayFont);
    }

    [Fact]
    public void Parse_RejectsDisplayFontLongerThan64Characters()
    {
        var tooLong = new string('A', 65);
        var json = $$"""{ "id": "x", "name": "X", "light": false, "displayFont": "{{tooLong}}", "chrome": { "base": "#101010", "text": "#EEEEEE", "accent": "#4CC2FF" } }""";
        Assert.Null(ThemeFiles.Parse(json, out var errors, Fallback));
        Assert.Contains(errors, error => error.Contains("displayFont", StringComparison.Ordinal));
    }

    [Fact]
    public void Parse_RefusesAFileWithoutATerminalSchemeWhenThereIsNoFallback()
    {
        const string json = """{ "id": "x", "name": "X", "light": false, "chrome": { "base": "#101010", "text": "#EEEEEE", "accent": "#4CC2FF" } }""";
        Assert.Null(ThemeFiles.Parse(json, out var errors));
        Assert.Contains(errors, error => error.StartsWith("terminal is missing", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("4CC2FF", "000000")]
    [InlineData("FCE100", "000000")]
    [InlineData("005FB8", "FFFFFF")]
    [InlineData("01263E", "FFFFFF")]
    public void Ink_IsBlackOrWhiteByContrast(string color, string ink)
    {
        Assert.Equal(ink, ThemeFiles.Ink(color));
    }

    [Fact]
    public void ReadFolder_ListsGoodFilesInNameOrderAndReportsTheRest()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "sic-themes-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            static string Minimal(string id) => $$"""{ "id": "{{id}}", "name": "{{id}}", "light": false, "chrome": { "base": "#101010", "text": "#EEEEEE", "accent": "#4CC2FF" } }""";
            File.WriteAllText(Path.Combine(folder, "b-second.json"), Minimal("second"));
            File.WriteAllText(Path.Combine(folder, "a-first.json"), Minimal("first"));
            File.WriteAllText(Path.Combine(folder, "broken.json"), "{ \"id\": \"broken\" ");
            File.WriteAllText(Path.Combine(folder, "clash.json"), Minimal("sic-dark"));
            File.WriteAllText(Path.Combine(folder, "dupe.json"), Minimal("first"));
            File.WriteAllText(Path.Combine(folder, "notes.txt"), "not a theme");
            // A ready-made file copied in before its theme shipped with SicTerm: the built-in theme exactly, so passed over.
            File.WriteAllText(Path.Combine(folder, "nord.json"), ThemeFiles.Write(ThemeCatalog.Find("nord")));
            var (themes, problems) = ThemeFiles.ReadFolder(folder, ThemeCatalog.BuiltIn, Fallback);
            Assert.Equal(["first", "second"], themes.Select(theme => theme.Id));
            Assert.Equal(["broken.json", "clash.json", "dupe.json"], problems.Select(problem => problem.File));
            Assert.Contains("not valid JSON", problems[0].Error);
            Assert.Contains("a built-in theme's", problems[1].Error);
            Assert.Contains("a-first.json's", problems[2].Error);
            var (none, noProblems) = ThemeFiles.ReadFolder(Path.Combine(folder, "missing"), ThemeCatalog.BuiltIn, Fallback);
            Assert.Empty(none); Assert.Empty(noProblems);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void AThemeWhoseFileCannotBeUsedIsAwayOnlyWhileTheFileIsThere()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "sic-themes-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            static string Minimal(string id) => $$"""{ "id": "{{id}}", "name": "{{id}}", "light": false, "chrome": { "base": "#101010", "text": "#EEEEEE", "accent": "#4CC2FF" } }""";
            var (file, other) = (Path.Combine(folder, "ocean.json"), Path.Combine(folder, "other.json"));
            File.WriteAllText(other, "{");
            ThemeCatalog.Reload(folder);
            // Not read since the start: its file may be the one that cannot be used.
            Assert.True(ThemeCatalog.IsAway("own-ocean"));
            File.WriteAllText(file, Minimal("own-ocean"));
            ThemeCatalog.Reload(folder);
            Assert.False(ThemeCatalog.IsAway("own-ocean"));
            File.WriteAllText(file, "{ \"id\": ");
            ThemeCatalog.Reload(folder);
            Assert.True(ThemeCatalog.IsAway("own-ocean"));
            File.WriteAllText(file, Minimal("own-ocean"));
            ThemeCatalog.Reload(folder);
            Assert.True(ThemeCatalog.Has("own-ocean") && !ThemeCatalog.IsAway("own-ocean"));
            // Gone, and the other file is not its.
            File.Delete(file);
            ThemeCatalog.Reload(folder);
            Assert.False(ThemeCatalog.IsAway("own-ocean"));
            Assert.False(ThemeCatalog.IsAway("nord"));
        }
        finally
        {
            ThemeCatalog.Reload(null);
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void AnOwnThemeWithTheIdOfOneThatCameLaterStaysListed_AndStaysTheOneChosen()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "sic-themes-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            static string Own(string id, string name, string family, bool light) => $$"""{ "id": "{{id}}", "name": "{{name}}", "family": "{{family}}", "light": {{(light ? "true" : "false")}}, "chrome": { "base": "#101010", "text": "#EEEEEE", "accent": "#4CC2FF" } }""";
            File.WriteAllText(Path.Combine(folder, "paper.json"), Own("paper", "Paper", "Paper", false));
            File.WriteAllText(Path.Combine(folder, "hc-dark.json"), Own("high-contrast-dark", "Loud", "High Contrast", false));
            File.WriteAllText(Path.Combine(folder, "hc-light.json"), Own("high-contrast-light", "Loud light", "High Contrast", true));
            Assert.Empty(ThemeCatalog.Reload(folder));
            Assert.Equal(["own:high-contrast-dark", "own:high-contrast-light", "own:paper"], ThemeCatalog.All.Skip(ThemeCatalog.BuiltIn.Count).Select(theme => theme.Id).Order());
            Assert.Equal(("Paper (own)", "101010"), (ThemeCatalog.Find("own:paper").Name, ThemeCatalog.Find("own:paper").Base));
            Assert.Equal("Loud", ThemeCatalog.Find("own:high-contrast-dark").Name);
            Assert.NotEqual("101010", ThemeCatalog.Find("paper").Base);
            // A pair of its own goes on being one.
            Assert.Equal("own:high-contrast-light", ThemeCatalog.Toggle(ThemeCatalog.Find("own:high-contrast-dark")).Id);
            Assert.Equal("high-contrast-light", ThemeCatalog.Toggle(ThemeCatalog.Find("high-contrast-dark")).Id);
            Assert.Equal("own:high-contrast-light", ThemeGroups.ForMode(ThemeCatalog.Find("own:high-contrast-dark"), light: true, null, ThemeCatalog.All).Id);

            // Chosen before the built-in one came, it stays chosen; from then on the id is the built-in theme's.
            var before = new AppPreferences { Theme = "paper", OtherModeTheme = "high-contrast-dark" };
            Assert.True(ThemeCatalog.KeepOwnChoices(before));
            Assert.Equal(("own:paper", "own:high-contrast-dark"), (before.Theme, before.OtherModeTheme));
            before.Theme = "paper";
            Assert.False(ThemeCatalog.KeepOwnChoices(before));
            Assert.Equal("paper", before.Theme);
            var other = new AppPreferences { Theme = "nord" };
            Assert.False(ThemeCatalog.KeepOwnChoices(other));
            Assert.Equal("nord", other.Theme);
            ThemeCatalog.Reload(null);
            var none = new AppPreferences { Theme = "paper" };
            Assert.False(ThemeCatalog.KeepOwnChoices(none));
            Assert.Equal("paper", none.Theme);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
            ThemeCatalog.Reload(null);
        }
    }

    [Fact]
    public void ACopyOfAnOwnThemeBesideABuiltInOne_LoadsFromItsFile()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "sic-themes-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "paper.json"), """{ "id": "paper", "name": "Mine", "light": false, "chrome": { "base": "#101010", "text": "#EEEEEE", "accent": "#4CC2FF" } }""");
            Assert.Empty(ThemeCatalog.Reload(folder));
            var own = ThemeCatalog.Find("own:paper");
            Assert.Equal("Mine", own.Name);
            foreach (var (id, name) in new[] { ("own-paper-copy", "Mine Copy"), ("own-paper-copy-2", "Mine Copy 2") })
            {
                var copy = ThemeFiles.CopyOf(own, taken => ThemeCatalog.All.Any(theme => theme.Id == taken));
                Assert.Equal((id, name), (copy.Id, copy.Name));
                File.WriteAllText(Path.Combine(folder, copy.Id + ThemeFiles.Extension), ThemeFiles.Write(copy));
                Assert.Empty(ThemeCatalog.Reload(folder));
                Assert.Equal(copy, ThemeCatalog.Find(id));
            }
            Assert.Equal(3, Directory.GetFiles(folder).Length);
            // Within a theme file's 64 and 80 characters, as before.
            var longest = ThemeFiles.CopyOf(own with { Id = new('a', 64), Name = new('b', 80) }, _ => false);
            Assert.Equal((new string('a', 59) + "-copy", new string('b', 75) + " Copy"), (longest.Id, longest.Name));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
            ThemeCatalog.Reload(null);
        }
    }

    [Fact]
    public void OwnThemesNamedPaperAndPaperOwn_AreBothListed_AndAChoiceStaysItsFiles()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "sic-themes-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            static string Own(string id, string @base) => $$"""{ "id": "{{id}}", "name": "{{id}}", "light": false, "chrome": { "base": "#{{@base}}", "text": "#EEEEEE", "accent": "#4CC2FF" } }""";
            // Each alone first, chosen, and then the other beside it, before it in the folder's order and after it.
            foreach (var (paper, other) in new[] { ("paper.json", "paper-own.json"), ("a.json", "b.json") })
            {
                File.WriteAllText(Path.Combine(folder, paper), Own("paper", "101010"));
                Assert.Empty(ThemeCatalog.Reload(folder));
                var chosen = new AppPreferences { Theme = "paper" };
                Assert.True(ThemeCatalog.KeepOwnChoices(chosen));
                Assert.Equal("101010", ThemeCatalog.Find(chosen.Theme).Base);

                File.WriteAllText(Path.Combine(folder, other), Own("paper-own", "202020"));
                Assert.Empty(ThemeCatalog.Reload(folder));
                Assert.Equal(["101010", "202020"], ThemeCatalog.All.Skip(ThemeCatalog.BuiltIn.Count).Select(theme => theme.Base).Order());
                Assert.Equal("101010", ThemeCatalog.Find(chosen.Theme).Base);
                Assert.Equal("202020", ThemeCatalog.Find("paper-own").Base);

                File.Delete(Path.Combine(folder, paper));
                ThemeCatalog.Reload(folder);
                Assert.Equal("202020", ThemeCatalog.Find("paper-own").Base);
                Assert.False(ThemeCatalog.Has(chosen.Theme));
                File.Delete(Path.Combine(folder, other));
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
            ThemeCatalog.Reload(null);
        }
    }

    [Fact]
    public void Reload_PutsTheUsersThemesAfterTheBuiltInOnesAndANullFolderTakesThemAway()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "sic-themes-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "ocean.json"), """{ "id": "ocean-dark", "name": "Ocean dark", "light": false, "chrome": { "base": "#101820", "text": "#E8F0F8", "accent": "#4CC2FF" } }""");
            File.WriteAllText(Path.Combine(folder, "bad.json"), "{");
            var problems = ThemeCatalog.Reload(folder);
            Assert.Equal(folder, ThemeCatalog.Folder);
            Assert.Equal(ThemeCatalog.BuiltIn.Count + 1, ThemeCatalog.All.Count);
            Assert.Equal("ocean-dark", ThemeCatalog.All[^1].Id);
            Assert.Equal("Ocean dark", ThemeCatalog.Find("ocean-dark").Name);
            Assert.Equal(["bad.json"], problems.Select(problem => problem.File));
            Assert.Same(problems, ThemeCatalog.Problems);
            // A theme alone in its family toggles to itself.
            Assert.Equal("ocean-dark", ThemeCatalog.Toggle(ThemeCatalog.Find("ocean-dark")).Id);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
            ThemeCatalog.Reload(null);
        }
        Assert.Equal(ThemeCatalog.BuiltIn.Count, ThemeCatalog.All.Count);
        Assert.Empty(ThemeCatalog.Problems);
        Assert.Equal("sic-dark", ThemeCatalog.Find("ocean-dark").Id);
    }
}
