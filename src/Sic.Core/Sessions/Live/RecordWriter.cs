namespace Sic.Core.Sessions.Live;

/// <summary>Adds what one record of a transcript says to the changes, each with the time of the record.</summary>
internal readonly record struct RecordWriter(List<LiveChange> Changes, DateTimeOffset? At)
{
    public void Say(string? turn, LivePayload payload) => Changes.Add(new(turn, At, payload));

    /// <summary>A block that is written whole.</summary>
    public void Whole(string? turn, string id, BlockKind kind, string text, string? tool = null, string? call = null, bool? isError = null)
    {
        Say(turn, new BlockChanged(id, kind, BlockChange.Start, text, tool, call, isError));
        Say(turn, new BlockChanged(id, kind, BlockChange.Finish, null, tool, call, isError));
    }
}
