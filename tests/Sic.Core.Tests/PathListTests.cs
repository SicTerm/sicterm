using Sic.Core.Shell;
using Xunit;

namespace Sic.Core.Tests;

public sealed class PathListTests
{
    [Fact]
    public void Find_TakesTheFirstFolderThatHoldsTheFile()
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"C:\tools\npm.cmd", @"D:\later\npm.cmd" };
        Assert.Equal(@"C:\tools\npm.cmd", PathList.Find("npm.cmd", @"C:\empty;""C:\tools"";D:\later", files.Contains));
        Assert.Null(PathList.Find("winget.exe", @"C:\empty;C:\tools", files.Contains));
        Assert.Null(PathList.Find("npm.cmd", "", files.Contains));
    }

    /// <summary>Each would be a folder of wherever SicTerm runs.</summary>
    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData(@"node_modules\.bin")]
    [InlineData(@""".\bin""")]
    [InlineData(@"\tools")]
    [InlineData("C:")]
    [InlineData("C:tools")]
    [InlineData(@"%SIC_NO_SUCH_VARIABLE%\bin")]
    public void Find_PassesOverAFolderThatIsNotGivenByItsFullPath(string folder)
    {
        Assert.Null(PathList.Find("npm.cmd", folder, _ => true));
        Assert.Equal(@"C:\tools\npm.cmd", PathList.Find("npm.cmd", folder + @";C:\tools", _ => true));
    }

    [Fact]
    public void Find_ExpandsAVariableInAnEntry() =>
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "bin", "npm.cmd"), PathList.Find("npm.cmd", @".;""%USERPROFILE%\bin""", _ => true));

    [Theory]
    [InlineData(@"C:\a;C:\Users\someone\.local\bin", true)]
    [InlineData(@"C:\a;c:\users\SOMEONE\.local\bin\", true)]
    [InlineData(@"C:\a;""C:\Users\someone\.local\bin""", true)]
    [InlineData(@"C:\a; C:\Users\someone\.local\bin ;C:\b", true)]
    [InlineData(@"C:\a;C:\Users\someone\.local\bin2", false)]
    [InlineData(@"C:\a;C:\Users\someone\.local", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Contains_ComparesFoldersWithoutCaseQuotesOrATrailingBackslash(string? path, bool expected)
        => Assert.Equal(expected, PathList.Contains(path, @"C:\Users\someone\.local\bin"));

    [Fact]
    public void Contains_ExpandsAVariableInAnEntry()
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin");
        Assert.True(PathList.Contains(@"C:\a;%USERPROFILE%\.local\bin", folder));
    }

    /// <summary>A folder that the Path gives by no full path holds nothing, though the file was found through it and is written out in full.</summary>
    [Theory]
    [InlineData(@"C:\tools", true)]
    [InlineData(@"C:\other;""c:\TOOLS\""", true)]
    [InlineData(@"C:\tools\sub\..", true)]
    [InlineData(@".;..;tools;\tools;C:tools", false)]
    [InlineData(@"C:\tools\sub;C:\", false)]
    [InlineData("", false)]
    public void Holds_OnlyAFileInAFolderGivenInFull(string path, bool expected)
    {
        Assert.Equal(expected, PathList.Holds(path, @"C:\tools\codex.exe"));
        Assert.False(PathList.Holds(path, "codex.exe"));
    }

    /// <summary>The variables of the Path are expanded, and those of the file's own folder are its name: the folder that is called so is another than the one they stand for.</summary>
    [Fact]
    public void Holds_TakesTheFilesFolderAsItStands()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.True(PathList.Holds(@"C:\a;%USERPROFILE%\bin", Path.Combine(home, "bin", "codex.exe")));
        // On the Path is the user's own folder, and the file lies in one named with percent signs.
        foreach (var file in new[] { @"C:\%OS%\codex.exe", @"C:\tools\%OS%\sub\..\codex.exe" })
            Assert.False(PathList.Holds(@$"C:\{Environment.GetEnvironmentVariable("OS")};C:\tools\{Environment.GetEnvironmentVariable("OS")}", file));
        // One that stands for nothing is a name in both.
        Assert.True(PathList.Holds(@"C:\%SIC_NO_SUCH_VARIABLE%", @"C:\%SIC_NO_SUCH_VARIABLE%\codex.exe"));
    }

    /// <summary>What is no path lies in no folder, and is no error either, whether it is the file's or an entry's.</summary>
    [Fact]
    public void Holds_NothingThatIsNoPath()
    {
        foreach (var file in new[] { "C:\\tools\\co\0dex.exe", "C:\\to\0ols\\codex.exe", @"C:\tools\" + new string('x', 40_000) + @"\codex.exe", @"C:\", "" })
            Assert.False(PathList.Holds(@"C:\tools;C:\", file));
        Assert.True(PathList.Holds("C:\\to\0ols;C:\\tools", @"C:\tools\codex.exe"));
        // A drive's own folder is one like any other.
        Assert.True(PathList.Holds(@"C:\", @"C:\codex.exe"));
    }

    [Fact]
    public void Append_AddsTheFolderLastAndLeavesEveryOtherEntryAsWritten()
    {
        const string folder = @"C:\Users\someone\.local\bin";
        Assert.Equal(@"%USERPROFILE%\go\bin;C:\tools;" + folder, PathList.Append(@"%USERPROFILE%\go\bin;C:\tools", folder));
        // One separator between the old end and the new folder, whatever the value ended with.
        Assert.Equal(@"C:\tools;" + folder, PathList.Append(@"C:\tools;", folder));
        Assert.Equal(folder, PathList.Append("", folder));
        Assert.Equal(folder, PathList.Append(null, folder));
        // Already there, however it is spelled: nothing to write.
        Assert.Null(PathList.Append(@"C:\tools;c:\users\someone\.local\bin\", folder));
    }

    [Theory]
    [InlineData("PS C:\\Users\\someone>", true)]
    [InlineData("Windows PowerShell\nCopyright (C) Microsoft Corporation.\n\nPS C:\\Users\\someone> \n\n\n", true)]
    [InlineData("PS C:\\Users\\someone> winget install", false)]
    [InlineData("Loading personal and system profiles took 1200ms.", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void ShellPromptReady_IsPowerShellsPromptWithNothingTypedAfterIt(string? screen, bool expected)
        => Assert.Equal(expected, ShellPrompt.Ready(screen));
}
