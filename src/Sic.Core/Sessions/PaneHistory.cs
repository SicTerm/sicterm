namespace Sic.Core.Sessions;

/// <summary>
/// The panes the user has worked in since SicTerm started, the latest first and each once: what Ctrl+Shift+B goes back through and Ctrl+Shift+P
/// lists by. An id is the open pane's own, not its saved one, which two open panes can share: a pinned tab opened again after its panes were
/// moved into another. It is not saved, and a pane keeps its place when it moves to another tab or workspace.
/// A move begins at the pane the user leaves (<see cref="Begin"/>) and is recorded once it has come to rest (<see cref="Settle"/>), so a tab or a
/// workspace shown only on the way to another pane is never in it.
/// </summary>
public sealed class PaneHistory
{
    private readonly List<string> _recent = [];
    private string? _from;

    /// <summary>The panes, the latest first.</summary>
    public IReadOnlyList<string> Recent => _recent;

    /// <summary>Whether a move has begun and not come to rest.</summary>
    public bool Moving { get; private set; }

    /// <summary>The user leaves <paramref name="from"/>, null for no pane at all. Until the move settles, the panes passed through are not where it began.</summary>
    public void Begin(string? from)
    {
        if (Moving) return;
        (Moving, _from) = (true, from);
    }

    /// <summary>The move has come to rest at <paramref name="at"/>, null for no pane at all. Nothing is recorded when none had begun.</summary>
    public void Settle(string? at)
    {
        if (!Moving) return;
        // The pane left counts too: SicTerm itself may have put the user there (a restore, a closed neighbor), which records nothing.
        var from = _from;
        (Moving, _from) = (false, null);
        Put(from);
        Put(at);
    }

    /// <summary>
    /// The pane to go back to from <paramref name="current"/>: the latest other one that <paramref name="available"/> allows. Null when there is
    /// none. Nothing is recorded, so one passed over, a pane whose close may yet be called off, keeps its place.
    /// </summary>
    public string? Previous(string? current, Func<string, bool> available)
    {
        ArgumentNullException.ThrowIfNull(available);
        return _recent.FirstOrDefault(id => id != current && available(id));
    }

    /// <summary>A pane has closed.</summary>
    public void Remove(string id)
    {
        _recent.Remove(id);
        if (_from == id) _from = null;
    }

    /// <summary>Drops every pane that is not among <paramref name="open"/>.</summary>
    public void Keep(IEnumerable<string> open)
    {
        var kept = open.ToHashSet(StringComparer.Ordinal);
        _recent.RemoveAll(id => !kept.Contains(id));
        if (_from is not null && !kept.Contains(_from)) _from = null;
    }

    private void Put(string? id)
    {
        if (id is null) return;
        _recent.Remove(id);
        _recent.Insert(0, id);
    }
}
