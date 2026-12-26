namespace Sic.Core.Appearance;

/// <summary>
/// What a session's row says beside its name (Settings → Layout → Sidebar details): "smart", the default, the two things most worth
/// knowing; "detailed", all there is; "minimal", only that it waits or failed. Kept as a word, and normalized on load.
/// </summary>
public static class SidebarDetail
{
    public const string Smart = "smart", Detailed = "detailed", Minimal = "minimal";
    public static IReadOnlyList<string> Choices { get; } = [Smart, Detailed, Minimal];

    /// <summary>The most a row says under <see cref="Smart"/>, an agent's name aside.</summary>
    public const int SmartItems = 2;

    public static string Normalize(string? detail) => detail?.Trim().ToLowerInvariant() is { } word && Choices.Contains(word) ? word : Smart;

    public static string Label(string? detail) => Normalize(detail) switch { Detailed => "Detailed", Minimal => "Minimal", _ => "Smart" };

    /// <summary>A state's words for a row of one line, where the session's name needs the room: "Needs you" of "Needs you (permission)".</summary>
    public static string? Brief(string? state) => state is not null && state.IndexOf(" (", StringComparison.Ordinal) is > 0 and var at ? state[..at] : state;

    /// <summary>What is known of a session for its row; null or empty for what there is nothing to say of.</summary>
    /// <param name="State">What it is doing, in words.</param>
    /// <param name="Urgent">Whether those words are why it is marked: it waits, or it failed.</param>
    /// <param name="Host">The host it runs on, when that is not this PC and its workspace's row does not say so.</param>
    /// <param name="Subfolder">The folder it works in, when that is not its workspace's own and nothing above it says so.</param>
    /// <param name="Apart">That it is a sub-agent not joined to its lead, in the words of its pane's header.</param>
    public sealed record Facts(string? State, bool Urgent, string? Host, string? Subfolder, string? Model, string? Agent, string? Apart = null);

    /// <summary>What the row says, the most important first: the state when it is urgent, that a sub-agent is apart from its lead, the host, the subfolder, the model, and with <paramref name="agentNames"/> the agent.</summary>
    public static IReadOnlyList<string> Items(string? detail, Facts facts, bool agentNames)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var level = Normalize(detail);
        string?[] wanted = level switch
        {
            Minimal => [facts.Urgent ? facts.State : null],
            Detailed => [facts.State, facts.Apart, facts.Host, facts.Subfolder, facts.Model],
            _ => [facts.Urgent ? facts.State : null, facts.Apart, facts.Host, facts.Subfolder, facts.Model]
        };
        var items = wanted.Where(item => !string.IsNullOrWhiteSpace(item)).Select(item => item!.Trim());
        if (level == Smart) items = items.Take(SmartItems);
        if (agentNames && !string.IsNullOrWhiteSpace(facts.Agent)) items = items.Append(facts.Agent.Trim());
        return items.ToList();
    }

    /// <summary>
    /// The subfolders of the sessions of one split or team, each name said once: the one most of them work in is <c>Common</c>,
    /// for the line over them, and each row says its own only where it differs. A session in the workspace's own folder is then such
    /// an exception, named by <paramref name="home"/>. With no such name, null, and every row says its own.
    /// </summary>
    public static (string? Common, IReadOnlyList<string?> Rows) Shared(IReadOnlyList<string?> subfolders, string? home)
    {
        ArgumentNullException.ThrowIfNull(subfolders);
        var common = subfolders.Where(name => name is not null).GroupBy(name => name, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(group => group.Count() > 1 && group.Count() * 2 > subfolders.Count)?.Key;
        if (common is null) return (null, subfolders);
        return (common, subfolders.Select(name => string.Equals(name, common, StringComparison.OrdinalIgnoreCase) ? null : name ?? home).ToList());
    }

    /// <summary>
    /// The subfolders the rows of a workspace name, given each of its top rows' sessions: a session's own row, or a split's or a
    /// team's header with the rows under it. A session with no such line over it names its own subfolder, whatever the rows around
    /// it name, and one in the workspace's own folder names none: the workspace's row is the line over that one. Inside a split or a
    /// team the folder they share is <c>Line</c>, on the header (<see cref="Shared"/>).
    /// </summary>
    /// <param name="tops">Each top row: whether it is a header, and its sessions' subfolders, null for the workspace's own folder.</param>
    /// <param name="shared">Whether a header says the folder its rows share; otherwise every row says its own.</param>
    public static IReadOnlyList<(string? Line, IReadOnlyList<string?> Rows)> Named(IReadOnlyList<(bool Group, IReadOnlyList<string?> Subfolders)> tops, string? home, bool shared)
    {
        ArgumentNullException.ThrowIfNull(tops);
        return tops.Select(top => top.Group && shared ? Shared(top.Subfolders, home) : (null, top.Subfolders)).ToList();
    }

    /// <summary>The host every session of a workspace runs on, for the workspace's own row; null when they differ, or when it is this PC.</summary>
    public static string? SharedHost(IReadOnlyCollection<string?> hosts)
    {
        ArgumentNullException.ThrowIfNull(hosts);
        return hosts.Count > 0 && hosts.First() is { } first && hosts.All(host => string.Equals(host, first, StringComparison.OrdinalIgnoreCase)) ? first : null;
    }
}
