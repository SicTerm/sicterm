using System.Text.RegularExpressions;
using Sic.Core.Agents;
using Sic.Core.Hosts;

namespace Sic.Core.Sessions;

/// <summary>
/// What tells a row the reader of <see cref="BuiltInAgents.Removed"/> wrote from another agent's under the same id. An id alone proves
/// nothing: a saved agent may once have had it, for another tool. That reader read one database, state.db right in the history home, and
/// no other reads a file of that name; in a WSL distribution the id is made from the distribution its paths name. Any other row stays.
/// </summary>
internal static partial class RemovedAgentHistory
{
    private const string Database = "state.db", Scanned = "|scanned";

    /// <summary>Whether a stored conversation is one it read: <paramref name="source"/> the database in <paramref name="home"/>, on the id's own host, and a session id in its form.</summary>
    public static bool IsConversation(string agent, string? session, string? source, string? home)
    {
        if (session is null || !IsSession(session) || home is null || !IsDatabase(agent, source)) return false;
        return HostPath.TryParseHostKey(source, out var path)
            ? HostPath.TryParseHostKey(home, out var folder) && folder.Host == path.Host && folder.Path.TrimEnd('/') + "/" + Database == path.Path
            : string.Equals(Path.Combine(home, Database), source, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether an import fingerprint is one of its database: <c>agent|path</c>, that with <c>|scanned</c>, or with <c>#</c> and a session id it read.</summary>
    public static bool IsFingerprint(string agent, string source)
    {
        var path = source[(agent.Length + 1)..];
        if (path.EndsWith(Scanned, StringComparison.Ordinal)) path = path[..^Scanned.Length];
        else if (path.LastIndexOf('#') is > 0 and var cut && IsSession(path[(cut + 1)..])) path = path[..cut];
        return IsDatabase(agent, path);
    }

    /// <summary>Whether a session id is in a form it read: one of its own, or a GUID.</summary>
    public static bool IsSession(string session) => IsOwnSession(session) || Guid.TryParseExact(session, "D", out _);

    /// <summary>
    /// Whether a session id is in a form only its sessions have: a time and a word, or local- and a digest. Its older ids are GUIDs, as other
    /// agents' are. A record of a deleted conversation keeps no source, so this is all it says.
    /// </summary>
    public static bool IsOwnSession(string session) => OwnSession().IsMatch(session);

    private static bool IsDatabase(string agent, string? source)
    {
        if (HostPath.TryParseHostKey(source, out var path))
            return path.Host.Kind == HostKind.Wsl && path.Path.EndsWith("/" + Database, StringComparison.Ordinal) && agent == WslAgentCatalog.IdOf(path.Host, BuiltInAgents.Removed);
        return agent == BuiltInAgents.Removed && WindowsFolders.IsHome(source) && Path.GetFileName(source) == Database;
    }

    [GeneratedRegex(@"\A(?:[0-9]{8}_[0-9]{6}_[a-zA-Z0-9]{6,32}|local-[0-9a-f]{64})\z")]
    private static partial Regex OwnSession();
}
