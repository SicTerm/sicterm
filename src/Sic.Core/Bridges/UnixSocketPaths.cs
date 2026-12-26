using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Sic.Core.Hosts;

namespace Sic.Core.Bridges;

/// <summary>What is at a path itself, its own link not followed: its kind, its owner and its permission bits.</summary>
/// <param name="Gid">Its group; null when that was not looked at.</param>
/// <param name="NoAccessList">Whether it is known to have no access list. With one, the group's bits are no longer the group's: they are the most that anybody it names may do.</param>
public readonly record struct UnixEntry(UnixEntryKind Kind, uint Uid = 0, int Mode = 0, uint? Gid = null, bool NoAccessList = false)
{
    internal bool GroupWrites => (Mode & 0x10) != 0;

    /// <summary>What a whole <c>st_mode</c> says is there, its type bits (S_IFMT) and its permissions. A type is what it is named, never what it is not.</summary>
    internal static UnixEntry Of(int mode, uint uid, uint? gid = null) => new((mode & 0xF000) switch
    {
        0x4000 => UnixEntryKind.Folder,
        0x8000 => UnixEntryKind.File,
        0xA000 => UnixEntryKind.Link,
        0xC000 => UnixEntryKind.Socket,
        _ => UnixEntryKind.Other
    }, uid, mode & 0xFFF, gid);
}

/// <summary><see cref="File"/> is a regular file, and nothing else; <see cref="Other"/> is a pipe or a device.</summary>
public enum UnixEntryKind { Missing, Folder, Link, Socket, File, Other, Unknown }

/// <summary>
/// The folders on the way to a socket: <paramref name="Base"/> must be there, <paramref name="Shared"/> may be made below it and is the
/// user's whole, and <paramref name="Private"/> below those is SicTerm's alone.
/// </summary>
public sealed record UnixSocketFolder(string Base, IReadOnlyList<string> Shared, IReadOnlyList<string> Private, bool RuntimeFolder)
{
    public string Path => string.Join('/', [Base == "/" ? "" : Base, .. Shared, .. Private]);

    public string Socket => Path + "/" + UnixSocketPaths.SocketName;

    /// <summary>The folders below the base, in order, and whether each is SicTerm's own.</summary>
    internal IEnumerable<(string Name, bool Own)> Below => Shared.Select(name => (name, false)).Concat(Private.Select(name => (name, true)));

    /// <summary>Whether <paramref name="name"/> is SicTerm's folder in the user's state folder, which everything it keeps there is in.</summary>
    internal bool IsState(string name) => !RuntimeFolder && name == UnixSocketPaths.FolderName;
}

/// <summary>
/// Where a Linux bridge's socket goes: <c>$XDG_RUNTIME_DIR/sicterm/&lt;instance&gt;/c.sock</c>, else
/// <c>$HOME/.local/state/sicterm/&lt;instance&gt;/c.sock</c>, the first that is private to the user and short enough. There is no third:
/// not <c>/tmp</c>, which everyone shares, and never a path cut to fit, which would be another path. This is the choice alone, from what
/// <see cref="LinuxNative"/> finds at each folder.
/// </summary>
public static class UnixSocketPaths
{
    /// <summary>SicTerm's own folder, in the runtime folder and in the user's state folder.</summary>
    internal const string FolderName = "sicterm";
    public const string SocketName = "c.sock";
    public const string LockName = "lock";
    public const int InstanceLength = 20;

    /// <summary>What <c>sun_path</c> holds, its closing zero among it.</summary>
    public const int PathSize = 108;

    /// <summary>
    /// The instance's name for one SicTerm on one host: the same for its data folder, its Windows user and the host at every start, and
    /// another's for any other, so a review copy never meets the real one. It says nothing of the three.
    /// </summary>
    public static string Instance(string dataDirectory, string userSid, HostTarget host)
    {
        var key = HostPath.NormalizeLocal(dataDirectory).ToLowerInvariant() + "|" + userSid + "|" + host.Identity;
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..InstanceLength];
    }

    public static bool IsInstance([NotNullWhen(true)] string? text) => BridgeProtocol.IsHex(text, InstanceLength);

    /// <summary>Whether a socket's path fits, counted in bytes with its closing zero.</summary>
    public static bool Fits(string path) => Encoding.UTF8.GetByteCount(path) + 1 <= PathSize;

    /// <summary>Whether <paramref name="path"/> is the socket of <paramref name="instance"/>, in one of the two places there are.</summary>
    public static bool IsSocketOf(string? path, string instance) =>
        path is not null && Fits(path) && HostPath.NormalizePosix(path) == path && path.EndsWith("/sicterm/" + instance + "/" + SocketName, StringComparison.Ordinal);

    /// <summary>The places for <paramref name="instance"/>'s socket, in order, by their texts alone; one whose variable is unset or no full path is left out.</summary>
    public static IReadOnlyList<UnixSocketFolder> Candidates(string? runtime, string? home, string instance)
    {
        if (!IsInstance(instance)) throw new ArgumentException("Not an instance.", nameof(instance));
        var places = new List<UnixSocketFolder>();
        if (HostPath.NormalizePosix(runtime) is { } first and not "/") places.Add(new(first, [], [FolderName, instance], RuntimeFolder: true));
        if (HostPath.NormalizePosix(home) is { } second) places.Add(State(second, instance));
        return places;
    }

    /// <summary>A folder of SicTerm's own in the user's state folder.</summary>
    internal static UnixSocketFolder State(string home, string name) => new(home, [".local", "state"], [FolderName, name], RuntimeFolder: false);

    /// <summary>What is in SicTerm's state folder and was once made with whatever mode the process's mask left, as that folder itself was.</summary>
    internal static readonly IReadOnlyList<string> OnceLeftOpen = [Limits.LinuxStatusLine.SettingsFolder, Teams.TeamWorktrees.HooksFolder];

    /// <summary>
    /// Whether a folder of SicTerm's own that is open to others may be closed to them and used: a real one, the user's, that nobody else could write in,
    /// so that what is in it is the user's too. With an access list the group's bits are the most that anybody it names may do.
    /// </summary>
    internal static bool CanClose(UnixEntry entry, uint user) => entry.Kind == UnixEntryKind.Folder && entry.Uid == user && (entry.Mode & 0x3F) != 0 && (entry.Mode & 0x12) == 0;

    /// <summary>
    /// Whether a file of SicTerm's own that holds what it should may stay, once it is closed to others: a real one, the user's, that nobody else could
    /// write. One that somebody could may be open in their hands still, whatever its mode is made now, and gives way to a new one.
    /// </summary>
    internal static bool CanKeep(UnixEntry entry, uint user) => entry.Kind == UnixEntryKind.File && entry.Uid == user && (entry.Mode & 0x12) == 0;

    /// <summary>
    /// The first of <see cref="Candidates"/> that <paramref name="user"/> alone can use, by what <paramref name="look"/> finds.
    /// </summary>
    /// <param name="privateGroup">The user's own group (<see cref="UnixUserGroup"/>), which may write in the folders above SicTerm's; none when left out.</param>
    /// <exception cref="BridgeRefusedException">None is, with what is wrong with each.</exception>
    public static UnixSocketFolder Select(string? runtime, string? home, string instance, uint user, Func<string, UnixEntry> look, Lazy<uint?>? privateGroup = null)
    {
        var wrong = new List<string>();
        foreach (var place in Candidates(runtime, home, instance))
        {
            if (Problem(place, user, look, privateGroup) is not { } problem) return place;
            wrong.Add(problem);
        }
        throw new BridgeRefusedException(BridgeReason.UnsafeSocket, wrong.Count == 0 ? "Neither XDG_RUNTIME_DIR nor HOME is a full path." : string.Join(" ", wrong));
    }

    /// <summary>What keeps <paramref name="place"/> from being used; null when nothing does. A folder not made yet is no problem below its base, nor is a state folder that is closed as it is opened (<see cref="UnixFolders"/>).</summary>
    public static string? Problem(UnixSocketFolder place, uint user, Func<string, UnixEntry> look, Lazy<uint?>? privateGroup = null)
    {
        if (!Fits(place.Socket)) return place.Socket + " is longer than a socket's path may be (" + (PathSize - 1) + " bytes).";
        var path = place.Base;
        if (Unsafe(path, look(path), user, place.RuntimeFolder, required: true, privateGroup) is { } wrong) return wrong;
        foreach (var (name, own) in place.Below)
        {
            path += (path == "/" ? "" : "/") + name;
            var entry = look(path);
            if (entry.Kind == UnixEntryKind.Missing) return null;
            if (place.IsState(name) && CanClose(entry, user)) continue;
            if (Unsafe(path, entry, user, own, required: false, privateGroup) is { } found) return found;
        }
        return null;
    }

    /// <summary>
    /// What is wrong with one folder: a link, another user's, or open to others (all of it for one of SicTerm's own, writing for the rest). Writing by the
    /// group is no wrong where the group is the user's alone, unless the folder has an access list, which may let anybody write as the group does.
    /// </summary>
    internal static string? Unsafe(string path, UnixEntry entry, uint user, bool own, bool required, Lazy<uint?>? privateGroup) => entry.Kind switch
    {
        UnixEntryKind.Missing => required ? path + " is not there." : null,
        UnixEntryKind.Link => path + " is a link.",
        UnixEntryKind.Unknown => path + " cannot be looked at.",
        not UnixEntryKind.Folder => path + " is not a folder.",
        _ when entry.Uid != user => path + " belongs to user " + entry.Uid + ".",
        _ when own && (entry.Mode & 0x3F) != 0 => path + " is open to other users (chmod 700 closes it).",
        _ when (entry.Mode & 0x2) != 0 || entry.GroupWrites && !(entry is { Gid: { } group, NoAccessList: true } && privateGroup?.Value == group) => path + " can be written by other users (chmod go-w stops that).",
        _ => null
    };

    /// <summary>What is wrong with a socket a client is about to trust; null when it is the user's own and closed to others.</summary>
    public static string? SocketProblem(string path, UnixEntry entry, uint user) => entry.Kind switch
    {
        UnixEntryKind.Missing => path + " is not there.",
        not UnixEntryKind.Socket => path + " is not a socket.",
        _ when entry.Uid != user => path + " belongs to user " + entry.Uid + ".",
        _ when (entry.Mode & 0x3F) != 0 => path + " is open to other users.",
        _ => null
    };
}
