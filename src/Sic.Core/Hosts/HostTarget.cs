using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sic.Core.Hosts;

/// <summary>Where a pane, an agent or a folder is: this PC's Windows, a WSL distribution on it, or a machine reached over SSH.</summary>
public enum HostKind { Local, Wsl, Ssh }

/// <summary>
/// One host: <see cref="HostKind.Local"/>, which has no name, or a WSL distribution or an SSH alias by its name. Its one written
/// form is <c>local</c>, <c>wsl:&lt;name&gt;</c> or <c>ssh:&lt;name&gt;</c>, the name's characters outside letters, digits,
/// <c>-</c>, <c>.</c> and <c>_</c> percent-encoded as UTF-8 (<c>wsl:My%20Distro</c>), so a colon never stands inside a name and
/// what follows the host can be told from it (<see cref="HostPath.Key"/>, <see cref="Teams.TeamIds"/>). Only that form reads back:
/// another spelling of a name is refused rather than taken for the same host. Windows keeps distribution names without regard to
/// case, so two spellings of one distribution are one host; SSH aliases are compared exactly.
/// Settings and layouts leave a local host out, so a file with nothing on another host is written as it always was.
/// </summary>
[JsonConverter(typeof(HostTargetConverter))]
public sealed class HostTarget : IEquatable<HostTarget>
{
    /// <summary>The longest name taken, in characters.</summary>
    public const int MaxNameLength = 128;

    private const string LocalText = "local", WslPrefix = "wsl:", SshPrefix = "ssh:";
    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);
    private readonly string _text;

    /// <summary>This PC's Windows.</summary>
    public static HostTarget Local { get; } = new(HostKind.Local, null);

    /// <exception cref="ArgumentException">A local host with a name, another host without a usable one (<see cref="IsValidName"/>), or an unknown kind.</exception>
    public HostTarget(HostKind kind, string? name)
    {
        switch (kind)
        {
            case HostKind.Local when name is not null: throw new ArgumentException("The local host has no name.", nameof(name));
            case HostKind.Local: _text = LocalText; break;
            case HostKind.Wsl or HostKind.Ssh:
                if (!IsValidName(name)) throw new ArgumentException("The host's name is empty or has characters a host name cannot have.", nameof(name));
                _text = (kind == HostKind.Wsl ? WslPrefix : SshPrefix) + Encode(name);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not a kind of host.");
        }
        Kind = kind;
        Name = name;
    }

    public HostKind Kind { get; }

    /// <summary>The distribution or the alias; null for the local host.</summary>
    public string? Name { get; }

    public bool IsLocal => Kind == HostKind.Local;

    public static HostTarget Wsl(string distribution) => new(HostKind.Wsl, distribution);

    public static HostTarget Ssh(string alias) => new(HostKind.Ssh, alias);

    /// <summary>
    /// Whether a name can be a distribution's or an alias's. Beside what is empty, too long or unprintable, a leading hyphen is
    /// refused, which wsl.exe and ssh would read as an option; slashes and the names <c>.</c> and <c>..</c>, which would lead a
    /// distribution's network path elsewhere; and white space at either end.
    /// </summary>
    public static bool IsValidName([NotNullWhen(true)] string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaxNameLength || name[0] == '-' || name is "." or "..") return false;
        if (char.IsWhiteSpace(name[0]) || char.IsWhiteSpace(name[^1])) return false;
        for (var i = 0; i < name.Length; i++)
        {
            if (char.IsControl(name[i]) || name[i] is '/' or '\\' || char.GetUnicodeCategory(name, i) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) return false;
            if (char.IsHighSurrogate(name[i]) && i + 1 < name.Length && char.IsLowSurrogate(name[i + 1])) i++;
            else if (char.IsSurrogate(name[i])) return false;
        }
        return true;
    }

    /// <summary>The host <paramref name="text"/> names in its one written form; false for anything else.</summary>
    public static bool TryParse([NotNullWhen(true)] string? text, [NotNullWhen(true)] out HostTarget? host)
    {
        host = null;
        if (text is null) return false;
        if (text == LocalText) { host = Local; return true; }
        var kind = text.StartsWith(WslPrefix, StringComparison.Ordinal) ? HostKind.Wsl : text.StartsWith(SshPrefix, StringComparison.Ordinal) ? HostKind.Ssh : HostKind.Local;
        if (kind == HostKind.Local || Decode(text.AsSpan(WslPrefix.Length)) is not { } name || !IsValidName(name)) return false;
        var parsed = new HostTarget(kind, name);
        if (parsed._text != text) return false;
        host = parsed;
        return true;
    }

    /// <summary><see cref="TryParse"/>'s host, or a <see cref="FormatException"/>.</summary>
    public static HostTarget Parse(string text) => TryParse(text, out var host) ? host : throw new FormatException("Not a host: " + text);

    /// <summary>What a record keeps of a host: null for the local one, so it is not written.</summary>
    public static HostTarget? OrNull(HostTarget? host) => host is { IsLocal: false } ? host : null;

    /// <summary>The written form; see the type.</summary>
    public override string ToString() => _text;

    /// <summary>A text equal for equal hosts and for no others: <see cref="ToString"/>, a distribution's name in upper case, as an ordinal comparison without case has it.</summary>
    internal string Identity => Kind == HostKind.Wsl ? WslPrefix + Encode(Name!.ToUpperInvariant()) : _text;

    public bool Equals(HostTarget? other) => other is not null && Kind == other.Kind
        && string.Equals(Name, other.Name, Kind == HostKind.Wsl ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public override bool Equals(object? other) => Equals(other as HostTarget);

    public override int GetHashCode() => HashCode.Combine(Kind, Name is null ? 0 : (Kind == HostKind.Wsl ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).GetHashCode(Name));

    public static bool operator ==(HostTarget? first, HostTarget? second) => first is null ? second is null : first.Equals(second);

    public static bool operator !=(HostTarget? first, HostTarget? second) => !(first == second);

    private static bool Plain(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_';

    private static string Encode(string name)
    {
        if (name.All(Plain)) return name;
        var text = new StringBuilder(name.Length + 8);
        foreach (var value in StrictUtf8.GetBytes(name))
            if (Plain((char)value)) text.Append((char)value); else text.Append('%').Append(value.ToString("X2", CultureInfo.InvariantCulture));
        return text.ToString();
    }

    private static string? Decode(ReadOnlySpan<char> text)
    {
        // Three characters for each byte of a name at most four bytes a character.
        if (text.Length is 0 or > MaxNameLength * 12) return null;
        var bytes = new List<byte>(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (Plain(text[i])) { bytes.Add((byte)text[i]); continue; }
            if (text[i] != '%' || i + 2 >= text.Length || !byte.TryParse(text.Slice(i + 1, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value)) return null;
            bytes.Add(value);
            i += 2;
        }
        try { return StrictUtf8.GetString(bytes.ToArray()); }
        catch (DecoderFallbackException) { return null; }
    }
}

/// <summary>
/// A host in a JSON file, as its written form. One that cannot be read fails the file rather than reading as the local host:
/// a pane or an agent of another host is never taken for one of this PC's.
/// </summary>
public sealed class HostTargetConverter : JsonConverter<HostTarget>
{
    public override HostTarget Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String && HostTarget.TryParse(reader.GetString(), out var host) ? host : throw new JsonException("Not a host SicTerm knows.");

    public override void Write(Utf8JsonWriter writer, HostTarget value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString());
}
