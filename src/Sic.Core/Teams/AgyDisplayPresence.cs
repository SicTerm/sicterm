using System.Text;
using Sic.Core.Agents;
using Sic.Core.Limits;
using Sic.Core.Sessions;
using Sic.Core.Sessions.Runtime;
using Sic.Core.State;

namespace Sic.Core.Teams;

/// <summary>What an Antigravity lead's rest is seen under: once any of it is another, what was seen says nothing any more.</summary>
/// <param name="Place">The pane's run and the conversation it is linked to.</param>
/// <param name="Conversation">The conversation the lead's carrier last found it in (<see cref="IWakeCarrier.Conversation"/>); null while that is not known.</param>
/// <param name="Reported">What agy last reported of itself.</param>
/// <param name="WorkingSince">When the work began that it reports.</param>
/// <param name="Input">How often the user has typed into the pane.</param>
/// <param name="Wake">The wake under way; null for none.</param>
public readonly record struct AgyDisplayStamp(SessionStamp Place, string? Conversation, ProgramState? Reported, DateTimeOffset? WorkingSince, long Input, string? Wake);

/// <summary>One look at an Antigravity lead that reports work.</summary>
/// <param name="Seen">The conversation it is in, where that is certain, and how its last turn stands there.</param>
/// <param name="Waits">Its waiting command holds its place in the name of that conversation (<see cref="StandbyFiles.Held"/>).</param>
/// <param name="WrittenAt">When its transcript was last written; null when that is not known.</param>
/// <param name="EnteredAt">When the user last pressed Enter in the pane; null for never.</param>
public readonly record struct AgyDisplayLook(AgySeen Seen, bool Waits, DateTimeOffset? WrittenAt, DateTimeOffset? EnteredAt);

/// <summary>
/// Whether an Antigravity lead that reports work is shown at rest. agy goes on reporting work after its reply while a command runs in the background that the model
/// did not mark as a daemon, and its waiting command (<see cref="StandbyCommand"/>) may be one for hours. It is at rest once the last turn of the conversation it is
/// certain to be in ended with a reply, that has stood for <see cref="AgyStandby.Settles"/>, and the command waits for that conversation: the evidence a wake goes by.
/// Whatever is missing or unknown leaves the state as reported. Only what is shown changes: <see cref="PresenceTracker"/>, the chimes and the wakes go by the
/// report. Not thread-safe: the window's thread alone uses it.
/// </summary>
/// <param name="tool">The pane's agent. For any but Antigravity nothing is ever changed.</param>
public sealed class AgyDisplayPresence(string? tool)
{
    private (AgyDisplayStamp Stamp, AgySeen Seen, DateTimeOffset Since)? _reply;

    /// <summary>The reply has stood long enough, by the last look.</summary>
    public bool AtRest { get; private set; }

    /// <summary>The lead as it was seen with the reply that stands; null while none does.</summary>
    public AgySeen? Reply => _reply?.Seen;

    /// <summary>
    /// Looks at the lead once and takes in what is seen. Each step is gone on to, and the last one's word taken, only while the lead is what it was as the look
    /// began: what a launch since, or anything else of the stamp, has overtaken is dropped, and the steps left are not begun.
    /// </summary>
    /// <param name="stamp">As the look began.</param>
    /// <param name="now">As it is now; null once that launch is over.</param>
    /// <param name="find">Finds the conversation the lead is in and how its last turn stands; null where that is not certain.</param>
    /// <param name="confirm">Whether what was found still stands, once it has been read; null where it does not.</param>
    /// <returns>False when the look was overtaken.</returns>
    public async Task<bool> LookAsync(AgyDisplayStamp stamp, Func<AgyDisplayStamp?> now, Func<Task<AgySeen?>> find, Func<AgySeen, Task<AgyDisplayLook?>> confirm, Func<DateTimeOffset> clock)
    {
        if (now() != stamp) { Forget(); return false; }
        var began = clock();
        var seen = await find();
        if (now() != stamp) { Forget(); return false; }
        var look = seen is { } found ? await confirm(found) : null;
        if (now() != stamp) { Forget(); return false; }
        See(stamp, look, began, clock());
        return true;
    }

    /// <summary>Takes in one look. A reply has stood from the end of the look that first saw it to the beginning of the newest: how long either took is no time it is known to have stood.</summary>
    /// <param name="stamp">As it was before the look and still is.</param>
    /// <param name="look">Null when the lead could not be seen.</param>
    /// <param name="began">When the look began.</param>
    /// <param name="confirmed">When all of it had been read.</param>
    public void See(AgyDisplayStamp stamp, AgyDisplayLook? look, DateTimeOffset began, DateTimeOffset confirmed)
    {
        if (tool != "agy" || look is not { } now || !Rests(stamp, now)) { Forget(); return; }
        if (_reply is not { } reply || reply.Stamp != stamp || !Same(reply.Seen.Session, now.Seen.Session) || reply.Seen.Turn != now.Seen.Turn)
        {
            _reply = (stamp, now.Seen, confirmed);
            AtRest = false;
        }
        else AtRest = began - reply.Since >= AgyStandby.Settles;
    }

    /// <summary>What is shown for <paramref name="state"/>, the pane's own: at rest instead of at work, and any other state as it is. Rest seen under another stamp is forgotten.</summary>
    public PaneState Shown(PaneState state, AgyDisplayStamp stamp)
    {
        if (_reply is { } reply && reply.Stamp != stamp) Forget();
        return AtRest && state == PaneState.Working ? PaneState.Idle : state;
    }

    /// <summary>Something speaks against it: it is seen anew from here.</summary>
    public void Forget() => (_reply, AtRest) = (null, false);

    private static bool Rests(AgyDisplayStamp stamp, AgyDisplayLook look) =>
        stamp is { Reported: ProgramState.Working, Wake: null } && look.Waits && look.Seen.Turn is { State: AgyTurnState.Ended, Standby: true }
        && (stamp.Conversation is null || Same(stamp.Conversation, look.Seen.Session))
        // What the user sent may not be in the transcript yet, and the reply there be the one before it.
        && (look.EnteredAt is not { } entered || look.WrittenAt > entered);

    private static bool Same(string? one, string? other) => string.Equals(one, other, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// An Antigravity lead as it stood when a look at it for its display began. Values alone: whatever is found by them, the lead's process included, is of that look and
/// changes nothing in the pane's own record, which wakes and approvals go by.
/// </summary>
/// <param name="Pane">With the conversation it is linked to.</param>
/// <param name="Reports">The conversation whose status line may name the lead's process (<see cref="PaneOrigin.Tells"/>); null when it was launched without one.</param>
/// <param name="Process">The lead's process as far as the pane knows it, and in <paramref name="ProcessReadAt"/> when the reading that told it was written.</param>
/// <param name="Others">The conversations of every other pane.</param>
/// <param name="Mark">The launch's mark.</param>
public sealed record AgyDisplayLead(SavedPane Pane, string? Reports, string Data, DateTimeOffset LaunchedAt, int? Process, DateTimeOffset ProcessReadAt, IReadOnlySet<string> Others, string? Mark)
{
    /// <summary>The conversation it is in, only where that is certain, and how its last turn stands. Reads files: off the window's thread.</summary>
    public AgySeen? See(AgyLeadMarks marks)
    {
        var reading = Reports is null ? null : ClaudeStatusLine.ReadContext(Data, Reports);
        var process = PaneOrigin.Tells(Pane.Id, Reports, reading, LaunchedAt, ProcessReadAt) ? reading!.AgentProcess : Process;
        return LeadSession.Current(Pane, "agy", Data, LaunchedAt, process, Others, Mark, certain: true, agyMarks: marks) is { } session
            ? AgySeen.Read(Pane.HistoryDirectory, session, Data, Pane.Id, LaunchedAt) : null;
    }
}

/// <summary>
/// Whose the conversations in an Antigravity lead's folder are, by the marks in them (<see cref="AgyHistoryReader.LeadEvidenceOf"/>), kept for one launch that is looked
/// at again and again. A transcript is not read while its creation, last write and length stay as they were, and from its beginning once any of them is another: what
/// was written may have replaced a mark anywhere in it, its length and its end the same. Not thread-safe: one look at a time uses it.
/// </summary>
public sealed class AgyLeadMarks
{
    private readonly Dictionary<string, Transcript> _transcripts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How much of the transcripts has been read so far, in bytes.</summary>
    internal long Read { get; private set; }

    /// <summary>As <see cref="AgyHistoryReader.LeadEvidenceOf"/>.</summary>
    public SessionEvidence Of(string agyHome, string conversationId, string? mark, string? paneId)
    {
        if (!AgentLaunchBuilder.IsExactSessionId("agy", conversationId)) return SessionEvidence.Unknown;
        var path = TranscriptTail.AgyTranscript(agyHome, conversationId);
        if (!_transcripts.TryGetValue(path, out var transcript)) _transcripts[path] = transcript = new();
        try { Read += transcript.Refresh(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _transcripts.Remove(path);
            return SessionEvidence.Unknown;
        }
        return transcript.Marks.Of(mark, paneId);
    }

    private sealed class Transcript
    {
        private (DateTime Created, DateTime Written, long Length)? _file;

        public AgyHistoryReader.LeadMarks Marks { get; private set; } = new();

        /// <summary>Reads it anew if it was written since; returns how many bytes were read for it.</summary>
        public long Refresh(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            // Taken before it is read: what is written meanwhile makes it another for the next look.
            var file = (Created: File.GetCreationTimeUtc(stream.SafeFileHandle), Written: File.GetLastWriteTimeUtc(stream.SafeFileHandle), stream.Length);
            if (_file == file) return 0;
            Marks = new();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (reader.ReadLine() is { } line) Marks.Take(line);
            _file = file;
            return stream.Position;
        }
    }
}
