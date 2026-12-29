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
/// <param name="startsLate">The record is longer than what the reading begins with: something came before the first event given.</param>
public sealed class HybridLiveSource(ILiveEventSource events, Action finish, bool startsLate = false) : IAsyncDisposable
{
    public ILiveEventSource Events => events;
    public bool StartsLate => startsLate;

    /// <summary>The agent has exited: what it wrote last is still given, and then the events end.</summary>
    public void Finish() => finish();

    public ValueTask DisposeAsync() => events.DisposeAsync();
}

/// <summary>
/// Makes the source of a conversation's events from what its agent writes on this PC, beside the terminal the agent runs in. The one place that says which agents an
/// app view is offered for and which of them it reads: Claude Code so far.
/// </summary>
public static class HybridLiveSourceFactory
{
    /// <summary>Whether a pane of <paramref name="tool"/> may be shown as an app view at all: an agent's may, a shell's may not.</summary>
    public static bool Offers(string? tool) => tool is "claude" or "codex" or "agy" or "opencode" or "grok";

    /// <summary>Whether that view can show the conversation yet. For one it cannot, it says so and leads back to the terminal.</summary>
    public static bool Reads(string? tool) => tool == "claude";

    /// <summary>
    /// The conversation's source; null while its agent has written none, or none that can be told for certain, and for a tool that is not read. It looks through folders
    /// on the disk, so it is not for the window's thread, and is asked once for a reading: what it finds is followed from then on.
    /// </summary>
    public static HybridLiveSource? Open(HybridLiveTarget target, JsonlLiveOptions? options = null, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!Reads(target.Tool) || TranscriptTail.OfSession(target.Tool, target.Home, target.Session) is not { } transcript) return null;
        options ??= new();
        // The transcript is found by its name: what is in it is shown only as far as it names the pane's own conversation.
        var reader = new JsonlLiveReader(transcript.Path, target.Stamp, new ClaudeLiveDecoder(), options, time, target.Session);
        return new(reader, reader.Finish, LengthOf(transcript.Path) > options.SnapshotBytes);
    }

    /// <summary>How much of a transcript's end is read for the user's last request.</summary>
    private const int PromptBytes = 4 * 1024 * 1024;

    /// <summary>
    /// What the user asked in the conversation, by the end of its transcript, oldest first, for <see cref="Consult.PaneProof"/>. Only a record that itself names the
    /// conversation counts: one of another, which a transcript may go on with, would prove the pane to be where it is not. Empty when there is none, or it cannot be read.
    /// Reads from the disk, so it is not for the window's thread.
    /// </summary>
    public static IReadOnlyList<TranscriptMessage> Prompts(HybridLiveTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!Reads(target.Tool) || TranscriptTail.OfSession(target.Tool, target.Home, target.Session) is not { } transcript) return [];
        var prompts = new ClaudePrompts(target.Session);
        // One look takes all of it.
        _ = new JsonlLiveReader(transcript.Path, target.Stamp, prompts, new() { SnapshotBytes = PromptBytes, PassBytes = 2 * PromptBytes }, expectedSessionId: target.Session).Poll();
        return prompts.Found;
    }

    /// <summary>Gathers the requests of one conversation from Claude Code's records, and changes nothing that is shown.</summary>
    private sealed class ClaudePrompts(string session) : ILiveRecordDecoder
    {
        internal List<TranscriptMessage> Found { get; } = [];

        public string? SessionIdOf(JsonElement record) => LiveJson.Flag(record, "isSidechain") ? null : LiveJson.Text(record, "sessionId");

        public void Decode(JsonElement record, long offset, List<LiveChange> changes)
        {
            if (!string.Equals(SessionIdOf(record), session, StringComparison.OrdinalIgnoreCase) || !Asks(record)) return;
            Found.Add(new("user", LiveJson.Words(LiveJson.Property(LiveJson.Property(record, "message"), "content")), LiveJson.Time(record, "timestamp"), null));
        }

        public void Reset() => Found.Clear();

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

    private static long LengthOf(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return 0; }
    }
}
