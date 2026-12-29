using Sic.Core.Markdown;

namespace Sic.Core.Teams;

/// <summary>
/// The cards of Team Comms opened with Show more, and their messages as Markdown, so that a redraw reads none of them again. A line that is
/// gone takes both with it (<see cref="TeamCommsLog.Dropped"/>), and neither ever holds more than its bound: past it the card opened, or
/// the message shown, longest ago goes first. Used on the window's thread.
/// </summary>
public sealed class CommsOpened
{
    public const int MostOpen = TeamCommsLog.MaxEntries, MostDocuments = 32;

    // Oldest first.
    private readonly List<long> _open = [];
    private readonly List<(long Id, MarkdownDocument Document)> _documents = [];

    public int Open => _open.Count;
    public int Documents => _documents.Count;

    public bool IsOpen(long id) => _open.Contains(id);

    /// <summary>Opens a card, or closes it again; a closed one's message is let go.</summary>
    public void Toggle(long id)
    {
        if (_open.Remove(id)) { _documents.RemoveAll(item => item.Id == id); return; }
        _open.Add(id);
        if (_open.Count > MostOpen) Drop([_open[0]]);
    }

    /// <summary>The message of <paramref name="entry"/> as Markdown, read once while it is kept.</summary>
    public MarkdownDocument Document(CommsEntry entry)
    {
        var at = _documents.FindIndex(item => item.Id == entry.Id);
        var item = at < 0 ? (entry.Id, CommsSummary.Document(entry.Text)) : _documents[at];
        if (at >= 0) _documents.RemoveAt(at);
        _documents.Add(item);
        if (_documents.Count > MostDocuments) _documents.RemoveAt(0);
        return item.Item2;
    }

    /// <summary>These lines are gone.</summary>
    public void Drop(IReadOnlyCollection<long> ids)
    {
        if (_open.Count == 0 && _documents.Count == 0) return;
        var gone = ids.ToHashSet();
        _open.RemoveAll(gone.Contains);
        _documents.RemoveAll(item => gone.Contains(item.Id));
    }
}
