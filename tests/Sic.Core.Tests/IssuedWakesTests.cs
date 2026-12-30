using System.Text;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>The record of the wakes sent on the user's click: who may write it, what is left when that is cut short, and where it is kept.</summary>
public sealed class IssuedWakesTests : IDisposable
{
    private const string Session = "11111111-1111-4111-8111-111111111111", Other = "22222222-2222-4222-8222-222222222222";
    private readonly string _root = Directory.CreateTempSubdirectory("sic-wakes-").FullName;
    private readonly string _data;

    public IssuedWakesTests() => Directory.CreateDirectory(StandbyFiles.Folder(_data = Path.Combine(_root, "data")));
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static WakeMessage Click() => new(WakeMessage.NewId(), Pressed: true);
    private string FileOf(string conversation = Session) => IssuedWakes.PathOf(_data, conversation);
    private bool Known(WakeMessage wake, string conversation = Session) => IssuedWakes.In(_data, conversation)(wake.Id) is not null;

    /// <summary>Notes <paramref name="wake"/> as one that was sent.</summary>
    internal static bool Send(string data, string conversation, WakeMessage wake, DateTimeOffset? at = null)
    {
        using var issue = IssuedWakes.Begin(data, conversation, wake, at);
        return issue?.Commit() == true;
    }

    [Fact]
    public void AWakeCounts_OnlyOnceItWasSent()
    {
        var (first, lost, last) = (Click(), Click(), Click());
        Assert.True(Send(_data, Session, first));
        using (IssuedWakes.Begin(_data, Session, lost)) Assert.True(Known(first) && !Known(lost));
        Assert.True(Known(first) && !Known(lost));
        Assert.True(Send(_data, Session, last));
        Assert.True(Known(first) && Known(last) && !Known(lost));
        Assert.Equal(2 * IssuedWakes.Record, new FileInfo(FileOf()).Length);
    }

    [Fact]
    public void AWake_IsNotedWithTheTimeOfItsClick()
    {
        var (wake, at) = (Click(), new DateTimeOffset(2026, 12, 24, 5, 0, 8, 123, TimeSpan.Zero));
        Assert.True(Send(_data, Session, wake, at));
        Assert.Equal(at, IssuedWakes.In(_data, Session)(wake.Id));
    }

    /// <summary>What SicTerm leaves when it ends at the worst moment: a record not sent yet, whole or cut short, or a part of one. None counts, and the next takes its place.</summary>
    [Theory]
    [InlineData("?wake-abcdefghjkmn019b6a2f1c00\n")]
    [InlineData("?wake-abc")]
    [InlineData("+wake-abcdefghjkmn019b6a2f1c00")]
    [InlineData("+wake-abcdefghjkm!019b6a2f1c00\n")]
    [InlineData("+wake-abcdefghjkmn019b6a2f1c0 \n")]
    [InlineData("+wake-abcdefghjkmnffffffffffff\n")]
    [InlineData("\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0")]
    public void WhatWasCutShort_CountsForNothing_AndIsWrittenOver(string left)
    {
        var (first, next) = (Click(), Click());
        Assert.True(Send(_data, Session, first));
        File.AppendAllText(FileOf(), left, Encoding.ASCII);
        Assert.True(Known(first));
        Assert.False(Known(new("wake-abcdefghjkmn")));
        Assert.True(Send(_data, Session, next));
        Assert.True(Known(first) && Known(next));
        Assert.Equal(2 * IssuedWakes.Record, new FileInfo(FileOf()).Length);
    }

    /// <summary>Two panes, or two SicTerms, may be in one conversation: one writes at a time, and nobody waits for another conversation's.</summary>
    [Fact]
    public void OneWritesAtATime_InEachConversation()
    {
        var (first, second) = (Click(), Click());
        using (var issue = IssuedWakes.Begin(_data, Session, first)!)
        {
            Assert.Null(IssuedWakes.Begin(_data, Session.ToUpperInvariant(), second));
            Assert.True(Send(_data, Other, second));
            Assert.True(issue.Commit());
        }
        Assert.True(Known(first) && !Known(second) && Known(second, Other));
    }

    [Fact]
    public void ManyAtOnce_LoseNone()
    {
        var wakes = Enumerable.Range(0, 200).Select(_ => Click()).ToList();
        Parallel.ForEach(wakes, new ParallelOptions { MaxDegreeOfParallelism = 8 }, wake => Assert.True(SpinWait.SpinUntil(() => Send(_data, Session, wake), TimeSpan.FromSeconds(30))));
        Assert.All(wakes, wake => Assert.True(Known(wake)));
        Assert.Equal(wakes.Count * IssuedWakes.Record, new FileInfo(FileOf()).Length);
    }

    /// <summary>Only files named as one go, once they are old, and none while a wake is noted in it.</summary>
    [Fact]
    public void Pruning_TakesOnlyOldFilesOfItsOwn_AndNoneInUse()
    {
        var folder = StandbyFiles.Folder(_data);
        var old = DateTime.UtcNow - IssuedWakes.Keep - TimeSpan.FromDays(1);
        var wake = Click();
        Assert.True(Send(_data, Session, wake) && Send(_data, Other, wake));
        var strangers = new[] { "notes.wakes", new string('a', 63) + ".wakes", new string('A', 64) + ".wakes", new string('g', 64) + ".wakes", new string('b', 64) + ".wakes2" }.Select(name => Path.Combine(folder, name)).ToList();
        foreach (var path in strangers) File.WriteAllText(path, "x");
        foreach (var path in strangers.Append(FileOf())) File.SetLastWriteTimeUtc(path, old);
        using (IssuedWakes.Begin(_data, Session, Click()))
        {
            File.SetLastWriteTimeUtc(FileOf(Other), old);
            using var writes = new FileStream(FileOf(Other), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            IssuedWakes.Prune(_data);
        }
        Assert.True(Known(wake) && Known(wake, Other));
        File.SetLastWriteTimeUtc(FileOf(), old);
        File.SetLastWriteTimeUtc(FileOf(Other), DateTime.UtcNow);
        IssuedWakes.Prune(_data);
        Assert.False(File.Exists(FileOf()));
        Assert.True(Known(wake, Other));
        Assert.All(strangers, path => Assert.True(File.Exists(path)));
    }

    /// <summary>The newest are read, however long the file is.</summary>
    [Fact]
    public void ALongFile_IsReadFromItsNewestOnly()
    {
        var (oldest, newest) = (Click(), Click());
        Assert.True(Send(_data, Session, oldest));
        File.AppendAllText(FileOf(), string.Concat(Enumerable.Range(0, IssuedWakes.MostRead - 1).Select(_ => "+" + WakeMessage.NewId() + "019b6a2f1c00\n")), Encoding.ASCII);
        Assert.True(Known(oldest));
        Assert.True(Send(_data, Session, newest));
        Assert.True(Known(newest) && !Known(oldest));
    }

    /// <summary>A folder that leads elsewhere is neither read, written nor cleared, and no waiting command is told there.</summary>
    [Fact]
    public void AFolderThatIsALink_IsNotFollowed()
    {
        var wake = Click();
        Assert.True(Send(_data, Session, wake));
        var (folder, elsewhere) = (StandbyFiles.Folder(_data), Path.Combine(_root, "elsewhere"));
        Directory.Move(folder, elsewhere);
        var file = Path.Combine(elsewhere, Path.GetFileName(FileOf()));
        File.WriteAllText(Path.Combine(elsewhere, "theirs.json"), "{}");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow - IssuedWakes.Keep - TimeSpan.FromDays(1));
        GrokHistoryTests.Junction(folder, elsewhere);
        try
        {
            Assert.True(File.Exists(FileOf()));
            Assert.False(Known(wake));
            Assert.Null(IssuedWakes.Begin(_data, Session, Click()));
            IssuedWakes.Prune(_data);
            Assert.Throws<IOException>(() => new StandbyHost(_data, Guid.NewGuid().ToString("N")));
            Assert.Equal(new[] { Path.GetFileName(file), "theirs.json" }.Order(StringComparer.Ordinal), Directory.GetFileSystemEntries(elsewhere).Select(path => Path.GetFileName(path)!).Order(StringComparer.Ordinal));
        }
        finally { Directory.Delete(folder); }
    }
}
