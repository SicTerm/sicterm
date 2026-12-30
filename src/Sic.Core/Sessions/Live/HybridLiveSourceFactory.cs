using System.Text.Json;
using Sic.Core.Sessions.Runtime;
using Sic.Core.Teams;

namespace Sic.Core.Sessions.Live;

/// <summary>
/// The conversation an app view reads: the tool that keeps it, the folder of that tool's history it is in, its id there, and the run and the conversation the pane was in
/// when it was asked for. Two that are equal are the same reading, so one that no longer equals the pane's own is another conversation's, or another run's.
/// </summary>
public sealed record HybridLiveTarget(string Tool, string Home, string Session, SessionStamp Stamp);

/// <summary>What is read of a conversation while its agent runs in a terminal and keeps the record itself.</summary>
/// <param name="events">The events, which this disposes of.</param>
/// <param name="finish">Tells the source that the agent has exited (<see cref="Finish"/>).</param>
/// <param name="startsLate">Whether the record is longer than what the reading began with, so that something came before the first event given: asked whenever it is to be
/// known, on any thread, as a record read only later, or anew, may be another length.</param>
public sealed class HybridLiveSource(ILiveEventSource events, Action finish, Func<bool>? startsLate = null) : IAsyncDisposable
{
    public ILiveEventSource Events => events;
    public bool StartsLate => startsLate?.Invoke() == true;

    /// <summary>The agent has exited: what it wrote last is still given, and then the events end.</summary>
    public void Finish() => finish();

    public ValueTask DisposeAsync() => events.DisposeAsync();
}

/// <summary>
/// Makes the source of a conversation's events from what its agent writes on this PC, beside the terminal the agent runs in. The one place that says which agents an
/// app view is offered for and which of them it reads: Claude Code, Codex, Antigravity, OpenCode and Grok.
/// </summary>
public static class HybridLiveSourceFactory
{
    /// <summary>Whether a pane of <paramref name="tool"/> may be shown as an app view at all: an agent's may, a shell's may not.</summary>
    public static bool Offers(string? tool) => tool is "claude" or "codex" or "agy" or "opencode" or "grok";

    /// <summary>Whether that view can show the conversation yet. For one it cannot, it says so and leads back to the terminal.</summary>
    public static bool Reads(string? tool) => tool is "claude" or "codex" or "agy" or "opencode" or "grok";

    /// <summary>
    /// The conversation's source; null while its agent has written none, or none that can be told for certain, and for a tool that is not read. It looks through folders
    /// on the disk, and looks for a session in its database, so it is not for the window's thread, and is asked once for a reading: what it finds is followed from then on.
    /// </summary>
    /// <param name="options">How to read, for every tool: of those a tool's own reader has no use for, nothing is taken.</param>
    public static HybridLiveSource? Open(HybridLiveTarget target, JsonlLiveOptions? options = null, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        return target.Tool switch
        {
            "claude" => OpenJsonl(target, path => new(path, target.Stamp, new ClaudeLiveDecoder(), options, time, target.Session)),
            // Codex names the session at a rollout's start and in some records since: nothing counts before one that does.
            "codex" => OpenJsonl(target, path => new(path, target.Stamp, new CodexRolloutDecoder(), options, time, target.Session, namedFirst: true)),
            // Antigravity names it nowhere: the file is checked for being in its place, each time it is opened.
            "agy" => OpenJsonl(target, path => new(path, target.Stamp, new AgyLiveDecoder(), options, time, check: AgyCheck(target))),
            "opencode" => OpenOpenCode(target, options ?? new(), time),
            "grok" => OpenGrok(target, options ?? new(), time),
            _ => null
        };
    }

    /// <param name="read">Makes the reader of the transcript, which is found by its name: what is in it is shown only as far as that reader finds it to be the pane's own.</param>
    private static HybridLiveSource? OpenJsonl(HybridLiveTarget target, Func<string, JsonlLiveReader> read)
    {
        if (TranscriptOf(target) is not { } transcript) return null;
        var reader = read(transcript.Path);
        return new(reader, reader.Finish, () => reader.StartsLate);
    }

    private static HybridLiveSource? OpenOpenCode(HybridLiveTarget target, JsonlLiveOptions options, TimeProvider? time)
    {
        // One database holds every session: that it is there says nothing of this one.
        if (TranscriptOf(target) is null || !OpenCodeLiveReader.IsThere(target.Home, target.Session)) return null;
        var reader = new OpenCodeLiveReader(target.Home, target.Session, target.Stamp,
            new() { Interval = options.Interval, FailuresTold = options.FailuresTold, SnapshotBytes = options.SnapshotBytes, RecordBytes = options.LineBytes }, time);
        return new(reader, reader.Finish, () => reader.StartsLate);
    }

    private static HybridLiveSource? OpenGrok(HybridLiveTarget target, JsonlLiveOptions options, TimeProvider? time)
    {
        // Grok makes it with the session's first turn.
        if (TranscriptOf(target) is not { } transcript || !File.Exists(transcript.Path)) return null;
        var reader = new GrokLiveReader(target.Home, target.Session, target.Stamp,
            new() { Interval = options.Interval, FailuresTold = options.FailuresTold, SnapshotBytes = options.SnapshotBytes }, time);
        return new(reader, reader.Finish, () => reader.StartsLate);
    }

    /// <summary>The conversation's transcript, by its id; null when there is none, or none that is certain.</summary>
    private static TranscriptSource? TranscriptOf(HybridLiveTarget target)
    {
        if (TranscriptTail.OfSession(target.Tool, target.Home, target.Session) is not { } transcript) return null;
        if (target.Tool != "agy") return transcript;
        try
        {
            using var file = new FileStream(transcript.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            AgyCheck(target)(file);
            return transcript;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    private static Action<FileStream> AgyCheck(HybridLiveTarget target) => file => TranscriptTail.CheckAgyTranscript(file, target.Home, target.Session);

    /// <summary>How much of a transcript's end is read for the user's last request.</summary>
    private const int PromptBytes = 4 * 1024 * 1024;

    /// <summary>
    /// What the user asked in the conversation, by the end of its record, oldest first, for <see cref="Consult.PaneProof"/>. Only what is known to be of the
    /// conversation counts, each agent's by what its records name: one of another, which a transcript may go on with, would prove the pane to be where it is not. Empty when there is none, or it cannot be read.
    /// Reads from the disk, so it is not for the window's thread.
    /// </summary>
    public static IReadOnlyList<TranscriptMessage> Prompts(HybridLiveTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return target.Tool switch
        {
            "claude" => JsonlPrompts(target, new ClaudePrompts(target.Session), namedFirst: false),
            "codex" => JsonlPrompts(target, new CodexPrompts(), namedFirst: true),
            // With where each stands in the transcript: agy dates by the whole second, and the place tells the rest.
            "agy" => TranscriptTail.OfSession("agy", target.Home, target.Session) is { } transcript ? TranscriptTail.AgyPrompts(transcript, PromptBytes, AgyCheck(target)) : [],
            "opencode" => TranscriptOf(target) is null ? [] : OpenCodeLiveReader.Prompts(target.Home, target.Session),
            "grok" => TranscriptOf(target) is null ? [] : GrokAsked(target),
            _ => []
        };
    }

    /// <summary>The requests of a Grok session, verified in full now: what was verified before is kept to be shown, and proves nothing of what is there.</summary>
    private static IReadOnlyList<TranscriptMessage> GrokAsked(HybridLiveTarget target) =>
        GrokLiveReader.LinkedAt(target.Home, target.Session) is null && GrokHistoryReader.Read(target.Home, target.Session, shown: false) is { Status: GrokReadStatus.Ready, Session: { } session }
            ? [.. session.Turns.TakeLast(TranscriptTail.SessionRows).Select(turn => new TranscriptMessage("user", turn.UserText, turn.UserAt, null))] : [];

    private static IReadOnlyList<TranscriptMessage> JsonlPrompts(HybridLiveTarget target, PromptDecoder prompts, bool namedFirst)
    {
        if (TranscriptOf(target) is not { } transcript) return [];
        // One look takes all of it.
        _ = new JsonlLiveReader(transcript.Path, target.Stamp, prompts, new() { SnapshotBytes = PromptBytes, PassBytes = 2 * PromptBytes }, expectedSessionId: target.Session, namedFirst: namedFirst).Poll();
        return prompts.Found;
    }

    /// <summary>Gathers the requests of one conversation from its records, and changes nothing that is shown.</summary>
    private abstract class PromptDecoder : ILiveRecordDecoder
    {
        internal List<TranscriptMessage> Found { get; } = [];
        public abstract string? SessionIdOf(JsonElement record);
        public abstract void Decode(JsonElement record, long offset, List<LiveChange> changes);
        public virtual void Reset() => Found.Clear();
    }

    /// <summary>
    /// Codex's: just what is shown as the user's, so that a request which the rollout holds twice is one, of the time it was first written. The later record of a request
    /// from before an Enter would otherwise pass for one made after it. An answer to a question of Codex's own asks for nothing, and is still the user's (<see cref="Consult.PaneProof"/>).
    /// </summary>
    private sealed class CodexPrompts : PromptDecoder
    {
        private readonly CodexRolloutDecoder _shown = new();
        private readonly List<LiveChange> _changes = [];

        public override string? SessionIdOf(JsonElement record) => _shown.SessionIdOf(record);

        public override void Decode(JsonElement record, long offset, List<LiveChange> changes)
        {
            _changes.Clear();
            _shown.Decode(record, offset, _changes);
            foreach (var change in _changes)
                if (change.Payload is BlockChanged { Kind: BlockKind.UserText, Change: BlockChange.Start, Text: { } said })
                    Found.Add(new("user", said, change.At, null) { IsUserPrompt = !said.TrimStart().StartsWith(TranscriptTail.CodexQuestionReply, StringComparison.Ordinal) });
        }

        public override void Reset()
        {
            base.Reset();
            _shown.Reset();
        }
    }

    /// <summary>Claude Code's, of which each record names its conversation.</summary>
    private sealed class ClaudePrompts(string session) : PromptDecoder
    {
        public override string? SessionIdOf(JsonElement record) => LiveJson.Flag(record, "isSidechain") ? null : LiveJson.Text(record, "sessionId");

        public override void Decode(JsonElement record, long offset, List<LiveChange> changes)
        {
            if (!string.Equals(SessionIdOf(record), session, StringComparison.OrdinalIgnoreCase) || !Asks(record)) return;
            Found.Add(new("user", LiveJson.Words(LiveJson.Property(LiveJson.Property(record, "message"), "content")), LiveJson.Time(record, "timestamp"), null));
        }

        private static bool Asks(JsonElement record)
        {
            try
            {
                return TranscriptTail.ClaudeUserSays(record) switch
                {
                    ClaudeUserRecord.Unnamed => true,
                    // A person's too, but what a command of Claude Code's own leaves asks for nothing.
                    ClaudeUserRecord.Human => LiveJson.Words(LiveJson.Property(LiveJson.Property(record, "message"), "content")).TrimStart() is var said
                        && !new[] { "<command-", "<local-command-", "<bash-stdout>", "<bash-stderr>" }.Any(tag => said.StartsWith(tag, StringComparison.Ordinal)),
                    _ => false
                };
            }
            // Of another form than Claude Code's.
            catch (InvalidOperationException) { return false; }
        }
    }
}
