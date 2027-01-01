using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using Sic.Core.Sessions;
using Sic.Core.Shell;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

public sealed class TeamCommsStoreTests : IDisposable
{
    private const string Lead = "0123456789abcdef0123456789abcdef", Other = "fedcba9876543210fedcba9876543210";
    private static readonly DateTimeOffset At = new(2026, 12, 31, 9, 30, 0, TimeSpan.FromHours(-5));
    private readonly string _data = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "sic-comms-test-" + Guid.NewGuid().ToString("N")[..8])).FullName;
    private readonly TeamCommsStore _store;

    public TeamCommsStoreTests() => _store = new(_data);

    public void Dispose()
    {
        try { Directory.Delete(_data, recursive: true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private string FileOf(string lead, string rest = ".json") => Path.Combine(_store.Folder, lead + rest);
    private static SavedCommsEntry Line(string text, CommsKind kind = CommsKind.Message) => new(At, kind.ToString(), "child", "Reviewer", text);
    private static SavedComms Comms(params SavedCommsEntry[] lines) => new(SavedComms.CurrentVersion, Lead, At, new Dictionary<string, string> { [Lead] = "claude", ["child"] = "codex" }, ["child"], lines);

    private string Put(string text, string lead = Lead, string rest = ".json")
    {
        Directory.CreateDirectory(_store.Folder);
        File.WriteAllText(FileOf(lead, rest), text);
        return FileOf(lead, rest);
    }

    /// <summary>A good file's text with something changed in it.</summary>
    private string Edited(Action<JsonObject> edit, params SavedCommsEntry[] lines)
    {
        _store.Write(Comms(lines));
        var file = JsonNode.Parse(File.ReadAllText(FileOf(Lead)))!.AsObject();
        edit(file);
        return Put(file.ToJsonString());
    }

    /// <summary>A preview could have a lead's work go on in another conversation: the lines of both are there, whatever else its file holds.</summary>
    [Fact]
    public void AFileOfAPreviewThatHandedALeadsWorkOver_IsReadWithTheLinesOfBothConversations()
    {
        SavedCommsEntry[] lines = [Line("before", CommsKind.Task) with { LeadConversation = "claude:1", Conversation = "codex:1" }, Line("after") with { LeadConversation = "claude:2", Conversation = "codex:1" }, Line("not named yet")];
        Edited(file =>
        {
            file["Checkpoint"] = new JsonObject { ["Summary"] = "Half done." };
            foreach (var line in file["Entries"]!.AsArray()) line!["Transfer"] = new JsonObject { ["From"] = "claude:1", ["IsPending"] = true };
            file["Entries"]!.AsArray().Insert(1, new JsonObject { ["At"] = "2026-12-31T09:30:00-05:00", ["Kind"] = "Checkpoint", ["ChildId"] = Lead, ["Role"] = "", ["Text"] = "Of a kind that is not known." });
        }, lines);
        var (file, read) = _store.Load(Lead);
        Assert.Equal(CommsFile.Read, file);
        Assert.Equal(lines, read!.Entries);
        Assert.Equal(["before", "after", "not named yet"], read.ToEntries().Select(line => line.Text));
        Assert.Equal(["child"], read.Members);
        Assert.Equal("codex", read.Agents["child"]);
    }

    [Fact]
    public void EveryKind_IsReadAsItWasWritten()
    {
        var log = new TeamCommsLog(() => At);
        var saved = new List<SavedCommsEntry>();
        log.Recorded += (_, entry, whole) => saved.Add(SavedCommsEntry.Of(entry, whole, RedactedCopy.LookAtMarkdown));
        foreach (var kind in Enum.GetValues<CommsKind>())
            log.Add(Lead, kind, "child", "Reviewer é 日本", kind + ": **Approved.** It holds, 日本 🎉.\n\n## Open\n\n- One thing", profile: "codex-ask", turn: "turn_1", via: "task file", model: "gpt-6-luna", detail: "high",
                origin: kind == CommsKind.Reply ? ReplyOrigin.Of("x", "codex:1") : null, summary: kind == CommsKind.Task ? "Review it" : null, upgrade: kind == CommsKind.Blocked ? 7 : null);
        _store.Write(Comms([.. saved]));

        var (file, read) = _store.Load(Lead);
        Assert.Equal(CommsFile.Read, file);
        Assert.Equal((At, 1), (read!.SavedAt, read.Version));
        Assert.Equal(["child"], read.Members);
        Assert.Equal("codex", read.Agents["child"]);
        // A reply that is whole keeps its conversation alone.
        Assert.Equal(log.Of(Lead).Select(entry => entry with { Id = 0, Origin = entry.Origin is null ? null : new("", "codex:1") }), read.ToEntries());
        Assert.Equal(Enum.GetValues<CommsKind>().Length, read.Entries.Count);
        Assert.Contains("日本", File.ReadAllText(FileOf(Lead)));
    }

    [Fact]
    public void ACutLine_IsStillCut_AlsoWithinACharacter()
    {
        var whole = new string('a', TeamCommsLog.MaxText - 1) + "🎉 and the rest.";
        var entry = new TeamCommsLog().Add(Lead, CommsKind.Reply, "child", "Reviewer", whole, turn: "turn_1", origin: ReplyOrigin.Of(whole, null));
        _store.Write(Comms(SavedCommsEntry.Of(entry, whole, RedactedCopy.LookAtMarkdown)));
        var read = Assert.Single(_store.Load(Lead).Saved!.ToEntries());
        Assert.True(read.IsCut);
        Assert.Equal(TeamCommsLog.MaxText + 1, read.Text.Length);
        Assert.True(read.Origin!.Is(whole));
        Assert.False(read.Origin.Is(whole + "."));
    }

    [Fact]
    public void AFileHoldsTheNewestThreeHundredLines()
    {
        var kept = _store.Write(Comms([.. Enumerable.Range(0, 350).Select(at => Line("line " + at))]));
        Assert.Equal(TeamCommsLog.MaxEntries, kept.Entries.Count);
        var read = _store.Load(Lead).Saved!.Entries;
        Assert.Equal(("line 50", "line 349", 300), (read[0].Text, read[^1].Text, read.Count));
    }

    [Theory]
    [InlineData("a")]
    [InlineData("日")]
    [InlineData("🎉")]
    [InlineData("\"")]
    [InlineData("\u0001")]
    public void AFileIsNoLargerThanAMebibyte_WhateverItsLettersTake(string letter)
    {
        var text = string.Concat(Enumerable.Repeat(letter, TeamCommsLog.MaxText / letter.Length));
        _store.Write(Comms([.. Enumerable.Range(0, 300).Select(at => Line(at + text))]));
        var size = new FileInfo(FileOf(Lead)).Length;
        var read = _store.Load(Lead).Saved!.Entries;
        Assert.InRange(size, SavedComms.MaxBytes - 60_000, SavedComms.MaxBytes);
        Assert.InRange(read.Count, 1, 299);
        // The oldest are what is left out.
        Assert.Equal(Enumerable.Range(300 - read.Count, read.Count).Select(at => at + text), read.Select(line => line.Text));
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("not json")]
    [InlineData("{\"Version\":1,\"LeadPaneId\":\"0123456789abcdef0123456789abcdef\",\"Entries\":[{\"At\":\"2026-")]
    [InlineData("{\"Version\":0,\"LeadPaneId\":\"0123456789abcdef0123456789abcdef\",\"Entries\":[]}")]
    [InlineData("{\"Version\":\"1\",\"LeadPaneId\":\"0123456789abcdef0123456789abcdef\",\"Entries\":[]}")]
    [InlineData("{\"Version\":1,\"LeadPaneId\":\"fedcba9876543210fedcba9876543210\",\"Entries\":[]}")]
    [InlineData("{\"Version\":1,\"LeadPaneId\":\"0123456789abcdef0123456789abcdef\"}")]
    public void ADamagedFile_IsPutAside_AndANewOneMayBeWritten(string text)
    {
        var path = Put(text);
        // However old it is, it is there for a week from now.
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-30));
        Assert.Equal(new CommsLoad(CommsFile.Damaged), _store.Load(Lead));
        Assert.False(File.Exists(path));
        Assert.Equal(text, File.ReadAllText(path + ".damaged"));
        Assert.Equal(0, _store.Prune(new HashSet<string>(), DateTimeOffset.UtcNow));
        Assert.Equal(CommsFile.None, _store.Load(Lead).File);
        _store.Write(Comms(Line("anew")));
        Assert.Equal("anew", Assert.Single(_store.Load(Lead).Saved!.Entries).Text);
    }

    [Fact]
    public void AFileOfMoreThanFourMebibytes_IsNotRead()
    {
        _store.Write(Comms(Line("a")));
        File.AppendAllText(FileOf(Lead), new string(' ', TeamCommsStore.MostRead));
        Assert.Equal(CommsFile.Damaged, _store.Load(Lead).File);
        Assert.True(File.Exists(FileOf(Lead, ".json.damaged")));
    }

    [Fact]
    public void AHeldFile_IsLeftAsItIs()
    {
        _store.Write(Comms(Line("a")));
        using (new FileStream(FileOf(Lead), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(new CommsLoad(CommsFile.Locked), _store.Load(Lead));
            Assert.ThrowsAny<Exception>(() => _store.Write(Comms(Line("b"))));
            Assert.ThrowsAny<IOException>(() => _store.Delete(Lead));
        }
        Assert.Equal("a", Assert.Single(_store.Load(Lead).Saved!.Entries).Text);
        Assert.Single(Directory.GetFiles(_store.Folder));
    }

    [Fact]
    public void ANewerSicTermsFile_IsLeftAsItIs()
    {
        var path = Edited(file => { file["Version"] = 2; file["Entries"] = "elsewhere"; });
        var text = File.ReadAllText(path);
        Assert.Equal(new CommsLoad(CommsFile.NotOurs), _store.Load(Lead));
        Assert.Equal(text, File.ReadAllText(path));
    }

    [Fact]
    public void ABadLine_TakesNoOtherWithIt()
    {
        Edited(file =>
        {
            var lines = file["Entries"]!.AsArray();
            JsonObject Bad(Action<JsonObject> edit) { var line = lines[0]!.DeepClone().AsObject(); edit(line); return line; }
            lines.Insert(1, Bad(line => line["Kind"] = "Celebrated"));
            lines.Insert(1, Bad(line => line["Kind"] = "2"));
            lines.Insert(1, Bad(line => line["Kind"] = 2));
            lines.Insert(1, Bad(line => line.Remove("Text")));
            lines.Insert(1, Bad(line => line["Text"] = new JsonArray()));
            lines.Insert(1, Bad(line => line["ChildId"] = ""));
            lines.Insert(1, Bad(line => line["At"] = "yesterday"));
            lines.Insert(1, Bad(line => line.Remove("At")));
            lines.Insert(1, "a line");
            lines.Insert(1, null);
            file["Agents"]!["odd"] = 5;
            file["Members"]!.AsArray().Add(5);
        }, Line("first"), Line("last"));
        var (state, read) = _store.Load(Lead);
        Assert.Equal(CommsFile.Read, state);
        Assert.Equal(["first", "last"], read!.ToEntries().Select(entry => entry.Text));
        Assert.Equal(["child"], read.Members);
        Assert.Equal(2, read.Agents.Count);
    }

    [Theory]
    [InlineData("Approved.", "Approved", "Approved", CommsVerdict.Approved, "Approved")]
    [InlineData("Approved.", "Approved", "Rejected", CommsVerdict.None, "")]
    [InlineData("Ok", "Approved", "Ok, and much longer", CommsVerdict.None, "")]
    [InlineData("Approved.", "Approved", null, CommsVerdict.None, "")]
    [InlineData("Approved.", "Splendid", "Approved", CommsVerdict.None, "")]
    [InlineData("Approved.", "77", "Approved", CommsVerdict.None, "")]
    [InlineData("Approved.", null, "Approved", CommsVerdict.None, "")]
    public void ASummarysVerdict_IsTakenOnlyWhereItsWordsOpenIt(string text, string? verdict, string? words, CommsVerdict expected, string opening)
    {
        _store.Write(Comms(Line("Approved. It holds.", CommsKind.Reply) with { Brief = new(text, true, verdict, words, true) }));
        var brief = Assert.Single(_store.Load(Lead).Saved!.ToEntries()).Brief!;
        Assert.Equal(new CommsSummary(text, true, expected, opening, true), brief);
        // What the card does with it.
        _ = brief.Text[brief.VerdictWords.Length..];
    }

    [Fact]
    public void ASummaryThatIsNone_IsMadeAnew()
    {
        _store.Write(Comms(Line("Approved. It holds.", CommsKind.Reply), Line("Approved. It holds.", CommsKind.Reply) with { Brief = new(null, true) },
            Line("Approved. It holds.", CommsKind.Reply) with { Brief = new(new string('a', 5000), true) }, Line("A note.", CommsKind.Closed) with { Brief = new("Else", true) }));
        var read = _store.Load(Lead).Saved!.ToEntries();
        Assert.All(read.Take(3), entry => Assert.Equal(CommsSummary.Of(CommsKind.Reply, "Approved. It holds.", null), entry.Brief));
        Assert.Null(read[3].Brief);
    }

    [Theory]
    [InlineData("")]
    [InlineData("lead")]
    [InlineData("..\\layout")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("01234567-89ab-cdef-0123-456789abcdef")]
    [InlineData("0123456789abcdef0123456789abcdef\\..\\..\\layout")]
    public void AnIdThatIsNoPanes_NamesNoFile(string id)
    {
        Assert.False(TeamCommsStore.IsLead(id));
        Assert.Equal(CommsFile.None, _store.Load(id).File);
        Assert.Throws<ArgumentException>(() => _store.Write(Comms(Line("a")) with { LeadPaneId = id }));
        _store.Delete(id);
        Assert.Empty(Directory.GetFileSystemEntries(_data));
    }

    [Fact]
    public void NothingIsReadWrittenOrDeletedThroughALink()
    {
        var elsewhere = Directory.CreateDirectory(Path.Combine(_data, "elsewhere")).FullName;
        var real = new TeamCommsStore(elsewhere);
        real.Write(Comms(Line("a")));
        File.SetLastWriteTimeUtc(Path.Combine(real.Folder, Lead + ".json"), DateTime.UtcNow.AddDays(-30));
        GrokHistoryTests.Junction(_store.Folder, real.Folder);
        try
        {
            Assert.Equal(CommsFile.NotOurs, _store.Load(Lead).File);
            Assert.Throws<IOException>(() => _store.Write(Comms(Line("b"))));
            _store.Delete(Lead);
            Assert.Equal(0, _store.Prune(new HashSet<string>(), DateTimeOffset.UtcNow));
            Assert.Empty(_store.Leads());
            Assert.Equal("a", Assert.Single(real.Load(Lead).Saved!.Entries).Text);
        }
        finally { Directory.Delete(_store.Folder); }
    }

    /// <summary>A file elsewhere that a link at the lead's own file leads to, with what is in it and how old it is.</summary>
    private (string Path, string Text, DateTime Written) Elsewhere(string text)
    {
        Directory.CreateDirectory(_store.Folder);
        var path = Path.Combine(_data, "elsewhere.json");
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-30));
        return (path, text, File.GetLastWriteTimeUtc(path));
    }

    private static void AssertAsItWas((string Path, string Text, DateTime Written) file) => Assert.Equal((file.Text, file.Written), (File.ReadAllText(file.Path), File.GetLastWriteTimeUtc(file.Path)));

    [Theory]
    [InlineData("damaged")]
    [InlineData(null)]
    public void AFileWithASecondName_IsNeitherReadNorPutAsideNorWrittenOver(string? text)
    {
        if (text is null) { _store.Write(Comms(Line("a"))); text = File.ReadAllText(FileOf(Lead)); File.Delete(FileOf(Lead)); }
        var other = Elsewhere(text);
        Assert.True(CreateHardLinkW(FileOf(Lead), other.Path, 0), Marshal.GetLastPInvokeErrorMessage());
        Assert.True(FolderIdentity.HasOtherNames(FileOf(Lead)));
        Assert.Equal(new CommsLoad(CommsFile.NotOurs), _store.Load(Lead));
        Assert.Throws<IOException>(() => _store.Write(Comms(Line("b")), keepTime: true));
        AssertAsItWas(other);
        Assert.Equal([FileOf(Lead)], Directory.GetFiles(_store.Folder));
        // Its name here may go, and is then free again.
        _store.Delete(Lead);
        AssertAsItWas(other);
        Assert.False(FolderIdentity.HasOtherNames(other.Path));
        Assert.False(FolderIdentity.HasOtherNames(FileOf(Lead)));
        _store.Write(Comms(Line("b")));
        Assert.Equal("b", Assert.Single(_store.Load(Lead).Saved!.Entries).Text);
    }

    [Fact]
    public void OneThatWasPutAsideAndHasASecondName_KeepsItsPlaceAndItsTime()
    {
        var other = Elsewhere("another's");
        Assert.True(CreateHardLinkW(FileOf(Lead, ".json.damaged"), other.Path, 0), Marshal.GetLastPInvokeErrorMessage());
        var path = Put("not json");
        Assert.Equal(CommsFile.NotOurs, _store.Load(Lead).File);
        Assert.Equal("not json", File.ReadAllText(path));
        AssertAsItWas(other);
    }

    /// <summary>A junction needs no right that a symbolic link does, and is as much of a link where a file is looked for.</summary>
    [Theory]
    [InlineData(".json")]
    [InlineData(".json.damaged")]
    public void ALinkInAFilesPlace_IsNotFollowed(string rest)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_data, "elsewhere")).FullName;
        Directory.CreateDirectory(_store.Folder);
        if (rest != ".json") Put("not json");
        Assert.False(TeamCommsStore.IsLink(FileOf(Lead, rest)));
        GrokHistoryTests.Junction(FileOf(Lead, rest), folder);
        try
        {
            Assert.True(TeamCommsStore.IsLink(FileOf(Lead, rest)));
            Assert.Equal(CommsFile.NotOurs, _store.Load(Lead).File);
            if (rest == ".json") Assert.Throws<IOException>(() => _store.Write(Comms(Line("b"))));
            Assert.Empty(Directory.GetFileSystemEntries(folder));
        }
        finally { Directory.Delete(FileOf(Lead, rest)); }
    }

    [Fact]
    public void ASymbolicLinkInAFilesPlace_IsNotFollowed()
    {
        _store.Write(Comms(Line("a")));
        var other = Elsewhere(File.ReadAllText(FileOf(Lead)));
        File.Delete(FileOf(Lead));
        try { File.CreateSymbolicLink(FileOf(Lead), other.Path); }
        // Windows allows it with Developer Mode or elevated alone; the junction above stands for it then.
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return; }
        Assert.True(TeamCommsStore.IsLink(FileOf(Lead)));
        Assert.Equal(CommsFile.NotOurs, _store.Load(Lead).File);
        Assert.Throws<IOException>(() => _store.Write(Comms(Line("b"))));
        File.Delete(other.Path);
        // One that leads nowhere is a link too.
        Assert.True(TeamCommsStore.IsLink(FileOf(Lead)));
        Assert.Equal(CommsFile.NotOurs, _store.Load(Lead).File);
        _store.Delete(Lead);
        Assert.Equal(CommsFile.None, _store.Load(Lead).File);
    }

    [Fact, System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void ADamagedFileWhoseTimeCannotBeSet_IsPutAsideAllTheSame()
    {
        var path = Put("not json");
        var written = DateTime.UtcNow.AddDays(-3);
        File.SetLastWriteTimeUtc(path, written);
        var file = new FileInfo(path);
        var rights = file.GetAccessControl();
        rights.AddAccessRule(new(WindowsIdentity.GetCurrent().User!, FileSystemRights.WriteAttributes, AccessControlType.Deny));
        file.SetAccessControl(rights);
        Assert.Throws<UnauthorizedAccessException>(() => File.SetLastWriteTimeUtc(path, DateTime.UtcNow));

        Assert.Equal(new CommsLoad(CommsFile.Damaged), _store.Load(Lead));
        Assert.Equal(written, File.GetLastWriteTimeUtc(path + ".damaged"), TimeSpan.FromSeconds(1));
        _store.Write(Comms(Line("anew")));
        Assert.Equal("anew", Assert.Single(_store.Load(Lead).Saved!.Entries).Text);
    }

    [Fact]
    public void WhatIsLeftOver_GoesButForWhatIsHeld()
    {
        string Part() => ".json." + Guid.NewGuid().ToString("N") + ".tmp";
        var file = Put("{}");
        string[] left = [Put("{", rest: ".json.damaged"), Put("{", rest: Part()), Put("{", Other, ".json.damaged"), Put("{", Other, Part())];
        foreach (var held in left)
        {
            foreach (var path in left) File.WriteAllText(path, "{");
            using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.Read)) Assert.Throws<IOException>(_store.DropAside);
            Assert.Equal(new[] { file, held }.Order(), Directory.GetFiles(_store.Folder).Order());
        }
        _store.DropAside();
        Assert.Equal([file], Directory.GetFiles(_store.Folder));
    }

    [Fact]
    public void WhatIsThereIsToldAtOnce_UnlessALinkLeadsThere()
    {
        Assert.Empty(_store.LeadsAtOnce()!);
        Assert.Equal(CommsFile.None, _store.Load(Lead).File);
        _store.Write(Comms(Line("a")));
        Put("{", Other, ".json.damaged");
        Assert.Equal([Lead], _store.LeadsAtOnce()!);
        Directory.Delete(_store.Folder, recursive: true);
        GrokHistoryTests.Junction(_store.Folder, Directory.CreateDirectory(Path.Combine(_data, "elsewhere")).FullName);
        try { Assert.Null(_store.LeadsAtOnce()); }
        finally { Directory.Delete(_store.Folder); }
    }

    [Theory]
    [InlineData(40_000, 1)]
    [InlineData(10, 600_000)]
    public void AFileIsNoLargerThanAMebibyte_HoweverManyPanesItNames(int panes, int length)
    {
        string Pane(int at) => at.ToString("x32") + new string('a', length - 1);
        var many = Enumerable.Range(0, panes).Select(Pane).ToList();
        var kept = _store.Write(Comms(Line("first"), Line("last")) with { Members = [.. many, "child"], Agents = many.Append("child").ToDictionary(pane => pane, _ => "codex") });
        Assert.InRange(new FileInfo(FileOf(Lead)).Length, 1, SavedComms.MaxBytes);
        Assert.Equal(["first", "last"], _store.Load(Lead).Saved!.Entries.Select(line => line.Text));
        // The pane a line is about is named still.
        Assert.Equal(["child"], kept.Members);
        Assert.Equal(["child"], kept.Agents.Keys);
        // Unless that alone is too much.
        kept = _store.Write(Comms(Line("first")) with { Agents = new Dictionary<string, string> { ["child"] = new('a', SavedComms.MaxBytes) } });
        Assert.Empty(kept.Agents);
        Assert.Equal("first", Assert.Single(_store.Load(Lead).Saved!.Entries).Text);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string name, string existing, nint security);

    [Fact]
    public void Prune_TakesWhatIsAWeekOldAndNobodysAnyMore()
    {
        var now = DateTimeOffset.UtcNow;
        string Aged(string lead, string rest, double days) { var path = Put("{}", lead, rest); File.SetLastWriteTimeUtc(path, now.UtcDateTime.AddDays(-days)); return path; }
        string third = Guid.NewGuid().ToString("N"), part = ".json." + Guid.NewGuid().ToString("N") + ".tmp";
        string[] kept = [Aged(Lead, ".json", 30), Aged(Other, ".json", 6.9), Aged(Other, ".json.damaged", 6.9), Aged(Other, part, 6.9), Aged("notes", ".json", 30), Aged(third, ".txt", 30)];
        string[] gone = [Aged(third, ".json", 7.1), Aged(Lead, ".json.damaged", 7.1), Aged(Lead, part, 7.1)];
        Assert.Equal(gone.Length, _store.Prune(new HashSet<string> { Lead }, now));
        Assert.All(kept, path => Assert.True(File.Exists(path), path));
        Assert.All(gone, path => Assert.False(File.Exists(path), path));
    }

    [Fact]
    public void Delete_TakesAllThatIsTheLeads()
    {
        Put("{}"); Put("{}", rest: ".json.damaged"); Put("{", rest: ".json." + Guid.NewGuid().ToString("N") + ".tmp");
        var other = Put("{}", Other);
        _store.Delete(Lead);
        Assert.Equal([other], Directory.GetFiles(_store.Folder));
        Assert.Equal([Other], _store.Leads());
    }

    [Fact]
    public void Gone_IsWhatWasSaidInTheDeletedConversation()
    {
        SavedCommsEntry Said(CommsKind kind, string child, string? turn, string? conversation = null) => new(At, kind.ToString(), child, "", "", Turn: turn, Conversation: conversation);
        SavedCommsEntry[] lines =
        [
            Said(CommsKind.Task, "a", "turn_1"), Said(CommsKind.Reply, "a", "turn_1", "codex:gone"),
            // Begun again in the same pane, in another conversation.
            Said(CommsKind.Task, "a", "turn_1"), Said(CommsKind.Reply, "a", "turn_1", "codex:here"),
            Said(CommsKind.Message, "a", "turn_2"), Said(CommsKind.Task, "b", "turn_1"), Said(CommsKind.Wake, Lead, null)
        ];
        bool[] Of(string[] conversations, params string[] panes) => SavedComms.Gone(lines, Lead, conversations.ToHashSet(), panes.ToHashSet());
        Assert.Equal([true, true, false, false, false, false, false], Of(["codex:gone"]));
        // Its pane tells where a request went that has no reply.
        Assert.Equal([false, false, true, true, true, false, false], Of(["codex:here"], "a"));
        // The lead's own words, and what is said of it.
        Assert.Equal([true, false, true, false, true, true, true], Of(["claude:lead"], Lead));
        Assert.DoesNotContain(true, Of(["codex:none"]));
    }

    [Fact]
    public void Gone_GoesByTheConversationTheLeadWasIn_NotByTheOneItsPaneIsInNow()
    {
        SavedCommsEntry Said(CommsKind kind, string child, string? lead, string? conversation = null) => new(At, kind.ToString(), child, "", "", Conversation: conversation, LeadConversation: lead);
        SavedCommsEntry[] lines =
        [
            Said(CommsKind.Task, "a", "claude:1", "codex:a"), Said(CommsKind.Reply, "a", "claude:1", "codex:a"), Said(CommsKind.Wake, Lead, "claude:1"), Said(CommsKind.Tools, Lead, "claude:1"),
            Said(CommsKind.Message, "a", "claude:2", "codex:a"), Said(CommsKind.Wake, Lead, "claude:2"), Said(CommsKind.Task, "b", "claude:2"), Said(CommsKind.Message, "b", null)
        ];
        bool[] Of(string[] conversations, params string[] panes) => SavedComms.Gone(lines, Lead, conversations.ToHashSet(), panes.ToHashSet());
        // The lead's pane is closed, or in the other one.
        Assert.Equal([true, false, true, true, false, false, false, false], Of(["claude:1"]));
        // It is open in the one that goes: the lines of the other stay, and one that is not known to be of either goes with the pane's.
        Assert.Equal([false, false, false, false, true, true, true, true], Of(["claude:2"], Lead));
        // A sub-agent that is closed, and answered nothing to the last.
        Assert.Equal([true, true, false, false, true, false, false, false], Of(["codex:a"]));
        Assert.Equal([false, false, false, false, false, false, true, true], Of(["codex:b"], "b"));
    }

    /// <summary>What is said of a sub-agent as it closes and after is its conversation's, and never the lead's, whichever pane is open.</summary>
    [Theory]
    [InlineData(CommsKind.Closed)]
    [InlineData(CommsKind.Worktree)]
    public void Gone_TakesWhatWasSaidOfAClosedSubAgent(CommsKind kind)
    {
        SavedCommsEntry[] lines = [new(At, kind.ToString(), "a", "Reviewer", "", Detail: @"C:\worktrees\a", Conversation: "codex:a", LeadConversation: "claude:1"), new(At, kind.ToString(), "b", "", "", Conversation: "codex:b", LeadConversation: "claude:1")];
        bool[] Of(string conversation, params string[] panes) => SavedComms.Gone(lines, Lead, new HashSet<string> { conversation }, panes.ToHashSet());
        Assert.Equal([true, false], Of("codex:a"));
        Assert.Equal([false, false], Of("claude:1", Lead));
    }

    [Fact]
    public void NamingOnly_KeepsTheLeadAndWhatALineIsAbout()
    {
        var comms = Comms(Line("one"));
        var named = (comms with { Members = ["old", "child"], Agents = new Dictionary<string, string>(comms.Agents) { ["old"] = "grok" } }).NamingOnly();
        Assert.Equal(["child"], named.Members);
        Assert.Equal(comms.Agents.Keys.Order(StringComparer.Ordinal), named.Agents.Keys.Order(StringComparer.Ordinal));
        Assert.Equal([Lead], (named with { Entries = [] }).NamingOnly().Agents.Keys);
    }

    [Fact]
    public void BothConversations_AreReadAsTheyWereWritten()
    {
        var entry = new TeamCommsLog(() => At).Add(Lead, CommsKind.Task, "child", "Reviewer", "Read it.", profile: "codex-ask");
        _store.Write(Comms(SavedCommsEntry.Of(entry, "Read it.", RedactedCopy.LookAtMarkdown, "claude:1", "codex:1"), Line("b")));
        var read = _store.Load(Lead).Saved!;
        Assert.Equal([("claude:1", "codex:1"), (null, null)], read.Entries.Select(line => (line.LeadConversation, line.Conversation)));
        // It is a reply's alone in Team Comms.
        Assert.Null(read.ToEntries()[0].Origin);
    }
}
