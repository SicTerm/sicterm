using System.Text.RegularExpressions;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>
/// Test-AppSmoke.ps1 and Publish-App.ps1 with -SmokeSection. No SicTerm runs: the application is a stand-in that notes what it was started with and hands in a report made beforehand.
/// All of one script's runs are in one PowerShell, since starting one takes far longer than they do.
/// </summary>
public sealed class SmokeScriptTests
{
    private const string BothPassed = """{"success":true,"scoped":true,"sections":["exit","teams"],"sectionResults":{"exit":true,"teams":true}}""";

    [Fact]
    public void AScopedRunPassesOnlyWithEverySectionAskedForAndNoOther()
    {
        (string? Asked, string Report, string Answer, string? Started)[] runs =
        [
            ("exit,teams", BothPassed, "ok", "exit,teams"),
            (" Teams , EXIT,exit", BothPassed, "ok", "exit,teams"),
            ("exit,teams", """{"success":true,"scoped":true,"sections":["exit"],"sectionResults":{"exit":true}}""", "'teams' were asked for and did not run", "exit,teams"),
            ("exit", BothPassed, "'teams' ran and were not asked for", "exit"),
            ("exit,teams", """{"success":true,"scoped":true,"sections":["exit","teams"],"sectionResults":{"exit":true}}""", "'teams' failed", "exit,teams"),
            ("exit,teams", """{"success":true,"scoped":true,"sections":["exit","teams"],"sectionResults":{"exit":true,"teams":false}}""", "'teams' failed", "exit,teams"),
            ("exit", """{"success":true,"sections":["exit"],"sectionResults":{"exit":true}}""", "did not report 'scoped'", "exit"),
            ("exit", """{"success":true,"scoped":true}""", "'exit' were asked for and did not run", "exit"),
            // Nothing asked for, or nothing the app has: not the full suite, and the application is not started.
            ("", BothPassed, "needs at least one section name", null),
            ("   ", BothPassed, "needs at least one section name", null),
            (" , ", BothPassed, "needs at least one section name", null),
            ("exit,bogus", BothPassed, "Unknown smoke section(s) 'bogus'", null),
            // Left out: the full suite, which a scoped report does not pass for.
            (null, BothPassed, "'terminalReady' failed", "")
        ];
        InScratch(folder =>
        {
            var lines = new List<string>();
            foreach (var (run, index) in runs.Select((run, index) => (run, index)))
            {
                var here = Directory.CreateDirectory(Path.Combine(folder, index.ToString())).FullName;
                File.WriteAllText(Path.Combine(here, "report.json"), run.Report);
                // Started with --terminal-smoke-test --data-dir <folder> --report <file> and the rest.
                File.WriteAllText(Path.Combine(here, "app.cmd"), "@echo off\r\n>\"%~dp0started.txt\" echo %*\r\ncopy /y \"%~dp0report.json\" \"%~5\" >nul\r\nexit /b 0\r\n");
                lines.Add(Attempt("& " + Quoted(RigExclusionTests.Repo("scripts", "Test-AppSmoke.ps1")) + " -ApplicationPath " + Quoted(Path.Combine(here, "app.cmd")) + " -ScratchRoot " + Quoted(Path.Combine(here, "s"))
                    + (run.Asked is null ? "" : " -SmokeSection " + Quoted(run.Asked))));
            }
            var answers = Answers(folder, lines);
            Assert.Equal(runs.Length, answers.Length);
            Assert.All(runs.Select((run, index) => (run, index)), item =>
            {
                Assert.Contains(item.run.Answer, answers[item.index], StringComparison.Ordinal);
                var started = Path.Combine(folder, item.index.ToString(), "started.txt");
                Assert.Equal(item.run.Started is not null, File.Exists(started));
                if (item.run.Started is { } sections) Assert.Equal(sections, Regex.Match(File.ReadAllText(started), @"--smoke-section (\S+)").Groups[1].Value);
            });
        });
    }

    [Fact]
    public void PublishRefusesBeforeItBuildsAndPassesSectionsOnOnlyWhenGiven()
    {
        InScratch(folder =>
        {
            var publish = RigExclusionTests.Repo("scripts", "Publish-App.ps1");
            var source = File.ReadAllText(publish).ReplaceLineEndings("\n");
            // Its parameters, its reading of them and its last step, over a Test-AppSmoke.ps1 that says what it was given: what lies between builds and publishes.
            var head = source[..source.IndexOf("$default = ", StringComparison.Ordinal)];
            var smoke = Regex.Match(source, @"(?m)^if \(\$Smoke\) \{\n(?s:.*?)^\}\n").Value;
            Assert.Contains("Test-AppSmoke.ps1", smoke, StringComparison.Ordinal);
            var scripts = Directory.CreateDirectory(Path.Combine(folder, "scripts")).FullName;
            var list = Directory.CreateDirectory(Path.Combine(folder, "src", "Sic.Core", "Shell")).FullName;
            File.Copy(RigExclusionTests.Repo("src", "Sic.Core", "Shell", "SmokeSections.cs"), Path.Combine(list, "SmokeSections.cs"));
            File.Copy(RigExclusionTests.Repo("scripts", "SmokeSections.ps1"), Path.Combine(scripts, "SmokeSections.ps1"));
            File.WriteAllText(Path.Combine(scripts, "Publish-App.ps1"), head + "$target = 'built'\n" + smoke);
            File.WriteAllText(Path.Combine(scripts, "Test-AppSmoke.ps1"),
                "param($ApplicationPath, $ScratchRoot, [switch]$SkipIdentity, [string]$SmokeSection)\nthrow \"given=$($PSBoundParameters.ContainsKey('SmokeSection')) sections=[$SmokeSection]\"\n");
            var cut = "& " + Quoted(Path.Combine(scripts, "Publish-App.ps1"));
            var answers = Answers(folder,
            [
                Attempt(cut + " -Smoke"), Attempt(cut + " -Smoke -SmokeSection 'Teams, exit'"), Attempt(cut + " -Smoke -SmokeSection ''"), Attempt(cut + " -Smoke -SmokeSection '  '"),
                Attempt(cut + " -Smoke -SmokeSection 'tems'"), Attempt(cut + " -SmokeSection 'exit'"), Attempt(cut + " -SmokeSection ''")
            ]);
            Assert.Equal(["refused: given=False sections=[]", "refused: given=True sections=[exit,teams]"], answers.Take(2));
            Assert.Contains("needs at least one section name", answers[2], StringComparison.Ordinal);
            Assert.Contains("needs at least one section name", answers[3], StringComparison.Ordinal);
            Assert.Contains("Unknown smoke section(s) 'tems'. Valid sections: " + Sic.Core.Shell.SmokeSections.Valid, answers[4], StringComparison.Ordinal);
            Assert.All(answers[5..], answer => Assert.Contains("needs -Smoke", answer, StringComparison.Ordinal));
        });
    }

    private static string Quoted(string text) => "'" + text.Replace("'", "''") + "'";

    private static string Attempt(string command) => "try { $null = " + command + " 6>$null; 'ANSWER ok' } catch { 'ANSWER refused: ' + $_.Exception.Message }";

    private static string[] Answers(string folder, IReadOnlyList<string> lines)
    {
        var file = Path.Combine(folder, "runs.ps1");
        File.WriteAllLines(file, lines);
        var (exit, output) = RigExclusionTests.RunPowerShell(file, []);
        Assert.True(exit == 0, output);
        return [.. output.Split('\n', StringSplitOptions.TrimEntries).Where(line => line.StartsWith("ANSWER ", StringComparison.Ordinal)).Select(line => line["ANSWER ".Length..])];
    }

    private static void InScratch(Action<string> test)
    {
        var folder = Directory.CreateTempSubdirectory("sic-smoke-script-").FullName;
        try { test(folder); }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
