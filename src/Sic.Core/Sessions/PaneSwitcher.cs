namespace Sic.Core.Sessions;

/// <summary>An open pane as Ctrl+Shift+P lists it: only what its row says, which is all a search looks at.</summary>
/// <param name="Title">The pane's name, or no more than whose session it is while titles are hidden (<see cref="RecentWork.Title"/>).</param>
/// <param name="Tab">Its tab, where that says more than the title; empty otherwise.</param>
/// <param name="Folder">Its folder's name; empty when it is unknown.</param>
/// <param name="Current">The pane the user is in.</param>
public sealed record PaneChoice(string Id, string Title, string Workspace, string Tab, string Agent, string Folder, string Status, bool Current = false)
{
    /// <summary>The row's second line.</summary>
    public string Detail => string.Join(" · ", new[] { Workspace, Tab, Agent, Folder }.Where(part => part.Length > 0));

    /// <summary>The row for a screen reader.</summary>
    public string Spoken => string.Join(", ", new[] { Title, Workspace, Tab, Agent, Folder, Status, Current ? "current pane" : "" }.Where(part => part.Length > 0));
}

/// <summary>The list of open panes Ctrl+Shift+P shows: its order, its search and where its choice stands. It opens and starts nothing.</summary>
public static class PaneSwitcher
{
    /// <summary>What a pane's tab is called on its row while titles are hidden: its place on the strip, and the pane's in a tab of several.</summary>
    public static string Place(int tab, int pane, int panes) => "Tab " + tab + (panes > 1 ? ", pane " + pane : "");

    /// <summary>The current pane first, then the others as they were last used, then those not used yet in the order given.</summary>
    public static IReadOnlyList<PaneChoice> Ranked(IEnumerable<PaneChoice> open, IReadOnlyList<string> recent)
    {
        ArgumentNullException.ThrowIfNull(open);
        ArgumentNullException.ThrowIfNull(recent);
        var places = recent.Select((id, place) => (id, place)).ToDictionary(entry => entry.id, entry => entry.place, StringComparer.Ordinal);
        return [.. open.OrderBy(choice => choice.Current ? -1 : places.GetValueOrDefault(choice.Id, int.MaxValue))];
    }

    /// <summary>The panes whose rows have every word of <paramref name="query"/>, in any of their parts and in any case; all of them for an empty one.</summary>
    public static IReadOnlyList<PaneChoice> Matching(IReadOnlyList<PaneChoice> choices, string? query)
    {
        ArgumentNullException.ThrowIfNull(choices);
        var words = (query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return [.. choices.Where(choice => words.All(word => new[] { choice.Title, choice.Workspace, choice.Tab, choice.Agent, choice.Folder, choice.Status }
            .Any(part => part.Contains(word, StringComparison.CurrentCultureIgnoreCase))))];
    }

    /// <summary>The row chosen as a list shows: the first that is not the current pane, so Enter alone goes back; -1 for an empty list.</summary>
    public static int Start(IReadOnlyList<PaneChoice> choices)
    {
        ArgumentNullException.ThrowIfNull(choices);
        for (var index = 0; index < choices.Count; index++) if (!choices[index].Current) return index;
        return choices.Count - 1;
    }

    /// <summary>The row <paramref name="by"/> places along from <paramref name="at"/>, round the ends; -1 for an empty list.</summary>
    public static int Step(int count, int at, int by) => count <= 0 ? -1 : at < 0 ? by < 0 ? count - 1 : 0 : ((at + by) % count + count) % count;
}
