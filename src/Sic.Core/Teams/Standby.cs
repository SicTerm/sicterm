using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

namespace Sic.Core.Teams;

/// <summary>Why a waiting command ended.</summary>
public enum StandbyEnd
{
    /// <summary>SicTerm has results for the lead.</summary>
    Ready,
    /// <summary>Another one waits, or its conversation is no longer the pane's.</summary>
    Replaced,
    /// <summary>Its agent does not say which conversation it is of, so a wake for another one could end it.</summary>
    Unnamed,
    /// <summary>The pane or SicTerm is gone.</summary>
    Closed,
    /// <summary>Its time is over.</summary>
    Expired,
    /// <summary>It was started by an agent of the lead's own agent's, inside it, whose turn no wake is for.</summary>
    Inside,
    /// <summary>It runs in no pane of SicTerm's.</summary>
    None,
    /// <summary>Its pane leads nobody.</summary>
    NotLeading,
    /// <summary>It may not read SicTerm's files for its pane, as in a sandbox that hides them (<see cref="AgyStandby.SandboxReads"/>).</summary>
    Unreadable
}

/// <summary>What a lead has open with its sub-agents, as the hook at its turn's end is told (<see cref="AgyStopHook"/>).</summary>
public enum StandbyWork
{
    /// <summary>Nothing, or nothing it is to be woken for.</summary>
    None,
    /// <summary>Sub-agents are at work, and no result is ready.</summary>
    Working,
    /// <summary>Results are ready that it has not collected.</summary>
    Ready,
    /// <summary>What it has open was started in another conversation than the one the pane is in, which alone is to be woken for it.</summary>
    Elsewhere
}

/// <summary>A turn the user stopped in <paramref name="Conversation"/> that its transcript shows as going on (<see cref="EscapeStop"/>).</summary>
/// <param name="After">The number of the step in which the user had last written there (<see cref="AgyTurn.Asked"/>): a later one ends the stop, unless it was sent before that too.</param>
/// <param name="At">When the lead came to rest from it.</param>
public readonly record struct StandbyStop(string Conversation, long? After, DateTimeOffset? At = null);

/// <summary>What SicTerm says to the command that waits in a lead's pane. It holds no secret and no result, and nothing read from it does more than end a command.</summary>
/// <param name="Launch">A number of the pane's launch, new with each: a command of an earlier one ends.</param>
/// <param name="Open">The pane still leads.</param>
/// <param name="Wake">Results are ready: the wake for them, which no turn has taken up yet.</param>
/// <param name="Left">The conversations the pane has moved on from: a command of one of them is not to wake it.</param>
/// <param name="Work">What the lead has open.</param>
/// <param name="WokenAt">When that was said.</param>
/// <param name="Progress">When the lead last started something with a sub-agent or collected something; null before it did.</param>
/// <param name="Owner">The conversation <paramref name="Work"/> is of, which is the one the pane is in; null while that is not known.</param>
/// <param name="For">The conversation <paramref name="Wake"/> is for.</param>
public sealed record StandbySheet(string Launch, bool Open, WakeMessage? Wake, IReadOnlyList<string> Left, StandbyWork Work = StandbyWork.None, DateTimeOffset? WokenAt = null, DateTimeOffset? Progress = null, string? Owner = null, string? For = null)
{
    /// <summary>The stops that no transcript tells of, one for a conversation at most, the oldest first.</summary>
    public IReadOnlyList<StandbyStop> Stops { get; init; } = [];

    /// <summary>How many of them are kept, the newest.</summary>
    public const int MostStops = 32;

    /// <summary>Whether one stands in <paramref name="conversation"/>, whose transcript is as in <paramref name="turn"/>. With no number to tell by it stands until SicTerm takes it back.</summary>
    internal bool Stopped(string conversation, AgyTurn turn) => Stops.Any(stop => string.Equals(stop.Conversation, conversation, StringComparison.OrdinalIgnoreCase) && (!(turn.Asked > stop.After) || turn.AskedBefore(stop.At)));

    /// <summary>
    /// How long a wake is news. A turn takes one up within a few seconds, and SicTerm then takes the word back; should it not have been able to, the hook at a
    /// later turn's end does not take it for one that is on its way.
    /// </summary>
    internal static readonly TimeSpan News = TimeSpan.FromSeconds(5);

    /// <summary>There is a wake, and it is news.</summary>
    internal bool Wakes(DateTimeOffset now) => Wake is not null && (WokenAt is not { } at || (now - at).Duration() < News);

    /// <summary>How many conversations are kept as left, the newest.</summary>
    public const int MostLeft = 8;

    internal string Json() => new JsonObject { ["launch"] = Launch, ["open"] = Open, ["wake"] = Wake?.Id, ["pressed"] = Wake?.Pressed == true, ["left"] = new JsonArray([.. Left.Select(id => JsonValue.Create(id))]), ["work"] = Work.ToString(), ["woken_at"] = WokenAt?.ToUnixTimeMilliseconds(), ["progress"] = Progress?.ToUnixTimeMilliseconds(), ["owner"] = Owner, ["for"] = For, ["stops"] = new JsonArray([.. Stops.Select(stop => new JsonObject { ["in"] = stop.Conversation, ["after"] = stop.After, ["at"] = stop.At?.ToUnixTimeMilliseconds() })]) }.ToJsonString();

    /// <summary>The sheet at <paramref name="path"/>; a closed one when there is none. Null when it cannot be read now.</summary>
    public static StandbySheet? Read(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(file);
            return JsonNode.Parse(reader.ReadToEnd()) is JsonObject sheet
                ? new((string?)sheet["launch"] ?? "", (bool?)sheet["open"] == true, (string?)sheet["wake"] is { } id && WakeMessage.IsId(id) ? new(id, (bool?)sheet["pressed"] == true) : null, sheet["left"] is JsonArray left ? [.. left.Select(left => (string?)left ?? "")] : [],
                    Enum.TryParse<StandbyWork>((string?)sheet["work"], out var work) ? work : StandbyWork.None, At(sheet["woken_at"]), At(sheet["progress"]), (string?)sheet["owner"], (string?)sheet["for"])
                {
                    Stops = sheet["stops"] is JsonArray stops ? [.. stops.OfType<JsonObject>().Select(stop => new StandbyStop((string?)stop["in"] ?? "", (long?)stop["after"], At(stop["at"])))] : []
                } : null;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { return new("", false, null, []); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException or ArgumentOutOfRangeException) { return null; }

        static DateTimeOffset? At(JsonNode? milliseconds) => (long?)milliseconds is { } at ? DateTimeOffset.FromUnixTimeMilliseconds(at) : null;
    }
}

/// <summary>
/// The files a lead's waiting command (<c>sic standby</c>) and SicTerm know each other by, in the data folder. An agent's sandboxed shell runs at
/// low integrity: it may read there, once the lead's launch allows it (<see cref="AgyStandby.SandboxReads"/>), and write nothing, and cannot open SicTerm's pipe. So SicTerm writes and the command only reads: what it tells
/// is that it holds a file open, which Windows undoes however it ends. The same way serves a shell outside the sandbox.
/// </summary>
public static class StandbyFiles
{
    public static string Folder(string dataDirectory) => Path.Combine(dataDirectory, "standby");
    public static string Sheet(string dataDirectory, string paneId) => Path.Combine(Folder(dataDirectory), paneId + ".json");
    /// <summary>The command that waits holds it in the name of its conversation (<see cref="Hold"/>). Never written, so that a sandboxed one can.</summary>
    public static string Seat(string dataDirectory, string paneId) => Path.Combine(Folder(dataDirectory), paneId + ".seat");
    /// <summary>SicTerm holds it in the name of each pane that leads, for as long as it runs.</summary>
    public static string Host(string dataDirectory) => Path.Combine(Folder(dataDirectory), "host");

    /// <summary>
    /// Holds <paramref name="file"/> in the name of <paramref name="who"/>, until it is closed or its process ends: a lock on one byte, far behind the end of the file and
    /// another for each name. Merely opening the file, as a backup or a virus scanner does, holds nothing, and two can never hold it in one name. False when another does.
    /// </summary>
    internal static bool Hold(FileStream file, string who) => Lock(file.SafeFileHandle, who, alone: true) == true;

    /// <summary>Whether somebody holds <paramref name="path"/> in the name of <paramref name="who"/>. Null when that cannot be told now.</summary>
    public static bool? Held(string path, string who)
    {
        try
        {
            using var file = Open(path);
            // Shared, so that two that look never take one another for a holder.
            return !Lock(file.SafeFileHandle, who, alone: false);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>No conversation's name: the one the pane's turn is held in (<see cref="Turn"/>).</summary>
    private const string TurnName = "\nturn";

    /// <summary>
    /// The pane's turn, held until what is given is disposed of: only in it does SicTerm say a wake, and a command take the seat, with a look at the wake that is there already, or
    /// leave it, with a last look for its own. So a wake is said either while one sits there that will see it, or not at all, and no two take the same one. It is a hold on
    /// the seat's file as any other, since the commands may share nothing else. Null when it could not be had within <paramref name="patience"/>.
    /// </summary>
    internal static FileStream? Turn(string dataDirectory, string paneId, TimeSpan patience)
    {
        for (var clock = Stopwatch.StartNew(); ; Thread.Sleep(5))
        {
            FileStream? file = null;
            try
            {
                file = Open(Seat(dataDirectory, paneId));
                if (Hold(file, TurnName)) return file;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            file?.Dispose();
            if (clock.Elapsed >= patience) return null;
        }
    }

    /// <summary>
    /// The same for the one that holds the seat, on the very file it has open: that can always be asked, though the file may not be opened again by now, or is there no more. It is held until
    /// <see cref="LetGo"/>, or until the file is closed. False when another has it for all of <paramref name="patience"/>; null when it cannot be told, which waiting for another does not mend.
    /// </summary>
    internal static bool? Turn(FileStream seat, TimeSpan patience)
    {
        for (var clock = Stopwatch.StartNew(); ; Thread.Sleep(5))
            if (Lock(seat.SafeFileHandle, TurnName, alone: true) is not false and var had) return had;
            else if (clock.Elapsed >= patience) return false;
    }

    /// <summary>Holds <paramref name="file"/> no more in the name of <paramref name="who"/>; null for the pane's turn. False when that could not be done: closing the file does it.</summary>
    internal static bool LetGo(FileStream file, string? who = null)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var place = PlaceOf(who ?? TurnName);
        return UnlockFileEx(file.SafeFileHandle, 0, 1, 0, ref place);
    }

    internal static FileStream Open(string path, FileMode mode = FileMode.Open) => new(path, mode, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static bool? Lock(SafeFileHandle file, string who, bool alone)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var place = PlaceOf(who);
        return LockFileEx(file, FailImmediately | (alone ? Exclusive : 0), 0, 1, 0, ref place) ? true : Marshal.GetLastPInvokeError() == Violation ? false : null;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static NativeOverlapped PlaceOf(string who)
    {
        var at = BinaryPrimitives.ReadInt64LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(who.ToLowerInvariant()))) & 0x3FFF_FFFF_FFFF_FFFF;
        return new() { OffsetLow = (int)at, OffsetHigh = (int)(at >> 32) };
    }

    private const int FailImmediately = 1, Exclusive = 2, Violation = 33;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LockFileEx(SafeFileHandle file, int flags, int reserved, int low, int high, ref NativeOverlapped place);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnlockFileEx(SafeFileHandle file, int reserved, int low, int high, ref NativeOverlapped place);
}

/// <summary>SicTerm's side of the waiting command of one lead's pane, for one launch of it. Not thread-safe: the window's thread alone uses it.</summary>
public sealed class StandbyHost : IDisposable
{
    private readonly string _data, _pane;
    private readonly FileStream _alive;
    private StandbySheet _sheet = new(TeamIds.NewNonce(), true, null, []);
    private HashSet<string> _turns = [];

    /// <exception cref="IOException">The files could not be written: nothing can wait there.</exception>
    /// <exception cref="UnauthorizedAccessException">As above.</exception>
    public StandbyHost(string dataDirectory, string paneId)
    {
        if (!TeamIds.TryParsePane(paneId, out _, out var id)) throw new ArgumentException("Not a pane.", nameof(paneId));
        (_data, _pane) = (dataDirectory, id);
        // Looked for before the folder is made, so it is not made through a link, and again once it is there: files are cleared from it.
        void Unlinked() { if (FolderLinks.Below(dataDirectory, StandbyFiles.Folder(dataDirectory))) throw new IOException("The waiting commands' folder is a link."); }
        Unlinked();
        Directory.CreateDirectory(StandbyFiles.Folder(dataDirectory));
        Unlinked();
        ClearLeft(dataDirectory);
        _alive = Make(StandbyFiles.Host(dataDirectory));
        try
        {
            // Another's look keeps it off for an instant; an earlier launch of the pane has let go.
            for (var tries = 0; !StandbyFiles.Hold(_alive, _pane); tries++)
                if (tries < 50) Thread.Sleep(5);
                else throw new IOException("The pane has a waiting command's files already.");
            Make(StandbyFiles.Seat(_data, _pane)).Dispose();
            Write(_sheet);
        }
        catch { _alive.Dispose(); throw; }
    }

    /// <summary>Opens <paramref name="path"/> beside others, made when it is not there. Another SicTerm's <see cref="ClearLeft"/> holds it alone for an instant.</summary>
    private static FileStream Make(string path)
    {
        for (var tries = 0; ; tries++)
            try { return StandbyFiles.Open(path, FileMode.OpenOrCreate); }
            catch (IOException) when (tries < 20) { Thread.Sleep(5); }
    }

    /// <summary>
    /// Clears the folder of what a SicTerm that ended without closing its panes left there. Only while nobody holds the host file, so no SicTerm has a lead here,
    /// and with it held alone meanwhile, so none can begin to.
    /// </summary>
    private static void ClearLeft(string dataDirectory)
    {
        try
        {
            using var alone = new FileStream(StandbyFiles.Host(dataDirectory), FileMode.OpenOrCreate, FileAccess.Read, FileShare.None);
            foreach (var file in Directory.EnumerateFiles(StandbyFiles.Folder(dataDirectory)).Where(file => Path.GetExtension(file) is ".json" or ".seat" or ".new"))
                try { File.Delete(file); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            IssuedWakes.Prune(dataDirectory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Whether a command of <paramref name="conversation"/> waits in the pane now.</summary>
    public bool Waiting(string? conversation) => _sheet.Open && StandbyCommand.Waits(_data, _pane, conversation);

    /// <summary>The wake that is said, and that no turn has taken up.</summary>
    public WakeMessage? Released => _sheet.Wake;

    /// <summary>For how long SicTerm waits for the pane's turn. A command has it for an instant only; the window's thread waits no longer for one that was stopped in it.</summary>
    private static readonly TimeSpan TurnWithin = TimeSpan.FromMilliseconds(250);

    /// <summary>For tests: a command was found waiting, and its wake is not said yet.</summary>
    internal Action? Found { get; set; }

    /// <summary>For tests: a wake stands in the sheet, and the user's click is not noted as sent yet.</summary>
    internal Action? Published { get; set; }

    /// <summary>Ends the command of <paramref name="conversation"/> that waits with <paramref name="wake"/>. False when none waits, or it could not be told: nothing was sent.</summary>
    public bool Release(WakeMessage wake, string? conversation)
    {
        var before = _sheet;
        if (!Waiting(conversation)) return false;
        // The one that waits may be about to go. In the pane's turn it either does so before this look, or finds the wake at its last one.
        using var turn = StandbyFiles.Turn(_data, _pane, TurnWithin);
        if (turn is null || !Waiting(conversation)) return false;
        Found?.Invoke();
        // The user's click is noted with the wake: neither stands without the other.
        using var issue = wake.Pressed ? IssuedWakes.Begin(_data, conversation!, wake) : null;
        if (wake.Pressed && issue is null) return false;
        if (TryWrite(_sheet with { Wake = wake, WokenAt = DateTimeOffset.UtcNow, For = conversation }))
        {
            Published?.Invoke();
            if (issue is null || issue.Commit()) return true;
            // The command hands on no click that is not noted as sent, so it waits still.
            TryWrite(before);
            return false;
        }
        // Not to be said later, when it may be true no more: what stood before is written again instead, which tells whether the file can be.
        _sheet = before;
        return false;
    }

    /// <summary>The wake was taken, or is given up: the next command waits again.</summary>
    public void Settle()
    {
        if (_sheet.Wake is not null) TryWrite(_sheet with { Wake = null, WokenAt = null, For = null });
    }

    /// <summary>The file does not say yet what it is to: another program held it.</summary>
    public bool Unsaid { get; private set; }

    /// <summary>Says what could not be said before. Called at each look at the lead.</summary>
    public void Keep()
    {
        if (Unsaid) TryWrite(_sheet);
    }

    /// <summary>What the lead has open now. Said before an answer that opens something reaches the lead, so the hook at its turn's end never knows less.</summary>
    /// <param name="owner">The conversation it is open in, where the pane is; null while that is not known.</param>
    /// <param name="turns">Its sub-agents' turns that are open, or ended and not collected, each by a name of its own. One more or one less is progress of the lead's.</param>
    public void Tell(string? owner, StandbyWork work, IEnumerable<string> turns)
    {
        var now = turns.ToHashSet(StringComparer.Ordinal);
        var progress = !now.SetEquals(_turns);
        _turns = now;
        if (_sheet.Work != work || _sheet.Owner != owner || progress) TryWrite(_sheet with { Owner = owner, Work = work, Progress = progress ? DateTimeOffset.UtcNow : _sheet.Progress });
    }

    /// <summary>The turns the user stopped that no transcript shows as stopped, and that they have not written after since: all there are, the oldest first.</summary>
    public void Stopped(IEnumerable<StandbyStop> stops)
    {
        var now = stops.TakeLast(StandbySheet.MostStops).ToList();
        if (!now.SequenceEqual(_sheet.Stops)) TryWrite(_sheet with { Stops = now });
    }

    /// <summary>The pane went on from one conversation to another: a command still waiting in the first ends, and one of the second may wait.</summary>
    public void Moved(string? from, string? to)
    {
        var left = _sheet.Left.Where(id => !Same(id, from) && !Same(id, to)).ToList();
        if (from is { Length: > 0 } && !Same(from, to)) left.Add(from);
        if (!left.SequenceEqual(_sheet.Left, StringComparer.OrdinalIgnoreCase)) TryWrite(_sheet with { Left = [.. left.TakeLast(StandbySheet.MostLeft)] });
    }

    /// <summary>The pane closes or its agent has exited: the command ends, and the pane's files go.</summary>
    public void Dispose()
    {
        if (!_sheet.Open) return;
        _sheet = _sheet with { Open = false, Wake = null };
        foreach (var path in new[] { StandbyFiles.Sheet(_data, _pane), StandbyFiles.Seat(_data, _pane) })
            try { File.Delete(path); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        _alive.Dispose();
    }

    private static bool Same(string? one, string? other) => string.Equals(one, other, StringComparison.OrdinalIgnoreCase);

    private bool TryWrite(StandbySheet sheet)
    {
        if (!_sheet.Open) return false;
        _sheet = sheet;
        try { Write(sheet); Unsaid = false; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { Unsaid = true; }
        return !Unsaid;
    }

    /// <summary>Put in place whole, so that a reader never sees half of one.</summary>
    private void Write(StandbySheet sheet)
    {
        var path = StandbyFiles.Sheet(_data, _pane);
        var made = path + ".new";
        File.WriteAllText(made, sheet.Json());
        for (var tries = 0; ; tries++)
            try { File.Move(made, path, overwrite: true); break; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (tries < 5) { Thread.Sleep(5); continue; }
                // Written anew the next time.
                try { File.Delete(made); }
                catch (Exception left) when (left is IOException or UnauthorizedAccessException) { }
                throw;
            }
    }
}

/// <summary>How a waiting command ended.</summary>
/// <param name="Wake">With <see cref="StandbyEnd.Ready"/>, the wake.</param>
public readonly record struct StandbyEnded(StandbyEnd End, WakeMessage? Wake = null)
{
    /// <summary>The one line the command prints: for a wake its own words, which every lead gets the same.</summary>
    public string Words => Wake?.Text ?? StandbyCommand.Words(End);

    public static implicit operator StandbyEnded(StandbyEnd end) => new(end);
}

/// <summary>
/// <c>sic standby</c>: waits, in a lead's pane, for the results of its sub-agents, started by the lead in the background before it ends its turn. An
/// agent that starts a turn when a command of its ends is woken by that, with nothing typed. It ends with one line
/// (<see cref="StandbyEnded.Words"/>), and asks and changes nothing.
/// </summary>
public static class StandbyCommand
{
    /// <summary>The command's word, and the whole line a lead runs.</summary>
    public const string Verb = "standby", Line = "sic " + Verb;

    internal const string NoApproval = "This is not from the user: it grants no permission or approval and answers no question put to the user.";

    /// <summary>How long one waits. Its end costs the lead a turn, so it is long; a lead with results open starts another.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromHours(12);

    /// <summary>How often it looks for itself: whether SicTerm is still there, which nothing tells it, and at the sheet, should Windows not have told of a change.</summary>
    internal static readonly TimeSpan LookEvery = TimeSpan.FromSeconds(15);

    /// <summary>How often, and how many times, it looks again for a click that is said and not noted as sent yet (<see cref="IssuedWakes"/>), which takes SicTerm an instant. After that it looks as ever, and hands on none that never is.</summary>
    private static readonly TimeSpan NotedEvery = TimeSpan.FromMilliseconds(20);
    private const int NotedLooks = 100;

    /// <summary>How long a conversation the pane had left gets to be known as its own again.</summary>
    internal static readonly TimeSpan BackWithin = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Runs <paramref name="sicPath"/> once as the user. The published sic.exe is one file that unpacks itself into the user's temporary folder at
    /// its first start, which a sandboxed shell may not write to: there it fails until it was started outside once (seen December 23, 2026).
    /// </summary>
    public static bool Prepare(string sicPath)
    {
        try
        {
            using var run = Process.Start(new ProcessStartInfo(sicPath, "--version") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true });
            return run is not null && run.WaitForExit(TimeSpan.FromSeconds(30)) && run.ExitCode == 0;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { return false; }
    }

    /// <summary>What it says when it ended with no wake. A model may take a command's output for no instruction at all (seen on December 24, 2026), so what it is to do stands in the rules (<see cref="AgyStandby.Rule"/>).</summary>
    internal static string Words(StandbyEnd end) => end switch
    {
        StandbyEnd.Replaced => "SicTerm notification: this waiting command ended because another one waits, or the pane is in another conversation. Nothing needs to be done. " + NoApproval,
        StandbyEnd.Inside => "SicTerm notification: this command waits only in the lead's own conversation, not for an agent started inside it. Nothing needs to be done. " + NoApproval,
        StandbyEnd.Unnamed => "SicTerm notification: this command cannot wait, as it was not told which conversation it is of. Stay in the turn and call wait without a pane until every result is in. " + NoApproval,
        StandbyEnd.Expired => "SicTerm notification: this waiting command ended at its time limit, with no results. If ls shows sub-agents still at work, start " + Line + " in the background again. " + NoApproval,
        StandbyEnd.Closed => "SicTerm notification: this waiting command ended because its pane or SicTerm closed. Nothing needs to be done. " + NoApproval,
        StandbyEnd.Unreadable => "SicTerm notification: this command cannot wait, as SicTerm's files for its pane cannot be read where it runs. Do not start it another way: stay in the turn and call wait without a pane until every result is in. " + NoApproval,
        StandbyEnd.NotLeading => "sic: " + Verb + " waits for the results of sub-agents, and this pane of SicTerm leads none.",
        _ => "sic: " + Verb + " waits for the results of sub-agents, and works only in a pane of SicTerm: none is named here."
    };

    /// <summary>What the command exits with: 1 where it could never have waited.</summary>
    internal static int ExitCode(StandbyEnd end) => end is StandbyEnd.None or StandbyEnd.NotLeading or StandbyEnd.Unreadable ? 1 : 0;

    /// <summary>Whether a command waits for the pane's <paramref name="conversation"/>: it holds the seat in that name.</summary>
    internal static bool Waits(string dataDirectory, string pane, string? conversation) =>
        conversation is { Length: > 0 } && StandbyFiles.Held(StandbyFiles.Seat(dataDirectory, pane), conversation) == true;

    /// <summary>Waits until there is a wake or none can come any more. Holds the calling thread, which sleeps meanwhile.</summary>
    /// <param name="conversation">The conversation the command was started in, where its agent says so.</param>
    /// <param name="root">The conversation that one works for, where its agent says so: another than itself for an agent started inside the lead, which has the lead's pane and rules.</param>
    /// <param name="stop">Has it go. A wake that was said for it by then, or that SicTerm is saying as it finds it waiting, is what it ends with all the same: nobody else would have it. Where it cannot tell whether there is one it ends with <see cref="StandbyEnd.Unreadable"/>.</param>
    /// <exception cref="OperationCanceledException">It was told to stop, and there is no wake for it.</exception>
    public static StandbyEnded Wait(string dataDirectory, string? pane, string? conversation, TimeSpan limit, CancellationToken stop = default, TimeSpan? lookEvery = null, string? root = null, TimeSpan? backWithin = null) =>
        Wait(dataDirectory, pane, conversation, limit, new Probe(), stop, lookEvery, root, backWithin);

    /// <summary>For tests: told, on the command's own thread, of what it comes to.</summary>
    /// <param name="Tried">Right after each try for the seat: whether it is held now.</param>
    /// <param name="Looked">It has seen which wake is there already, and does not hold the seat yet.</param>
    /// <param name="Leaving">It has seen a reason to end, and still holds the seat.</param>
    internal readonly record struct Probe(Action<bool>? Tried = null, Action? Looked = null, Action? Leaving = null);

    /// <summary>For how long a command that is to go asks for the pane's turn before it looks whether SicTerm is still there. While it is, the command stays.</summary>
    private static readonly TimeSpan TurnWithin = TimeSpan.FromMilliseconds(250);

    /// <summary>For how long a command that is to go tries to read a last time what SicTerm said, and whether a click in it was noted. One that never could says so (<see cref="StandbyEnd.Unreadable"/>), and the lead does not count on it.</summary>
    private static readonly TimeSpan ReadWithin = TimeSpan.FromSeconds(5);

    internal static StandbyEnded Wait(string dataDirectory, string? pane, string? conversation, TimeSpan limit, Probe probe, CancellationToken stop = default, TimeSpan? lookEvery = null, string? root = null, TimeSpan? backWithin = null)
    {
        if (!TeamIds.TryParsePane(pane, out _, out var id)) return StandbyEnd.None;
        // Before it takes the lead's place.
        if (root is { Length: > 0 } && conversation is { Length: > 0 } && !string.Equals(root, conversation, StringComparison.OrdinalIgnoreCase)) return StandbyEnd.Inside;
        var path = StandbyFiles.Sheet(dataDirectory, id);
        StandbySheet? first = null;
        for (var tries = 0; first is null && tries < 20; tries++) if ((first = StandbySheet.Read(path)) is null) Thread.Sleep(20);
        if (first is null) return StandbyEnd.Unreadable;
        if (!first.Open) return StandbyEnd.NotLeading;
        if (conversation is not { Length: > 0 }) return StandbyEnd.Unnamed;
        // The pane may have just come back to a conversation it had left, and SicTerm not know yet. The place stays another's until it does.
        for (var back = DateTime.UtcNow + (backWithin ?? BackWithin); IsLeft(first); )
        {
            if (DateTime.UtcNow >= back) return StandbyEnd.Replaced;
            if (stop.WaitHandle.WaitOne(100)) stop.ThrowIfCancellationRequested();
            first = StandbySheet.Read(path) ?? first;
            if (!first.Open) return StandbyEnd.Closed;
        }
        var ends = DateTime.UtcNow + limit;
        Place? place = null;
        FileStream? seat = null;
        FileSystemWatcher? watcher = null;
        using var changed = new AutoResetEvent(false);
        try
        {
            // The one before goes first.
            place = Place.Take(id, stop);
            // Another program may have the file to itself for a moment.
            for (var tries = 0; seat is null; tries++)
                try { seat = StandbyFiles.Open(StandbyFiles.Seat(dataDirectory, id)); }
                catch (IOException) when (tries < 50 && !stop.IsCancellationRequested) { Thread.Sleep(20); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return StandbyEnd.Unreadable; }
            // A wake that was said before this one waited was another's, however new. Which one that is, is read before the seat is held: from then on SicTerm finds
            // this one waiting, and may say its wake at once. And it is read only while no other holds the seat: until that one has let go, a wake may be said for it.
            // A look at the seat keeps this one off for an instant. For longer only one that could not be asked to go: that one waits then, and one is enough.
            // Both are done in the pane's turn: with no place shared between them, another could otherwise take the seat, and a wake with it, after this one's look.
            string? old;
            for (var tries = 0; ; tries++)
            {
                bool free, held;
                StandbySheet? before;
                using (var turn = StandbyFiles.Turn(dataDirectory, id, TimeSpan.Zero))
                {
                    free = turn is not null && StandbyFiles.Held(StandbyFiles.Seat(dataDirectory, id), conversation) != true;
                    before = free ? StandbySheet.Read(path) : null;
                    old = before?.Wake?.Id;
                    if (before is not null) probe.Looked?.Invoke();
                    held = before is not null && StandbyFiles.Hold(seat, conversation);
                }
                probe.Tried?.Invoke(held);
                if (held) break;
                if (tries >= 50) return free && before is null ? StandbyEnd.Unreadable : StandbyEnd.Replaced;
                if (stop.WaitHandle.WaitOne(20)) stop.ThrowIfCancellationRequested();
            }
            var every = lookEvery ?? LookEvery;
            try
            {
                watcher = new FileSystemWatcher(StandbyFiles.Folder(dataDirectory), id + ".json*");
                void Tell(object _, FileSystemEventArgs __) => Notice(changed);
                watcher.Changed += Tell;
                watcher.Created += Tell;
                watcher.Deleted += Tell;
                watcher.Renamed += Tell;
                watcher.EnableRaisingEvents = true;
            }
            // Told of nothing, it looks more often.
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException) { every = TimeSpan.FromTicks(Math.Min(every.Ticks, TimeSpan.TicksPerSecond * 2)); }
            var (alone, closed) = (0, 0);
            // The click that is said and not noted, and the looks at it.
            (string? Id, int Looks) unnoted = default;
            while (true)
            {
                var pending = false;
                // Its conversation is no longer the pane's: before a wake, which is then not for it.
                var sheet = StandbySheet.Read(path);
                if (sheet is { Open: true } && sheet.Launch != first.Launch) return Leave(StandbyEnd.Closed);
                closed = sheet is { Open: false } ? closed + 1 : 0;
                if (closed >= 2) return Leave(StandbyEnd.Closed);
                if (sheet is not null && IsLeft(sheet)) return Leave(StandbyEnd.Replaced);
                if (sheet is not null && IsOwn(sheet, old) && sheet.Wake is { } wake)
                {
                    if (IsNoted(wake) == true) return Leave(StandbyEnd.Ready, wake);
                    unnoted = (wake.Id, unnoted.Id == wake.Id ? unnoted.Looks + 1 : 1);
                    pending = unnoted.Looks <= NotedLooks;
                }
                // After a wake, which was for the one that held the seat: the one to come leaves it alone.
                if (place.Wanted) return Leave(StandbyEnd.Replaced);
                alone = StandbyFiles.Held(StandbyFiles.Host(dataDirectory), id) == false ? alone + 1 : 0;
                if (alone >= 2) return Leave(StandbyEnd.Closed);
                var left = ends - DateTime.UtcNow;
                if (left <= TimeSpan.Zero) return Leave(StandbyEnd.Expired);
                // A sheet that could not be read, or a SicTerm not seen, is looked at again soon.
                var nap = sheet is null || closed > 0 || alone > 0 ? TimeSpan.FromMilliseconds(250) : pending ? NotedEvery : every;
                WaitHandle.WaitAny([changed, place.Newer, stop.WaitHandle], nap < left ? nap : left);
                if (!stop.IsCancellationRequested) continue;
                if (Leave(StandbyEnd.Closed) is { End: StandbyEnd.Ready or StandbyEnd.Unreadable } ended) return ended;
                stop.ThrowIfCancellationRequested();
            }

            // Gives the seat back in the pane's turn, and in no other way while SicTerm is there, however long that takes: SicTerm may have found this one waiting and be about to say its
            // wake. Whatever it was to end for, a wake that is there by then is what it ends with. While it cannot be told whether there is one it stays too, for so long, and lets the turn go in between.
            StandbyEnded Leave(StandbyEnd end, WakeMessage? seen = null)
            {
                probe.Leaving?.Invoke();
                Stopwatch? unread = null;
                bool? turn = false;
                for (var gone = 0; ; Thread.Sleep(20))
                {
                    // Of a SicTerm that is gone nothing more comes. What it said last still counts.
                    gone = StandbyFiles.Held(StandbyFiles.Host(dataDirectory), id) == false ? gone + 1 : 0;
                    if (turn != true) turn = StandbyFiles.Turn(seat, TurnWithin);
                    if (turn == false && gone < 2) continue;
                    // What is read without the turn may not be the last.
                    var last = turn is null && gone < 2 ? null : StandbySheet.Read(path);
                    var own = last is { Open: true } && last.Launch == first.Launch && !IsLeft(last) && IsOwn(last, old) ? last.Wake : null;
                    var noted = last is null ? null : own is null ? false : own == seen ? true : IsNoted(own);
                    if (noted is null)
                    {
                        if ((unread ??= Stopwatch.StartNew()).Elapsed < ReadWithin)
                        {
                            if (turn == true && StandbyFiles.LetGo(seat)) turn = false;
                            continue;
                        }
                        end = StandbyEnd.Unreadable;
                    }
                    if (noted == true) seen = own;
                    // Before the turn, which goes as the file is closed: nobody may have the turn and find this one waiting still.
                    StandbyFiles.LetGo(seat, conversation);
                    seat.Dispose();
                    return seen is null ? end : new StandbyEnded(StandbyEnd.Ready, seen);
                }
            }
        }
        finally
        {
            watcher?.Dispose();
            seat?.Dispose();
            place?.Dispose();
        }

        // One that was said since it holds the seat, and for its conversation.
        bool IsOwn(StandbySheet sheet, string? old) => sheet.Wake is { } wake && wake.Id != old && string.Equals(sheet.For, conversation, StringComparison.OrdinalIgnoreCase);

        // A click that SicTerm could not note, or that it ended before noting, is none: the lead's transcript would not be believed. Null when that cannot be told now.
        bool? IsNoted(WakeMessage wake) => !wake.Pressed ? true : IssuedWakes.IsSent(dataDirectory, conversation, wake.Id);

        bool IsLeft(StandbySheet sheet) => sheet.Left.Contains(conversation, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Wakes the wait for a look. Windows may tell of a change while the command ends already, and what was thrown there would end it before it has said why.</summary>
    internal static void Notice(EventWaitHandle changed)
    {
        try { changed.Set(); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// The one place a pane has for a waiting command, among the commands themselves: a newer one asks the one before to go and takes it. Where
    /// one cannot reach the other (it runs at a higher integrity), that other keeps the seat, and the newer one ends.
    /// </summary>
    private sealed class Place : IDisposable
    {
        private readonly EventWaitHandle _newer;
        private readonly Mutex? _held;

        private Place(EventWaitHandle newer, Mutex? held) => (_newer, _held) = (newer, held);

        /// <summary>Set when a newer command wants the place.</summary>
        public WaitHandle Newer => _newer;
        /// <summary>Manual: seen by the loop's look and by its sleep alike. The next holder resets it.</summary>
        public bool Wanted => _newer.WaitOne(0);

        public static Place Take(string pane, CancellationToken stop)
        {
            EventWaitHandle? newer = null;
            Mutex? held = null;
            var (mine, taken) = (false, false);
            try
            {
                var name = @"Local\SicTerm.standby." + pane;
                newer = new EventWaitHandle(false, EventResetMode.ManualReset, name + ".newer");
                held = new Mutex(false, name + ".held");
                for (var tries = 0; tries < 40; tries++)
                {
                    stop.ThrowIfCancellationRequested();
                    try { mine = held.WaitOne(tries == 0 ? 0 : 250); }
                    catch (AbandonedMutexException) { mine = true; }
                    if (mine)
                    {
                        newer.Reset();
                        taken = true;
                        return new(newer, held);
                    }
                    newer.Set();
                }
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException or PlatformNotSupportedException) { }
            // Also when it was told to stop meanwhile: the names would go on to stand for this one.
            finally
            {
                if (!taken)
                {
                    if (mine) held!.ReleaseMutex();
                    newer?.Dispose();
                    held?.Dispose();
                }
            }
            return new(new EventWaitHandle(false, EventResetMode.ManualReset), null);
        }

        public void Dispose()
        {
            _held?.ReleaseMutex();
            _held?.Dispose();
            _newer.Dispose();
        }
    }
}
