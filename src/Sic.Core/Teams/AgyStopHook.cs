using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sic.Core.Teams;

/// <summary>
/// <c>sic hook antigravity-stop</c>, which SicTerm's plugin has agy run as a turn ends (<see cref="AgyPlugin.Hooks"/>): a lead with sub-agents at
/// work, or with results not collected, that has started no waiting command (<see cref="StandbyCommand"/>) goes on with its turn, reminded once,
/// and again only when it has started or collected something since.
/// Without it only the plugin's rule would have the lead wait. agy runs a hook to its end before it goes on, and starts a turn only when a command the
/// model itself started ends, so the hook cannot wait in the lead's place. It knows what SicTerm says in the pane's file, as the command does, and
/// asks nobody: a hook in a sandbox could not.
/// </summary>
public static class AgyStopHook
{
    /// <summary>Its word after <c>sic hook</c>.</summary>
    public const string Kind = "antigravity-stop";

    /// <summary>The answer that leaves the turn to end.</summary>
    public const string Nothing = "{}";

    /// <summary>What agy records before the reason of a hook that goes on with a turn (1.6.4).</summary>
    internal const string Kept = "Stop hook blocked termination: ";

    /// <summary>What agy gives it before it goes on without it.</summary>
    public const int TimeoutSeconds = 20;

    /// <summary>How long a command the lead has started gets to be up before the lead is reminded: in agy's sandbox it took 4 to 8 seconds.</summary>
    internal static readonly TimeSpan StartsWithin = TimeSpan.FromSeconds(12);

    /// <summary>How long SicTerm gets to know that the pane is in the conversation whose turn ended.</summary>
    internal static readonly TimeSpan KnownWithin = TimeSpan.FromSeconds(5);

    /// <summary>The reminder to a lead whose sub-agents work.</summary>
    public const string WaitReason =
        "SicTerm notification: sub-agents are still at work, and no waiting command runs for their results. As the SicTerm rules say, run " + StandbyCommand.Line + " as a background command with IsDaemon true now, without waiting for it, and end the turn. " + Refused + StandbyCommand.NoApproval;

    /// <summary>The reminder to a lead with results ready.</summary>
    public const string CollectReason =
        "SicTerm notification: results of sub-agents are ready and not collected. As the SicTerm rules say, call ls and collect each with wait now. If sub-agents still work after that, run " + StandbyCommand.Line + " as a background command with IsDaemon true before the turn ends. " + Refused + StandbyCommand.NoApproval;

    private const string Refused = "If that command is refused or says that it cannot wait, call wait without a pane until every result is in. ";

    /// <summary>Whether <paramref name="reason"/>, for which a hook went on with a turn, is this hook's own.</summary>
    internal static bool Reminds(string reason) => reason.StartsWith(WaitReason, StringComparison.Ordinal) || reason.StartsWith(CollectReason, StringComparison.Ordinal);

    /// <summary>What agy is answered for the hook's <paramref name="input"/>. Holds the calling thread while a command that was started comes up.</summary>
    public static string Answer(string input, string dataDirectory, string? pane, CancellationToken stop = default, TimeSpan? startsWithin = null)
    {
        if (!TeamIds.TryParsePane(pane, out _, out var id) || Read(input) is not { } ended) return Nothing;
        var (ends, knows) = (DateTime.UtcNow + (startsWithin ?? StartsWithin), DateTime.UtcNow + (startsWithin is { } soon && soon < KnownWithin ? soon : KnownWithin));
        // One that could not be read now, or a SicTerm not seen, for a moment only.
        for (var unread = 0; ;)
        {
            var sheet = StandbySheet.Read(StandbyFiles.Sheet(dataDirectory, id));
            if (sheet is null || StandbyFiles.Held(StandbyFiles.Host(dataDirectory), id) != true)
            {
                if (++unread > 5) return Nothing;
            }
            else
            {
                var left = sheet.Left.Contains(ended.Conversation, StringComparer.OrdinalIgnoreCase);
                // Not a lead, or nothing open; a wake is on its way already; or a command waits.
                if (!sheet.Open || sheet.Work == StandbyWork.None || sheet.Work == StandbyWork.Elsewhere && !left || sheet.Wakes(DateTimeOffset.UtcNow) || StandbyCommand.Waits(dataDirectory, id, ended.Conversation)) return Nothing;
                var turn = ended.Transcript is { } transcript ? AgyTurn.Read(transcript, IssuedWakes.In(dataDirectory, ended.Conversation)) : default;
                var (known, late) = (turn.State != AgyTurnState.Unknown, DateTime.UtcNow >= ends);
                // Stopped by the user before this turn, which something else began: by the transcript, or by SicTerm where that has nothing of it.
                if (turn.User is { Stopped: true } || sheet.Stopped(ended.Conversation, turn)) return Nothing;
                // agy says only that some hook has kept the turn going, and goes on saying so in the turns a wake begins; its transcript says which hook, and in which turn.
                if (known ? turn.RemindedAt is { } then && !(sheet.Progress - then >= TimeSpan.FromSeconds(1)) : ended.Kept) return Nothing;
                // What is open is another conversation's, unless SicTerm learns meanwhile that the pane is in this one.
                if (left || !string.Equals(sheet.Owner, ended.Conversation, StringComparison.OrdinalIgnoreCase)) { if (DateTime.UtcNow >= knows) return Nothing; }
                // agy's own word for tasks still running (fullyIdle) leaves this one out.
                else if (late || ended.Transcript is null || known && !turn.Standby) return new JsonObject { ["decision"] = "continue", ["reason"] = sheet.Work == StandbyWork.Ready ? CollectReason : WaitReason }.ToJsonString();
            }
            if (stop.WaitHandle.WaitOne(100)) return Nothing;
        }
    }

    /// <summary>
    /// The conversation of a turn that ended with its reply, its transcript, and whether agy says a hook has kept the lead going before; null for any other: one
    /// stopped by the user, by an error or at a limit, and one of an agent inside the lead.
    /// </summary>
    private static (string Conversation, string? Transcript, bool Kept)? Read(string input)
    {
        try
        {
            return JsonNode.Parse(input) is JsonObject end && (string?)end["terminationReason"] == "NO_TOOL_CALL"
                // An agent of agy's own names the conversation it works for (seen with 1.6.4, December 24, 2026).
                && ((string?)end["rootConversationId"] is not { Length: > 0 } root || root == (string?)end["conversationId"])
                ? ((string?)end["conversationId"] ?? "", (string?)end["transcriptPath"], (bool?)end["continuationActive"] == true) : null;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException) { return null; }
    }
}
