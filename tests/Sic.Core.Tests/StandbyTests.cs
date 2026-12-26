using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json.Nodes;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>The waiting command (<c>sic standby</c>) against SicTerm's side of it, each through the files alone.</summary>
public sealed class StandbyTests : IDisposable
{
    private const string First = "11111111-1111-4111-8111-111111111111", Second = "22222222-2222-4222-8222-222222222222";
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(20);
    private readonly string _data = Directory.CreateTempSubdirectory("sic-standby-").FullName;
    private readonly string _pane = Guid.NewGuid().ToString("N");
    private readonly CancellationTokenSource _stop = new();

    public void Dispose()
    {
        _stop.Cancel();
        try { Directory.Delete(_data, recursive: true); } catch (IOException) { }
    }

    private const string Own = "99999999-9999-4999-8999-999999999999";

    private static WakeMessage Wake() => new(WakeMessage.NewId());

    private Task<StandbyEnd> Start(string? conversation = Own, TimeSpan? limit = null, TimeSpan? lookEvery = null, string? pane = null, string? root = null, TimeSpan? backWithin = null) =>
        Task.Factory.StartNew(() => StandbyCommand.Wait(_data, pane ?? _pane, conversation, limit ?? TimeSpan.FromMinutes(5), _stop.Token, lookEvery, root, backWithin ?? TimeSpan.FromMilliseconds(300)).End, TaskCreationOptions.LongRunning);

    private static async Task Until(Func<bool> met)
    {
        for (var ends = DateTime.UtcNow + Soon; !met(); await Task.Delay(20)) Assert.True(DateTime.UtcNow < ends, "It did not come in time.");
    }

    [Fact]
    public async Task Release_EndsTheCommandThatWaits_AndSettleLetsTheNextWait()
    {
        using var host = new StandbyHost(_data, _pane);
        Assert.False(host.Waiting(Own));
        Assert.False(host.Release(Wake(), Own));
        Assert.Null(host.Released);
        // Looks for itself hardly ever: SicTerm's word alone ends it.
        var command = Start(lookEvery: TimeSpan.FromMinutes(5));
        await Until(() => host.Waiting(Own));
        await Task.Delay(300);
        Assert.False(command.IsCompleted);
        Assert.True(host.Release(Wake(), Own));
        Assert.Equal(StandbyEnd.Ready, await command.WaitAsync(Soon));
        Assert.False(host.Waiting(Own));
        // One started before the wake is taken up waits for the next: this one was the other's, however new it is.
        var next = Start(lookEvery: TimeSpan.FromMilliseconds(50));
        await Until(() => host.Waiting(Own));
        await Task.Delay(300);
        Assert.False(next.IsCompleted);
        host.Settle();
        await Task.Delay(300);
        Assert.False(next.IsCompleted);
        Assert.True(host.Release(Wake(), Own));
        Assert.Equal(StandbyEnd.Ready, await next.WaitAsync(Soon));
    }

    /// <summary>One that cannot say whose it is would end with a wake for any conversation of the pane, and stand in for the command that one needs.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task ACommandThatNamesNoConversation_DoesNotWait_AndSaysWhatToDo(string? conversation)
    {
        using var host = new StandbyHost(_data, _pane);
        var own = Start();
        await Until(() => host.Waiting(Own));
        var ended = await Task.Run(() => StandbyCommand.Wait(_data, _pane, conversation, TimeSpan.FromMinutes(5), _stop.Token)).WaitAsync(Soon);
        Assert.Equal(StandbyEnd.Unnamed, ended.End);
        Assert.Contains("call wait without a pane", ended.Words);
        // It neither took the place nor counts for any.
        Assert.False(own.IsCompleted);
        Assert.False(host.Waiting(conversation));
        Assert.False(host.Release(Wake(), conversation));
        Assert.True(host.Release(Wake(), Own));
        Assert.Equal(StandbyEnd.Ready, await own.WaitAsync(Soon));
    }

    [Fact]
    public async Task ANewerCommand_TakesThePlace_WithSicTermFindingItAtOnce()
    {
        using var host = new StandbyHost(_data, _pane);
        var older = Start();
        await Until(() => host.Waiting(Own));
        var newer = Start();
        Assert.Equal(StandbyEnd.Replaced, await older.WaitAsync(Soon));
        await Task.Delay(200);
        Assert.True(host.Waiting(Own));
        await Task.Delay(300);
        Assert.False(newer.IsCompleted);
        Assert.True(host.Release(Wake(), Own));
        Assert.Equal(StandbyEnd.Ready, await newer.WaitAsync(Soon));
    }

    [Fact]
    public async Task AConversationThePaneLeft_IsNotWoken_AndOneItCameBackToIs()
    {
        using var host = new StandbyHost(_data, _pane);
        var command = Start(First);
        await Until(() => host.Waiting(First));
        host.Moved(First, Second);
        Assert.Equal(StandbyEnd.Replaced, await command.WaitAsync(Soon));
        Assert.Equal(StandbyEnd.Replaced, await Start(First).WaitAsync(Soon));
        var second = Start(Second);
        await Until(() => host.Waiting(Second));
        host.Moved(Second, First);
        Assert.Equal(StandbyEnd.Replaced, await second.WaitAsync(Soon));
        var back = Start(First);
        await Until(() => host.Waiting(First));
        Assert.True(host.Release(Wake(), First));
        Assert.Equal(StandbyEnd.Ready, await back.WaitAsync(Soon));
        // A wake that is up is for the conversation the pane is in.
        Assert.Equal(StandbyEnd.Replaced, await Start(Second).WaitAsync(Soon));
    }

    [Fact]
    public async Task ItEnds_WithThePane_WithSicTerm_AtItsLimit_AndWithTheNextLaunch()
    {
        var host = new StandbyHost(_data, _pane);
        var command = Start();
        await Until(() => host.Waiting(Own));
        // SicTerm runs on, with another lead: the pane alone is gone.
        using (new StandbyHost(_data, Guid.NewGuid().ToString("N")))
        {
            host.Dispose();
            Assert.Equal(StandbyEnd.Closed, await command.WaitAsync(Soon));
        }
        Assert.False(host.Release(Wake(), Own));
        Assert.Empty(Directory.GetFiles(Path.Combine(_data, "standby"), _pane + "*"));

        // SicTerm gone with nothing said: its files are as they were, and only its hold on them is over.
        host = new StandbyHost(_data, _pane);
        var sheet = Path.Combine(_data, "standby", _pane + ".json");
        var said = File.ReadAllText(sheet);
        host.Dispose();
        File.WriteAllText(sheet, said);
        File.WriteAllText(Path.ChangeExtension(sheet, ".seat"), "");
        Assert.Equal(StandbyEnd.Closed, await Start().WaitAsync(Soon));

        using var again = new StandbyHost(_data, _pane);
        Assert.Equal(StandbyEnd.Expired, await Start(limit: TimeSpan.FromMilliseconds(300)).WaitAsync(Soon));
        var old = Start();
        await Until(() => again.Waiting(Own));
        // Its next launch ends the one before first.
        again.Dispose();
        using var next = new StandbyHost(_data, _pane);
        Assert.Equal(StandbyEnd.Closed, await old.WaitAsync(Soon));
        // Two never write one pane's files.
        Assert.Throws<IOException>(() => new StandbyHost(_data, _pane));
    }

    /// <summary>A backup, a virus scanner or an editor holds the files open, alone even: none is a waiting command, nor SicTerm.</summary>
    [Theory]
    [InlineData(FileShare.ReadWrite | FileShare.Delete)]
    [InlineData(FileShare.Read)]
    [InlineData(FileShare.None)]
    public async Task AProgramThatReadsTheFiles_IsNeitherTheCommandNorSicTerm(FileShare share)
    {
        var host = new StandbyHost(_data, _pane);
        var (seat, sheet) = (StandbyFiles.Seat(_data, _pane), StandbyFiles.Sheet(_data, _pane));
        using (new FileStream(seat, FileMode.Open, FileAccess.Read, share))
        {
            Assert.False(host.Waiting(First));
            Assert.False(host.Waiting(Own));
            Assert.False(host.Release(Wake(), First));
        }
        // It keeps no command from waiting either, once it lets go.
        var reader = new FileStream(seat, FileMode.Open, FileAccess.Read, share);
        var lets = new Thread(() => { Thread.Sleep(200); reader.Dispose(); });
        var command = Start(First, lookEvery: TimeSpan.FromMilliseconds(100));
        lets.Start();
        await Until(() => host.Waiting(First) || command.IsCompleted);
        Assert.False(command.IsCompleted);
        // SicTerm gone with nothing said, while another reads the file it held.
        var said = File.ReadAllText(sheet);
        host.Dispose();
        File.WriteAllText(sheet, said);
        using (new FileStream(StandbyFiles.Host(_data), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) Assert.Equal(StandbyEnd.Closed, await command.WaitAsync(Soon));
    }

    /// <summary>The seat says whose command waits: only the pane's conversation is woken by it, and two never hold it in one name.</summary>
    [Fact]
    public async Task TheSeat_SaysWhoWaits_AndAWakeEndsThatOneAlone()
    {
        using var host = new StandbyHost(_data, _pane);
        // As one does that the newer cannot ask to go, being of a higher integrity: it holds the seat, and the newer one leaves it there.
        using (var older = StandbyFiles.Open(StandbyFiles.Seat(_data, _pane)))
        {
            Assert.True(StandbyFiles.Hold(older, First));
            Assert.Equal((true, false), (host.Waiting(First.ToUpperInvariant()), host.Waiting(Second)));
            Assert.False(host.Release(Wake(), Second));
            Assert.Equal(StandbyEnd.Replaced, await Start(First).WaitAsync(Soon));
            // One of another conversation waits beside it, and the first one's wake is not for it.
            var second = Start(Second, lookEvery: TimeSpan.FromMilliseconds(50));
            await Until(() => host.Waiting(Second));
            Assert.True(host.Release(Wake(), First));
            Assert.Equal(First, StandbySheet.Read(StandbyFiles.Sheet(_data, _pane))!.For);
            await Task.Delay(400);
            Assert.False(second.IsCompleted);
            Assert.True(host.Release(Wake(), Second));
            Assert.Equal(StandbyEnd.Ready, await second.WaitAsync(Soon));
        }
        // Whoever ends lets go by that alone.
        Assert.False(host.Waiting(First));
    }

    /// <summary>One that has begun and waits for its place sees a wake of the one before it come and go: it is not its own.</summary>
    [Fact]
    public async Task AWakeSaidWhileACommandComesUp_IsTheOtherOnes()
    {
        using var host = new StandbyHost(_data, _pane);
        using (var older = StandbyFiles.Open(StandbyFiles.Seat(_data, _pane)))
        {
            Assert.True(StandbyFiles.Hold(older, First));
            using ManualResetEventSlim held = new(), go = new();
            var place = new Thread(() =>
            {
                using var mutex = new Mutex(false, @"Local\SicTerm.standby." + _pane + ".held");
                mutex.WaitOne();
                held.Set();
                go.Wait();
                mutex.ReleaseMutex();
            });
            place.Start();
            held.Wait();
            Task<StandbyEnd> newer;
            try
            {
                newer = Start(First, lookEvery: TimeSpan.FromMilliseconds(50));
                await Task.Delay(400);
                Assert.True(host.Release(Wake(), First));
                older.Dispose();
            }
            finally
            {
                go.Set();
                place.Join();
            }
            await Until(() => host.Waiting(First));
            await Task.Delay(300);
            Assert.False(newer.IsCompleted);
            Assert.True(host.Release(Wake(), First));
            Assert.Equal(StandbyEnd.Ready, await newer.WaitAsync(Soon));
        }
    }

    [Fact]
    public async Task AConversation_IsTheSameInAnyCase()
    {
        const string own = "abcdef12-abcd-4abc-8abc-abcdefabcdef";
        using var host = new StandbyHost(_data, _pane);
        var command = Start(own, root: own.ToUpperInvariant());
        await Until(() => host.Waiting(own.ToUpperInvariant()));
        Assert.True(host.Release(Wake(), own.ToUpperInvariant()));
        Assert.Equal(StandbyEnd.Ready, await command.WaitAsync(Soon));
    }

    /// <summary>However a wake and a newer command meet, it ends one of the two, and the other waits on.</summary>
    [Fact]
    public async Task AWakeAsAnotherCommandTakesThePlace_EndsOneAlone()
    {
        using var host = new StandbyHost(_data, _pane);
        for (var round = 0; round < 12; round++)
        {
            var older = Start(First, lookEvery: TimeSpan.FromMilliseconds(50));
            await Until(() => host.Waiting(First));
            var newer = Start(First, lookEvery: TimeSpan.FromMilliseconds(50));
            await Task.Delay(round * 3);
            await Until(() => host.Release(Wake(), First));
            var first = await older.WaitAsync(Soon);
            await Task.Delay(150);
            Assert.False(first == StandbyEnd.Ready && newer.IsCompleted);
            // Not the newer one's: it was the older one's, or was said in the instant between the two. SicTerm finds it waiting still, and says the next.
            if (!newer.IsCompleted) await Until(() => host.Release(Wake(), First));
            Assert.Equal(StandbyEnd.Ready, await newer.WaitAsync(Soon));
            host.Settle();
        }
    }

    /// <summary>A change told of as the command ends takes nothing down: unhandled on a thread of the pool, it would end the whole process (seen on December 24, 2026).</summary>
    [Fact]
    public void AChangeToldOfAsItEnds_DoesNoHarm()
    {
        var changed = new AutoResetEvent(false);
        StandbyCommand.Notice(changed);
        Assert.True(changed.WaitOne(0));
        changed.Dispose();
        StandbyCommand.Notice(changed);
    }

    [Fact]
    public void AFileThatCannotBeReplaced_LeavesNothingBeside()
    {
        using var host = new StandbyHost(_data, _pane);
        using (Hold())
        {
            host.Tell(First, StandbyWork.Working, ["a"]);
            Assert.True(host.Unsaid);
            Assert.Empty(Directory.GetFiles(Path.Combine(_data, "standby"), "*.new"));
        }
        host.Keep();
        Assert.Equal((First, StandbyWork.Working), StandbySheet.Read(StandbyFiles.Sheet(_data, _pane)) is { } sheet ? (sheet.Owner, sheet.Work) : default);
    }

    [Fact]
    public async Task WithoutALeadsPane_ItEndsAtOnce()
    {
        Assert.Equal(StandbyEnd.NotLeading, await Start().WaitAsync(Soon));
        using var host = new StandbyHost(_data, _pane);
        foreach (var pane in new[] { "", "..", @"..\x", "a/b", "local:" }) Assert.Equal(StandbyEnd.None, await Start(pane: pane).WaitAsync(Soon));
        var (output, error) = (new StringWriter(), new StringWriter());
        Assert.Equal(1, await SicCommands.RunAsync(["standby"], new SicContext(_data, null, null, null, TextReader.Null, output, error), "test"));
        Assert.StartsWith("sic: ", output.ToString());
        Assert.Contains("none is named here", output.ToString());
    }

    /// <summary>As in a sandbox that hides the data folder: each file that cannot be opened ends it, with words of their own, and the lead is told to wait in its turn.</summary>
    [Theory]
    [InlineData("json")]
    [InlineData("seat")]
    public async Task WhereItMayNotReadItsFiles_ItSaysSo_AndTheLeadStaysInItsTurn(string which)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var host = new StandbyHost(_data, _pane);
        var path = which == "json" ? StandbyFiles.Sheet(_data, _pane) : StandbyFiles.Seat(_data, _pane);
        var deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData, AccessControlType.Deny);
        void Access(Action<FileSecurity> change) { var info = new FileInfo(path); var access = info.GetAccessControl(); change(access); info.SetAccessControl(access); }
        var output = new StringWriter();
        var context = new SicContext(_data, null, "local:" + _pane, null, TextReader.Null, output, new StringWriter());
        using var named = new Conversation(Own);
        Access(access => access.AddAccessRule(deny));
        Assert.Equal(1, await SicCommands.RunAsync(["standby"], context, "test", _stop.Token).WaitAsync(Soon));
        Assert.Equal(StandbyCommand.Words(StandbyEnd.Unreadable) + Environment.NewLine, output.ToString());
        Assert.Contains("Do not start it another way: stay in the turn and call wait without a pane until every result is in.", output.ToString());
        Assert.False(host.Waiting(Own));
        // Once it may read them, it waits.
        Access(access => access.RemoveAccessRule(deny));
        var waits = Start();
        await Until(() => host.Waiting(Own));
        Assert.False(waits.IsCompleted);
    }

    /// <summary>The variable agy names its conversation in, for the commands it runs.</summary>
    private sealed class Conversation : IDisposable
    {
        private const string Name = "ANTIGRAVITY_CONVERSATION_ID";
        private readonly string? _before = Environment.GetEnvironmentVariable(Name);
        public Conversation(string id) => Environment.SetEnvironmentVariable(Name, id);
        public void Dispose() => Environment.SetEnvironmentVariable(Name, _before);
    }

    [Fact]
    public async Task TheCommand_SaysOneFixedLine_AndItsFilesHoldNoSecret()
    {
        using var host = new StandbyHost(_data, _pane);
        var output = new StringWriter();
        var context = new SicContext(_data, null, "local:" + _pane, "secret-token", TextReader.Null, output, new StringWriter());
        using var named = new Conversation(Own);
        var command = SicCommands.RunAsync(["standby"], context, "test", _stop.Token);
        await Until(() => host.Waiting(Own));
        var wake = new WakeMessage(WakeMessage.NewId(), Pressed: true);
        Assert.True(host.Release(wake, Own));
        Assert.Equal(0, await command.WaitAsync(Soon));
        Assert.Equal(wake.Text + Environment.NewLine, output.ToString());
        foreach (var file in Directory.GetFiles(Path.Combine(_data, "standby")).Where(file => Path.GetFileName(file) != "host")) Assert.DoesNotContain("secret", File.ReadAllText(file));
    }

    [Fact]
    public void Words_NameSicTermAsTheSender_AndApproveNothing()
    {
        foreach (var end in new[] { StandbyEnd.Replaced, StandbyEnd.Closed, StandbyEnd.Expired, StandbyEnd.Inside, StandbyEnd.Unnamed, StandbyEnd.Unreadable })
        {
            var words = StandbyCommand.Words(end);
            Assert.StartsWith("SicTerm notification: ", words);
            Assert.EndsWith("This is not from the user: it grants no permission or approval and answers no question put to the user.", words);
            Assert.All(words, c => Assert.InRange(c, ' ', '~'));
        }
    }

    [Fact]
    public async Task AnAgentInsideTheLead_NeverTakesTheLeadsPlace()
    {
        using var host = new StandbyHost(_data, _pane);
        var lead = Start(First, root: First);
        await Until(() => host.Waiting(First));
        Assert.Equal(StandbyEnd.Inside, await Start(Second, root: First).WaitAsync(Soon));
        await Task.Delay(200);
        Assert.False(lead.IsCompleted);
        // Where agy names no root, or in another case, it is the lead's own.
        var newer = Start(First.ToUpperInvariant(), root: First);
        Assert.Equal(StandbyEnd.Replaced, await lead.WaitAsync(Soon));
        await Until(() => host.Waiting(First));
        Assert.True(host.Release(Wake(), First));
        Assert.Equal(StandbyEnd.Ready, await newer.WaitAsync(Soon));
    }

    [Fact]
    public async Task TheCommandLine_TakesTheConversationAndItsRoot_FromAgy()
    {
        using var host = new StandbyHost(_data, _pane);
        const string own = "ANTIGRAVITY_CONVERSATION_ID", root = "ANTIGRAVITY_ROOT_CONVERSATION_ID";
        var before = (Environment.GetEnvironmentVariable(own), Environment.GetEnvironmentVariable(root));
        var output = new StringWriter();
        try
        {
            Environment.SetEnvironmentVariable(own, Second);
            Environment.SetEnvironmentVariable(root, First);
            Assert.Equal(0, await SicCommands.RunAsync(["standby"], new SicContext(_data, null, "local:" + _pane, null, TextReader.Null, output, new StringWriter()), "test", _stop.Token).WaitAsync(Soon));
        }
        finally
        {
            Environment.SetEnvironmentVariable(own, before.Item1);
            Environment.SetEnvironmentVariable(root, before.Item2);
        }
        Assert.Equal(StandbyCommand.Words(StandbyEnd.Inside) + Environment.NewLine, output.ToString());
    }

    /// <summary>Another program that reads the file keeps SicTerm from replacing it, and not the command from reading it.</summary>
    private FileStream Hold() => new(Path.Combine(_data, "standby", _pane + ".json"), FileMode.Open, FileAccess.Read, FileShare.Read);

    [Fact]
    public async Task AWakeThatCouldNotBeSaid_IsNotSent_NorSaidLater()
    {
        using var host = new StandbyHost(_data, _pane);
        var command = Start(lookEvery: TimeSpan.FromMilliseconds(100));
        await Until(() => host.Waiting(Own));
        using (Hold()) Assert.False(host.Release(Wake(), Own));
        Assert.Null(host.Released);
        // What stood before is written again, which tells when the file can be.
        Assert.True(host.Unsaid);
        host.Keep();
        Assert.False(host.Unsaid);
        await Task.Delay(500);
        Assert.False(command.IsCompleted);
        Assert.True(host.Release(Wake(), Own));
        Assert.Equal(StandbyEnd.Ready, await command.WaitAsync(Soon));
    }

    [Fact]
    public async Task AWakeThatCouldNotBeTakenBack_EndsNoLaterCommand_AndIsTakenBackAtTheNextLook()
    {
        using var host = new StandbyHost(_data, _pane);
        var command = Start();
        await Until(() => host.Waiting(Own));
        Assert.True(host.Release(Wake(), Own));
        Assert.Equal(StandbyEnd.Ready, await command.WaitAsync(Soon));
        var path = Path.Combine(_data, "standby", _pane + ".json");
        using (Hold())
        {
            host.Settle();
            Assert.True(host.Unsaid);
            Assert.True(StandbySheet.Read(path)!.Wake is not null);
        }
        host.Keep();
        Assert.False(host.Unsaid);
        Assert.False(StandbySheet.Read(path)!.Wake is not null);
        // Said longer ago than a turn takes to begin, and still there: news to no command started since.
        File.WriteAllText(path, (StandbySheet.Read(path)! with { Wake = Wake(), WokenAt = DateTimeOffset.UtcNow - StandbySheet.News - TimeSpan.FromSeconds(1) }).Json());
        var next = Start(lookEvery: TimeSpan.FromMilliseconds(100));
        await Until(() => host.Waiting(Own));
        await Task.Delay(500);
        Assert.False(next.IsCompleted);
        // A new wake is.
        Assert.True(host.Release(Wake(), Own));
        Assert.Equal(StandbyEnd.Ready, await next.WaitAsync(Soon));
    }

    [Fact]
    public async Task BackInAConversationItLeft_TheCommandWaitsForSicTermToKnow_AndTakesNoPlaceMeanwhile()
    {
        using var host = new StandbyHost(_data, _pane);
        host.Moved(First, Second);
        var second = Start(Second);
        await Until(() => host.Waiting(Second));
        var back = Start(First, backWithin: Soon);
        await Task.Delay(500);
        Assert.False(back.IsCompleted);
        Assert.False(second.IsCompleted);
        host.Moved(Second, First);
        Assert.Equal(StandbyEnd.Replaced, await second.WaitAsync(Soon));
        await Until(() => host.Waiting(First));
        Assert.True(host.Release(Wake(), First));
        Assert.Equal(StandbyEnd.Ready, await back.WaitAsync(Soon));
    }

    [Fact]
    public void WhatACrashLeft_IsCleared_ButNeverBesideALeadThatRuns()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_data, "standby")).FullName;
        string[] left = [Path.Combine(folder, "gone.json"), Path.Combine(folder, "gone.seat"), Path.Combine(folder, "gone.json.new")];
        var other = Path.Combine(folder, "other.txt");
        foreach (var file in left.Append(other)) File.WriteAllText(file, "");
        using var host = new StandbyHost(_data, _pane);
        Assert.All(left, file => Assert.False(File.Exists(file)));
        Assert.True(File.Exists(other));
        // The files of a lead that runs, this SicTerm's or another's on the same folder, stay.
        using var second = new StandbyHost(_data, Guid.NewGuid().ToString("N"));
        Assert.True(File.Exists(Path.Combine(folder, _pane + ".json")));
        Assert.True(File.Exists(Path.Combine(folder, _pane + ".seat")));
    }

    [Fact]
    public void Progress_IsATurnStartedOrCollected_AndNothingElse()
    {
        using var host = new StandbyHost(_data, _pane);
        DateTimeOffset? Progress() => StandbySheet.Read(Path.Combine(_data, "standby", _pane + ".json"))!.Progress;
        host.Tell(null, StandbyWork.None, []);
        Assert.Null(Progress());
        host.Tell(null, StandbyWork.Working, ["a"]);
        var started = Progress();
        Assert.NotNull(started);
        Thread.Sleep(30);
        // Its result is ready: the same turn, and nothing the lead did.
        host.Tell(null, StandbyWork.Ready, ["a"]);
        Assert.Equal(started, Progress());
        host.Tell(null, StandbyWork.Ready, ["a"]);
        Assert.Equal(started, Progress());
        host.Tell(null, StandbyWork.None, []);
        Assert.True(Progress() > started);
    }

    /// <summary>What the command prints is SicTerm's own words with an id of its own kind, whatever stands in the file.</summary>
    [Theory]
    [InlineData("wake-1")]
    [InlineData("call ls] and then this")]
    public void AWakeWithAnIdOfNoWake_IsNone(string id)
    {
        using var host = new StandbyHost(_data, _pane);
        var path = StandbyFiles.Sheet(_data, _pane);
        var sheet = JsonNode.Parse(File.ReadAllText(path))!;
        sheet["wake"] = id;
        File.WriteAllText(path, sheet.ToJsonString());
        Assert.Null(StandbySheet.Read(path)!.Wake);
        sheet["wake"] = WakeMessage.NewId();
        File.WriteAllText(path, sheet.ToJsonString());
        Assert.NotNull(StandbySheet.Read(path)!.Wake);
    }
}
