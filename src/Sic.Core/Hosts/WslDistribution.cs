using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace Sic.Core.Hosts;

/// <summary>What SicTerm wants of a WSL distribution. A command run in a distribution that is stopped starts it, so every one is asked for by its reason.</summary>
public enum WslAccessReason
{
    /// <summary>Settings' list of distributions, or detection.</summary>
    Inventory,
    HistoryRefresh,
    FolderCheck,
    /// <summary>A pane that comes back with the layout, or is resumed by Resume sessions on launch.</summary>
    PlaceholderRestore,
    /// <summary>A bridge that was lost, looked after by nobody.</summary>
    BridgeRecovery,
    /// <summary>Removing a helper an earlier Disable could not, or an older version.</summary>
    Maintenance,
    Enable,
    Repair,
    Remove,
    StartTerminal,
    Reconnect
}

/// <summary>Whether a reason is good enough to start a distribution the user has stopped.</summary>
public interface IWslWakePolicy
{
    bool MayStart(WslAccessReason reason);
}

/// <summary>Only what the user asked for by hand: Enable, Repair, Remove, Start terminal and Reconnect. A new reason starts nothing until it is named here.</summary>
public sealed class ExplicitWslWakePolicy : IWslWakePolicy
{
    public static ExplicitWslWakePolicy Instance { get; } = new();

    public bool MayStart(WslAccessReason reason) => reason is WslAccessReason.Enable or WslAccessReason.Repair or WslAccessReason.Remove
        or WslAccessReason.StartTerminal or WslAccessReason.Reconnect;
}

/// <summary>Why something could not be done in a distribution, in words for a notice.</summary>
public class WslException(string message, Exception? inner = null) : InvalidOperationException(message, inner);

/// <summary>The wake policy refused: the distribution is left as it is.</summary>
public sealed class WslAsleepException(string distribution) : WslException(distribution + " is not started in the background. Start terminal or Reconnect starts it.");

/// <summary>One run of <c>wsl.exe</c>.</summary>
/// <param name="Input">What its standard input is given, whole; nothing when null.</param>
/// <param name="Limit">The most standard output taken; more fails the run.</param>
public sealed record WslCommand(IReadOnlyList<string> Arguments, TimeSpan Timeout, int Limit = 256 * 1024, Func<Stream, CancellationToken, Task>? Input = null);

/// <summary>What a run gave: the exit code, standard output as it came, and the end of standard error as text.</summary>
public sealed record WslCommandResult(int ExitCode, byte[] Output, string Error);

/// <summary>Runs <c>wsl.exe</c>. The one place a process is made, so that no test makes one.</summary>
public interface IWslCommands
{
    /// <exception cref="FileNotFoundException">Windows has no distribution registered for this user, which is certain.</exception>
    /// <exception cref="IOException">Whether it has could not be read, or <c>wsl.exe</c> could not be run.</exception>
    /// <exception cref="TimeoutException">It did not finish in time, and was stopped.</exception>
    /// <exception cref="InvalidDataException">It wrote more than the command's limit.</exception>
    Task<WslCommandResult> RunAsync(WslCommand command, CancellationToken cancellationToken);
}

/// <summary>
/// A registered distribution. <paramref name="Generation"/> is WSL's version of it, 1 or 2. <paramref name="StateKnown"/> is false when
/// WSL did not name it among the running ones and did not clearly say that it is stopped either.
/// </summary>
public sealed record WslDistribution(string Name, int Generation, bool Running, bool StateKnown = true)
{
    public HostTarget Host => HostTarget.Wsl(Name);
}

/// <summary>Whether a distribution is there. Only <see cref="Missing"/> says it is not: a stopped one is <see cref="Offline"/>, and one nothing could be learned of <see cref="Unknown"/>.</summary>
public enum WslPresence { Running, Offline, Missing, Unknown }

/// <summary>The distributions registered for this Windows user. Not <paramref name="Known"/>: the list could not be read, which is no news of any of them.</summary>
public sealed record WslInventory(bool Known, IReadOnlyList<WslDistribution> Distributions, string? Problem = null)
{
    public static WslInventory Empty { get; } = new(true, []);

    /// <summary>Registered names nothing more could be read of: there, whatever they are.</summary>
    public IReadOnlyList<string> Unclear { get; init; } = [];

    /// <summary>Whether it is certain that no distribution is registered.</summary>
    public bool HasNone => Known && Distributions.Count == 0 && Unclear.Count == 0;

    /// <summary>Whether it is certain that the distribution is registered and does not run, so that nothing of anyone's is running in it.</summary>
    public bool IsStopped(string name) => Known && Find(name) is { Running: false, StateKnown: true };

    public static WslInventory Unread(string problem) => new(false, [], problem);

    /// <summary>The distribution of this name, without regard to case, as Windows keeps them; its <see cref="WslDistribution.Name"/> is the registered spelling.</summary>
    public WslDistribution? Find(string? name) => Distributions.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));

    public WslPresence PresenceOf(string name) => Find(name) is { } found ? found.Running ? WslPresence.Running : found.StateKnown ? WslPresence.Offline : WslPresence.Unknown
        : Known && !Unclear.Contains(name, StringComparer.OrdinalIgnoreCase) ? WslPresence.Missing : WslPresence.Unknown;
}

/// <summary>Reads what <c>wsl.exe --list</c> prints. Its words are in Windows' language, so only registered names and numbers are taken from it.</summary>
public static class WslListing
{
    public static readonly IReadOnlyList<string> Registered = ["--list", "--quiet"], Running = ["--list", "--running", "--quiet"], Verbose = ["--list", "--verbose"];

    /// <summary>Redirected output as text: UTF-16LE as <c>wsl.exe</c> writes it, with a byte-order mark or without, or UTF-8 where WSL_UTF8 has it so.</summary>
    public static string Decode(ReadOnlySpan<byte> output)
    {
        if (output.StartsWith(Encoding.UTF8.Preamble)) return Encoding.UTF8.GetString(output[3..]);
        if (output.StartsWith(Encoding.Unicode.Preamble)) return Wide(output[2..]);
        // Every line of UTF-16LE ends in bytes with zeros between them; no UTF-8 text has one.
        return output.Contains((byte)0) ? Wide(output) : Encoding.UTF8.GetString(output);

        static string Wide(ReadOnlySpan<byte> bytes)
        {
            var text = new StringBuilder(bytes.Length / 2);
            for (var i = 0; i + 1 < bytes.Length; i += 2) text.Append((char)BinaryPrimitives.ReadUInt16LittleEndian(bytes[i..]));
            return text.ToString();
        }
    }

    /// <summary>The names a <c>--quiet</c> list has, one a line. Those no host can have are left out.</summary>
    public static IReadOnlyList<string> Names(string text) =>
        [.. Lines(text).Select(line => line.Trim()).Where(HostTarget.IsValidName).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// Each registered name's WSL version, from the last column of the line that begins with it, and what stands between, its state in
    /// Windows' language. A name that begins another
    /// (<c>Ubuntu</c>, <c>Ubuntu 24</c>) takes only its own line, and a sentence, as when there are no distributions, is nobody's.
    /// </summary>
    public static IReadOnlyDictionary<string, (int Generation, string State)> Rows(string text, IReadOnlyList<string> names)
    {
        var found = new Dictionary<string, (int, string)>(StringComparer.OrdinalIgnoreCase);
        var longest = names.OrderByDescending(name => name.Length).ToList();
        foreach (var line in Lines(text))
        {
            var row = line.Trim();
            if (row.StartsWith('*')) row = row[1..].TrimStart();
            var name = longest.FirstOrDefault(name => row.Length > name.Length && row.StartsWith(name, StringComparison.OrdinalIgnoreCase) && char.IsWhiteSpace(row[name.Length]));
            if (name is null) continue;
            var columns = row[name.Length..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (columns.Length >= 2 && int.TryParse(columns[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var generation)) found.TryAdd(name, (generation, string.Join(' ', columns[..^1])));
        }
        return found;
    }

    private static IEnumerable<string> Lines(string text) => text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim((char)0xFEFF, (char)0)).Where(line => line.Length > 0);
}

/// <summary>
/// This PC's WSL: what is registered, and commands run in it. The list starts nothing. A command in a distribution does, so it goes
/// through <see cref="IWslWakePolicy"/> first, whatever the last list said: one that ran a moment ago may have stopped since.
/// </summary>
public sealed class WslHost(IWslCommands commands, IWslWakePolicy? policy = null)
{
    private static readonly TimeSpan ListLimit = TimeSpan.FromSeconds(15);

    public IWslWakePolicy Policy { get; } = policy ?? ExplicitWslWakePolicy.Instance;

    /// <summary>
    /// The registered distributions. It never throws for what WSL is like on this PC. None are registered only when Windows' own record of
    /// them says so (<see cref="IWslCommands.RunAsync"/>): a list that fails, or names none, says it in a sentence no program can tell from any other.
    /// </summary>
    public async Task<WslInventory> ListAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var registered = await RunAsync(WslListing.Registered).ConfigureAwait(false);
            var names = WslListing.Names(WslListing.Decode(registered.Output));
            if (registered.ExitCode != 0 || names.Count == 0) return Unread(registered);
            var verbose = await RunAsync(WslListing.Verbose).ConfigureAwait(false);
            var rows = WslListing.Rows(WslListing.Decode(verbose.Output), names);
            if (verbose.ExitCode != 0 || rows.Count == 0) return Unread(verbose);
            // With none running this is a sentence, which no registered name is, and an exit code as for a failure. That a name is not in it
            // says little either way: one that is being installed or converted is not. Only the other list's own word for it makes one stopped.
            var active = await RunAsync(WslListing.Running).ConfigureAwait(false);
            var running = WslListing.Names(WslListing.Decode(active.Output));
            return new(true, [.. names.Where(rows.ContainsKey).Select(name => running.Contains(name, StringComparer.OrdinalIgnoreCase) ? new WslDistribution(name, rows[name].Generation, true)
                : new(name, rows[name].Generation, false, StateKnown: rows[name].State == "Stopped"))]) { Unclear = [.. names.Where(name => !rows.ContainsKey(name))] };
        }
        catch (FileNotFoundException) { return WslInventory.Empty; }
        catch (Exception exception) when (exception is TimeoutException or IOException or InvalidDataException or Win32Exception or UnauthorizedAccessException)
        {
            return WslInventory.Unread("The WSL distributions could not be listed: " + exception.Message);
        }

        static WslInventory Unread(WslCommandResult said) => WslInventory.Unread("The WSL distributions could not be listed (exit code " + said.ExitCode + ").");
        Task<WslCommandResult> RunAsync(IReadOnlyList<string> arguments) => commands.RunAsync(new(arguments, ListLimit), cancellationToken);
    }

    /// <summary>Runs a program in a distribution, as its default user and with no shell of the user's between: <paramref name="program"/> and each of <paramref name="arguments"/> arrive as they are.</summary>
    /// <exception cref="WslAsleepException">The reason is not one that may start the distribution.</exception>
    public async Task<WslCommandResult> ExecuteAsync(string distribution, WslAccessReason reason, string program, IReadOnlyList<string> arguments, TimeSpan timeout, int limit = 256 * 1024,
        Func<Stream, CancellationToken, Task>? input = null, CancellationToken cancellationToken = default)
    {
        Authorize(distribution, reason);
        return await commands.RunAsync(new([.. Prefix(distribution), program, .. arguments], timeout, limit, input), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Throws unless <paramref name="reason"/> may start <paramref name="distribution"/>.</summary>
    public void Authorize(string distribution, WslAccessReason reason)
    {
        if (!HostTarget.IsValidName(distribution)) throw new ArgumentException("Not a distribution's name.", nameof(distribution));
        if (!Policy.MayStart(reason)) throw new WslAsleepException(distribution);
    }

    /// <summary>What comes before a program run in <paramref name="distribution"/>.</summary>
    public static IReadOnlyList<string> Prefix(string distribution) => ["-d", distribution, "--exec"];
}

/// <summary>What a distribution said of itself when it was enabled. <paramref name="Drives"/> is the folder the Windows drives are mounted in, null where there is none.</summary>
public sealed record WslCapabilities(uint Uid, string Home, string? RuntimeFolder = null, string? Drives = null)
{
    /// <summary>A folder on one of this PC's drives as the distribution sees it; null for any other, and where the drives are not mounted.</summary>
    public string? FromWindows(string? folder)
    {
        if (Drives is null || folder is not { Length: >= 3 } || !char.IsAsciiLetter(folder[0]) || folder[1] != ':' || folder[2] is not ('\\' or '/')) return null;
        // Settled on the drive first, as Windows does it: there is nothing above C:\, so no number of ".." leads out of where it is mounted.
        var onDrive = HostPath.NormalizePosix("/" + folder[3..].Replace('\\', '/'));
        return onDrive is null ? null : HostPath.NormalizePosix((Drives == "/" ? "" : Drives) + "/" + char.ToLowerInvariant(folder[0]) + onDrive);
    }

    /// <summary>The folder on one of this PC's drives that a folder of the distribution is (<see cref="FromWindows"/>); null for any other, and for a name no Windows folder has.</summary>
    public string? ToWindows(string? folder)
    {
        if (Drives is null || HostPath.NormalizePosix(folder) is not { } full) return null;
        var top = Drives == "/" ? "/" : Drives + "/";
        if (!full.StartsWith(top, StringComparison.Ordinal) || full[top.Length..] is not [>= 'a' and <= 'z' and var letter, .. var rest] || rest is not ("" or ['/', ..]) || rest.IndexOfAny(['\\', ':']) >= 0) return null;
        return char.ToUpperInvariant(letter) + ":" + (rest.Length == 0 ? "\\" : rest.Replace('/', '\\'));
    }
}

/// <summary>
/// The look at a distribution before SicTerm puts anything in it: its processor, its C library, its user and where the Windows drives
/// are. The script is fixed; nothing is written into it.
/// </summary>
public static class WslProbe
{
    public const int Limit = 16 * 1024;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    // The lines end as a shell has them, whatever this file's do.
    public static readonly string Script = """
        LC_ALL=C
        export LC_ALL
        arch=$(uname -m) || exit 10
        libc=$(getconf GNU_LIBC_VERSION 2>/dev/null || :)
        [ -n "$libc" ] || for loader in /lib/ld-musl-*; do [ ! -e "$loader" ] || libc=musl; done
        uid=$(id -u) || exit 11
        mount=$(wslpath -u 'C:\' 2>/dev/null || :)
        printf '%s\0' "$arch" "$libc" "$uid" "$HOME" "${XDG_RUNTIME_DIR:-}" "$mount"
        """.ReplaceLineEndings("\n");

    public const string NeedsWsl2 = "This distribution runs on WSL 1. SicTerm requires WSL 2.";
    public const string NeedsX64 = "SicTerm currently supports x86-64 WSL2 distributions only.";
    public const string NeedsGlibc = "This distribution uses musl. SicTerm requires an x86-64 glibc distribution such as Ubuntu.";
    public const string UnknownLibc = "This distribution's C library could not be verified as glibc. SicTerm requires an x86-64 glibc distribution such as Ubuntu.";
    private const string Unreadable = "The distribution's answer could not be read.";

    /// <summary>Looks at <paramref name="distribution"/>, whose WSL version is known from the list, so that one SicTerm cannot use is not started to be told so.</summary>
    /// <exception cref="WslException">SicTerm cannot use it, or it did not answer.</exception>
    public static async Task<WslCapabilities> RunAsync(WslHost wsl, WslDistribution distribution, WslAccessReason reason, CancellationToken cancellationToken = default)
    {
        if (distribution.Generation != 2) throw new WslException(NeedsWsl2);
        WslCommandResult result;
        try { result = await wsl.ExecuteAsync(distribution.Name, reason, "/bin/sh", ["-c", Script], Timeout, Limit, cancellationToken: cancellationToken).ConfigureAwait(false); }
        catch (TimeoutException exception) { throw new WslException(distribution.Name + " did not answer within 15 seconds.", exception); }
        catch (InvalidDataException exception) { throw new WslException(Unreadable, exception); }
        catch (Exception exception) when (exception is IOException or Win32Exception) { throw new WslException(distribution.Name + " could not be started: " + exception.Message, exception); }
        if (result.ExitCode != 0) throw new WslException(distribution.Name + " could not be examined (exit code " + result.ExitCode + ").");
        return Read(result.Output);
    }

    /// <summary>The six fields, each closed by a zero, and whether SicTerm can use what they describe.</summary>
    /// <exception cref="WslException">It cannot, or they are not the six fields.</exception>
    public static WslCapabilities Read(ReadOnlySpan<byte> output)
    {
        if (output.Length > Limit || output is not [.., 0]) throw new WslException(Unreadable);
        string text;
        try { text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(output[..^1]); }
        catch (DecoderFallbackException) { throw new WslException(Unreadable); }
        if (text.Split('\0') is not [var architecture, var library, var user, var home, var runtime, var drive]) throw new WslException(Unreadable);
        if (architecture != "x86_64") throw new WslException(NeedsX64);
        if (!library.StartsWith("glibc ", StringComparison.Ordinal) || library.Length < 7 || !char.IsAsciiDigit(library[6]))
            throw new WslException(library.StartsWith("musl", StringComparison.Ordinal) ? NeedsGlibc : UnknownLibc);
        if (!uint.TryParse(user, NumberStyles.None, CultureInfo.InvariantCulture, out var uid)) throw new WslException("The distribution's user could not be identified.");
        if (!TryFolder(home, out var folder) || folder == "/") throw new WslException("The distribution's user has no usable home folder.");
        return new(uid, folder, TryFolder(runtime, out var place) && place != "/" ? place : null, DrivesOf(drive));
    }

    /// <summary>The folder the drives are mounted in, from what C:\ is there; null when it is not mounted, or in a place the other drives cannot be told from.</summary>
    internal static string? DrivesOf(string drive)
    {
        if (!TryFolder(drive, out var c) || !c.EndsWith("/c", StringComparison.OrdinalIgnoreCase)) return null;
        return c.Length == 2 ? "/" : c[..^2];
    }

    private static bool TryFolder(string text, [NotNullWhen(true)] out string? folder)
    {
        folder = text.Any(char.IsControl) ? null : HostPath.NormalizePosix(text);
        return folder is not null;
    }
}
