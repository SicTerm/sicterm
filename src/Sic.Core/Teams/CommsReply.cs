namespace Sic.Core.Teams;

/// <summary>
/// A reply shown in Team Comms, whole: its card holds no more than <see cref="TeamCommsLog.MaxText"/> characters of it, the turn it ended all of them. Only a reply
/// known to be whole is given.
/// </summary>
public static class CommsReply
{
    /// <summary>What stands at the end of a reply that a host cut to pass it on.</summary>
    internal const string CutMark = "\n[cut: the reply is longer than SicTerm passes on]";

    /// <summary>The whole text of <paramref name="entry"/>, by the turns of the sub-agent that wrote it; null for anything but a reply, and when only a part of it is left.</summary>
    public static string? Whole(CommsEntry entry, IEnumerable<TurnRecord>? turns)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Kind != CommsKind.Reply || string.IsNullOrWhiteSpace(entry.Text)) return null;
        // A card that holds all of it needs no turn. For any other, a sub-agent begun anew counts its turns again, and two replies may begin alike: only the very
        // reply the card was made of is given, by what was noted of it then (ReplyOrigin).
        var whole = entry.Text.Length <= TeamCommsLog.MaxText ? entry.Text
            : entry is { Turn: { } id, Origin: { } origin } ? turns?.LastOrDefault(turn => turn.Id == id && turn is { Status: TurnStatus.Done, Reply: { } reply } && origin.Is(reply))?.Reply : null;
        return whole?.EndsWith(CutMark, StringComparison.Ordinal) == true ? null : whole;
    }
}
