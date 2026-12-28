using Sic.App;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>The app's own command line (src\Sic.App\StartupOptions.cs, compiled in here), where it chooses smoke sections and where a refusal is written.</summary>
public sealed class StartupOptionsTests
{
    private static string Full(string name) => Path.GetFullPath(name);

    private static (string Message, string? Report) Refused(params string[] arguments)
    {
        string? report = null;
        return (Assert.ThrowsAny<ArgumentException>(() => StartupOptions.Parse(arguments, ref report)).Message, report);
    }

    [Fact]
    public void ASmokeOfChosenSectionsIsReadAndOneOfNoneIsTheFullSuite()
    {
        Assert.Equal(["exit", "teams"], StartupOptions.Parse(["--terminal-smoke-test", "--data-dir", "d", "--report", "r.json", "--smoke-section", "teams,exit"]).SmokeSections);
        var full = StartupOptions.Parse(["--terminal-smoke-test", "--data-dir", "d", "--report", "r.json"]);
        Assert.Null(full.SmokeSections);
        Assert.Equal((true, Full("r.json")), (full.SmokeTest, full.ReportPath));
    }

    [Theory]
    // The value of another option is not an option, whatever it reads like.
    [InlineData("--agent --report notes.txt")]
    [InlineData("--terminal-smoke-test --agent --report notes.txt")]
    [InlineData("--terminal-smoke-test --data-dir --report notes.txt")]
    [InlineData("--terminal-smoke-test --smoke-section --report notes.txt")]
    [InlineData("--agent --terminal-smoke-test --report notes.txt --bogus")]
    // What follows an option that is not known may be its value.
    [InlineData("--terminal-smoke-test --bogus --report notes.txt")]
    // No smoke was asked for, or not yet.
    [InlineData("--report notes.txt --bogus")]
    [InlineData("--report notes.txt --smoke-section exit")]
    [InlineData("--restore-smoke-test --data-dir d --report notes.txt --smoke-section exit")]
    // The report's own value left out.
    [InlineData("--terminal-smoke-test --report --data-dir notes.txt")]
    [InlineData("--terminal-smoke-test --report")]
    public void ARefusalNamesNoFileThatWasNotReadAsTheReportOfASmoke(string line) => Assert.Null(Refused(line.Split(' ')).Report);

    [Theory]
    [InlineData("--terminal-smoke-test --data-dir d --report r.json --smoke-section bogus")]
    [InlineData("--report r.json --terminal-smoke-test --bogus")]
    [InlineData("--terminal-smoke-test --report r.json")]
    [InlineData("--terminal-smoke-test --report r.json --agent --report notes.txt")]
    public void ARefusedSmokeIsToldInTheReportItNamed(string line) => Assert.Equal(Full("r.json"), Refused(line.Split(' ')).Report);

    [Theory]
    [InlineData("--terminal-smoke-test --data-dir d --report r.json --smoke-section exit --quit")]
    [InlineData("--quit --terminal-smoke-test --data-dir d --report r.json --smoke-section exit")]
    [InlineData("--terminal-smoke-test --data-dir d --report r.json --smoke-section exit --restore-smoke-test")]
    [InlineData("--terminal-smoke-test --data-dir d --report r.json --smoke-section exit --measure-hidden-output")]
    [InlineData("--data-dir d --report r.json --smoke-section exit --measure-hidden-output")]
    public void SectionsGoWithNothingButTheSmoke(string line) => Assert.Contains("--smoke-section chooses sections of --terminal-smoke-test", Refused(line.Split(' ')).Message, StringComparison.Ordinal);

    [Theory]
    [InlineData("teams")]
    [InlineData("exit")]
    [InlineData("bogus")]
    public void SectionsAreGivenOnceSoThatNoneIsDropped(string second)
    {
        var (message, report) = Refused("--terminal-smoke-test", "--data-dir", "d", "--report", "r.json", "--smoke-section", "exit", "--smoke-section", second);
        Assert.Contains("given once", message, StringComparison.Ordinal);
        Assert.Equal(Full("r.json"), report);
    }

    [Fact]
    public void AReportThatCannotBeWrittenIsSaidAndNothingIsThrown()
    {
        var folder = Directory.CreateTempSubdirectory("sic-report-").FullName;
        try
        {
            var notes = Path.Combine(folder, "notes.txt");
            File.WriteAllText(notes, "mine");
            Assert.Null(StartupOptions.TryWriteReport(null, new { success = false }));
            // A folder in the file's place, and a file in its folder's.
            Assert.NotNull(StartupOptions.TryWriteReport(folder, new { success = false }));
            Assert.NotNull(StartupOptions.TryWriteReport(Path.Combine(notes, "r.json"), new { success = false }));
            Assert.Equal("mine", File.ReadAllText(notes));
            var report = Path.Combine(folder, "new", "r.json");
            Assert.Null(StartupOptions.TryWriteReport(report, new { success = false, error = "why" }));
            Assert.Contains("why", File.ReadAllText(report), StringComparison.Ordinal);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
