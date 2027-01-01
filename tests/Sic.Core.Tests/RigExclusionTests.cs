using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Sic.Core.Shell;
using Sic.Core.Teams;
using Sic.Rig;
using Sic.RigDriver;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>
/// The isolated live test rig: its rules (the pipe name, reparse points, the scratch boundary, tool allowlists), and the guards
/// that keep it out of every release: Sic.App compiles it only with -p:SicTermTestRig=true, sic.exe and Sic.Core never hold it,
/// and scripts\Build-Release.ps1 runs scripts\Test-RigExclusion.ps1 before and after the publish whatever its switches.
/// </summary>
public sealed class RigExclusionTests
{
    private static readonly string[] Markers = ["SICTERM_TEST_RIG", "--rig-pipe", "--rig-workspace", ".sicterm-rig-workspace", "sic-rig-", "MainWindow.Rig"];

    [Fact]
    public void SendInput_PressesTheEnterKey_SoThatItCountsAsTheUsers()
    {
        // A carriage return no key sent is not taken for the user's Enter (src/terminal/input.ts), and their message would be nobody's.
        var rig = File.ReadAllText(Repo("src", "Sic.App", "MainWindow.Rig.cs"));
        Assert.Equal(2, Regex.Count(rig, Regex.Escape("terminal.PressKeyAsync(\"Enter\")")));
        Assert.DoesNotContain("SendFromRendererAsync(\"\\r\")", rig);
    }

    [Fact]
    public void TheRigNeverClearsBriefsInADistribution_WhereOtherSicTermsHaveTheirs()
    {
        var teams = File.ReadAllText(Repo("src", "Sic.App", "MainWindow.WslTeams.cs"));
        Assert.Single(Regex.Matches(teams, "PruneBriefsAsync"));
        Assert.Matches(new Regex(@"#if !SICTERM_TEST_RIG\r?\n(?:(?!#endif).)*PruneBriefsAsync(?:(?!#if).)*?#endif", RegexOptions.Singleline), teams);
        foreach (var file in Directory.EnumerateFiles(Repo("src", "Sic.App"), "MainWindow*.cs", SearchOption.TopDirectoryOnly).Where(file => !file.EndsWith("MainWindow.WslTeams.cs", StringComparison.Ordinal)))
            Assert.DoesNotContain("PruneBriefsAsync", File.ReadAllText(file));
    }

    /// <summary>A pane never shown has no page: the calls that read or type show it first.</summary>
    [Fact]
    public void TheRigShowsAPaneBeforeItReadsItsScreenOrTypesIntoIt()
    {
        var rig = File.ReadAllText(Repo("src", "Sic.App", "MainWindow.Rig.cs"));
        foreach (var (call, show, page) in new[]
        {
            ("RigReadScreenAsync(JsonObject", "await RigShowAsync(pane, terminal)", "ReadScreenAsync()"),
            ("RigSendInputAsync(JsonObject", "await RigShowAsync(pane, terminal, typing: true)", "RigSubmitAsync(pane")
        })
        {
            var body = rig[rig.IndexOf("Task<JsonNode?> " + call, StringComparison.Ordinal)..];
            Assert.InRange(body.IndexOf(show, StringComparison.Ordinal), 0, body.IndexOf(page, StringComparison.Ordinal));
        }
    }

    // ---- send_input's until_working ----

    /// <summary>What a run of <see cref="RigEnter"/> typed and pressed, with a report made at the point named: before, typing, pause, or after press n.</summary>
    private static async Task<(string Outcome, int Presses, int Typed)> SubmitAsync(string? at = null, string state = "Working", Func<int, bool>? running = null)
    {
        int typed = 0, pressed = 0;
        var submit = new RigEnter(() => running?.Invoke(pressed) ?? true);
        void When(string point) { if (point == at) submit.Reported(state); }
        When("before");
        var quick = TimeSpan.FromMilliseconds(20);
        var (outcome, presses) = await submit.SubmitAsync(() => { typed++; When("typing"); return Task.CompletedTask; },
            async () => { pressed++; await Task.Yield(); When("press " + pressed); }, quick, quick, retries: 2, quick);
        Assert.Equal(pressed, presses);
        return (outcome, presses, typed);
    }

    [Fact]
    public async Task UntilWorking_PressesEnterAgainOnlyWhileTheAgentIsSilent()
    {
        Assert.Equal((RigEnter.Working, 1, 1), await SubmitAsync("press 1"));
        Assert.Equal((RigEnter.Working, 2, 1), await SubmitAsync("press 2"));
        Assert.Equal((RigEnter.Working, 3, 1), await SubmitAsync("press 3"));
        Assert.Equal((RigEnter.Silent, 3, 1), await SubmitAsync());
        // Rest is no sign that the text was taken.
        Assert.Equal((RigEnter.Silent, 3, 1), await SubmitAsync("press 1", "Idle"));
        Assert.Equal((RigEnter.Stopped, 1, 1), await SubmitAsync(running: pressed => pressed == 0));
    }

    [Theory]
    [InlineData("Working")]
    [InlineData("Blocked")]
    [InlineData("Error")]
    public async Task UntilWorking_NeverPressesEnterOnceAPromptWorkOrAnErrorIsReported(string state)
    {
        // Already so before typing: nothing is typed either. Come up while typing: the text stays, and no Enter follows it.
        Assert.Equal((RigEnter.NotAtRest, 0, 0), await SubmitAsync("before", state));
        Assert.Equal((RigEnter.NotAtRest, 0, 1), await SubmitAsync("typing", state));
        // After an Enter: no second one, which could answer it.
        Assert.Equal((state.ToLowerInvariant(), 1, 1), await SubmitAsync("press 1", state));
    }

    [Theory]
    [InlineData("{}", true)]
    [InlineData("{\"until_working\":false}", true)]
    [InlineData("{\"enter\":true,\"until_working\":true}", true)]
    [InlineData("{\"until_working\":true}", false)]
    [InlineData("{\"enter\":false,\"until_working\":true}", false)]
    [InlineData("{\"enter\":true,\"until_working\":null}", false)]
    [InlineData("{\"enter\":true,\"until_working\":\"true\"}", false)]
    [InlineData("{\"enter\":true,\"until_working\":1}", false)]
    public void UntilWorking_IsTrueOrFalse_NeverNull_AndNeedsEnter(string step, bool runs) =>
        Assert.Equal(runs, RigDriverRules.CheckUntilWorking(System.Text.Json.Nodes.JsonNode.Parse(step)!.AsObject()) is null);

    // ---- the pipe name ----

    [Fact]
    public void NewPipeNamesAreValidAndDistinct()
    {
        var names = Enumerable.Range(0, 200).Select(_ => RigRules.NewPipeName()).ToList();
        Assert.All(names, name => Assert.True(RigRules.IsValidPipeName(name), name));
        Assert.All(names, name => Assert.Matches("^sic-rig-[0-9a-f]{32}$", name));
        Assert.Equal(names.Count, names.Distinct(StringComparer.Ordinal).Count());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("sic-rig-")]
    [InlineData("sic-rig-0123456789abcdef0123456789abcde")]     // 31 digits
    [InlineData("sic-rig-0123456789abcdef0123456789abcdef0")]   // 33 digits
    [InlineData("sic-rig-0123456789ABCDEF0123456789ABCDEF")]    // upper case
    [InlineData("sic-rig-0123456789abcdef0123456789abcdeg")]    // not hex
    [InlineData("SIC-RIG-0123456789abcdef0123456789abcdef")]
    [InlineData("sicterm-0123456789abcdef0123456789abcdef")]    // SicTerm's own team pipe prefix
    [InlineData(" sic-rig-0123456789abcdef0123456789abcdef")]
    [InlineData("sic-rig-0123456789abcdef0123456789abcdef\n")]  // a regex's $ would let this through
    [InlineData("sic-rig-0123456789abcdef0123456789abcdef ")]
    [InlineData("..\\sic-rig-0123456789abcdef0123456789abcdef")]
    public void MalformedPipeNamesAreRefused(string? name) => Assert.False(RigRules.IsValidPipeName(name));

    [Fact]
    public void ThePipeNameIsRedactedFromTheLoggedCommandLine()
    {
        var name = RigRules.NewPipeName();
        var logged = RigRules.Redact(["--data-dir", @"C:\scratch\data", "--rig-pipe", name]);
        Assert.DoesNotContain(name, logged);
        Assert.Equal(["--data-dir", @"C:\scratch\data", "--rig-pipe", "(rig pipe)"], logged);
    }

    // ---- reparse points and the scratch boundary ----

    [Fact]
    public void AJunctionAtOrAboveAFolderIsFound()
    {
        var root = Path.Combine(Path.GetTempPath(), "sic-rig-test-" + Guid.NewGuid().ToString("N"));
        var target = Path.Combine(root, "target");
        var link = Path.Combine(root, "link");
        Directory.CreateDirectory(Path.Combine(target, "data"));
        try
        {
            Assert.Null(RigRules.FindReparsePoint(Path.Combine(target, "data")));
            // A junction needs no administrator or Developer Mode, unlike a symbolic link.
            var mklink = Process.Start(new ProcessStartInfo("cmd.exe", ["/d", "/c", "mklink", "/J", link, target]) { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true })!;
            mklink.StandardOutput.ReadToEnd();
            mklink.WaitForExit();
            Assert.Equal(0, mklink.ExitCode);
            Assert.Equal(link, RigRules.FindReparsePoint(link));
            // The data folder seen through the junction, and a folder that does not exist yet under it.
            Assert.Equal(link, RigRules.FindReparsePoint(Path.Combine(link, "data")));
            Assert.Equal(link, RigRules.FindReparsePoint(Path.Combine(link, "data", "not-yet")));
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void InsideMeansTheFolderItselfOrBelowItNeverASiblingThatSharesItsPrefix()
    {
        var root = Path.Combine(Path.GetTempPath(), "rig-scratch");
        Assert.True(RigRules.IsInside(root, root));
        Assert.True(RigRules.IsInside(root, root + Path.DirectorySeparatorChar));
        Assert.True(RigRules.IsInside(root, Path.Combine(root, "workspace", "repo")));
        Assert.True(RigRules.IsInside(root, Path.Combine(root.ToUpperInvariant(), "temp")));
        Assert.False(RigRules.IsInside(root, root + "2"));
        Assert.False(RigRules.IsInside(root, Path.Combine(root, "..", "elsewhere")));
        Assert.False(RigRules.IsInside(Path.Combine(root, "workspace"), root));
    }

    // ---- tool allowlists ----

    [Theory]
    [InlineData("*")]
    [InlineData("spawn*")]
    [InlineData("mcp__sicterm__*")]
    [InlineData("s?awn")]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("Bash")]
    [InlineData("mcp__other__spawn")]
    [InlineData("SPAWN")]
    public void AnAllowlistWithAWildcardOrANonDelegationToolIsRefused(string tool)
    {
        Assert.NotNull(RigRules.CheckToolAllowlist(["spawn", tool]));
        Assert.NotNull(RigRules.CheckToolAllowlist([tool]));
    }

    [Fact]
    public void AnAllowlistOfExplicitDelegationToolsIsAccepted()
    {
        Assert.Null(RigRules.CheckToolAllowlist(null));
        Assert.Null(RigRules.CheckToolAllowlist(["spawn", "wait", "send", "close", "ls"]));
        Assert.Null(RigRules.CheckToolAllowlist(["mcp__sicterm__spawn", "mcp__sicterm__wait"]));
        Assert.Null(RigRules.CheckToolAllowlist([.. RigRules.DelegationTools]));
        Assert.NotNull(RigRules.CheckToolAllowlist([]));
        Assert.NotNull(RigRules.CheckToolAllowlist([null]));
    }

    [Fact]
    public void TheDriverScrubsEveryVariableSicTermItselfClearsAtLaunch()
    {
        foreach (var name in TeamVariables.Inherited) Assert.Contains(name, RigRules.ScrubbedVariables);
        foreach (var name in new[] { "SIC_PANE", "SIC_PIPE", "SIC_TOKEN", "SIC_DATA", "CLAUDE_CODE_SUBAGENT", "CLAUDECODE", "CLAUDE_CODE_ENTRYPOINT" })
            Assert.Contains(name, RigRules.ScrubbedVariables);
    }

    // ---- the launch: never production data, always the scratch layout ----

    [Fact]
    public void TheRigNeverRunsOnSicTermsOwnOrLegacyDataFolder()
    {
        var local = Path.Combine(Path.GetTempPath(), "rig-local-" + Guid.NewGuid().ToString("N"));
        var os = Path.Combine(local, "Temp");
        foreach (var name in new[] { "SuperIntelligentChat", "CommandCentral" })
        {
            var production = Path.Combine(local, name);
            // The case the old check let through: %LOCALAPPDATA%\Temp lies inside the production folder's parent.
            Assert.NotNull(RigRules.CheckRigLaunch(production, os, os, local));
            Assert.NotNull(RigRules.CheckRigLaunch(production.ToUpperInvariant() + Path.DirectorySeparatorChar, os, os, local));
            Assert.NotNull(RigRules.CheckRigLaunch(Path.Combine(production, "data"), Path.Combine(production, "temp"), Path.Combine(production, "temp"), local));
        }
        // Above the production folder: the data folder would hold it.
        Assert.NotNull(RigRules.CheckRigLaunch(local, os, os, local));
    }

    [Fact]
    public void TheRigNeedsADataFolderNamedDataWithTempAndTmpBothItsSiblingTemp()
    {
        var local = Path.Combine(Path.GetTempPath(), "rig-local-" + Guid.NewGuid().ToString("N"));
        var scratch = Path.Combine(Path.GetTempPath(), "rig-scratch-" + Guid.NewGuid().ToString("N"));
        var data = Path.Combine(scratch, "data");
        var temp = Path.Combine(scratch, "temp");
        Assert.Null(RigRules.CheckRigLaunch(data, temp, temp, local));
        Assert.Null(RigRules.CheckRigLaunch(data + Path.DirectorySeparatorChar, temp.ToUpperInvariant(), temp + Path.DirectorySeparatorChar, local));
        Assert.NotNull(RigRules.CheckRigLaunch(Path.Combine(scratch, "state"), Path.Combine(scratch, "temp"), Path.Combine(scratch, "temp"), local));
        Assert.NotNull(RigRules.CheckRigLaunch(data, Path.GetTempPath(), temp, local));          // TEMP the OS default
        Assert.NotNull(RigRules.CheckRigLaunch(data, temp, Path.GetTempPath(), local));          // TMP the OS default
        Assert.NotNull(RigRules.CheckRigLaunch(data, temp, null, local));
        Assert.NotNull(RigRules.CheckRigLaunch(data, "", temp, local));
        Assert.NotNull(RigRules.CheckRigLaunch(data, Path.Combine(temp, "deeper"), temp, local)); // inside, but not the folder itself
        Assert.NotNull(RigRules.CheckRigLaunch(data, Path.Combine(scratch, "data", "temp"), temp, local));
    }

    [Fact]
    public void TheRigNeverTakesLocalAppDataItselfOrTheSystemTempAsItsScratchFolder()
    {
        var local = Path.Combine(Path.GetTempPath(), "rig-local-" + Guid.NewGuid().ToString("N"));
        var systemTemp = Path.Combine(local, "Temp");
        // %LOCALAPPDATA%\data: its scratch folder would be %LOCALAPPDATA%, whose temp is the system's and which holds SicTerm's own data.
        Assert.NotNull(RigRules.CheckRigLaunch(Path.Combine(local, "data"), systemTemp, systemTemp, local));
        Assert.NotNull(RigRules.CheckRigLaunch(Path.Combine(local, "data"), systemTemp.ToLowerInvariant() + Path.DirectorySeparatorChar, systemTemp, local));
        // Above %LOCALAPPDATA%, and a scratch folder inside or holding SicTerm's own folders.
        var above = Path.GetDirectoryName(local)!;
        Assert.NotNull(RigRules.CheckRigLaunch(Path.Combine(above, "data"), Path.Combine(above, "temp"), Path.Combine(above, "temp"), local));
        foreach (var name in new[] { "SuperIntelligentChat", "CommandCentral" })
        {
            var inside = Path.Combine(local, name, "rig");
            Assert.NotNull(RigRules.CheckRigLaunch(Path.Combine(inside, "data"), Path.Combine(inside, "temp"), Path.Combine(inside, "temp"), local));
        }
        // Refused for the scratch folder (it holds SicTerm's own folders) before TEMP is looked at; the system TEMP check is a second line.
        Assert.Contains("scratch folder", RigRules.CheckRigLaunch(Path.Combine(local, "data"), systemTemp, systemTemp, local) ?? "");
        // A run folder somewhere under the system temp, as the driver makes them, is fine.
        var run = Path.Combine(systemTemp, "rig-scratch", "run-1");
        Assert.Null(RigRules.CheckRigLaunch(Path.Combine(run, "data"), Path.Combine(run, "temp"), Path.Combine(run, "temp"), local));
        // The panes' own check, independent of the launch's.
        var rig = File.ReadAllText(Repo("src", "Sic.App", "MainWindow.Rig.cs"));
        Assert.Contains("foreach (var production in RigRules.ProtectedFolders(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)))", rig);
        Assert.Contains("if (RigRules.Overlaps(production, full)) throw new RigError(\"bad_folder\"", rig);
    }

    // ---- deadlines ----

    [Fact]
    public async Task APollStillOutWhenTheStepsBudgetEndsIsCancelledNotWaitedOn()
    {
        var clock = Stopwatch.StartNew();
        CancellationToken seen = default;
        var met = await RigDriverRules.PollAsync(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(20), async due =>
        {
            seen = due;
            await Task.Delay(Timeout.Infinite, due);   // a call that never answers on its own
            return true;
        }, CancellationToken.None);
        Assert.False(met);
        Assert.True(seen.IsCancellationRequested);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), clock.Elapsed.ToString());
    }

    [Fact]
    public async Task AResultThatComesBackAfterTheBudgetIsNotAccepted()
    {
        // The work ignores its token and answers yes, late: the answer is refused.
        Assert.False(await RigDriverRules.PollAsync(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(20), async _ =>
        {
            await Task.Delay(400);
            return true;
        }, CancellationToken.None));
        Assert.True(await RigDriverRules.PollAsync(TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(20), _ => Task.FromResult(true), CancellationToken.None));
        var polls = 0;
        Assert.True(await RigDriverRules.PollAsync(TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(10), _ => Task.FromResult(++polls >= 3), CancellationToken.None));
        Assert.Equal(3, polls);
    }

    [Fact]
    public async Task TheRunsWallClockEndsAPollAsTheRunsTimeoutWhateverTheStepsBudget()
    {
        using var wallClock = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        CancellationToken seen = default;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RigDriverRules.PollAsync(TimeSpan.FromMinutes(10), TimeSpan.FromMilliseconds(20), async due =>
        {
            seen = due;
            await Task.Delay(Timeout.Infinite, due);
            return true;
        }, wallClock.Token));
        Assert.True(seen.IsCancellationRequested);
        // A late yes after the wall clock ran out, from work that ignores its token, is refused the same way.
        using var shortClock = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RigDriverRules.PollAsync(TimeSpan.FromMinutes(10), TimeSpan.FromMilliseconds(20), async _ =>
        {
            await Task.Delay(400);
            return true;
        }, shortClock.Token));
    }

    [Fact]
    public void APassNeedsTheTreeToEndWithinTheRunsWallClock()
    {
        var program = File.ReadAllText(Repo("tests", "Sic.RigDriver", "Program.cs")).ReplaceLineEndings("\n");
        var pass = program.IndexOf("? await process.WaitForTreeAsync(TimeSpan.FromSeconds(15), wallClock.Token)", StringComparison.Ordinal);
        var failed = program.IndexOf(": await process.WaitForTreeAsync(TimeSpan.FromSeconds(2), CancellationToken.None);", StringComparison.Ordinal);
        var check = program.IndexOf("if (_status == RigRules.Pass && wallClock.IsCancellationRequested) Fail(RigRules.Timeout,", StringComparison.Ordinal);
        Assert.True(pass > 0 && failed > pass && check > failed, "the tree wait on a pass is bounded by the wall clock and checked against it");
        Assert.True(check < program.IndexOf("[\"leftover_processes\"]", StringComparison.Ordinal));
        // Every wait polls through PollAsync, with the step's own token handed to the calls it makes.
        Assert.DoesNotContain("async () =>\n                (await client.CallAsync(\"list_panes\"", program);
        Assert.Equal(5, Regex.Matches(program, @"await WaitForAsync\([^\n]*, async due =>").Count);
        Assert.Contains("if (!await RigDriverRules.PollAsync(budget, Poll, done, stop))", program);
    }

    [Fact]
    public void TheRigRefusesAJunctionAtOrAboveItsDataTempOrTmp()
    {
        var local = Path.Combine(Path.GetTempPath(), "rig-local-" + Guid.NewGuid().ToString("N"));
        var root = Path.Combine(Path.GetTempPath(), "sic-rig-test-" + Guid.NewGuid().ToString("N"));
        var real = Path.Combine(root, "real");
        var link = Path.Combine(root, "scratch");
        Directory.CreateDirectory(Path.Combine(real, "temp"));
        try
        {
            Junction(link, real);
            Assert.NotNull(RigRules.CheckRigLaunch(Path.Combine(link, "data"), Path.Combine(link, "temp"), Path.Combine(link, "temp"), local));
            Assert.Null(RigRules.CheckRigLaunch(Path.Combine(real, "data"), Path.Combine(real, "temp"), Path.Combine(real, "temp"), local));
            // TEMP alone through a junction inside the scratch folder.
            Directory.Delete(Path.Combine(real, "temp"));
            Junction(Path.Combine(real, "temp"), Path.Combine(root, "elsewhere"));
            Assert.NotNull(RigRules.CheckRigLaunch(Path.Combine(real, "data"), Path.Combine(real, "temp"), Path.Combine(real, "temp"), local));
        }
        finally
        {
            foreach (var junction in new[] { link, Path.Combine(real, "temp") }) if (Directory.Exists(junction) && (File.GetAttributes(junction) & FileAttributes.ReparsePoint) != 0) Directory.Delete(junction);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TheDriverRefusesAScratchRootUnderAJunctionBeforeCreatingAnything()
    {
        var root = Path.Combine(Path.GetTempPath(), "sic-rig-test-" + Guid.NewGuid().ToString("N"));
        var real = Path.Combine(root, "real");
        var link = Path.Combine(root, "link");
        Directory.CreateDirectory(real);
        try
        {
            Junction(link, real);
            Assert.Throws<InvalidOperationException>(() => RigDriverRules.CreateScratch(Path.Combine(link, "not", "yet")));
            Assert.Empty(Directory.EnumerateFileSystemEntries(real));
            var run = RigDriverRules.CreateScratch(Path.Combine(real, "scratch"), true, out var id);
            foreach (var name in new[] { "data", "workspace", "temp" }) Assert.True(Directory.Exists(Path.Combine(run, name)));
            // The id read from the handle that made the run folder is that folder's.
            Assert.Equal(RigWorkspace.FolderId(run), id);
            Assert.Null(RigRules.CheckRigLaunch(Path.Combine(run, "data"), Path.Combine(run, "temp"), Path.Combine(run, "temp"), Path.Combine(root, "local")));
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
            Directory.Delete(root, recursive: true);
        }
    }

    // ---- the shared workspace (--workspace, --rig-workspace) ----

    [Theory]
    [InlineData(@"\\server\share\workspace")]
    [InlineData(@"\\?\C:\rig\workspace")]
    [InlineData(@"\\.\C:\rig\workspace")]
    [InlineData(@"//server/share/workspace")]
    [InlineData(@"C:\rig\work*")]
    [InlineData(@"C:\rig\work?pace")]
    [InlineData(@"C:\rig\[workspace]")]
    [InlineData(@"C:\rig\workspace.")]
    [InlineData(@"C:\rig\workspace ")]
    [InlineData(@"C:\rig.\workspace")]
    [InlineData(@" C:\rig\workspace")]
    [InlineData(@"rig\workspace")]
    [InlineData(@"C:rig\workspace")]
    [InlineData(@"C:\rig\workspace:stream")]
    [InlineData("C:\\rig\\work\0space")]
    [InlineData("C:\\rig\\work\u00ADspace")]
    [InlineData("C:\\rig\\work\tspace")]
    [InlineData(@"C:\rig\work|space")]
    [InlineData("")]
    public void AWorkspacePathWindowsWouldReadOtherwiseIsRefused(string given)
    {
        Assert.Throws<ArgumentException>(() => RigRules.ResolveSafePath(given, "The workspace"));
        var root = Path.Combine(Path.GetTempPath(), "sic-rig-ws-" + Guid.NewGuid().ToString("N"));
        Assert.NotNull(RigRules.CheckRigWorkspace(given, Path.Combine(root, "local"), Path.Combine(root, "profile"), [], [], requireMarker: false, out _));
    }

    [Fact]
    public void AWorkspaceIsResolvedToItsNameOnDiskAndAnEightDotThreeNameIsRefused()
    {
        var root = Path.Combine(Path.GetTempPath(), "sic-rig-ws-" + Guid.NewGuid().ToString("N"));
        var real = Path.Combine(root, "A Long Workspace Folder Name");
        Directory.CreateDirectory(real);
        try
        {
            // Case as the disk has it; a part not there yet is kept as given.
            var resolved = RigRules.ResolveSafePath(Path.Combine(root, "a long workspace folder NAME", "new"), "The workspace");
            Assert.Equal(Path.Combine(real, "new"), resolved, ignoreCase: true);
            Assert.EndsWith(@"\A Long Workspace Folder Name\new", resolved, StringComparison.Ordinal);
            var shortName = ShortPath(real);
            if (string.Equals(shortName, real, StringComparison.OrdinalIgnoreCase)) return;   // 8.3 names are off on this volume
            var refused = Assert.Throws<ArgumentException>(() => RigRules.ResolveSafePath(Path.Combine(shortName, "new"), "The workspace"));
            Assert.Contains("8.3", refused.Message);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void AWorkspaceIsNeverARootSicTermsOwnFolderTheProfileLocalAppDataOrTheTempRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "sic-rig-ws-" + Guid.NewGuid().ToString("N"));
        var local = Path.Combine(root, "profile", "AppData", "Local");
        var profile = Path.Combine(root, "profile");
        var temp = Path.Combine(local, "Temp");
        var scratch = Path.Combine(temp, "SicTerm-RigScratch");
        var app = Path.Combine(root, "repo", "artifacts", "SicTerm-rig");
        var repo = Path.Combine(root, "repo");
        Directory.CreateDirectory(temp);
        try
        {
            (string, string?)[] apart = [("--scratch-root", scratch), ("--app's folder", app), ("the repository", repo)];
            string? Check(string workspace) => RigRules.CheckRigWorkspace(workspace, local, profile, [temp], apart, requireMarker: false, out _);
            Assert.NotNull(Check(Path.GetPathRoot(root)!));
            foreach (var refused in new[]
            {
                profile, root, local, temp,                                                   // the roots themselves, or above them
                Path.Combine(local, "SuperIntelligentChat"), Path.Combine(local, "SuperIntelligentChat", "rig"),
                Path.Combine(local, "CommandCentral", "rig"), Path.Combine(local, "SicTerm"), Path.Combine(local, "SicTerm", "current"),
                Path.Combine(profile, ".gemini"), Path.Combine(profile, ".gemini", "antigravity"),
                scratch, Path.Combine(scratch, "run-1", "workspace"),                         // the scratch root, or inside it
                repo, Path.Combine(repo, "workspace"), app, Path.Combine(app, "workspace")    // the repository and the app's folder
            })
                Assert.True(Check(refused) is not null, refused + " was accepted as a workspace.");
            // A dedicated folder inside the system temp, or inside the profile, is fine; so is one beside the scratch root.
            Assert.Null(Check(Path.Combine(temp, "SicTerm-RigWorkspace")));
            Assert.Null(Check(Path.Combine(profile, "RigWorkspace")));
            // The app's own launch check: never overlapping the run's data or scratch folder.
            var run = Path.Combine(scratch, "run-1");
            Assert.NotNull(RigRules.CheckRigWorkspace(run, local, profile, [temp], [("the data folder", Path.Combine(run, "data")), ("the run's scratch folder", run)], requireMarker: false, out _));
            Assert.NotNull(RigRules.CheckRigWorkspace(Path.Combine(run, "data", "w"), local, profile, [temp], [("the data folder", Path.Combine(run, "data"))], requireMarker: false, out _));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void TheRigBuildTakesAWorkspaceOnlyWhenItHoldsThePlainMarkerFile()
    {
        var root = Path.Combine(Path.GetTempPath(), "sic-rig-ws-" + Guid.NewGuid().ToString("N"));
        var local = Path.Combine(root, "local");
        var profile = Path.Combine(root, "profile");
        var workspace = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workspace);
        try
        {
            string? Check() => RigRules.CheckRigWorkspace(workspace, local, profile, [], [], requireMarker: true, out _);
            Assert.Contains(RigRules.WorkspaceMarker, Check() ?? "");
            Assert.NotNull(RigRules.CheckRigWorkspace(Path.Combine(root, "missing"), local, profile, [], [], requireMarker: true, out _));
            Directory.CreateDirectory(Path.Combine(workspace, RigRules.WorkspaceMarker));
            Assert.NotNull(Check());
            Directory.Delete(Path.Combine(workspace, RigRules.WorkspaceMarker));
            File.WriteAllText(Path.Combine(workspace, RigRules.WorkspaceMarker), "");
            Assert.Null(Check());
            Assert.Null(RigRules.CheckRigWorkspace(workspace, local, profile, [], [], requireMarker: true, out var resolved));
            Assert.Equal(workspace, resolved, ignoreCase: true);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void TheDriverMakesAndMarksANewOrEmptyWorkspaceAndRefusesOneThatHoldsFilesButNoMarker()
    {
        var root = Path.Combine(Path.GetTempPath(), "sic-rig-ws-" + Guid.NewGuid().ToString("N"));
        var marker = (string folder) => Path.Combine(folder, RigRules.WorkspaceMarker);
        try
        {
            // New: made and marked.
            var fresh = Path.Combine(root, "fresh", "workspace");
            Assert.Null(RigDriverRules.CheckWorkspaceOwnership(fresh));
            RigDriverRules.PrepareWorkspace(fresh).Dispose();
            Assert.True(File.Exists(marker(fresh)));
            Assert.Single(Directory.EnumerateFileSystemEntries(fresh));
            // Empty: marked.
            var empty = Path.Combine(root, "empty");
            Directory.CreateDirectory(empty);
            RigDriverRules.PrepareWorkspace(empty).Dispose();
            Assert.True(File.Exists(marker(empty)));
            // Holding files and no marker: someone else's, refused, and nothing in it touched.
            var theirs = Path.Combine(root, "theirs");
            Directory.CreateDirectory(Path.Combine(theirs, "src"));
            File.WriteAllText(Path.Combine(theirs, "notes.txt"), "keep me");
            Assert.NotNull(RigDriverRules.CheckWorkspaceOwnership(theirs));
            Assert.Throws<InvalidOperationException>(() => RigDriverRules.PrepareWorkspace(theirs));
            Assert.Throws<InvalidOperationException>(() => RigWorkspace.Open(theirs));
            Assert.Equal("keep me", File.ReadAllText(Path.Combine(theirs, "notes.txt")));
            Assert.True(Directory.Exists(Path.Combine(theirs, "src")));
            Assert.False(File.Exists(marker(theirs)));
            // A marker that is a folder is no marker.
            var fake = Path.Combine(root, "fake");
            Directory.CreateDirectory(marker(fake));
            File.WriteAllText(Path.Combine(fake, "notes.txt"), "keep me");
            Assert.NotNull(RigDriverRules.CheckWorkspaceOwnership(fake));
            Assert.ThrowsAny<Exception>(() => RigDriverRules.PrepareWorkspace(fake));
            Assert.True(File.Exists(Path.Combine(fake, "notes.txt")));
            // A file where the folder should be.
            var file = Path.Combine(root, "file");
            File.WriteAllText(file, "");
            Assert.NotNull(RigDriverRules.CheckWorkspaceOwnership(file));
            Assert.Throws<InvalidOperationException>(() => RigDriverRules.PrepareWorkspace(file));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void ClearingAMarkedWorkspaceRemovesEverythingButTheMarkerAndKeepsTheFolder()
    {
        var root = Path.Combine(Path.GetTempPath(), "sic-rig-ws-" + Guid.NewGuid().ToString("N"));
        var workspace = Path.Combine(root, "workspace");
        try
        {
            RigDriverRules.PrepareWorkspace(workspace).Dispose();
            var marker = Path.Combine(workspace, RigRules.WorkspaceMarker);
            var markerText = File.ReadAllText(marker);
            // What a run leaves: files, a hidden file, an empty folder, and a git repository's read-only objects deep down.
            File.WriteAllText(Path.Combine(workspace, "answer.txt"), "PONG");
            var hidden = Path.Combine(workspace, ".hidden");
            File.WriteAllText(hidden, "");
            File.SetAttributes(hidden, FileAttributes.Hidden);
            Directory.CreateDirectory(Path.Combine(workspace, "empty"));
            var deep = Path.Combine(workspace, "repo", ".git", "objects", "ab");
            Directory.CreateDirectory(deep);
            var readOnly = Path.Combine(deep, "cdef");
            File.WriteAllText(readOnly, "object");
            File.SetAttributes(readOnly, FileAttributes.ReadOnly);
            File.SetAttributes(Path.Combine(workspace, "empty"), FileAttributes.ReadOnly | FileAttributes.Directory);
            // The next run's preparation clears it, as the teardown's Clear does.
            using (var lease = RigDriverRules.PrepareWorkspace(workspace))
            {
                Assert.True(Directory.Exists(workspace));
                Assert.Equal([marker], Directory.EnumerateFileSystemEntries(workspace).ToList());
                // The lease holds the marker for writing: nothing else opens it while the run lasts.
                Assert.ThrowsAny<IOException>(() => File.ReadAllText(marker));
                File.WriteAllText(Path.Combine(workspace, "again.txt"), "");
                lease.Clear();
                Assert.Equal([marker], Directory.EnumerateFileSystemEntries(workspace).ToList());
                // Cleared again with nothing in it: still the folder and its marker.
                lease.Clear();
            }
            Assert.True(File.Exists(marker));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void AWorkspaceWithAJunctionAboveOrInsideItIsNeverClearedOrFollowed()
    {
        var root = Path.Combine(Path.GetTempPath(), "sic-rig-ws-" + Guid.NewGuid().ToString("N"));
        var real = Path.Combine(root, "real");
        var above = Path.Combine(root, "above");
        var elsewhere = Path.Combine(root, "elsewhere");
        var workspace = Path.Combine(root, "workspace");
        var inside = Path.Combine(workspace, "sub", "link");
        Directory.CreateDirectory(real);
        try
        {
            // Above: refused before anything is made.
            Junction(above, real);
            Assert.NotNull(RigRules.CheckRigWorkspace(Path.Combine(above, "workspace"), Path.Combine(root, "local"), Path.Combine(root, "profile"), [], [], requireMarker: false, out _));
            Assert.Throws<InvalidOperationException>(() => RigDriverRules.PrepareWorkspace(Path.Combine(above, "workspace")));
            Assert.Empty(Directory.EnumerateFileSystemEntries(real));
            // Inside a marked workspace: found by the whole-tree look before anything is removed, neither beside it nor through it.
            RigDriverRules.PrepareWorkspace(workspace).Dispose();
            File.WriteAllText(Path.Combine(workspace, "left.txt"), "");
            Directory.CreateDirectory(Path.GetDirectoryName(inside)!);
            Directory.CreateDirectory(elsewhere);
            File.WriteAllText(Path.Combine(elsewhere, "precious.txt"), "keep me");
            Junction(inside, elsewhere);
            using (var lease = RigWorkspace.Open(workspace))
            {
                Assert.Contains("junction or link", Assert.Throws<InvalidOperationException>(lease.Check).Message);
                Assert.Throws<InvalidOperationException>(lease.Clear);
                Assert.Throws<InvalidOperationException>(() => lease.RetainInto(Path.Combine(root, "kept")));
            }
            Assert.Throws<InvalidOperationException>(() => RigDriverRules.PrepareWorkspace(workspace));
            Assert.True(File.Exists(Path.Combine(workspace, "left.txt")));
            Assert.Equal("keep me", File.ReadAllText(Path.Combine(elsewhere, "precious.txt")));
            // The open_pane check holds for a folder in the shared workspace exactly as in the run's own.
            Assert.True(RigRules.IsInside(workspace, Path.Combine(inside, "deeper")));
            Assert.NotNull(RigRules.FindReparsePoint(Path.Combine(inside, "deeper")));
            Assert.False(RigRules.IsInside(workspace, Path.Combine(workspace, "..", "elsewhere")));
        }
        finally
        {
            foreach (var junction in new[] { above, inside }) if (Directory.Exists(junction) && (File.GetAttributes(junction) & FileAttributes.ReparsePoint) != 0) Directory.Delete(junction);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ANameWindowsWouldReadAsAnotherStopsTheClearBeforeAnythingIsRemoved()
    {
        var root = Path.Combine(Path.GetTempPath(), "sic-rig-ws-" + Guid.NewGuid().ToString("N"));
        var workspace = Path.Combine(root, "workspace");
        try
        {
            RigDriverRules.PrepareWorkspace(workspace).Dispose();
            var marker = Path.Combine(workspace, RigRules.WorkspaceMarker);
            var markerText = File.ReadAllText(marker);
            File.WriteAllText(Path.Combine(workspace, "left.txt"), "");
            // Made by its extended-length name, as an agent could: Win32 would read it as the marker.
            var alias = @"\\?\" + marker + ".";
            File.WriteAllText(alias, "not the marker");
            var refused = Assert.Throws<InvalidOperationException>(() => RigWorkspace.Open(workspace));
            Assert.Contains("named like", refused.Message);
            Assert.Equal(markerText, File.ReadAllText(marker));
            Assert.True(File.Exists(Path.Combine(workspace, "left.txt")));
            File.Delete(alias);
            // Deeper down: a trailing dot or space in any name stops the whole clear, nothing removed.
            Directory.CreateDirectory(Path.Combine(workspace, "sub"));
            var dotted = @"\\?\" + Path.Combine(workspace, "sub", "notes.");
            File.WriteAllText(dotted, "");
            using (var lease = RigWorkspace.Open(workspace))
            {
                Assert.Contains("dot or space", Assert.Throws<InvalidOperationException>(lease.Clear).Message);
                Assert.True(File.Exists(Path.Combine(workspace, "left.txt")));
            }
            File.Delete(dotted);
            using (var lease = RigWorkspace.Open(workspace)) lease.Clear();
            Assert.Equal([marker], Directory.EnumerateFileSystemEntries(workspace).ToList());
            Assert.Equal(markerText, File.ReadAllText(marker));
            Assert.Null(RigWorkspace.CheckName("plain.txt"));
            foreach (var name in new[] { "x.", "x ", "a\tb", "" }) Assert.NotNull(RigWorkspace.CheckName(name));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(@"\\?\" + root, recursive: true); }
    }

    [Fact]
    public void AHardLinkInTheWorkspaceIsRemovedByNameAndTheFileOutsideKeepsItsAttributes()
    {
        var root = Path.Combine(Path.GetTempPath(), "sic-rig-ws-" + Guid.NewGuid().ToString("N"));
        var workspace = Path.Combine(root, "workspace");
        var outside = Path.Combine(root, "outside.txt");
        try
        {
            RigDriverRules.PrepareWorkspace(workspace).Dispose();
            File.WriteAllText(outside, "keep me");
            File.SetAttributes(outside, FileAttributes.ReadOnly);
            HardLink(Path.Combine(workspace, "linked.txt"), outside);
            using (var lease = RigWorkspace.Open(workspace)) lease.Clear();
            Assert.False(File.Exists(Path.Combine(workspace, "linked.txt")));
            Assert.Equal("keep me", File.ReadAllText(outside));
            Assert.True((File.GetAttributes(outside) & FileAttributes.ReadOnly) != 0, "the file outside lost its read-only attribute");
            // A marker with another name elsewhere is not the rig's own.
            var marker = Path.Combine(workspace, RigRules.WorkspaceMarker);
            HardLink(Path.Combine(root, "marker-elsewhere"), marker);
            Assert.Contains("hard links", Assert.Throws<InvalidOperationException>(() => RigWorkspace.Open(workspace)).Message);
        }
        finally
        {
            if (File.Exists(outside)) File.SetAttributes(outside, FileAttributes.Normal);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void OneRunAtATimeHoldsTheWorkspaceWhichCannotBeMovedWhileHeldYetSicTermStillSeesItsMarker()
    {
        var root = Path.Combine(Path.GetTempPath(), "sic-rig-ws-" + Guid.NewGuid().ToString("N"));
        var workspace = Path.Combine(root, "workspace");
        var local = Path.Combine(root, "local");
        var profile = Path.Combine(root, "profile");
        try
        {
            using (var first = RigDriverRules.PrepareWorkspace(workspace))
            {
                File.WriteAllText(Path.Combine(workspace, "first-run.txt"), "mine");
                var second = Assert.Throws<InvalidOperationException>(() => RigDriverRules.PrepareWorkspace(workspace));
                Assert.Contains("Another run holds the workspace", second.Message);
                Assert.True(File.Exists(Path.Combine(workspace, "first-run.txt")));
                // The rig build's own launch check still finds the marker the driver holds.
                Assert.Null(RigRules.CheckWorkspaceMarker(workspace));
                Assert.Null(RigRules.CheckRigWorkspace(workspace, local, profile, [], [], requireMarker: true, out _));
                // Nothing renames or replaces the workspace while it is held.
                Assert.ThrowsAny<IOException>(() => Directory.Move(workspace, Path.Combine(root, "moved")));
                Assert.True(Directory.Exists(workspace));
            }
            using (var later = RigDriverRules.PrepareWorkspace(workspace))
                Assert.False(File.Exists(Path.Combine(workspace, "first-run.txt")));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void AFailedRunsWorkspaceIsCopiedIntoItsKeptRunFolderBeforeTheNextRunClearsIt()
    {
        var root = Path.Combine(Path.GetTempPath(), "sic-rig-ws-" + Guid.NewGuid().ToString("N"));
        var workspace = Path.Combine(root, "workspace");
        var retained = Path.Combine(root, "run-1", "workspace-retained");
        try
        {
            using (var lease = RigDriverRules.PrepareWorkspace(workspace))
            {
                File.WriteAllText(Path.Combine(workspace, "answer.txt"), "PONG-1");
                Directory.CreateDirectory(Path.Combine(workspace, "src", "empty"));
                File.WriteAllText(Path.Combine(workspace, "src", "main.cs"), "code");
                File.SetAttributes(Path.Combine(workspace, "src", "main.cs"), FileAttributes.ReadOnly);
                lease.RetainInto(retained);
                Assert.Throws<InvalidOperationException>(() => lease.RetainInto(retained));   // never into a folder that exists
            }
            Assert.Equal("PONG-1", File.ReadAllText(Path.Combine(retained, "answer.txt")));
            Assert.Equal("code", File.ReadAllText(Path.Combine(retained, "src", "main.cs")));
            Assert.True(Directory.Exists(Path.Combine(retained, "src", "empty")));
            Assert.False(File.Exists(Path.Combine(retained, RigRules.WorkspaceMarker)));
            // The workspace itself is left as the run left it, and the next run's preparation clears it; the copy stays.
            Assert.True(File.Exists(Path.Combine(workspace, "answer.txt")));
            RigDriverRules.PrepareWorkspace(workspace).Dispose();
            Assert.False(File.Exists(Path.Combine(workspace, "answer.txt")));
            Assert.Equal("PONG-1", File.ReadAllText(Path.Combine(retained, "answer.txt")));
        }
        finally
        {
            foreach (var file in Directory.Exists(root) ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories) : []) File.SetAttributes(file, FileAttributes.Normal);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TheDriverRefusesAWorkspaceWhenItCannotFindTheRepository()
    {
        var root = Path.Combine(Path.GetTempPath(), "sic-rig-ws-" + Guid.NewGuid().ToString("N"));
        var local = Path.Combine(root, "local");
        var profile = Path.Combine(root, "profile");
        var workspace = Path.Combine(root, "workspace");
        var app = Path.Combine(root, "rig", "SicTerm.exe");
        var scratch = Path.Combine(root, "scratch");
        Assert.Contains("repository", RigDriverRules.CheckWorkspace(workspace, scratch, app, null, local, profile, [], out _) ?? "");
        Assert.Contains("repository", RigDriverRules.CheckWorkspace(workspace, scratch, app, Path.Combine(root, "not-a-repo"), local, profile, [], out _) ?? "");
        Assert.Null(RigDriverRules.CheckWorkspace(workspace, scratch, app, Repo(), local, profile, [], out var resolved));
        Assert.Equal(workspace, resolved, ignoreCase: true);
        // The repository itself, or a folder inside it, is refused.
        Assert.NotNull(RigDriverRules.CheckWorkspace(Repo("rig-workspace"), scratch, app, Repo(), local, profile, [], out _));
    }

    [Fact]
    public void ADriveRootHoldsEverythingOnIt()
    {
        var drive = Path.GetPathRoot(Path.GetTempPath())!;   // C:\
        Assert.True(RigRules.IsInside(drive, Path.Combine(drive, "folder")));
        Assert.True(RigRules.IsInside(drive, Path.Combine(drive, "folder", "deeper")));
        Assert.True(RigRules.IsInside(drive, drive));
        Assert.True(RigRules.Overlaps(Path.Combine(drive, "folder"), drive));
        Assert.False(RigRules.IsInside(Path.Combine(drive, "folder"), drive));
    }

    [Fact]
    public void AWorkspaceOnASubstitutedMappedOrRemovableDriveIsRefused()
    {
        // The system's own answers for this machine's temp drive: a fixed volume of its own.
        var drive = Path.GetTempPath()[..2].ToUpperInvariant();
        RigRules.CheckLocalDrive(drive, "The workspace", drive + @"\x");
        // Stand-ins for the other kinds: a subst drive names a folder (\??\C:\...), a mapped share is a network drive.
        Assert.Contains("substituted", Assert.Throws<ArgumentException>(() => RigRules.CheckLocalDrive("S:", "The workspace", @"S:\x", _ => DriveType.Fixed, _ => @"\??\C:\Users\someone")).Message);
        Assert.Contains("substituted", Assert.Throws<ArgumentException>(() => RigRules.CheckLocalDrive("S:", "The workspace", @"S:\x", _ => DriveType.Fixed, _ => null)).Message);
        foreach (var type in new[] { DriveType.Network, DriveType.Removable, DriveType.CDRom, DriveType.Ram, DriveType.NoRootDirectory, DriveType.Unknown })
            Assert.Contains("not a fixed local drive", Assert.Throws<ArgumentException>(() => RigRules.CheckLocalDrive("Z:", "The workspace", @"Z:\x", _ => type, _ => @"\Device\HarddiskVolume9")).Message);
        RigRules.CheckLocalDrive("D:", "The workspace", @"D:\x", _ => DriveType.Fixed, _ => @"\Device\HarddiskVolume9");
        // A drive letter with no volume behind it at all.
        var free = Enumerable.Range('D', 'Z' - 'D' + 1).Select(letter => (char)letter + ":").FirstOrDefault(letter => !Directory.Exists(letter + "\\"));
        if (free is not null) Assert.Throws<ArgumentException>(() => RigRules.ResolveSafePath(free + @"\rig\workspace", "The workspace"));
    }

    [Fact]
    public void TheDriverHoldsTheWorkspaceFromPreparationToTeardownAndKeepsAFailedRunsFiles()
    {
        var program = File.ReadAllText(Repo("tests", "Sic.RigDriver", "Program.cs")).ReplaceLineEndings("\n");
        // Prepared first, under a lease; a refused folder never gets one, so its teardown never touches it.
        var prepare = program.IndexOf("if (options.Workspace is { } shared) lease = Step(\"workspace\", () => RigDriverRules.PrepareWorkspace(shared));", StringComparison.Ordinal);
        var scratch = program.IndexOf("RigDriverRules.CreateScratch(options.ScratchRoot, options.Workspace is null, out var id)", StringComparison.Ordinal);
        Assert.True(prepare > 0 && scratch > prepare, "the workspace is prepared before the scratch folder");
        // The workspace's files are copied (kept, or staged under --keep-scratch-on-failure while the run still passes) before it is
        // cleared; the lease is released; kept or not is decided again; then everything in the run folder but the staged copy is
        // removed, and the copy last, with the run folder. A missing run folder goes the same way as a copy that failed.
        var first = program.IndexOf("var keepScratch = RigDriverRules.KeepsScratch(options.KeepScratch, options.KeepScratchOnFailure, _status);", StringComparison.Ordinal);
        var stage = program.IndexOf("var stage = !keepScratch && options.KeepScratchOnFailure;", first, StringComparison.Ordinal);
        var missing = program.IndexOf("throw new IOException(\"the run folder (\"", stage, StringComparison.Ordinal);
        var retain = program.IndexOf("lease.RetainInto(retained);", missing, StringComparison.Ordinal);
        var abandon = program.IndexOf("lease.Abandon();", retain, StringComparison.Ordinal);
        var clear = program.IndexOf("await ClearWorkspaceAsync(lease);", abandon, StringComparison.Ordinal);
        var release = program.IndexOf("finally { lease.Dispose(); }", clear, StringComparison.Ordinal);
        var again = program.IndexOf("keepScratch = RigDriverRules.KeepsScratch(options.KeepScratch, options.KeepScratchOnFailure, _status);", release, StringComparison.Ordinal);
        var rest = program.IndexOf("await RigDriverRules.RemoveRunFolderAsync(runFolder, id, RetainedName, removeKept: false);", again, StringComparison.Ordinal);
        var removal = program.IndexOf("removal = await RigDriverRules.RemoveRunFolderAsync(runFolder, id, staged is null ? null : RetainedName, removeKept: true);", rest, StringComparison.Ordinal);
        Assert.True(first > 0 && stage > first && missing > stage && retain > missing && abandon > retain && clear > abandon && release > clear && again > release && rest > again && removal > rest,
            "copied, cleared, released, decided again, then the run folder removed with the staged copy last");
        Assert.Contains("if (!keepScratch && workspaceRetentionError is null)", program);
        Assert.Contains("else if (staged is not null) workspaceRetained = null;", program);
        Assert.Contains("if (staged is not null && removal.KeptTouched)", program);
        // Bound to the folder the run made: its file id taken as it is made, never removed by path.
        Assert.Contains("runFolderId = id;", program);
        Assert.DoesNotContain("RigWorkspace.FolderId(", program);
        Assert.Contains("id = RigWorkspace.CreateRunFolder(run, names);", File.ReadAllText(Repo("tests", "Sic.RigDriver", "RigDriverRules.cs")));
        Assert.DoesNotContain("Directory.Delete(", File.ReadAllText(Repo("tests", "Sic.RigDriver", "RigDriverRules.cs")));
        Assert.DoesNotContain("RemoveScratchAsync", program);
        // A copy that fails is recorded whatever the status already was, never swallowed by Fail.
        Assert.Contains("workspaceRetentionError = exception.Message;", program);
        Assert.Contains("[\"workspace_retention_error\"] = workspaceRetentionError", program);
        Assert.Contains("[\"--data-dir\", data, \"--rig-pipe\", pipe, \"--rig-workspace\", dedicated]", program);
        Assert.Contains("[\"workspace_cleared\"] = workspaceCleared", program);
        Assert.Contains("[\"workspace_retained\"] = workspaceRetained", program);
        // The driver never deletes the workspace folder by path: only the lease clears what is in it.
        Assert.DoesNotContain("Directory.Delete(options.Workspace", program);
        Assert.DoesNotContain("Directory.Delete(", File.ReadAllText(Repo("tests", "Sic.RigDriver", "RigWorkspace.cs")));
        Assert.DoesNotContain("File.Delete(", File.ReadAllText(Repo("tests", "Sic.RigDriver", "RigWorkspace.cs")));
        Assert.DoesNotContain("SetAttributes", File.ReadAllText(Repo("tests", "Sic.RigDriver", "RigWorkspace.cs")));
    }

    [Theory]
    [InlineData(false, false, RigRules.Pass, false)]
    [InlineData(false, false, RigRules.Fail, false)]
    [InlineData(true, false, RigRules.Pass, true)]
    [InlineData(true, false, RigRules.Fail, true)]
    [InlineData(false, true, RigRules.Pass, false)]
    [InlineData(false, true, RigRules.Fail, true)]
    [InlineData(false, true, RigRules.Timeout, true)]
    [InlineData(false, true, RigRules.Blocked, true)]
    public void TheScratchAndTheWorkspaceStayOnlyWhenAskedAndOnFailureOnlyAfterARunThatDidNotPass(bool keep, bool keepOnFailure, string status, bool kept) =>
        Assert.Equal(kept, RigDriverRules.KeepsScratch(keep, keepOnFailure, status));

    [Fact]
    public void TheRigBuildOpensPanesInTheWorkspaceOnlyOnceItsLaunchCheckPassed()
    {
        var app = File.ReadAllText(Repo("src", "Sic.App", "StartupOptions.cs")).ReplaceLineEndings("\n");
        Assert.Contains("if (!rigPipe || !explicitDirectory) throw new ArgumentException(\"--rig-workspace needs --rig-pipe and --data-dir.\");", app);
        Assert.Contains("requireMarker: true, out var resolved", app);
        Assert.Contains("(\"the data folder\", dataDirectory), (\"the run's scratch folder\", scratch), (\"SicTerm's own folder\", AppContext.BaseDirectory)", app);
        var rig = File.ReadAllText(Repo("src", "Sic.App", "MainWindow.Rig.cs")).ReplaceLineEndings("\n");
        Assert.Contains("var inWorkspace = _options.RigWorkspace is { } workspace && RigRules.IsInside(workspace, full);", rig);
        Assert.Contains("if (!(inScratch || inWorkspace) || RigRules.IsInside(_options.DataDirectory, full))", rig);
        Assert.Contains("RigRules.CheckWorkspaceMarker(_options.RigWorkspace!)", rig);
        // Still checked after: no pane in or above SicTerm's own folders, and no junction or link on the way.
        Assert.Contains("if (RigRules.FindReparsePoint(full) is { } reparse) throw new RigError(\"bad_folder\"", rig);
    }

    [Theory]
    [InlineData("temp")]
    [InlineData("profile")]
    [InlineData("local")]
    [InlineData("data")]
    [InlineData("repo")]
    [InlineData("scratch")]
    [InlineData("wildcard")]
    [InlineData("powershell-drive")]
    [InlineData("drive-relative")]
    [InlineData("soft-hyphen")]
    [InlineData("control")]
    public async Task TheMatrixScriptRefusesAWorkspaceThatIsARootProtectedOrOverlapping(string kind)
    {
        var temp = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var workspace = kind switch
        {
            "temp" => temp,
            "profile" => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "local" => local,
            "data" => Path.Combine(local, "SuperIntelligentChat", "rig-workspace"),
            "repo" => Repo("rig-workspace"),
            "scratch" => Path.Combine(temp, "SicTerm-RigScratch", "workspace"),
            "wildcard" => Path.Combine(temp, "SicTerm-RigWork*"),
            "powershell-drive" => @"Temp:\SicTerm-RigWorkspace",
            "drive-relative" => temp[..2] + "SicTerm-RigWorkspace",
            "soft-hyphen" => Path.Combine(temp, "SicTerm-Rig\u00ADWorkspace"),
            _ => Path.Combine(temp, "SicTerm-Rig\u0001Workspace")
        };
        var output = Path.Combine(temp, "sic-rig-ws-out-" + Guid.NewGuid().ToString("N"));
        var pwsh = PowerShellLocator.FindPowerShell7() ?? throw new InvalidOperationException("PowerShell 7 is needed to run scripts\\Run-TeamMatrix.ps1.");
        var start = new ProcessStartInfo(pwsh) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-File", Repo("scripts", "Run-TeamMatrix.ps1"), "-DryRun", "-NoBuild", "-WorkspaceDir", workspace, "-OutputDir", output })
            start.ArgumentList.Add(argument);
        start.Environment.Remove("SicTermTestRig");
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(60_000), "Run-TeamMatrix.ps1 did not finish within a minute.");
        Assert.NotEqual(0, process.ExitCode);
        Assert.Contains("-WorkspaceDir", await stdout + await stderr);
        // Refused while the folders are checked, before the output folder or the workspace is made.
        Assert.False(Directory.Exists(output));
        if (kind is "data" or "repo" or "scratch") Assert.False(Directory.Exists(workspace));
    }

    [Fact]
    public async Task TheMatrixScriptRefusesARigBuildMadeBeforeTheWorkspaceUnderNoBuild()
    {
        var temp = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        var root = Path.Combine(temp, "sic-rig-ws-stale-" + Guid.NewGuid().ToString("N"));
        var rig = Path.Combine(root, "rig");
        var workspace = Path.Combine(root, "workspace");
        var output = Path.Combine(root, "out");
        // A completed rig build as an earlier version left it: the rig pipe in SicTerm.dll, no --rig-workspace.
        Directory.CreateDirectory(Path.Combine(rig, "cli"));
        foreach (var file in new[] { "SicTerm.exe", @"cli\sic.exe", ".sicterm-rig", ".sicterm-rig-complete" }) File.WriteAllText(Path.Combine(rig, file), "");
        File.WriteAllBytes(Path.Combine(rig, "SicTerm.dll"), Encoding.Unicode.GetBytes("--data-dir --rig-pipe"));
        try
        {
            var pwsh = PowerShellLocator.FindPowerShell7() ?? throw new InvalidOperationException("PowerShell 7 is needed to run scripts\\Run-TeamMatrix.ps1.");
            var start = new ProcessStartInfo(pwsh) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-File", Repo("scripts", "Run-TeamMatrix.ps1"), "-SelfTest", "-NoBuild", "-RigDir", rig, "-WorkspaceDir", workspace, "-OutputDir", output })
                start.ArgumentList.Add(argument);
            start.Environment.Remove("SicTermTestRig");
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            Assert.True(process.WaitForExit(60_000), "Run-TeamMatrix.ps1 did not finish within a minute.");
            // PowerShell's error view wraps the message and colours it: read as one line.
            var text = Regex.Replace(Regex.Replace(await stdout + await stderr, "\u001b\\[[0-9;]*m", ""), @"\s*\n\s*\|?\s*", " ");
            Assert.NotEqual(0, process.ExitCode);
            Assert.Contains("before -WorkspaceDir existed", text);
            Assert.False(Directory.Exists(workspace));
            Assert.False(Directory.Exists(output));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void TheMatrixScriptRefusesSubstAndNetworkDrivesAndRebuildsAStaleRig()
    {
        var script = File.ReadAllText(Repo("scripts", "Run-TeamMatrix.ps1")).ReplaceLineEndings("\n");
        Assert.Contains("Assert-LocalDrive $full.Substring(0, 2).ToUpperInvariant() $what $given", script);
        Assert.Contains("if ($type -ne [IO.DriveType]::Fixed)", script);
        Assert.Contains("$device.StartsWith('\\Device\\', [StringComparison]::OrdinalIgnoreCase)", script);
        Assert.Contains("$buildApp = $BuildRig -or ($needApp -and -not (Test-RigComplete)) -or $staleApp", script);
        Assert.Contains("($useWorkspace -and -not (Test-RigWorkspaceSupport 'driver'))", script);
        // The help block holds no stray line.
        Assert.DoesNotContain("\nA\n", script);
    }

    [Fact]
    public void TheWorkspaceIsOpenedOneFolderAtATimeAndAJunctionOrFileOnTheWayStopsIt()
    {
        var root = Path.Combine(Path.GetTempPath(), "sic-rig-ws-" + Guid.NewGuid().ToString("N"));
        var real = Path.Combine(root, "real");
        var above = Path.Combine(root, "above");
        Directory.CreateDirectory(real);
        try
        {
            // Missing folders are made, one through the handle of the one above it, and the last marked.
            var deep = Path.Combine(root, "new", "deeper", "workspace");
            using (RigWorkspace.Open(deep)) Assert.True(File.Exists(Path.Combine(deep, RigRules.WorkspaceMarker)));
            // A junction on the way stops it at that folder: nothing is made beyond it, nor in what it points to.
            Junction(above, real);
            var refused = Assert.Throws<InvalidOperationException>(() => RigWorkspace.Open(Path.Combine(above, "made", "workspace")));
            Assert.Contains("junction or link, at above", refused.Message);
            Assert.Empty(Directory.EnumerateFileSystemEntries(real));
            // So does a file, or a name Windows would read as another.
            File.WriteAllText(Path.Combine(root, "file.txt"), "");
            Assert.Contains("runs through a file", Assert.Throws<InvalidOperationException>(() => RigWorkspace.Open(Path.Combine(root, "file.txt", "workspace"))).Message);
            Assert.Throws<InvalidOperationException>(() => RigWorkspace.Open(Path.Combine(root, "dotted.", "workspace")));
            Assert.False(Directory.Exists(Path.Combine(root, "dotted")));
            // Each folder on the way is held without delete sharing until the next is open, and the workspace's own handle the whole
            // lease: neither it nor the folder above it can be renamed while it is held.
            using (RigWorkspace.Open(deep))
            {
                Assert.ThrowsAny<IOException>(() => Directory.Move(deep, deep + "-moved"));
                Assert.ThrowsAny<IOException>(() => Directory.Move(Path.GetDirectoryName(deep)!, Path.GetDirectoryName(deep) + "-moved"));
            }
        }
        finally
        {
            if (Directory.Exists(above)) Directory.Delete(above);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void AnEmptyWorkspaceThatGainsAnEntryWhileItIsMarkedIsRefusedAndItsMarkerTakenBack()
    {
        var root = Path.Combine(Path.GetTempPath(), "sic-rig-ws-" + Guid.NewGuid().ToString("N"));
        var workspace = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workspace);
        try
        {
            // Another process writes into the folder between its empty listing and the marker.
            var refused = Assert.Throws<InvalidOperationException>(() => RigWorkspace.Open(workspace, () => File.WriteAllText(Path.Combine(workspace, "theirs.txt"), "not the rig's")));
            Assert.Contains("theirs.txt arrived while it was being marked", refused.Message);
            Assert.Equal([Path.Combine(workspace, "theirs.txt")], Directory.EnumerateFileSystemEntries(workspace).ToList());
            Assert.Equal("not the rig's", File.ReadAllText(Path.Combine(workspace, "theirs.txt")));
            // Unmarked, it is refused from then on, and nothing in it is cleared.
            Assert.Throws<InvalidOperationException>(() => RigDriverRules.PrepareWorkspace(workspace));
            Assert.True(File.Exists(Path.Combine(workspace, "theirs.txt")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void AKeptCopyIsMadeThroughHeldFoldersAndNeverThroughAJunction()
    {
        var root = Path.Combine(Path.GetTempPath(), "sic-rig-ws-" + Guid.NewGuid().ToString("N"));
        var workspace = Path.Combine(root, "workspace");
        var elsewhere = Path.Combine(root, "elsewhere");
        var run = Path.Combine(root, "run-1");
        Directory.CreateDirectory(elsewhere);
        try
        {
            using var lease = RigDriverRules.PrepareWorkspace(workspace);
            File.WriteAllText(Path.Combine(workspace, "answer.txt"), "PONG-1");
            // The run folder swapped for a junction: refused at it, nothing written where it points.
            Junction(run, elsewhere);
            Assert.Contains("junction or link, at run-1", Assert.Throws<InvalidOperationException>(() => lease.RetainInto(Path.Combine(run, "workspace-retained"))).Message);
            Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
            Directory.Delete(run);
            // A file already where the copy goes is never written over.
            Directory.CreateDirectory(run);
            File.WriteAllText(Path.Combine(run, "workspace-retained"), "theirs");
            Assert.Contains("exists already", Assert.Throws<InvalidOperationException>(() => lease.RetainInto(Path.Combine(run, "workspace-retained"))).Message);
            Assert.Equal("theirs", File.ReadAllText(Path.Combine(run, "workspace-retained")));
            lease.RetainInto(Path.Combine(run, "kept"));
            Assert.Equal("PONG-1", File.ReadAllText(Path.Combine(run, "kept", "answer.txt")));
        }
        finally
        {
            if (Directory.Exists(run) && (File.GetAttributes(run) & FileAttributes.ReparsePoint) != 0) Directory.Delete(run);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void AWorkspaceWhoseFilesCouldNotBeKeptIsGivenUpSoNoLaterRunClearsIt()
    {
        var root = Path.Combine(Path.GetTempPath(), "sic-rig-ws-" + Guid.NewGuid().ToString("N"));
        var workspace = Path.Combine(root, "workspace");
        try
        {
            using (var lease = RigDriverRules.PrepareWorkspace(workspace))
            {
                File.WriteAllText(Path.Combine(workspace, "answer.txt"), "PONG-1");
                lease.Abandon();
            }
            Assert.False(File.Exists(Path.Combine(workspace, RigRules.WorkspaceMarker)));
            Assert.Contains("no " + RigRules.WorkspaceMarker, Assert.Throws<InvalidOperationException>(() => RigDriverRules.PrepareWorkspace(workspace)).Message);
            Assert.Equal("PONG-1", File.ReadAllText(Path.Combine(workspace, "answer.txt")));
            // The matrix script records why, prints it, and skips every later pair.
            var script = File.ReadAllText(Repo("scripts", "Run-TeamMatrix.ps1")).ReplaceLineEndings("\n");
            Assert.Contains("if ($null -ne $result['workspace_retention_error']) { $entry.workspace_retention_error = [string]$result['workspace_retention_error'] }", script);
            Assert.Contains("Write-Host \"Run-TeamMatrix:     WORKSPACE NOT KEPT: $($entry.workspace_retention_error)\"", script);
            Assert.Contains("    elseif ($workspaceProblem) {\n        $entry.status = 'SKIPPED'", script);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void EveryFolderTheWorkspaceIsComparedWithMustResolveSafely()
    {
        var root = Path.Combine(Path.GetTempPath(), "sic-rig-ws-" + Guid.NewGuid().ToString("N"));
        var local = Path.Combine(root, "local");
        var profile = Path.Combine(root, "profile");
        var workspace = Path.Combine(root, "workspace");
        var scratch = Path.Combine(root, "scratch");
        Directory.CreateDirectory(Path.Combine(scratch, "a-long-folder-name"));
        try
        {
            string? Check(string? apart) => RigRules.CheckRigWorkspace(workspace, local, profile, [], [("--scratch-root", apart)], requireMarker: false, out _);
            Assert.Null(Check(scratch));
            // Spellings of the same folder that do not resolve safely are refused, never compared by their text.
            foreach (var spelling in new[] { @"\\?\" + workspace, @"\\.\" + workspace, workspace + ".", workspace + @"\.\x", "", null })
                Assert.NotNull(Check(spelling));
            Assert.Contains("does not resolve safely", Check(@"\\?\" + workspace) ?? "");
            var shortName = ShortPath(Path.Combine(scratch, "a-long-folder-name"));
            if (!string.Equals(shortName, Path.Combine(scratch, "a-long-folder-name"), StringComparison.OrdinalIgnoreCase)) Assert.Contains("8.3", Check(shortName) ?? "");
            // The driver's --scenario and --result: their folders resolved, or refused.
            Assert.True(RigRules.IsInsideResolved(workspace, Path.Combine(workspace, "sub"), "--result's folder"));
            Assert.False(RigRules.IsInsideResolved(workspace, scratch, "--result's folder"));
            Assert.Throws<ArgumentException>(() => RigRules.IsInsideResolved(workspace, @"\\?\" + Path.Combine(workspace, "sub"), "--result's folder"));
            Assert.Throws<ArgumentException>(() => RigRules.IsInsideResolved(workspace, workspace + "..", "--result's folder"));
            var program = File.ReadAllText(Repo("tests", "Sic.RigDriver", "Program.cs"));
            Assert.Contains("RigDriverRules.CheckRunFile(workspace, name, file)", program);
            Assert.DoesNotContain("RigRules.IsInside(workspace, scenario)", program);
            // The matrix script resolves the user and temp roots strictly, and compares by drive letter and by volume device.
            var script = File.ReadAllText(Repo("scripts", "Run-TeamMatrix.ps1")).ReplaceLineEndings("\n");
            Assert.Contains("function Test-Overlap([string]$a, [string]$b) { (Test-Inside $a $b) -or (Test-Inside $b $a) }", script);
            Assert.Contains("if ($device) { $forms += $device.TrimEnd('\\') + $path.Substring(2) }", script);
            Assert.Contains("foreach ($artifactsForm in Get-PathForms $artifacts) {", script);
            Assert.DoesNotContain("try { $forms += Resolve-SafePath $root[1] $root[0] } catch { }", script);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void AScenarioResultOrAppThatIsALinkIsRefusedBeforeTheWorkspaceIsTaken()
    {
        var root = Path.Combine(Path.GetTempPath(), "sic-rig-ws-" + Guid.NewGuid().ToString("N"));
        var workspace = Path.Combine(root, "workspace");
        var outside = Path.Combine(root, "outside");
        Directory.CreateDirectory(Path.Combine(workspace, "inner"));
        File.WriteAllText(Path.Combine(workspace, "inner", "result.json"), "");
        Directory.CreateDirectory(outside);
        var link = Path.Combine(outside, "result.json");
        try
        {
            // A symbolic link outside the workspace naming a file inside it; where this account may not make one, a junction at the
            // file's own name stands in: either way the leaf itself is the link, and its folder is not.
            try { File.CreateSymbolicLink(link, Path.Combine(workspace, "inner", "result.json")); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { Junction(link, Path.Combine(workspace, "inner")); }
            Assert.Null(RigRules.FindReparsePoint(outside));
            foreach (var name in new[] { "--scenario", "--result", "--app" })
                Assert.Contains("junction or link", RigDriverRules.CheckRunFile(workspace, name, link) ?? "");
            Assert.Null(RigDriverRules.CheckRunFile(workspace, "--result", Path.Combine(outside, "plain.json")));
            Assert.Contains("outside --workspace", RigDriverRules.CheckRunFile(workspace, "--result", Path.Combine(workspace, "inner", "result.json")) ?? "");
            Assert.NotNull(RigDriverRules.CheckRunFile(workspace, "--result", @"\\?\" + Path.Combine(outside, "plain.json")));
            // --app is checked by the driver's own workspace check, before any lease.
            Assert.Contains("--app", RigDriverRules.CheckWorkspace(workspace, Path.Combine(root, "scratch"), link, Repo(), Path.Combine(root, "local"), Path.Combine(root, "profile"), [], out _) ?? "");
            Assert.True(File.Exists(Path.Combine(workspace, "inner", "result.json")));
            Assert.False(File.Exists(Path.Combine(workspace, RigRules.WorkspaceMarker)));
        }
        finally
        {
            if (File.Exists(link) || Directory.Exists(link)) { if (Directory.Exists(link)) Directory.Delete(link); else File.Delete(link); }
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void AMarkerMadeForALeaseThatWasNotTakenIsAlwaysTakenBack()
    {
        var root = Path.Combine(Path.GetTempPath(), "sic-rig-ws-" + Guid.NewGuid().ToString("N"));
        var workspace = Path.Combine(root, "workspace");
        try
        {
            // Anything that stops Open after the marker is made, not only an entry arriving.
            Assert.Contains("simulated", Assert.Throws<IOException>(() => RigWorkspace.Open(workspace, () => throw new IOException("simulated"))).Message);
            Assert.Empty(Directory.EnumerateFileSystemEntries(workspace));
            Assert.Throws<InvalidOperationException>(() => RigWorkspace.Open(workspace, () => throw new InvalidOperationException("simulated")));
            Assert.Empty(Directory.EnumerateFileSystemEntries(workspace));
            // Still a plain empty folder, so the next run takes it.
            using var lease = RigWorkspace.Open(workspace);
            Assert.False(lease.HoldsEntries());
            File.WriteAllText(Path.Combine(workspace, "answer.txt"), "");
            Assert.True(lease.HoldsEntries());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    /// <summary>A process whose current folder is <paramref name="folder"/>: it holds it open without delete sharing, once it runs (<see cref="HoldsAsync"/>).</summary>
    private static Process Holder(string folder) =>
        Process.Start(new ProcessStartInfo("cmd.exe", "/d /k") { WorkingDirectory = folder, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true })!;

    /// <summary>Waits until the process answers: it opens its current folder as it begins to run, which on a busy PC is well after its start was asked for.</summary>
    private static async Task HoldsAsync(Process holder)
    {
        using var late = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await holder.StandardInput.WriteLineAsync("echo here^now");
        await holder.StandardInput.FlushAsync(late.Token);
        while (await holder.StandardOutput.ReadLineAsync(late.Token) is { } line) if (line == "herenow") return;
        Assert.Fail("The process that was to hold the folder has ended.");
    }

    [Fact]
    public async Task ARunFolderHeldWithoutDeleteSharingKeepsItsStagedCopyWhole()
    {
        var root = Path.Combine(Path.GetTempPath(), "sic-rig-ws-" + Guid.NewGuid().ToString("N"));
        var run = Path.Combine(root, "run-1");
        var staged = Path.Combine(run, "workspace-retained");
        Directory.CreateDirectory(Path.Combine(run, "data"));
        Directory.CreateDirectory(Path.Combine(staged, "src"));
        File.WriteAllText(Path.Combine(staged, "src", "main.cs"), "code");
        File.WriteAllText(Path.Combine(run, "data", "state.json"), "");
        File.WriteAllText(Path.Combine(run, "hidden.txt"), "");
        File.SetAttributes(Path.Combine(run, "hidden.txt"), FileAttributes.Hidden | FileAttributes.ReadOnly);
        var id = RigWorkspace.FolderId(run);
        var holder = Holder(run);
        try
        {
            await HoldsAsync(holder);
            // Everything but the staged copy goes (hidden and read-only included); the folder itself is not needed for that.
            var rest = await RigDriverRules.RemoveRunFolderAsync(run, id, "workspace-retained", removeKept: false, attempts: 2);
            Assert.True(rest.Done, rest.Problem);
            Assert.Equal([staged], Directory.EnumerateFileSystemEntries(run).ToList());
            // The run folder cannot be opened for deletion: stopped before the staged copy is touched.
            var held = await RigDriverRules.RemoveRunFolderAsync(run, id, "workspace-retained", removeKept: true, attempts: 2);
            Assert.False(held.Done);
            Assert.False(held.KeptTouched);
            Assert.Equal("code", File.ReadAllText(Path.Combine(staged, "src", "main.cs")));
            holder.Kill();
            holder.WaitForExit();
            // Let go: the copy, then the folder itself through its own handle.
            var gone = await RigDriverRules.RemoveRunFolderAsync(run, id, "workspace-retained", removeKept: true, attempts: 2);
            Assert.True(gone.Done, gone.Problem);
            Assert.True(gone.KeptTouched);
            Assert.False(Directory.Exists(run));
            Assert.True((await RigDriverRules.RemoveRunFolderAsync(run, id, attempts: 2)).Done);   // already gone
        }
        finally
        {
            if (!holder.HasExited) { holder.Kill(); holder.WaitForExit(); }
            holder.Dispose();
            foreach (var file in Directory.Exists(root) ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories) : []) File.SetAttributes(file, FileAttributes.Normal);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task AStagedCopyHeldWithoutDeleteSharingIsNotTouchedAndStaysWhole()
    {
        var root = Path.Combine(Path.GetTempPath(), "sic-rig-ws-" + Guid.NewGuid().ToString("N"));
        var run = Path.Combine(root, "run-1");
        var staged = Path.Combine(run, "workspace-retained");
        var id = RigWorkspace.CreateRunFolder(run, ["workspace-retained"]);
        Directory.CreateDirectory(Path.Combine(staged, "src"));
        File.WriteAllText(Path.Combine(staged, "src", "main.cs"), "code");
        File.WriteAllText(Path.Combine(staged, "answer.txt"), "PONG-1");
        // The staged copy itself is some process's current folder: it cannot be opened for deletion, so nothing in it is.
        var holder = Holder(staged);
        try
        {
            await HoldsAsync(holder);
            var held = await RigDriverRules.RemoveRunFolderAsync(run, id, "workspace-retained", removeKept: true, attempts: 2);
            Assert.False(held.Done);
            Assert.False(held.KeptTouched);
            Assert.Equal("code", File.ReadAllText(Path.Combine(staged, "src", "main.cs")));
            Assert.Equal("PONG-1", File.ReadAllText(Path.Combine(staged, "answer.txt")));
            holder.Kill();
            holder.WaitForExit();
            var gone = await RigDriverRules.RemoveRunFolderAsync(run, id, "workspace-retained", removeKept: true, attempts: 2);
            Assert.True(gone.Done, gone.Problem);
            Assert.True(gone.KeptTouched);
            Assert.False(Directory.Exists(run));
        }
        finally
        {
            if (!holder.HasExited) { holder.Kill(); holder.WaitForExit(); }
            holder.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ARunFolderIsRemovedOnlyAsTheFolderTheRunMadeAndNeverThroughAJunction()
    {
        var root = Path.Combine(Path.GetTempPath(), "sic-rig-ws-" + Guid.NewGuid().ToString("N"));
        var run = Path.Combine(root, "run-1");
        var elsewhere = Path.Combine(root, "elsewhere");
        Directory.CreateDirectory(Path.Combine(elsewhere, "deep"));
        File.WriteAllText(Path.Combine(elsewhere, "deep", "precious.txt"), "keep me");
        try
        {
            Directory.CreateDirectory(run);
            var id = RigWorkspace.FolderId(run);
            // Another folder put in its place by the same name: refused, nothing in it removed, never retried.
            Directory.Delete(run);
            Directory.CreateDirectory(run);
            File.WriteAllText(Path.Combine(run, "theirs.txt"), "");
            var swapped = await RigDriverRules.RemoveRunFolderAsync(run, id, attempts: 40);
            Assert.False(swapped.Done);
            Assert.Contains("not the folder the run made", swapped.Problem);
            Assert.True(File.Exists(Path.Combine(run, "theirs.txt")));
            // A junction in its place: refused at it, nothing removed where it points.
            Directory.Delete(run, recursive: true);
            Junction(run, elsewhere);
            var linked = await RigDriverRules.RemoveRunFolderAsync(run, id, attempts: 2);
            Assert.False(linked.Done);
            Assert.Contains("junction or link", linked.Problem);
            Assert.Equal("keep me", File.ReadAllText(Path.Combine(elsewhere, "deep", "precious.txt")));
            Directory.Delete(run);
            // Inside the run folder, a junction is removed as itself, never followed.
            Directory.CreateDirectory(Path.Combine(run, "data"));
            var ownId = RigWorkspace.FolderId(run);
            Junction(Path.Combine(run, "data", "link"), elsewhere);
            var removed = await RigDriverRules.RemoveRunFolderAsync(run, ownId, attempts: 2);
            Assert.True(removed.Done, removed.Problem);
            Assert.False(Directory.Exists(run));
            Assert.Equal("keep me", File.ReadAllText(Path.Combine(elsewhere, "deep", "precious.txt")));
        }
        finally
        {
            foreach (var junction in new[] { run, Path.Combine(run, "data", "link") })
                if (Directory.Exists(junction) && (File.GetAttributes(junction) & FileAttributes.ReparsePoint) != 0) Directory.Delete(junction);
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>A second name for <paramref name="target"/>, as cmd's mklink /H makes it.</summary>
    private static void HardLink(string link, string target)
    {
        var mklink = Process.Start(new ProcessStartInfo("cmd.exe", ["/d", "/c", "mklink", "/H", link, target]) { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true })!;
        mklink.StandardOutput.ReadToEnd();
        mklink.WaitForExit();
        Assert.Equal(0, mklink.ExitCode);
    }

    /// <summary>The 8.3 short form of <paramref name="path"/>, as cmd's %~s gives it; the path itself when the volume makes none.</summary>
    private static string ShortPath(string path)
    {
        // Arguments as cmd reads them: ArgumentList would escape the quotes in a way cmd does not understand.
        var cmd = Process.Start(new ProcessStartInfo("cmd.exe", "/d /c for %I in (\"" + path + "\") do @echo %~sI") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true })!;
        var text = cmd.StandardOutput.ReadToEnd().Trim();
        cmd.WaitForExit();
        return text.Length > 0 ? text : path;
    }

    // ---- the environment ----

    [Fact]
    public void TheDriverScrubsEveryClaudeSicAndSicTermVariableWhateverItsCase()
    {
        var source = new System.Collections.Hashtable
        {
            ["CLAUDE_CONFIG_DIR"] = @"C:\elsewhere", ["claude_code_use_bedrock"] = "1", ["CLAUDECODE"] = "1", ["SICTERM_PIPE"] = "sicterm-x", ["SicTerm_Token"] = "t",
            ["SIC_PANE"] = "p", ["SIC_FUTURE"] = "f", ["CLAUDE_CODE_CHILD_SESSION"] = "1", ["PATH"] = @"C:\Windows", ["USERPROFILE"] = @"C:\Users\x",
            ["CLAUDE"] = "kept: no underscore", ["SICK_DAYS"] = "kept", ["TEMP"] = @"C:\os\temp", ["TMP"] = @"C:\os\tmp"
        };
        var scrubbed = RigDriverRules.ScrubbedEnvironment(source, @"C:\scratch\run\temp");
        Assert.Equal([@"C:\scratch\run\temp", @"C:\scratch\run\temp"], new[] { scrubbed["TEMP"], scrubbed["TMP"] });
        Assert.Equal(["CLAUDE", "PATH", "SICK_DAYS", "TEMP", "TMP", "USERPROFILE"], scrubbed.Keys.Order(StringComparer.Ordinal));
        Assert.True(RigRules.IsScrubbed("CLAUDE_CONFIG_DIR"));
        Assert.False(RigRules.IsScrubbed("PATH"));
    }

    // ---- the tool allowlist, enforced ----

    [Fact]
    public void TheGateRefusesEveryPipeToolTheAllowlistLeavesOut()
    {
        var allowlist = new HashSet<string>(["ls", "wait", "search", "show", "limits"], StringComparer.Ordinal);
        foreach (var tool in new[] { "spawn", "send", "close", "read" }) Assert.False(RigRules.ToolAllowed(allowlist, tool), tool);
        foreach (var tool in new[] { "ls", "wait" }) Assert.True(RigRules.ToolAllowed(allowlist, tool), tool);
        // Not delegation tools: the handshake, a wait's receipt, the sub-agents' Stop hooks and the rules always go through.
        foreach (var method in new[] { "hello", "wait.ack", "hook.stop", "hook.stop_failure", "rules" }) Assert.True(RigRules.ToolAllowed(allowlist, method), method);
        // No allowlist allows every tool; the gated and ungated tools are the delegation tools, each once.
        foreach (var tool in RigRules.GatedTools) Assert.True(RigRules.ToolAllowed(null, tool));
        Assert.Equal(RigRules.DelegationTools.Order(StringComparer.Ordinal), RigRules.GatedTools.Concat(RigRules.UngatedTools).Order(StringComparer.Ordinal));
        Assert.Equal(new[] { TeamProtocol.Checkpoint, TeamProtocol.Close, TeamProtocol.EndTurn, TeamProtocol.List, TeamProtocol.Read, TeamProtocol.Send, TeamProtocol.Spawn, TeamProtocol.Tasks, TeamProtocol.Wait }.Order(StringComparer.Ordinal), RigRules.GatedTools);
        Assert.Equal(new[] { SicCommands.Limits, SicCommands.Search, SicCommands.Show }.Order(StringComparer.Ordinal), RigRules.UngatedTools);
    }

    [Fact]
    public void AnAllowlistTheRigCannotEnforceIsRefusedAsUnsupported()
    {
        Assert.Null(RigRules.CheckEnforceableAllowlist(null));
        Assert.Null(RigRules.CheckEnforceableAllowlist(["spawn", "wait", "search", "show", "limits"]));
        Assert.Null(RigRules.CheckEnforceableAllowlist(["mcp__sicterm__spawn", "mcp__sicterm__search", "show", "limits"]));
        foreach (var missing in RigRules.UngatedTools)
        {
            var refused = RigRules.CheckEnforceableAllowlist([.. RigRules.DelegationTools.Where(tool => tool != missing)]);
            Assert.NotNull(refused);
            Assert.StartsWith("unsupported", refused);
        }
        Assert.DoesNotContain("unsupported", RigRules.CheckEnforceableAllowlist(["*"]) ?? "unsupported");
    }

    [Fact]
    public void EveryControlPipeCallPassesTheRigGateFirst()
    {
        var teams = File.ReadAllText(Repo("src", "Sic.App", "MainWindow.Teams.cs")).ReplaceLineEndings("\n");
        Assert.Matches(new Regex(@"private async Task<JsonNode\?> TeamCallAsync\(string paneId, string method, JsonObject parameters, CancellationToken cancellationToken\)\n    \{\n#if SICTERM_TEST_RIG\n(        //[^\n]*\n)*        RigGateTool\(paneId, method\);\n#endif\n"), teams);
        var rig = File.ReadAllText(Repo("src", "Sic.App", "MainWindow.Rig.cs"));
        Assert.Contains("if (RigRules.ToolAllowed(_rigToolAllowlist, method)) return;", rig);
        // configure_teams clears what a call leaves out, and probe_tool answers through the gate itself.
        Assert.Contains("_rigFirstSpawnTier = tier;", rig);
        Assert.Contains("_rigToolAllowlist = allowlist;", rig);
        Assert.DoesNotContain("ContainsKey(\"auto_approve_first_spawn\")", rig);
        Assert.Contains("try { RigGateTool(\"probe\", method);", rig);
        // An Antigravity lead is recognized by its lead channel, not its id.
        Assert.Contains("AgentAdapters.Of(leadsVia).LeadChannel == LeadChannel.Plugin", rig);
        Assert.DoesNotContain("agent == \"agy\"", rig);
    }

    [Fact]
    public void RigFirstSpawnAtReadOnlyLowersCodexAndRefusesGrok()
    {
        // configure_teams accepts read-only (it validates against TeamTiers.Choices) and its comments say so.
        Assert.Contains(TeamTiers.ReadOnly, TeamTiers.Choices);
        var rig = File.ReadAllText(Repo("src", "Sic.App", "MainWindow.Rig.cs"));
        Assert.Contains("!TeamTiers.Choices.Contains(tier)", rig);
        Assert.Contains("(read-only, ask, auto-edit or auto)", rig);
        // The rig's automatic answer is built as the question's: the choices the ceiling resolves to, from the same list.
        var consentSource = File.ReadAllText(Repo("src", "Sic.App", "MainWindow.TeamConsent.cs"));
        Assert.Contains("SpawnChoice.ForTier(agents, ProfilesOn(target), answer.Tier, requestedEffort)", consentSource);
        // That answer at read-only, with Codex and Grok profiles agents may start: Codex is lowered to codex-read-only and covered;
        // Grok, which has no Read-only profile, is refused at launch resolution rather than started higher.
        var folder = Path.Combine(Path.GetTempPath(), "sic-rig-readonly");
        var agents = Sic.Core.Agents.BuiltInAgents.Create(folder).Select(agent => agent with { Enabled = true }).ToList();
        var profiles = TeamProfiles.Defaults().Select(profile => profile with { AllowSpawn = profile.Id is "codex-auto" or "codex-read-only" or "grok-auto" or "grok-default" }).ToList();
        var consent = new TeamConsent(TeamTiers.ReadOnly, SpawnChoice.ForTier(agents, profiles, TeamTiers.ReadOnly), []);
        var codex = agents.Single(agent => agent.Id == "codex");
        var lowered = TeamTiers.Resolve(profiles.Single(profile => profile.Id == "codex-auto"), TeamTiers.ReadOnly, profiles, codex.ToolId);
        Assert.Equal("codex-read-only", lowered?.Id);
        Assert.True(consent.Covers(lowered!, codex, null));
        var grok = agents.Single(agent => agent.Id == "grok");
        Assert.Null(TeamTiers.Resolve(profiles.Single(profile => profile.Id == "grok-auto"), TeamTiers.ReadOnly, profiles, grok.ToolId));
        Assert.Null(TeamTiers.Resolve(profiles.Single(profile => profile.Id == "grok-default"), TeamTiers.ReadOnly, profiles, grok.ToolId));
        Assert.False(consent.Covers(profiles.Single(profile => profile.Id == "grok-default"), grok, null));
    }

    [Fact]
    public void RigTeamSetup_AModeIsTheCeilingWithEveryVouchedBuiltIn_AndAListIsTheSwitches()
    {
        var rig = File.ReadAllText(Repo("src", "Sic.App", "MainWindow.Rig.cs"));
        // Each states both halves, so nothing of an earlier call is left.
        Assert.Contains("if (mode is not null) _preferences.TeamProfiles = [.. Profiles.Select(profile => profile with { AllowSpawn = TeamModes.Vouched(profile, ToolOfAgent) })];", rig);
        Assert.Contains("if (ids is not null) _preferences.TeamProfiles = [.. Profiles.Select(profile => profile with { AllowSpawn = ids.Contains(profile.Id) })];", rig);
        Assert.Contains("if (mode is not null || ids is not null) _preferences.TeamDefaultCeiling = TeamTiers.CeilingOf(mode ?? TeamModes.SafeAsk);", rig);
        Assert.Contains("Give mode or allow_profiles, not both.", rig);
        Assert.Contains("[\"mode\"] = TeamModeNow,", rig);
    }

    // ---- wait_comms ----

    [Fact]
    public void WaitCommsCountsOnlyLinesPastTheLastOneCounted()
    {
        System.Text.Json.Nodes.JsonObject Line(long id, string kind, string text = "") => new() { ["id"] = id, ["kind"] = kind, ["text"] = text };
        var entries = new System.Text.Json.Nodes.JsonArray(Line(1, "Task"), Line(2, "Reply", "first"), Line(3, "Message"), Line(4, "Reply", "second"), Line(6, "Reply", "third DONE"));
        Assert.Equal(2, RigDriverRules.MatchComms(entries, 0, "Reply", null, 1));
        // The first reply counted, the next wait sees the second, not the first again.
        Assert.Equal(4, RigDriverRules.MatchComms(entries, 2, "Reply", null, 1));
        Assert.Equal(6, RigDriverRules.MatchComms(entries, 2, "Reply", null, 2));
        Assert.Null(RigDriverRules.MatchComms(entries, 4, "Reply", null, 2));
        Assert.Equal(6, RigDriverRules.MatchComms(entries, 0, "Reply", "DONE", 1));
        Assert.Null(RigDriverRules.MatchComms(entries, 6, "Reply", null, 1));
        Assert.Null(RigDriverRules.MatchComms(entries, 0, "Quota", null, 1));
        Assert.Null(RigDriverRules.MatchComms(null, 0, "Reply", null, 1));
    }

    private static void Junction(string link, string target)
    {
        Directory.CreateDirectory(target);
        var mklink = Process.Start(new ProcessStartInfo("cmd.exe", ["/d", "/c", "mklink", "/J", link, target]) { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true })!;
        mklink.StandardOutput.ReadToEnd();
        mklink.WaitForExit();
        Assert.Equal(0, mklink.ExitCode);
    }

    // ---- the rig stays out of production code ----

    [Fact]
    public void SicAppCompilesTheRigOnlyWhenSicTermTestRigIsTrue()
    {
        var project = File.ReadAllText(Repo("src", "Sic.App", "Sic.App.csproj"));
        Assert.Matches(new Regex(@"<PropertyGroup Condition=""'\$\(SicTermTestRig\)' == 'true'"">\s*<DefineConstants>\$\(DefineConstants\);SICTERM_TEST_RIG</DefineConstants>"), project);
        Assert.Matches(new Regex(@"<ItemGroup Condition=""'\$\(SicTermTestRig\)' != 'true'"">\s*<Compile Remove=""MainWindow\.Rig\.cs"" />\s*<Compile Remove=""Rig\\\*\*"" />"), project);
        // SICTERM_TEST_RIG is defined in that one conditional group and nowhere else.
        Assert.Single(Regex.Matches(project, "SICTERM_TEST_RIG"));
        Assert.StartsWith("#if SICTERM_TEST_RIG", File.ReadAllText(Repo("src", "Sic.App", "MainWindow.Rig.cs")));
        Assert.StartsWith("#if SICTERM_TEST_RIG || SIC_RIG_SHARED", File.ReadAllText(Repo("src", "Sic.App", "Rig", "RigRules.cs")));
    }

    [Fact]
    public void EveryRigLineInTheAppsSharedFilesIsInsideTheRigsIf()
    {
        foreach (var file in Directory.EnumerateFiles(Repo("src", "Sic.App"), "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(Repo("src", "Sic.App"), file);
            if (relative.StartsWith("bin", StringComparison.OrdinalIgnoreCase) || relative.StartsWith("obj", StringComparison.OrdinalIgnoreCase)) continue;
            if (relative is "MainWindow.Rig.cs" || relative.StartsWith("Rig" + Path.DirectorySeparatorChar, StringComparison.Ordinal)) continue;
            var depth = 0;
            var inRig = new Stack<bool>();
            var lineNumber = 0;
            foreach (var line in File.ReadLines(file))
            {
                lineNumber++;
                var trimmed = line.TrimStart();
                if (trimmed.StartsWith("#if ", StringComparison.Ordinal)) { inRig.Push(trimmed.Contains("SICTERM_TEST_RIG", StringComparison.Ordinal)); depth++; continue; }
                if (trimmed.StartsWith("#endif", StringComparison.Ordinal)) { if (inRig.Count > 0) inRig.Pop(); depth--; continue; }
                var rigLine = line.Contains("RigPipe", StringComparison.Ordinal) || line.Contains("RigWorkspace", StringComparison.Ordinal) || line.Contains("Sic.Rig", StringComparison.Ordinal) || line.Contains("RigRules", StringComparison.Ordinal)
                    || line.Contains("StartRigIfRequested", StringComparison.Ordinal) || line.Contains("RigFirstSpawn", StringComparison.Ordinal)
                    || Markers.Any(marker => line.Contains(marker, StringComparison.Ordinal) && !trimmed.StartsWith("#if", StringComparison.Ordinal));
                if (rigLine) Assert.True(inRig.Contains(true), $"{relative}:{lineNumber} uses the rig outside #if SICTERM_TEST_RIG: {line.Trim()}");
            }
            Assert.Equal(0, depth);
        }
    }

    [Fact]
    public void SicCliAndSicCoreHoldNoRigCode()
    {
        foreach (var project in new[] { "Sic.Cli", "Sic.Core", "Sic.StatusLine" })
        {
            foreach (var file in Directory.EnumerateFiles(Repo("src", project), "*.*", SearchOption.AllDirectories)
                .Where(path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                .Where(path => !path.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar) && !path.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)))
            {
                var text = File.ReadAllText(file);
                foreach (var marker in Markers.Append("SicTermTestRig").Append("RigDriver").Append("RigRules"))
                    Assert.False(text.Contains(marker, StringComparison.Ordinal), $"{file} mentions {marker}.");
            }
        }
    }

    [Fact]
    public void TheDriverHasNoPackagesNoLockFileAndNothingInSrcReferencesIt()
    {
        var driver = File.ReadAllText(Repo("tests", "Sic.RigDriver", "Sic.RigDriver.csproj"));
        Assert.DoesNotContain("PackageReference", driver);
        Assert.DoesNotContain("ProjectReference", driver);
        Assert.Contains("<RestorePackagesWithLockFile>false</RestorePackagesWithLockFile>", driver);
        Assert.False(File.Exists(Repo("tests", "Sic.RigDriver", "packages.lock.json")));
        foreach (var project in Directory.EnumerateFiles(Repo("src"), "*.csproj", SearchOption.AllDirectories))
            Assert.DoesNotMatch(new Regex(@"<ProjectReference[^>]*RigDriver"), File.ReadAllText(project));
        Assert.DoesNotContain("RigDriver", File.ReadAllText(Repo("SuperIntelligentChat.slnx")));
    }

    // ---- the release's guard ----

    [Fact]
    public void BuildReleaseRunsBothRigChecksOnEveryRelease()
    {
        var lines = File.ReadAllLines(Repo("scripts", "Build-Release.ps1"));
        int Index(Func<string, bool> match, string what)
        {
            var at = Array.FindIndex(lines, line => match(line));
            Assert.True(at >= 0, "Build-Release.ps1 has no " + what + ".");
            return at;
        }
        var environment = Index(line => line == "& (Join-Path $PSScriptRoot 'Test-RigExclusion.ps1') -Environment", "environment check at the top level");
        var published = Index(line => line == "& (Join-Path $PSScriptRoot 'Test-RigExclusion.ps1') -Published $published", "publish check at the top level");
        var errorPreference = Index(line => line == "$ErrorActionPreference = 'Stop'", "$ErrorActionPreference = 'Stop'");
        var publish = Index(line => line.Contains("'Publish-App.ps1'", StringComparison.Ordinal), "Publish-App.ps1 call");
        var publishedKnown = Index(line => line.StartsWith("if (-not $published)", StringComparison.Ordinal), "check that Publish-App.ps1 said where it published");
        var pack = Index(line => line.Contains("dotnet vpk pack", StringComparison.Ordinal), "vpk pack");
        // Right after the error preference, before any check that a switch could skip; and after the publish, before vpk packs it.
        Assert.Equal(errorPreference + 3, environment);
        Assert.True(environment < publish);
        Assert.True(publishedKnown < published && published < pack);
        // Written at column 0, so neither sits inside an if, a SkipSmoke branch or any other block.
        Assert.DoesNotContain(lines.Take(pack), line => line.Contains("SkipSmoke", StringComparison.Ordinal) && line.Contains("Test-RigExclusion", StringComparison.Ordinal));
    }

    [Fact]
    public void TheExclusionScriptLooksForEveryMarkerInBothEncodings()
    {
        var script = File.ReadAllText(Repo("scripts", "Test-RigExclusion.ps1"));
        foreach (var marker in Markers) Assert.Contains("'" + marker + "'", script);
        Assert.Contains("[Text.Encoding]::UTF8", script);
        Assert.Contains("[Text.Encoding]::Unicode", script);
        Assert.Contains("'Sic.RigDriver*'", script);
        foreach (var file in new[] { "'SicTerm.dll'", "'SicTerm.exe'", "'cli\\sic.exe'", "'cli\\linux-x64\\sic'", "'win-x64'", "'linux-x64'" }) Assert.Contains(file, script);
    }

    [Fact]
    public void TheExclusionScriptPassesACleanPublishAndFailsEachKindOfRigTrace()
    {
        var root = Path.Combine(Path.GetTempPath(), "sic-rig-exclusion-" + Guid.NewGuid().ToString("N"));
        try
        {
            // A publish and the repository build behind it, as Build-Release.ps1 leaves them: <name>\publish and <name>\repo.
            string[] binaries = ["publish/SicTerm.dll", "publish/SicTerm.exe", "publish/cli/sic.exe", "publish/cli/linux-x64/sic",
                .. new[] { "win-x64", "linux-x64" }.SelectMany(runtime => new[] { "linked/sic.dll", "linked/Sic.Core.dll", "sic.dll" }.Select(file => "repo/src/Sic.Cli/obj/Release/net10.0/" + runtime + "/" + file)),
                "repo/src/Sic.Core/bin/Release/net10.0/Sic.Core.dll"];
            const string Linux = "publish/cli/linux-x64/sic", Digest = Linux + ".sha256";
            void Sign(string folder) => File.WriteAllText(Path.Combine(folder, Digest), Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(folder, Linux)))) + "\n");
            string Fixture(string name, Action<string>? spoil = null)
            {
                var folder = Path.Combine(root, name);
                foreach (var file in binaries)
                {
                    var path = Path.Combine(folder, file);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllBytes(path, [.. Header(file), .. Encoding.Unicode.GetBytes("--data-dir --open sicterm-pipe"), .. Enumerable.Range(0, 4096).Select(i => (byte)(i * 31))]);
                }
                File.WriteAllText(Path.Combine(folder, "repo/src/Sic.Cli/Sic.Cli.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><AssemblyName>sic</AssemblyName></PropertyGroup></Project>");
                File.WriteAllText(Path.Combine(folder, "repo/src/Sic.Core/Sic.Core.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
                Sign(folder);
                spoil?.Invoke(folder);
                return folder;
            }
            void Append(string file, byte[] bytes) { using var stream = new FileStream(file, FileMode.Append); stream.Write(bytes); }
            var refused = new List<string>();
            void Refused(Action<string> spoil) => refused.Add(Fixture("spoiled-" + refused.Count, spoil));

            var clean = RunScript("-Published", Fixture("clean"));
            Assert.True(clean.Exit == 0, clean.Output);
            foreach (var marker in Markers)
            {
                Refused(folder => Append(Path.Combine(folder, "publish/SicTerm.dll"), Encoding.Unicode.GetBytes(marker)));
                Refused(folder => Append(Path.Combine(folder, "publish/cli/sic.exe"), Encoding.UTF8.GetBytes(marker)));
                // sic.exe's own bytes are compressed: the uncompressed assemblies its bundle holds are searched too.
                foreach (var runtime in new[] { "win-x64", "linux-x64" })
                {
                    Refused(folder => Append(Path.Combine(folder, "repo/src/Sic.Cli/obj/Release/net10.0", runtime, "linked/Sic.Core.dll"), Encoding.Unicode.GetBytes(marker)));
                    Refused(folder => Append(Path.Combine(folder, "repo/src/Sic.Cli/obj/Release/net10.0", runtime, "linked/sic.dll"), Encoding.UTF8.GetBytes(marker)));
                }
                // With its digest made again, so that the marker alone is what is wrong.
                foreach (var encoding in new[] { Encoding.UTF8, Encoding.Unicode }) Refused(folder => { Append(Path.Combine(folder, Linux), encoding.GetBytes(marker)); Sign(folder); });
            }
            Refused(folder => Append(Path.Combine(folder, "repo/src/Sic.Cli/obj/Release/net10.0/win-x64/sic.dll"), Encoding.Unicode.GetBytes("sic-rig-")));
            Refused(folder => Append(Path.Combine(folder, "repo/src/Sic.Cli/obj/Release/net10.0/linux-x64/sic.dll"), Encoding.Unicode.GetBytes("sic-rig-")));
            Refused(folder => Append(Path.Combine(folder, "repo/src/Sic.Core/bin/Release/net10.0/Sic.Core.dll"), Encoding.Unicode.GetBytes("--rig-pipe")));
            Refused(folder => Append(Path.Combine(folder, "publish/SicTerm.exe"), Encoding.Unicode.GetBytes("sic-rig-")));
            Refused(folder => File.WriteAllBytes(Path.Combine(folder, "publish/cli/Sic.RigDriver.dll"), [0]));
            // Every file is required: one missing is one that cannot be vouched for.
            foreach (var file in binaries) Refused(folder => File.Delete(Path.Combine(folder, file)));
            Refused(folder => File.Delete(Path.Combine(folder, Digest)));
            Refused(folder => Append(Path.Combine(folder, Linux), [0]));
            // The projects sic.exe is built from carry no rig define or rig file.
            Refused(folder => File.WriteAllText(Path.Combine(folder, "repo/src/Sic.Cli/Sic.Cli.csproj"), "<Project><PropertyGroup><DefineConstants>SICTERM_TEST_RIG</DefineConstants></PropertyGroup></Project>"));
            Refused(folder => File.WriteAllText(Path.Combine(folder, "repo/src/Sic.Core/Sic.Core.csproj"), "<Project><ItemGroup><Compile Include=\"..\\Sic.App\\Rig\\RigRules.cs\" /></ItemGroup></Project>"));

            var answers = RunEach("Test-RigExclusion.ps1", refused.Select(folder => new[] { "-Published", Path.Combine(folder, "publish"), "-Repository", Path.Combine(folder, "repo") }));
            Assert.All(answers, answer => Assert.Matches("^refused: (Rig exclusion|Linux helper): ", answer));

            Assert.Equal(0, RunScript("-Environment", null, rigVariable: null).Exit);
            Assert.NotEqual(0, RunScript("-Environment", null, rigVariable: "true").Exit);
            Assert.NotEqual(0, RunScript("-Environment", null, rigVariable: "false").Exit);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    /// <summary>What a file of a publish begins with: a Windows program's two letters, or an x86-64 ELF executable's header.</summary>
    private static byte[] Header(string file)
    {
        if (!file.EndsWith("cli/linux-x64/sic", StringComparison.Ordinal)) return "MZ"u8.ToArray();
        var elf = new byte[64];
        "\u007fELF"u8.CopyTo(elf);
        (elf[4], elf[5], elf[16], elf[18]) = (2, 1, 3, 0x3E);
        return elf;
    }

    [Fact]
    public void TheLinuxHelperCheck_TakesOneProperExecutableWithItsDigest_AndTheSameInEachPackage()
    {
        var root = Path.Combine(Path.GetTempPath(), "sic-linux-helper-" + Guid.NewGuid().ToString("N"));
        try
        {
            var count = 0;
            // A publish, and the two packages made from it as vpk lays them out.
            string Fixture(Action<string>? spoil = null, Action<string>? spoilPacked = null, string cli = "cli/linux-x64/", string? second = null)
            {
                var folder = Path.Combine(root, "fixture-" + count++);
                foreach (var file in new[] { "publish/cli/sic.exe", "publish/cli/linux-x64/sic" })
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, file))!);
                    File.WriteAllBytes(Path.Combine(folder, file), [.. Header(file), .. Enumerable.Range(0, 4096).Select(i => (byte)(i * 31))]);
                }
                Sign(folder);
                spoilPacked?.Invoke(folder);
                foreach (var (package, inside) in new[] { ("app.zip", "current"), ("app.nupkg", "lib/app") })
                {
                    using var archive = ZipFile.Open(Path.Combine(folder, package), ZipArchiveMode.Create);
                    foreach (var file in Directory.EnumerateFiles(Path.Combine(folder, "publish"), "*", SearchOption.AllDirectories))
                        archive.CreateEntryFromFile(file, inside + "/" + Path.GetRelativePath(Path.Combine(folder, "publish"), file).Replace('\\', '/').Replace("cli/linux-x64/", cli));
                    if (second is not null) archive.CreateEntryFromFile(Linux(folder), second);
                }
                spoil?.Invoke(folder);
                return folder;
            }
            string Linux(string folder) => Path.Combine(folder, "publish/cli/linux-x64/sic");
            void Sign(string folder) => File.WriteAllText(Linux(folder) + ".sha256", Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Linux(folder)))) + "\n");
            void Set(string folder, int at, byte value) { var bytes = File.ReadAllBytes(Linux(folder)); bytes[at] = value; File.WriteAllBytes(Linux(folder), bytes); Sign(folder); }
            string[] Arguments(string folder, string? package = null) => ["-Published", Path.Combine(folder, "publish"), .. package is null ? Array.Empty<string>() : ["-Package", Path.Combine(folder, package)]];
            string[] both = ["app.zip", "app.nupkg"];

            foreach (var package in both.Prepend(null)) { var clean = RunPowerShell("Test-LinuxHelper.ps1", Arguments(Fixture(), package)); Assert.True(clean.Exit == 0, clean.Output); }
            (string Folder, string? Package, string Says)[] refused =
            [
                (Fixture(folder => File.Delete(Linux(folder))), null, "missing"),
                (Fixture(folder => File.Delete(Linux(folder) + ".sha256")), null, "missing"),
                (Fixture(folder => File.WriteAllText(Linux(folder) + ".dbg", "x")), null, "does not ship"),
                (Fixture(folder => File.WriteAllText(Path.Combine(folder, "publish/cli/sic.exe"), "#!/bin/sh")), null, "not a Windows program"),
                (Fixture(folder => Set(folder, 0, 0)), null, "not an ELF"),
                (Fixture(folder => Set(folder, 4, 1)), null, "x86-64"),
                (Fixture(folder => Set(folder, 18, 0xB7)), null, "x86-64"), // arm64
                (Fixture(folder => Set(folder, 16, 1)), null, "not an executable"),
                (Fixture(folder => File.AppendAllText(Linux(folder), "x")), null, "SHA-256"),
                (Fixture(folder => File.WriteAllText(Linux(folder) + ".sha256", File.ReadAllText(Linux(folder) + ".sha256").Replace("\n", "\r\n"))), null, "SHA-256"),
                (Fixture(folder => File.WriteAllText(Linux(folder) + ".sha256", File.ReadAllText(Linux(folder) + ".sha256").ToUpperInvariant())), null, "SHA-256"),
                // Each package by itself: people unzip the one, and SicTerm updates from the other.
                .. both.SelectMany(package => new (string, string?, string)[]
                {
                    (Fixture(folder => Set(folder, 100, 1)), package, "not the one that was published"),
                    (Fixture(folder => File.Delete(Path.Combine(folder, package))), package, "no package"),
                    (Fixture(spoil: folder => { File.WriteAllBytes(Linux(folder), Header("cli/linux-x64/sic")); Sign(folder); }, spoilPacked: folder => File.Delete(Linux(folder))), package, "found: none"),
                    // There, but not where SicTerm looks: another folder, another case, or a second copy beside the right one.
                    (Fixture(cli: "other/cli/linux-x64/"), package, "nowhere else"),
                    (Fixture(cli: "linux-x64/"), package, "nowhere else"),
                    (Fixture(cli: "CLI/linux-x64/"), package, "nowhere else"),
                    (Fixture(second: "old/cli/linux-x64/sic"), package, "nowhere else")
                }),
                // Neither package's layout.
                (Fixture(folder => File.Move(Path.Combine(folder, "app.zip"), Path.Combine(folder, "app.7z"))), "app.7z", "neither a .zip nor a .nupkg")
            ];
            var answers = RunEach("Test-LinuxHelper.ps1", refused.Select(item => Arguments(item.Folder, item.Package)));
            foreach (var (item, answer) in refused.Zip(answers)) { Assert.StartsWith("refused: Linux helper: ", answer); Assert.Contains(item.Says, answer); }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void TheLinuxHelperIsCheckedOnEveryPublish_AndInThePackagesBeforeAnythingIsUploaded()
    {
        var publish = File.ReadAllText(Repo("scripts", "Publish-App.ps1"));
        var check = publish.IndexOf("\n& (Join-Path $PSScriptRoot 'Test-LinuxHelper.ps1') -Published $target", StringComparison.Ordinal);
        Assert.InRange(check, publish.IndexOf("\ndotnet publish ", StringComparison.Ordinal) + 1, publish.IndexOf("\nif ($Smoke)", StringComparison.Ordinal));
        var release = File.ReadAllText(Repo("scripts", "Build-Release.ps1"));
        // At the block's own level, four spaces in, so that no switch leaves it out.
        check = release.IndexOf("\n    & (Join-Path $PSScriptRoot 'Test-LinuxHelper.ps1') -Published $published -Package (Join-Path $OutputDir \"$packageId-win-Portable.zip\"), (Join-Path $OutputDir \"$packageId-$Version-full.nupkg\")", StringComparison.Ordinal);
        Assert.InRange(check, release.IndexOf("    dotnet vpk pack", StringComparison.Ordinal) + 1, release.IndexOf("\n    if ($Upload) {", StringComparison.Ordinal));
        Assert.True(check < release.IndexOf("dotnet vpk upload", StringComparison.Ordinal));
    }

    /// <summary>Runs the script as Build-Release.ps1 does; a fixture folder holds the publish and the repository build it checks.</summary>
    private static (int Exit, string Output) RunScript(string mode, string? fixture, string? rigVariable = null)
    {
        return RunPowerShell("Test-RigExclusion.ps1", fixture is null ? [mode] : [mode, .. new[] { Path.Combine(fixture, "publish"), "-Repository", Path.Combine(fixture, "repo") }], rigVariable);
    }

    /// <summary>
    /// Runs a script once for each set of arguments, all in one PowerShell, since starting one takes far longer than the script does. An
    /// answer for each: ok, or refused with the message it threw.
    /// </summary>
    private static string[] RunEach(string script, IEnumerable<string[]> runs)
    {
        var file = Path.Combine(Path.GetTempPath(), "sic-run-each-" + Guid.NewGuid().ToString("N") + ".ps1");
        static string Quote(string text) => text.StartsWith('-') ? text : "'" + text.Replace("'", "''") + "'";
        var lines = runs.Select(arguments => "try { $null = & " + Quote(Repo("scripts", script)) + " " + string.Join(' ', arguments.Select(Quote)) + "; 'ok' } catch { 'refused: ' + $_.Exception.Message }").ToArray();
        try
        {
            File.WriteAllLines(file, lines);
            var run = RunPowerShell(file, []);
            Assert.True(run.Exit == 0, run.Output);
            var answers = run.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.Equal(lines.Length, answers.Length);
            return answers;
        }
        finally { File.Delete(file); }
    }

    internal static (int Exit, string Output) RunPowerShell(string script, string[] arguments, string? rigVariable = null)
    {
        var pwsh = PowerShellLocator.FindPowerShell7() ?? throw new InvalidOperationException("PowerShell 7 is needed to run scripts\\" + script + ", as Build-Release.ps1 does.");
        var start = new ProcessStartInfo(pwsh) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-File", Repo("scripts", script) }.Concat(arguments)) start.ArgumentList.Add(argument);
        start.Environment.Remove("SicTermTestRig");
        if (rigVariable is not null) start.Environment["SicTermTestRig"] = rigVariable;
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(60_000), script + " did not finish within a minute.");
        return (process.ExitCode, output.Result + error.Result);
    }

    internal static string Repo(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "SuperIntelligentChat.slnx"))) directory = directory.Parent;
        Assert.NotNull(directory);
        return Path.Combine([directory!.FullName, .. parts]);
    }
}
