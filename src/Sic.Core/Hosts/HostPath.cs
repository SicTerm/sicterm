using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sic.Core.Hosts;

/// <summary>
/// A folder or file on a host, kept as that host compares its paths. A local one is written as the folder lists have always
/// kept a Windows path (<see cref="NormalizeLocal"/>) and compared without case; one on a WSL distribution or over SSH is an
/// absolute POSIX path, its repeated slashes and its <c>.</c> and <c>..</c> taken out by their text alone, compared exactly.
/// <see cref="Key"/> is the one text that stands for it wherever a folder is kept or compared as a string (settings, layouts,
/// the catalog, a workspace's id): a local path by itself, unchanged from before there were hosts, and any other as its host
/// and its path, <c>wsl:Ubuntu-24.04:/home/me/app</c> or <c>ssh:devbox:/srv/app</c>. The two never meet: a host's written name
/// holds no colon, what follows it starts with a slash, and a Windows drive is one letter. The network path Windows reaches a
/// distribution by is for showing and opening (<see cref="WslShares"/>), never what is kept.
/// Links are not followed here: a check that must hold on the disk resolves both paths on their host (<see cref="IHostRuntime"/>).
/// </summary>
[JsonConverter(typeof(HostPathConverter))]
public sealed class HostPath : IEquatable<HostPath>
{
    private HostPath(HostTarget host, string path) { Host = host; Path = path; }

    public HostTarget Host { get; }

    /// <summary>The path as its own host writes it, normalized.</summary>
    public string Path { get; }

    /// <summary>The text kept for it; see the type.</summary>
    public string Key => Host.IsLocal ? Path : Host + ":" + Path;

    /// <exception cref="ArgumentException">The path cannot be one on the host (<see cref="TryCreate"/>).</exception>
    public static HostPath Create(HostTarget? host, string path) => TryCreate(host, path, out var made) ? made : throw new ArgumentException("Not a full path on " + (host ?? HostTarget.Local) + ".", nameof(path));

    /// <summary>
    /// A path on a host: any text that is not blank for the local one, as folder lists take it, unless it names a host, well or badly
    /// (<see cref="NamesHost"/>); an absolute path without control characters for any other.
    /// </summary>
    public static bool TryCreate(HostTarget? host, string? path, [NotNullWhen(true)] out HostPath? made)
    {
        host ??= HostTarget.Local;
        var normal = host.IsLocal ? NamesHost(path) ? "" : NormalizeLocal(path) : NormalizePosix(path) ?? "";
        made = normal.Length > 0 ? new(host, normal) : null;
        return made is not null;
    }

    /// <summary>
    /// The path a key stands for (<see cref="Key"/>): another host's when it is written as one, else a local one. False for blank, and for a
    /// text that names a host but is no key of one, which is never read as a local path instead (<see cref="IsMalformedKey"/>).
    /// </summary>
    public static bool TryParse(string? key, [NotNullWhen(true)] out HostPath? path) => TryParseHostKey(key, out path) || TryCreate(HostTarget.Local, key, out path);

    /// <summary>Whether <paramref name="key"/> is the key of a path on a host other than this PC's Windows.</summary>
    public static bool IsHostKey([NotNullWhen(true)] string? key) => TryParseHostKey(key, out _);

    /// <summary>
    /// Whether <paramref name="text"/> begins as a key with a host does, whether or not the rest makes one: a word of two letters or more
    /// and a colon (<c>wsl:</c>, <c>ssh:</c>, <c>local:</c>, or a scheme SicTerm has no hosts of). No full Windows path does, its drive being one letter.
    /// </summary>
    public static bool NamesHost([NotNullWhen(true)] string? text)
    {
        var rest = text.AsSpan().TrimStart();
        if (rest.IsEmpty || !char.IsAsciiLetter(rest[0])) return false;
        var end = 1;
        while (end < rest.Length && (char.IsAsciiLetterOrDigit(rest[end]) || rest[end] is '+' or '-' or '.')) end++;
        return end > 1 && end < rest.Length && rest[end] == ':';
    }

    /// <summary>
    /// Whether <paramref name="key"/> names a host but is no key of one: a broken escape, a host that is not one, a path that is not
    /// absolute, a scheme SicTerm does not know, or this PC said outright. It stands for no folder anywhere, this PC's Windows included.
    /// </summary>
    public static bool IsMalformedKey([NotNullWhen(true)] string? key) => NamesHost(key) && !IsHostKey(key);

    /// <summary>
    /// The key of a folder a pane, an agent or a history recorded as its own host writes it: the text as it is for the local host,
    /// and "" (unknown) for one that is no path on the host, which is never taken for a Windows path instead, and for a malformed key.
    /// </summary>
    public static string KeyOf(HostTarget? host, string? path)
    {
        if (host is null or { IsLocal: true }) return IsMalformedKey(path) ? "" : path ?? "";
        if (TryParseHostKey(path, out var kept)) return kept.Host == host ? kept.Key : "";
        return TryCreate(host, path, out var made) ? made.Key : "";
    }

    /// <summary>
    /// A key taken apart, as <see cref="KeyOf"/> put it together: its host, null for this PC's Windows, and the path as that host writes it
    /// ("" when unknown). False for a malformed key (<see cref="IsMalformedKey"/>), which is on no host at all.
    /// </summary>
    public static bool TrySplit(string? key, out HostTarget? host, out string path)
    {
        (host, path) = (null, "");
        if (TryParseHostKey(key, out var elsewhere)) { (host, path) = (elsewhere.Host, elsewhere.Path); return true; }
        if (NamesHost(key)) return false;
        path = key ?? "";
        return true;
    }

    /// <summary>A key as it is kept: a local path as <see cref="NormalizeLocal"/> writes it, another host's in its one form; "" for a malformed one, as for a blank.</summary>
    public static string NormalizeKey(string? key) => TryParseHostKey(key, out var path) ? path.Key : NamesHost(key) ? "" : NormalizeLocal(key);

    /// <summary>
    /// A Windows folder as the folder lists keep it: trimmed, backslashes, no trailing one, except a drive root's, since "C:"
    /// alone names the drive's current directory.
    /// </summary>
    public static string NormalizeLocal(string? path)
    {
        var trimmed = (path ?? "").Trim().Replace('/', '\\').TrimEnd('\\');
        return trimmed.Length == 2 && trimmed[1] == ':' ? trimmed + '\\' : trimmed;
    }

    /// <summary>
    /// An absolute POSIX path without repeated or trailing slashes, <c>.</c> or <c>..</c> (one above the root stays there); null
    /// for a relative one or one with a control character. Spaces and backslashes are part of a name there, and stay.
    /// </summary>
    public static string? NormalizePosix(string? path)
    {
        if (path is not { Length: > 0 } || path[0] != '/' || path.Any(char.IsControl)) return null;
        var kept = new List<string>();
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part != "..") kept.Add(part);
            else if (kept.Count > 0) kept.RemoveAt(kept.Count - 1);
        }
        return "/" + string.Join('/', kept);
    }

    /// <summary>Whether <paramref name="other"/> is this folder or inside it, on the same host, by their texts.</summary>
    public bool Holds(HostPath other)
    {
        if (Host != other.Host) return false;
        var comparison = Host.IsLocal ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var separator = Host.IsLocal ? '\\' : '/';
        return string.Equals(Path, other.Path, comparison) || other.Path.StartsWith(Path.EndsWith(separator) ? Path : Path + separator, comparison);
    }

    /// <summary>What follows this folder in the path of one inside it ("docs/welcome"); "" for itself and for one outside it.</summary>
    public string Under(HostPath other)
    {
        if (!Holds(other) || other.Path.Length <= Path.Length) return "";
        return other.Path[(Path.EndsWith(Host.IsLocal ? '\\' : '/') ? Path.Length : Path.Length + 1)..];
    }

    /// <summary>The last name in the path; the path itself for a root.</summary>
    public string Leaf
    {
        get
        {
            var cut = Path.LastIndexOf(Host.IsLocal ? '\\' : '/');
            return cut >= 0 && cut + 1 < Path.Length ? Path[(cut + 1)..] : Path;
        }
    }

    public bool Equals(HostPath? other) => other is not null && Host == other.Host
        && string.Equals(Path, other.Path, Host.IsLocal ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public override bool Equals(object? other) => Equals(other as HostPath);

    public override int GetHashCode() => HashCode.Combine(Host, (Host.IsLocal ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).GetHashCode(Path));

    public static bool operator ==(HostPath? first, HostPath? second) => first is null ? second is null : first.Equals(second);

    public static bool operator !=(HostPath? first, HostPath? second) => !(first == second);

    public override string ToString() => Key;

    /// <summary>A text equal for equal paths and no others.</summary>
    internal string Identity => Host.IsLocal ? Path.ToUpperInvariant() : Host.Identity + ":" + Path;

    /// <summary>The host's path a key is written as; false for a local path. The first test alone settles nearly every call.</summary>
    internal static bool TryParseHostKey(string? key, [NotNullWhen(true)] out HostPath? path)
    {
        path = null;
        if (key is null || !(key.StartsWith("wsl:", StringComparison.Ordinal) || key.StartsWith("ssh:", StringComparison.Ordinal))) return false;
        var end = key.IndexOf(':', 4);
        return end > 0 && HostTarget.TryParse(key[..end], out var host) && TryCreate(host, key[(end + 1)..], out path);
    }
}

/// <summary>
/// Compares folder keys (<see cref="HostPath.Key"/>) as their hosts compare paths: local ones without case, as Windows does and
/// as every folder list did before there were hosts, another host's exactly. A key may stand after a word of SicTerm's own that
/// ends in a colon or a bar, as a folded section's (<c>root:</c>, <c>folder:</c>) and an imported transcript's (<c>claude|</c>) do.
/// Local keys come before any other host's. A malformed key equals its own exact text alone, never a local folder.
/// </summary>
public sealed class FolderKeyComparer : StringComparer
{
    public static FolderKeyComparer Instance { get; } = new();

    private FolderKeyComparer() { }

    public override bool Equals(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return true;
        if (x is null || y is null) return false;
        return (Canonical(x), Canonical(y)) switch
        {
            (null, null) => OrdinalIgnoreCase.Equals(x, y),
            ({ } first, { } second) => string.Equals(first, second, StringComparison.Ordinal),
            _ => false
        };
    }

    public override int GetHashCode(string key) => Canonical(key) is { } canonical ? Ordinal.GetHashCode(canonical) : OrdinalIgnoreCase.GetHashCode(key);

    public override int Compare(string? x, string? y)
    {
        var (first, second) = (Canonical(x), Canonical(y));
        if (first is null && second is null) return OrdinalIgnoreCase.Compare(x, y);
        return first is null ? -1 : second is null ? 1 : string.CompareOrdinal(first, second);
    }

    /// <summary>Whether <paramref name="key"/>, by itself or after a word of SicTerm's own, names a host: its case and its spaces are then part of it.</summary>
    internal static bool Elsewhere(string? key) => Canonical(key) is not null;

    /// <summary>One text for every spelling of a key on another host, the word before it in upper case; null for a local key.</summary>
    private static string? Canonical(string? key)
    {
        if (key is null || !Schemes.Any(scheme => key.Contains(scheme, StringComparison.OrdinalIgnoreCase))) return null;
        if (HostPath.TryParseHostKey(key, out var path)) return path.Identity;
        if (NamesOne(key)) return "?" + key;
        var word = key.AsSpan().IndexOfAny(':', '|') + 1;
        if (word == 0) return null;
        if (HostPath.TryParseHostKey(key[word..], out path)) return key[..word].ToUpperInvariant() + path.Identity;
        return NamesOne(key[word..]) ? "?" + key : null;
    }

    private static readonly string[] Schemes = ["wsl:", "ssh:", "local:"];

    private static bool NamesOne(string text) => Schemes.Any(scheme => text.StartsWith(scheme, StringComparison.OrdinalIgnoreCase));
}

/// <summary>A path in a JSON file, as its key.</summary>
public sealed class HostPathConverter : JsonConverter<HostPath>
{
    public override HostPath Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String && HostPath.TryParse(reader.GetString(), out var path) ? path : throw new JsonException("Not a folder.");

    public override void Write(Utf8JsonWriter writer, HostPath value, JsonSerializerOptions options) => writer.WriteStringValue(value.Key);
}

/// <summary>What Windows may be asked of a folder as the lists keep it: asked first wherever one goes to a call of Windows' own.</summary>
public static class WindowsFolders
{
    /// <summary>Whether <paramref name="folder"/> is a Windows path at all, one the user may open or list here: no other host's folder, nor a malformed key.</summary>
    public static bool CanOpen([NotNullWhen(true)] string? folder) => !string.IsNullOrWhiteSpace(folder) && !HostPath.NamesHost(folder);

    /// <summary>
    /// Whether <paramref name="home"/> can be an agent's history home on this PC: a full Windows path. Another host's key, a malformed one, a
    /// path of another system's and a relative one are none, and no agent is linked to one or started with one.
    /// </summary>
    public static bool IsHome([NotNullWhen(true)] string? home) => CanOpen(home) && Path.IsPathFullyQualified(home);

    /// <summary>
    /// Whether SicTerm may look at <paramref name="folder"/> without being asked to: a Windows path that does not lead into a WSL
    /// distribution, since the look alone would start one that is stopped.
    /// </summary>
    public static bool CanProbe([NotNullWhen(true)] string? folder) => CanOpen(folder) && !WslShares.IsShare(folder);

    /// <summary>Whether a path that may not be known may be looked at unasked (<see cref="CanProbe"/>); one that is not known leads nowhere.</summary>
    public static bool MayLook(string? path) => string.IsNullOrEmpty(path) || CanProbe(path);

    /// <summary>Whether a folder SicTerm may look at unasked is there; false, with nothing looked at, for any other.</summary>
    public static bool Exists([NotNullWhen(true)] string? folder) => CanProbe(folder) && Directory.Exists(folder);

    /// <summary>
    /// Whether <paramref name="path"/> begins as a network or device path does, with two separators of either kind: <c>\\server\share</c>,
    /// <c>//server/share</c>, <c>\/server/share</c>, <c>\\?\UNC\server</c> and <c>\\.\pipe</c> alike. Windows reads all of them as one, and a look at one may
    /// reach another PC or hold the caller as long as the network does. A path on a drive letter that stands for a share is one too; which those
    /// are Windows says by itself, without the share being asked.
    /// </summary>
    public static bool IsNetwork([NotNullWhen(true)] string? path) => path is [ '\\' or '/', '\\' or '/', ..]
        || path is [var letter, ':', ..] && char.IsAsciiLetter(letter) && KindOfDrive(char.ToUpperInvariant(letter)) == DriveType.Network;

    /// <summary>What kind of drive a letter in upper case stands for, as Windows says by itself; unknown on another system.</summary>
    internal static DriveType KindOfDrive(char letter)
    {
        if (s_drives.Value is { } told) return told(letter);
        return OperatingSystem.IsWindows() ? new DriveInfo(letter + @":\").DriveType : DriveType.Unknown;
    }

    /// <summary>A test's own drives in place of this PC's.</summary>
    internal static Func<char, DriveType>? Drives { get => s_drives.Value; set => s_drives.Value = value; }
    private static readonly AsyncLocal<Func<char, DriveType>?> s_drives = new();
}

/// <summary>
/// The network paths Windows reaches a WSL distribution's files by, <c>\\wsl.localhost\Ubuntu\home\me</c> and the older
/// <c>\\wsl$\Ubuntu\home\me</c>, to show or open a folder there and to take one the user picks in a Windows dialog.
/// </summary>
public static class WslShares
{
    /// <summary>The network path of a folder on a distribution; null for another host, or a name Windows cannot write (a backslash, a colon and the like).</summary>
    public static string? ToWindows(HostPath path) =>
        path.Host is { Kind: HostKind.Wsl, Name: { } name } && path.Path.IndexOfAny(['\\', ':', '*', '?', '"', '<', '>', '|']) < 0
            ? @"\\wsl.localhost\" + name + path.Path.Replace('/', '\\')
            : null;

    /// <summary>Whether a Windows path leads into a distribution, whichever way it is written: looking at it starts the distribution.</summary>
    public static bool IsShare(string? windows)
    {
        var text = (windows ?? "").Trim().Replace('/', '\\');
        foreach (var device in (string[])[@"\\?\UNC\", @"\\.\UNC\"])
            if (text.StartsWith(device, StringComparison.OrdinalIgnoreCase)) { text = @"\\" + text[device.Length..]; break; }
        return ((string[])[@"\\wsl.localhost", @"\\wsl$"]).Any(share => text.StartsWith(share, StringComparison.OrdinalIgnoreCase) && (text.Length == share.Length || text[share.Length] == '\\'));
    }

    /// <summary>The distribution's own path a network path leads to; false for any other path.</summary>
    public static bool TryFromWindows(string? windows, [NotNullWhen(true)] out HostPath? path)
    {
        path = null;
        var text = (windows ?? "").Trim().Replace('/', '\\');
        foreach (var share in (string[])[@"\\wsl.localhost\", @"\\wsl$\"])
        {
            if (!text.StartsWith(share, StringComparison.OrdinalIgnoreCase)) continue;
            var rest = text[share.Length..];
            var cut = rest.IndexOf('\\');
            var name = cut < 0 ? rest : rest[..cut];
            return HostTarget.IsValidName(name) && HostPath.TryCreate(HostTarget.Wsl(name), cut < 0 ? "/" : rest[cut..].Replace('\\', '/'), out path);
        }
        return false;
    }
}
