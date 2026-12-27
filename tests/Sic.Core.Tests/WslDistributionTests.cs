using System.Text;
using Sic.Core.Hosts;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>Stands in for <c>wsl.exe</c>: answers what a test says and keeps what it was asked. No test here, or anywhere, starts the real one.</summary>
internal sealed class FakeWsl(Func<WslCommand, Task<WslCommandResult>> answer) : IWslCommands
{
    private readonly Lock _lock = new();
    private readonly List<WslCommand> _asked = [];

    public FakeWsl(Func<WslCommand, WslCommandResult> answer) : this(command => Task.FromResult(answer(command))) { }

    public IReadOnlyList<WslCommand> Asked { get { lock (_lock) return [.. _asked]; } }

    /// <summary>The commands that would have started a distribution.</summary>
    public IEnumerable<WslCommand> Executed => Asked.Where(command => command.Arguments.Contains("--exec"));

    public Task<WslCommandResult> RunAsync(WslCommand command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_lock) _asked.Add(command);
        return answer(command);
    }

    public static WslCommandResult Wide(string text, int exit = 0, bool mark = false) => new(exit, [.. mark ? Encoding.Unicode.Preamble.ToArray() : [], .. Encoding.Unicode.GetBytes(text)], "");

    /// <summary>A PC with these distributions, its lists in German; an <c>--exec</c> goes to <paramref name="run"/>.</summary>
    public static FakeWsl With((string Name, int Generation, bool Running)[] distributions, Func<WslCommand, WslCommandResult>? run = null) => new(command =>
    {
        if (command.Arguments.Contains("--exec")) return run?.Invoke(command) ?? throw new InvalidOperationException("Nothing was to run in a distribution.");
        if (command.Arguments.Contains("--verbose"))
            return Wide("  NAME                   STATUS           VERSION\r\n" + string.Concat(distributions.Select((item, index) => $"{(index == 0 ? '*' : ' ')} {item.Name,-22} {(item.Running ? "Wird ausgeführt" : "Beendet"),-16} {item.Generation}\r\n")));
        if (!command.Arguments.Contains("--running")) return Wide(string.Concat(distributions.Select(item => item.Name + "\r\n")));
        var running = distributions.Where(item => item.Running).ToList();
        return running.Count == 0 ? Wide("Es werden keine Verteilungen ausgeführt.\r\n", -1) : Wide(string.Concat(running.Select(item => item.Name + "\r\n")));
    });

    public static byte[] Probe(string architecture = "x86_64", string library = "glibc 2.39", string uid = "1000", string home = "/home/me", string runtime = "/run/user/1000", string drive = "/mnt/c/") =>
        Encoding.UTF8.GetBytes(string.Join('\0', architecture, library, uid, home, runtime, drive) + "\0");
}

public sealed class WslDistributionTests
{
    private static readonly WslDistribution Ubuntu = new("Ubuntu", 2, true);

    // ---- the lists ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Decode_ReadsUtf16_WithOrWithoutItsMark(bool mark)
    {
        var bytes = FakeWsl.Wide("Ubuntu\r\nDébian 日本\r\n", mark: mark).Output;
        Assert.Equal(["Ubuntu", "Débian 日本"], WslListing.Names(WslListing.Decode(bytes)));
    }

    [Fact]
    public void Decode_ReadsUtf8_WithOrWithoutItsMark_AndNothing()
    {
        Assert.Equal("Débian\n", WslListing.Decode("Débian\n"u8));
        Assert.Equal("Débian\n", WslListing.Decode([.. Encoding.UTF8.Preamble, .. "Débian\n"u8]));
        Assert.Equal("", WslListing.Decode([]));
        // Cut in the middle of a character: what came whole is read.
        Assert.Equal("Ub", WslListing.Decode([.. Encoding.Unicode.GetBytes("Ub"), 0x75]));
    }

    [Fact]
    public void Names_LeaveOutWhatNoDistributionIsCalled() =>
        Assert.Equal(["Ubuntu", "My Distro"], WslListing.Names("Ubuntu\r\n\r\n-d\r\nubuntu\r\nMy Distro \r\n../x\r\n"));

    [Fact]
    public void Generations_ComeFromTheLastColumn_WhateverTheLanguage()
    {
        const string text = "  名前              状態           バージョン\r\n* Ubuntu          実行中         2\r\n  Ubuntu 24       停止           1\r\n  Alpine\t\tStopped 2\r\n";
        var found = WslListing.Rows(text, ["Ubuntu", "Ubuntu 24", "Alpine", "Gone"]);
        Assert.Equal(((2, "実行中"), (1, "停止"), (2, "Stopped"), false), (found["Ubuntu"], found["Ubuntu 24"], found["Alpine"], found.ContainsKey("Gone")));
    }

    [Fact]
    public async Task List_GivesEachDistributionItsVersionAndWhetherItRuns()
    {
        var wsl = new WslHost(FakeWsl.With([("Ubuntu", 2, true), ("Ubuntu Old", 1, false), ("Alpine", 2, false)]));
        var inventory = await wsl.ListAsync();
        Assert.True(inventory.Known);
        // The other two are not among the running ones, and what their state is called is not known.
        Assert.Equal([new("Ubuntu", 2, true), new("Ubuntu Old", 1, false, StateKnown: false), new("Alpine", 2, false, StateKnown: false)], inventory.Distributions);
        Assert.Equal((WslPresence.Running, WslPresence.Unknown, WslPresence.Missing), (inventory.PresenceOf("ubuntu"), inventory.PresenceOf("Alpine"), inventory.PresenceOf("Debian")));
        // The registered spelling, however it was asked for.
        Assert.Equal("Ubuntu Old", inventory.Find("ubuntu old")!.Name);
    }

    [Fact]
    public async Task List_WithNoneRunning_TakesTheSentenceForNoName()
    {
        // In a language its state is not known in, it is not certain to be stopped.
        var inventory = await new WslHost(FakeWsl.With([("Ubuntu", 2, false)])).ListAsync();
        Assert.False(Assert.Single(inventory.Distributions).Running);
        Assert.Equal((WslPresence.Unknown, false), (inventory.PresenceOf("Ubuntu"), inventory.IsStopped("Ubuntu")));
        var english = await Listing("Stopped", FakeWsl.Wide("There are no running distributions.\r\n", -1)).ListAsync();
        Assert.Equal((WslPresence.Offline, true), (english.PresenceOf("Ubuntu"), english.IsStopped("ubuntu")));
    }

    /// <summary>A PC with Ubuntu, in this state by one list, and what the list of the running ones gives.</summary>
    private static WslHost Listing(string state, WslCommandResult running, int verboseExit = 0) => new(new FakeWsl(command => command.Arguments.Contains("--running") ? running
        : command.Arguments.Contains("--verbose") ? FakeWsl.Wide("  NAME      STATE     VERSION\r\n* Ubuntu    " + state + "    2\r\n", verboseExit) : FakeWsl.Wide("Ubuntu\r\n")));

    [Theory]
    [InlineData("Stopped", "", 0, true)]
    [InlineData("Beendet", "", 0, false)]
    [InlineData("Installing", "", 0, false)]
    [InlineData("Converting", "", 0, false)]
    [InlineData("Uninstalling", "", 0, false)]
    [InlineData("Not Stopped", "", 0, false)]
    [InlineData("Stopped", "Something failed.", -1, true)]
    [InlineData("Beendet", "Something failed.", -1, false)]
    [InlineData("Running", "Something failed.", -1, false)]
    [InlineData("Running", "", 0, false)]
    [InlineData("Installing", "Something failed.", 1, false)]
    [InlineData("Running", "Ubuntu", 0, false)]
    [InlineData("Stopped", "Ubuntu", 0, false)]
    public async Task OnlyADistributionThatIsSaidToBeStopped_IsCertainToBe(string state, string running, int exit, bool stopped)
    {
        var inventory = await Listing(state, FakeWsl.Wide(running + "\r\n", exit)).ListAsync();
        Assert.Equal(stopped, inventory.IsStopped("Ubuntu"));
        Assert.Equal(stopped, inventory.PresenceOf("Ubuntu") == WslPresence.Offline);
        Assert.False(inventory.IsStopped("Debian"));
    }

    [Fact]
    public async Task List_IsEmpty_OnlyWhenWindowsHasNoneRegistered()
    {
        var absent = await new WslHost(new FakeWsl((Func<WslCommand, WslCommandResult>)(_ => throw new FileNotFoundException("wsl.exe")))).ListAsync();
        Assert.True(absent.HasNone);
        Assert.Equal(WslPresence.Missing, absent.PresenceOf("Ubuntu"));
        // Windows had one a moment ago, or this would not have been asked: a sentence may be of anything, a refusal of access as well.
        var none = await new WslHost(new FakeWsl(_ => FakeWsl.Wide("Windows Subsystem for Linux has no installed distributions.\r\nhttps://aka.ms/wslstore\r\n", -1))).ListAsync();
        var quiet = await new WslHost(new FakeWsl(_ => FakeWsl.Wide("Windows Subsystem for Linux has no installed distributions.\r\nSee 'wsl.exe --list --online'\r\n"))).ListAsync();
        var denied = await new WslHost(new FakeWsl(_ => FakeWsl.Wide("Access is denied.\r\nError code: Wsl/E_ACCESSDENIED\r\n", -1))).ListAsync();
        // The names came, and what is said of them did not.
        var failed = await Listing("Stopped", FakeWsl.Wide(""), verboseExit: 1).ListAsync();
        var garbled = await new WslHost(new FakeWsl(command => FakeWsl.Wide(command.Arguments.Contains("--verbose") ? "?\r\n" : "Ubuntu\r\n"))).ListAsync();
        foreach (var inventory in new[] { none, quiet, denied, failed, garbled })
        {
            Assert.False(inventory.Known || inventory.HasNone || inventory.IsStopped("Ubuntu"));
            Assert.Equal(WslPresence.Unknown, inventory.PresenceOf("Ubuntu"));
        }
    }

    [Fact]
    public async Task AName_NothingMoreIsReadOf_IsThere_AndNotMissing()
    {
        var inventory = await new WslHost(new FakeWsl(command => command.Arguments.Contains("--running") ? FakeWsl.Wide("")
            : FakeWsl.Wide(command.Arguments.Contains("--verbose") ? "* Ubuntu Stopped 2\r\n  Debian ?\r\n" : "Ubuntu\r\nDebian\r\n"))).ListAsync();
        Assert.Equal(["Debian"], inventory.Unclear);
        Assert.Equal((WslPresence.Offline, WslPresence.Unknown, WslPresence.Missing), (inventory.PresenceOf("Ubuntu"), inventory.PresenceOf("debian"), inventory.PresenceOf("Alpine")));
    }

    [Fact]
    public async Task List_ThatCannotBeRead_IsNoNewsOfAnyDistribution()
    {
        var inventory = await new WslHost(new FakeWsl((Func<WslCommand, WslCommandResult>)(_ => throw new TimeoutException("Too long.")))).ListAsync();
        Assert.False(inventory.Known);
        Assert.Equal(WslPresence.Unknown, inventory.PresenceOf("Ubuntu"));
        Assert.Contains("Too long.", inventory.Problem);
    }

    [Fact]
    public async Task List_NeverRunsAnythingInADistribution()
    {
        var wsl = FakeWsl.With([("Ubuntu", 2, false)]);
        await new WslHost(wsl).ListAsync();
        Assert.All(wsl.Asked, command => Assert.Equal("--list", command.Arguments[0]));
        Assert.Empty(wsl.Executed);
    }

    // ---- who may start one ----

    [Theory]
    [InlineData(WslAccessReason.Inventory, false)]
    [InlineData(WslAccessReason.HistoryRefresh, false)]
    [InlineData(WslAccessReason.FolderCheck, false)]
    [InlineData(WslAccessReason.PlaceholderRestore, false)]
    [InlineData(WslAccessReason.BridgeRecovery, false)]
    [InlineData(WslAccessReason.Maintenance, false)]
    [InlineData(WslAccessReason.Enable, true)]
    [InlineData(WslAccessReason.Repair, true)]
    [InlineData(WslAccessReason.Remove, true)]
    [InlineData(WslAccessReason.StartTerminal, true)]
    [InlineData(WslAccessReason.Reconnect, true)]
    public async Task OnlyWhatTheUserAskedFor_StartsADistribution(WslAccessReason reason, bool starts)
    {
        Assert.Equal(starts, ExplicitWslWakePolicy.Instance.MayStart(reason));
        // Whatever the last list said: one that was running can have stopped since.
        var wsl = FakeWsl.With([("Ubuntu", 2, true)], _ => new(0, [], ""));
        var run = new WslHost(wsl).ExecuteAsync("Ubuntu", reason, "/bin/true", [], TimeSpan.FromSeconds(1));
        if (starts) await run;
        else await Assert.ThrowsAsync<WslAsleepException>(() => run);
        Assert.Equal(starts ? 1 : 0, wsl.Executed.Count());
    }

    [Fact]
    public void AReasonNobodyDecidedOn_StartsNothing()
    {
        Assert.Equal(11, Enum.GetValues<WslAccessReason>().Length);
        Assert.False(ExplicitWslWakePolicy.Instance.MayStart((WslAccessReason)999));
    }

    [Fact]
    public async Task AnotherPolicyCanBePutInItsPlace()
    {
        var wsl = FakeWsl.With([("Ubuntu", 2, true)], _ => new(0, [], ""));
        await Assert.ThrowsAsync<WslAsleepException>(() => new WslHost(wsl, new Never()).ExecuteAsync("Ubuntu", WslAccessReason.Enable, "/bin/true", [], TimeSpan.FromSeconds(1)));
        Assert.Empty(wsl.Asked);
    }

    private sealed class Never : IWslWakePolicy { public bool MayStart(WslAccessReason reason) => false; }

    [Fact]
    public async Task AProgramsArguments_ArriveEachAsItIs_AfterTheDistribution()
    {
        var wsl = FakeWsl.With([], _ => new(0, [], ""));
        await new WslHost(wsl).ExecuteAsync("My Distro", WslAccessReason.Enable, "/bin/echo", ["a b", "$(id)", "\"", ""], TimeSpan.FromSeconds(1));
        Assert.Equal(["-d", "My Distro", "--exec", "/bin/echo", "a b", "$(id)", "\"", ""], wsl.Asked.Single().Arguments);
        await Assert.ThrowsAsync<ArgumentException>(() => new WslHost(wsl).ExecuteAsync("--shutdown", WslAccessReason.Enable, "/bin/true", [], TimeSpan.FromSeconds(1)));
    }

    // ---- the look at one ----

    [Fact]
    public async Task Probe_RunsTheFixedScript_WithNothingWrittenIntoIt()
    {
        var wsl = FakeWsl.With([], _ => new(0, FakeWsl.Probe(), ""));
        Assert.Equal(new WslCapabilities(1000, "/home/me", "/run/user/1000", "/mnt"), await WslProbe.RunAsync(new(wsl), Ubuntu, WslAccessReason.Enable));
        var asked = wsl.Asked.Single();
        Assert.Equal(["-d", "Ubuntu", "--exec", "/bin/sh", "-c", WslProbe.Script], asked.Arguments);
        Assert.Equal((TimeSpan.FromSeconds(15), 16 * 1024), (asked.Timeout, asked.Limit));
        Assert.DoesNotContain('\r', WslProbe.Script);
        Assert.Contains("wslpath -u 'C:\\'", WslProbe.Script);
    }

    [Fact]
    public async Task Probe_OfAWsl1Distribution_IsRefused_WithoutStartingIt()
    {
        var wsl = FakeWsl.With([("Old", 1, false)]);
        var refused = await Assert.ThrowsAsync<WslException>(() => WslProbe.RunAsync(new(wsl), new("Old", 1, false), WslAccessReason.Enable));
        Assert.Equal(WslProbe.NeedsWsl2, refused.Message);
        Assert.Empty(wsl.Asked);
    }

    [Theory]
    [InlineData("aarch64", "glibc 2.39", WslProbe.NeedsX64)]
    [InlineData("arm64", "glibc 2.39", WslProbe.NeedsX64)]
    [InlineData("x86_64", "musl", WslProbe.NeedsGlibc)]
    [InlineData("x86_64", "", WslProbe.UnknownLibc)]
    [InlineData("x86_64", "glibc ", WslProbe.UnknownLibc)]
    [InlineData("x86_64", "bionic 1", WslProbe.UnknownLibc)]
    public void Probe_SaysWhyADistributionCannotBeUsed(string architecture, string library, string message)
    {
        Assert.Equal(message, Assert.Throws<WslException>(() => WslProbe.Read(FakeWsl.Probe(architecture, library))).Message);
        Assert.DoesNotContain("you", message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("/mnt/c/", "/mnt")]
    [InlineData("/mnt/c", "/mnt")]
    [InlineData("/windows drives/c/", "/windows drives")]
    [InlineData("/c/", "/")]
    [InlineData("", null)]
    [InlineData("/media/system", null)]
    [InlineData("C:\\", null)]
    public void Probe_TakesTheDrivesFolderFromTheAnswer_AndNeverAssumesOne(string drive, string? drives) => Assert.Equal(drives, WslProbe.Read(FakeWsl.Probe(drive: drive)).Drives);

    [Theory]
    [InlineData("/mnt", @"C:\Users\Me\my project", "/mnt/c/Users/Me/my project")]
    [InlineData("/mnt", @"D:\", "/mnt/d")]
    [InlineData("/", @"C:\a", "/c/a")]
    // Nothing is above a drive, for Windows or for this: no path of one leads out of where it is mounted.
    [InlineData("/mnt", @"C:\..\..\home\me", "/mnt/c/home/me")]
    [InlineData("/mnt", @"C:\repo\..\..\..\..\etc", "/mnt/c/etc")]
    [InlineData("/mnt", "C:/a/../../../../home/me", "/mnt/c/home/me")]
    [InlineData("/mnt", @"C:\..\d\x", "/mnt/c/d/x")]
    [InlineData("/mnt", @"C:\a\.\b\..\c", "/mnt/c/a/c")]
    [InlineData("/mnt", @"C:\..", "/mnt/c")]
    [InlineData("/", @"C:\..\..\home\me", "/c/home/me")]
    [InlineData("/win", @"\\server\share", null)]
    [InlineData("/win", @"C:relative", null)]
    [InlineData(null, @"C:\a", null)]
    public void AWindowsFolder_IsNamedAsTheDistributionHasIt(string? drives, string folder, string? there) => Assert.Equal(there, new WslCapabilities(1000, "/home/me", null, drives).FromWindows(folder));

    [Theory]
    [InlineData("/mnt", "/mnt/c/Work/My App", @"C:\Work\My App")]
    [InlineData("/mnt", "/mnt/d/", @"D:\")]
    [InlineData("/", "/c/Work", @"C:\Work")]
    [InlineData("/win/drives", "/win/drives/c/a/../b", @"C:\b")]
    [InlineData("/mnt", "/mnt/wsl/x", null)]
    [InlineData("/mnt", "/mnt", null)]
    [InlineData("/mnt", "/mnt2/c/x", null)]
    [InlineData("/mnt", "/home/me", null)]
    [InlineData("/mnt", "/mnt/c/a\\b", null)]
    [InlineData("/mnt", "mnt/c", null)]
    [InlineData(null, "/mnt/c/x", null)]
    public void AFolderOfADistribution_IsNamedAsWindowsHasIt(string? drives, string folder, string? there) => Assert.Equal(there, new WslCapabilities(1000, "/home/me", null, drives).ToWindows(folder));

    [Theory]
    [InlineData("-1", "/home/me")]
    [InlineData("me", "/home/me")]
    [InlineData("4294967296", "/home/me")]
    [InlineData("1000", "")]
    [InlineData("1000", "home/me")]
    [InlineData("1000", "/")]
    [InlineData("1000", "/home/m\ne")]
    public void Probe_RefusesAUserOrAHomeThatIsNone(string uid, string home) => Assert.Throws<WslException>(() => WslProbe.Read(FakeWsl.Probe(uid: uid, home: home)));

    [Fact]
    public void Probe_WithoutARuntimeFolder_GoesOn() => Assert.Null(WslProbe.Read(FakeWsl.Probe(runtime: "")).RuntimeFolder);

    [Fact]
    public void Probe_TakesExactlySixFieldsOfUtf8()
    {
        var whole = FakeWsl.Probe();
        Assert.Throws<WslException>(() => WslProbe.Read([]));
        Assert.Throws<WslException>(() => WslProbe.Read(whole.AsSpan(..^1)));
        Assert.Throws<WslException>(() => WslProbe.Read([.. whole, .. "more\0"u8]));
        Assert.Throws<WslException>(() => WslProbe.Read("x86_64\0glibc 2.39\0"u8));
        Assert.Throws<WslException>(() => WslProbe.Read([.. "x86_64\0glibc 2.39\01000\0/home/"u8, 0xFF, .. "\0\0\0"u8]));
        Assert.Throws<WslException>(() => WslProbe.Read(FakeWsl.Probe(home: "/" + new string('a', WslProbe.Limit))));
    }

    [Fact]
    public async Task Probe_ThatDoesNotAnswer_OrFails_IsAFactInWords()
    {
        async Task<string> SaidAsync(Func<WslCommand, WslCommandResult> run) => (await Assert.ThrowsAsync<WslException>(() => WslProbe.RunAsync(new(FakeWsl.With([], run)), Ubuntu, WslAccessReason.Enable))).Message;
        Assert.Equal("Ubuntu did not answer within 15 seconds.", await SaidAsync(_ => throw new TimeoutException()));
        Assert.Contains("exit code 11", await SaidAsync(_ => new(11, [], "")));
        Assert.Contains("could not be read", await SaidAsync(_ => throw new InvalidDataException()));
    }
}
