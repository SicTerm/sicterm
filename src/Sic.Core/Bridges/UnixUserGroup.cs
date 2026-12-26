using System.Globalization;
using System.Text;

namespace Sic.Core.Bridges;

/// <summary>
/// The group that is one user's alone: many distributions give each user a group of their own and a mask of 002, so the user's own folders can be
/// written by a group nobody else is in (Ubuntu's <c>USERGROUPS_ENAB</c>). It is told from the plain account files, as Debian's OpenSSH tells it: the
/// user's primary group, named as the user is, with no other member, and no other account's primary one. What cannot be read for certain, a line of
/// another form among it, is no such group. The installer's scripts have the same rule (<see cref="Hosts.WslHelperScripts"/>).
/// </summary>
internal static class UnixUserGroup
{
    public const string Accounts = "/etc/passwd", Groups = "/etc/group";

    /// <summary>More than any plain account file holds; a longer one is not read.</summary>
    private const int Most = 4 * 1024 * 1024;

    /// <summary>The group of <paramref name="user"/> alone, looked for when it is first asked for and once at most: one of these is for one use, whatever folders it looks at.</summary>
    public static Lazy<uint?> Find(IPlainFiles files, uint user) => new(() => Of(Text(files, Accounts), Text(files, Groups), user));

    // Byte for byte: no two names become one.
    private static string? Text(IPlainFiles files, string path) => PlainFile.Start(files, path, Most + 1) is { Length: <= Most } bytes ? Encoding.Latin1.GetString(bytes) : null;

    /// <summary>The group by the texts of the two files; null when there is none, or it is not certain.</summary>
    public static uint? Of(string? accounts, string? groups, uint user)
    {
        if (Lines(accounts, 7) is not { } people || Lines(groups, 4) is not { } sets) return null;
        (string Name, uint Group)? own = null;
        var others = new HashSet<uint>();
        foreach (var line in people)
        {
            if (Id(line[2]) is not { } id || Id(line[3]) is not { } primary) return null;
            if (id != user) others.Add(primary);
            else if (own is null && line[0].Length > 0) own = (line[0], primary);
            else return null;
        }
        if (own is not var (name, group) || others.Contains(group)) return null;
        var found = false;
        foreach (var line in sets)
        {
            if (Id(line[2]) is not { } id) return null;
            if (id != group) continue;
            if (found || line[0] != name || line[3].Length > 0 && line[3] != name) return null;
            found = true;
        }
        return found ? group : null;
    }

    /// <summary>The lines of an account file, each of so many fields; null when one is not. Empty ones and remarks are passed over, as the system does.</summary>
    private static List<string[]>? Lines(string? text, int fields)
    {
        if (text is null) return null;
        var lines = new List<string[]>();
        foreach (var line in text.Split('\n'))
        {
            if (line.Length == 0 || line[0] == '#') continue;
            if (line.Split(':') is not { } parts || parts.Length != fields) return null;
            lines.Add(parts);
        }
        return lines;
    }

    private static uint? Id(string text) => uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && (text.Length == 1 || text[0] != '0') ? id : null;
}
