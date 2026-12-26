using System.ComponentModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Sic.Core.Bridges;
using Sic.Core.Teams;

namespace Sic.Core.Hosts;

/// <summary>The Linux <c>sic</c> SicTerm was published with, checked against the digest published beside it.</summary>
public sealed partial record WslHelperPackage(string Version, string Digest, long Size, Func<Stream> Open)
{
    public const string ProgramName = "sic", DigestName = "sic.sha256";

    /// <summary>
    /// Whether a version can be a folder's name in a distribution: a semantic version without build data, which is a plain word to a
    /// shell and to a file system, and never <c>..</c> or an option.
    /// </summary>
    public static bool IsVersion(string? text) => text is { Length: <= 64 } && VersionForm().IsMatch(text);

    /// <summary>Checks the program in <paramref name="folder"/> (cli\linux-x64 beside SicTerm.exe). It is read again when it is sent, and checked again where it arrives.</summary>
    /// <exception cref="WslException">It is not there, or not what was published.</exception>
    public static WslHelperPackage Load(string folder, string version)
    {
        if (!IsVersion(version)) throw new WslException("This SicTerm's version, " + version + ", cannot name a Linux helper.");
        var program = Path.Combine(folder, ProgramName);
        try
        {
            var published = File.ReadAllText(Path.Combine(folder, DigestName)).Trim();
            if (!BridgeProtocol.IsHex(published, 64)) throw new WslException("The Linux helper's checksum file is damaged.");
            using var stream = File.OpenRead(program);
            var header = new byte[20];
            stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
            stream.Position = 0;
            // The digest first: a damaged copy of the right program is damaged, not another kind of program.
            if (Convert.ToHexStringLower(SHA256.HashData(stream)) != published) throw new WslException("The Linux helper does not match its checksum.");
            if (!IsLinuxProgram(header)) throw new WslException("The Linux helper is not an x86-64 Linux program.");
            return new(version, published, stream.Length, () => File.OpenRead(program));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { throw new WslException("The Linux helper is missing from this SicTerm.", exception); }
    }

    /// <summary>A 64-bit, little-endian ELF executable for x86-64, plain or position-independent.</summary>
    public static bool IsLinuxProgram(ReadOnlySpan<byte> header) => header is [0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, _, _, _, _, _, _, _, _, _, _, 2 or 3, 0, 0x3E, 0, ..];

    [GeneratedRegex(@"\A[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?\z")]
    private static partial Regex VersionForm();
}

/// <summary>A helper SicTerm has put in a distribution, and the user it is there for.</summary>
public sealed record WslInstallation(string Distribution, WslCapabilities User, string Version, string Digest)
{
    /// <summary>The version's own folder; the program, its digest, what it unpacks and SicTerm's mark are all there is in it.</summary>
    public string Folder => User.Home + "/.local/share/sicterm/" + Version;
    public string Helper => Folder + "/" + WslHelperPackage.ProgramName;
    /// <summary>Where the program unpacks its native libraries, for <see cref="LaunchVariables.ExtractFolder"/>.</summary>
    public string ExtractFolder => Folder + "/extract";
}

/// <summary>Removal did not finish: what is left of the helper stays until it is asked for again.</summary>
public sealed class WslRemovalPendingException(string message, Exception? inner = null) : WslException(message, inner);

/// <summary>
/// Puts the Linux <c>sic</c> into a distribution, for its default user and with nothing but that user's rights, and takes it out again.
/// The program goes into a folder of its own beside the versions, is checked and tried there, and only then takes its version's name, so
/// a version is whole or absent. SicTerms with data folders of their own share the versions: each leaves a record of the one it uses, a
/// version goes when no record names it and nothing runs from it, and changes are made one at a time under a lock. The scripts are
/// fixed: whatever varies is an argument, and the program comes through standard input.
/// </summary>
public sealed class WslHelperInstaller(WslHost wsl)
{
    private static readonly TimeSpan StepLimit = TimeSpan.FromMinutes(1), StageLimit = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Makes sure <paramref name="package"/> is in the distribution and recorded for <paramref name="instance"/>; one that is there and
    /// whole is left as it is. Nothing is to be remembered of the distribution until this returns.
    /// </summary>
    /// <exception cref="WslException">SicTerm cannot use the distribution, or the helper could not be put there. A version that worked still does.</exception>
    public async Task<WslInstallation> InstallAsync(WslDistribution distribution, WslAccessReason reason, WslHelperPackage package, string instance, CancellationToken cancellationToken = default)
    {
        if (!UnixSocketPaths.IsInstance(instance)) throw new ArgumentException("Not an instance.", nameof(instance));
        if (!WslHelperPackage.IsVersion(package.Version) || !BridgeProtocol.IsHex(package.Digest, 64)) throw new ArgumentException("Not a checked package.", nameof(package));
        var user = await WslProbe.RunAsync(wsl, distribution, reason, cancellationToken).ConfigureAwait(false);
        var installation = new WslInstallation(distribution.Name, user, package.Version, package.Digest);
        var stage = "";
        if (await CheckAsync(installation, instance, reason, cancellationToken).ConfigureAwait(false) is var (whole, recorded))
        {
            if (whole && recorded) return installation;
            if (!whole) stage = await StageAsync(installation, instance, package, reason, cancellationToken).ConfigureAwait(false);
        }
        // From here the change is made or it is not: giving up half-way would leave what neither end knows of.
        await StepAsync(distribution.Name, reason, WslHelperScripts.Commit, user, instance, [package.Version, package.Digest, stage], 1, StepLimit, null, CancellationToken.None).ConfigureAwait(false);
        return installation;
    }

    /// <summary>Whether the installation is still there and whole, for the same user, before anything is started from it.</summary>
    /// <exception cref="WslException">The distribution's user has changed, or it did not answer.</exception>
    public async Task<bool> VerifyAsync(WslInstallation installation, string instance, WslAccessReason reason, CancellationToken cancellationToken = default) =>
        await CheckAsync(installation, instance, reason, cancellationToken).ConfigureAwait(false) is (true, true);

    /// <summary>Takes out this SicTerm's record, its sockets, and every version no record names.</summary>
    /// <exception cref="WslRemovalPendingException">Something of it is still there.</exception>
    public async Task RemoveAsync(string distribution, WslCapabilities user, string instance, WslAccessReason reason, CancellationToken cancellationToken = default)
    {
        if (!UnixSocketPaths.IsInstance(instance)) throw new ArgumentException("Not an instance.", nameof(instance));
        try { await StepAsync(distribution, reason, WslHelperScripts.Remove, user, instance, [], 1, StepLimit, null, cancellationToken).ConfigureAwait(false); }
        catch (WslAsleepException) { throw; }
        catch (WslException exception) { throw new WslRemovalPendingException(exception.Message, exception); }
    }

    private async Task<(bool Whole, bool Recorded)> CheckAsync(WslInstallation installation, string instance, WslAccessReason reason, CancellationToken cancellationToken)
    {
        var answer = await StepAsync(installation.Distribution, reason, WslHelperScripts.Check, installation.User, instance, [installation.Version, installation.Digest], 2, StepLimit, null, cancellationToken).ConfigureAwait(false);
        return (answer[0] == "whole", answer[1] == installation.Version);
    }

    /// <summary>Sends the program into a folder of its own, has it checked and tried there, and gives the folder's name.</summary>
    private async Task<string> StageAsync(WslInstallation installation, string instance, WslHelperPackage package, WslAccessReason reason, CancellationToken cancellationToken)
    {
        var answer = await StepAsync(installation.Distribution, reason, WslHelperScripts.Stage, installation.User, instance,
            [package.Version, package.Digest, package.Size.ToString(CultureInfo.InvariantCulture)], 3, StageLimit, async (input, stop) =>
            {
                await using var program = package.Open();
                await program.CopyToAsync(input, 128 * 1024, stop).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
        if (Problem(answer[1], answer[2], package.Version, installation.User.Uid) is not { } problem) return answer[0];
        try { await StepAsync(installation.Distribution, reason, WslHelperScripts.Discard, installation.User, instance, [answer[0]], 1, StepLimit, null, CancellationToken.None).ConfigureAwait(false); }
        catch (WslException) { /* A later installation takes it out once it is an hour old. */ }
        throw new WslException(problem);
    }

    /// <summary>What is wrong with the program as it ran there: what it calls itself, and its own <c>doctor</c>. Null when nothing is.</summary>
    internal static string? Problem(string product, string report, string version, uint uid)
    {
        if (product.Trim() != "sic " + version) return "The Linux helper reports another version than " + version + ".";
        DoctorReport doctor;
        try { doctor = BridgeProtocol.Deserialize<DoctorReport>(Encoding.UTF8.GetBytes(report.Trim())); }
        // A check that failed leaves its field out, and what it said is the only thing worth telling.
        catch (Exception exception) when (exception is IOException or InvalidDataException) { return Failures(report) is { } said ? DoesNotWork + " " + HostText.Line(said) : "The Linux helper's check could not be read."; }
        if (doctor.Failed is { Count: > 0 } failed) return DoesNotWork + " " + HostText.Line(string.Join(" ", failed));
        if (!doctor.Ok || !doctor.Messages || !doctor.Native || string.IsNullOrEmpty(doctor.Sqlite)) return DoesNotWork;
        if (doctor.Product != version || doctor.BridgeProtocol != BridgeProtocol.Version || doctor.TeamProtocol != TeamProtocol.Version || doctor.Platform != "linux-x64") return "The Linux helper is not the one this SicTerm works with.";
        return doctor.Uid == uid ? null : WslHelperScripts.UserChanged;
    }

    private const string DoesNotWork = "The Linux helper does not work in this distribution.";

    private static string? Failures(string report)
    {
        try { return System.Text.Json.Nodes.JsonNode.Parse(report)?["failed"] is System.Text.Json.Nodes.JsonArray { Count: > 0 } failed ? string.Join(" ", failed.Select(item => item?.ToString())) : null; }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>Runs one of <see cref="WslHelperScripts"/> and gives its <paramref name="fields"/> answers; its refusals, and its failures, come as a sentence.</summary>
    private async Task<string[]> StepAsync(string distribution, WslAccessReason reason, string script, WslCapabilities user, string instance, IReadOnlyList<string> arguments, int fields, TimeSpan limit,
        Func<Stream, CancellationToken, Task>? input, CancellationToken cancellationToken)
    {
        WslCommandResult result;
        try
        {
            // After -c comes the script, its name for its own messages, and then its arguments.
            result = await wsl.ExecuteAsync(distribution, reason, "/bin/sh",
                ["-c", script, "sicterm", user.Uid.ToString(CultureInfo.InvariantCulture), user.Home, instance, .. arguments], limit, input: input, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException exception) { throw new WslException(distribution + " did not answer in time.", exception); }
        catch (Exception exception) when (exception is IOException or InvalidDataException or Win32Exception) { throw new WslException(distribution + " could not be reached: " + exception.Message, exception); }
        if (result.ExitCode != 0) throw new WslException(WslHelperScripts.Describe(result.ExitCode, result.Error));
        var answer = Encoding.UTF8.GetString(result.Output);
        return answer.Split('\0') is var parts && parts.Length == fields + 1 && parts[^1].Length == 0 ? parts[..^1] : throw new WslException(distribution + "'s answer could not be read.");
    }
}

/// <summary>
/// What <see cref="WslHelperInstaller"/> has a distribution's <c>/bin/sh</c> do. Each takes the user's id, their home and the instance,
/// then its own arguments; it goes on only for that user, answers in fields each closed by a zero, and says why not by its exit code.
/// </summary>
public static class WslHelperScripts
{
    internal const string UserChanged = "The distribution's default user has changed. Repair is required.";

    private const string Start = """
        set -u
        LC_ALL=C
        export LC_ALL
        umask 077
        fail() { code=$1; shift; printf '%s\n' "$*" >&2; exit "$code"; }
        uid=$1 home=$2 instance=$3
        shift 3
        [ "$(id -u)" = "$uid" ] && [ "${HOME%/}" = "$home" ] || fail 30
        for tool in cat chmod find flock mkdir mktemp mv rm rmdir sha256sum stat; do
          command -v "$tool" >/dev/null 2>&1 || fail 22 "$tool"
        done
        root=$home/.local/share/sicterm

        there() { [ -e "$1" ] || [ -L "$1" ]; }
        # This user's, and nobody else's to write in: neither their group's, whichever it is, nor everyone's.
        ours() {
          set -- $(stat -c '%u %a' -- "$1" 2>/dev/null)
          [ "$#" = 2 ] && [ "$1" = "$uid" ] || return 1
          case $2 in *[2367]|*[2367]?) return 1 ;; esac
        }
        # A folder, or a plain file, and no link to one.
        mine() { [ ! -L "$1" ] && [ -d "$1" ] && ours "$1"; }
        file() { [ ! -L "$1" ] && [ -f "$1" ] && ours "$1"; }
        # The group that is this user's alone, by the plain account files: their primary one, named as they are, with no other member, and no other account's
        # primary one. Fails for any other, and for a file with a line of another form in it (UnixUserGroup has the same rule).
        number() { case $1 in ''|*[!0-9]*|0?*|???????????*) return 1 ;; esac; }
        find_group() {
          set -f
          IFS=:
          user= group= others=' ' found=
          while IFS= read -r line || [ -n "$line" ]; do
            case $line in ''|'#'*) continue ;; *:*:*:*:*:*:*:*) return 1 ;; *:*:*:*:*:*:*) ;; *) return 1 ;; esac
            set -- $line
            number "$3" && number "$4" || return 1
            if [ "$3" != "$uid" ]; then others="$others$4 "
            elif [ -z "$user" ] && [ -n "$1" ]; then user=$1 group=$4
            else return 1
            fi
          done </etc/passwd || return 1
          [ -n "$user" ] || return 1
          case $others in *" $group "*) return 1 ;; esac
          while IFS= read -r line || [ -n "$line" ]; do
            case $line in ''|'#'*) continue ;; *:*:*:*:*) return 1 ;; *:*:*:*) ;; *) return 1 ;; esac
            set -- $line
            number "$3" || return 1
            [ "$3" = "$group" ] || continue
            [ -z "$found" ] && [ "$1" = "$user" ] || return 1
            case ${4-} in ''|"$user") ;; *) return 1 ;; esac
            found=1
          done </etc/group || return 1
          [ -n "$found" ] && printf %s "$group"
        }
        # Whether a folder is known to have no access list, which ls marks with a +: with one, the group's bits are the most that anybody it names may do.
        listless() { ls --version >/dev/null 2>&1 && case $(ls -ld -- "$1" 2>/dev/null) in ??????????' '*|??????????.' '*) ;; *) return 1 ;; esac; }
        # One of the user's folders that SicTerm's is in. Their own group may write in it, when it is theirs alone: read once, and only for a folder it matters for.
        private_group=unread
        shared() {
          [ ! -L "$1" ] && [ -d "$1" ] || return 1
          set -- "$1" $(stat -c '%u %a %g' -- "$1" 2>/dev/null)
          [ "$#" = 4 ] && [ "$2" = "$uid" ] || return 1
          case $3 in *[2367]) return 1 ;; *[2367]?) ;; *) return 0 ;; esac
          [ "$private_group" != unread ] || private_group=$(find_group) || private_group=
          [ "$4" = "$private_group" ] && listless "$1"
        }
        # A folder nobody else can even look into.
        private() { mine "$1" && case $(stat -c %a -- "$1") in 700|2700) ;; *) return 1 ;; esac; }
        # shared or mine, and the folder, made when it is missing.
        folder() {
          there "$2" || mkdir -- "$2" 2>/dev/null || [ -d "$2" ] || fail 20 "$2"
          "$1" "$2" || fail 21 "$2"
        }
        # The folders from the home down to SicTerm's own, each safe if it is there; false when SicTerm's is not.
        chain() {
          for place in "$home" "$home/.local" "$home/.local/share"; do
            there "$place" || return 1
            shared "$place" || fail 21 "$place"
          done
          there "$root" || return 1
          mine "$root" || fail 21 "$root"
        }

        # One change at a time. The lock's file may have been removed while this waited for it: then it is taken anew.
        lock() {
          tries=0
          while [ "$tries" -lt 5 ]; do
            ! there "$root/.lock" || file "$root/.lock" || fail 21 "$root/.lock"
            exec 9>>"$root/.lock"
            flock -w 20 9 || fail 23
            [ "$(stat -c %d:%i -- "$root/.lock" 2>/dev/null)" != "$(stat -L -c %d:%i /proc/self/fd/9)" ] || return 0
            tries=$((tries + 1))
          done
          fail 23
        }

        # A version's or a staging folder that SicTerm made, by its mark, which names the version.
        marked() {
          mine "$1" && file "$1/.sicterm-owned" && mark=$(cat -- "$1/.sicterm-owned") || return 1
          case $mark in "sicterm "[0-9]*) ;; *) return 1 ;; esac
        }
        owned() { marked "$1" && [ "$mark" = "sicterm $2" ]; }
        # What sic unpacks when it starts, and all it does: its one native library, in a folder named for the build, or for the process while
        # it is being written. Anything else in extract is not SicTerm's, whoever owns it.
        unpacked() {
          [ -d "$1/extract" ] || return 0
          odd=$(cd -- "$1/extract" && find . -mindepth 1 ! \( -type d -path ./sic \) ! \( -type d -path './sic/*' ! -path './sic/*/*' ! -path './sic/*[!0-9A-Za-z+_=-]*' \) \
            ! \( -type f -path './sic/*/libe_sqlite3.so' ! -path './sic/*/*/*' \) 2>&1) && [ -z "$odd" ]
        }
        # Whether all that is in it is what SicTerm puts there, each thing of its kind, this user's, and no link. Nothing is taken out of one of which this is not so.
        known() {
          odd=$(find "$1" -mindepth 1 \( ! -user "$uid" -o ! -type f ! -type d \) 2>&1) && [ -z "$odd" ] || return 1
          odd=$(find "$1" -mindepth 1 -maxdepth 1 ! \( -type f \( -name sic -o -name sic.sha256 -o -name .sicterm-owned \) \) ! \( -type d -name extract \) 2>&1) && [ -z "$odd" ] || return 1
          unpacked "$1"
        }
        # Takes out what was unpacked, by its name, and then the folders, each only once it is empty: what came there since it was looked at stays, and this fails.
        clear() {
          [ -d "$1/extract" ] || return 0
          rm -f -- "$1"/extract/sic/*/libe_sqlite3.so || return 1
          find "$1/extract" -depth -type d -exec rmdir -- {} \; 2>/dev/null
          ! there "$1/extract"
        }
        # A version fit to be run: whose program is the one asked for, and nobody else's to change.
        whole() {
          owned "$1" "$2" && private "$1" && private "$1/extract" && file "$1/sic" && [ -x "$1/sic" ] || return 1
          sum=$(sha256sum <"$1/sic") && [ "${sum%% *}" = "$3" ]
        }
        # An empty folder of the user's, as an interrupted change may leave: gone, whatever it was.
        empty() { mine "$1" && rmdir -- "$1" 2>/dev/null; }

        # Whether a record names a version. One that cannot be trusted may name any.
        referenced() {
          for owner in "$root"/owners/*; do
            there "$owner" || continue
            file "$owner" && held=$(cat -- "$owner") || { unsure=$owner; return 0; }
            [ "$held" != "$1" ] || return 0
          done
          return 1
        }

        # Takes out a folder of SicTerm's, its mark last. A bridge and a pane each hold the mark, shared, for as long as they run: 1 while one does.
        drop() {
          known "$1" || return 2
          (
            flock -n -x 8 || exit 1
            rm -f -- "$1/sic" "$1/sic.sha256" && clear "$1" && rm -f -- "$1/.sicterm-owned" && rmdir -- "$1" || exit 3
          ) 8<"$1/.sicterm-owned"
        }
        # Takes out the versions no record names, and what an installation left an hour ago. Sets running, stuck, and unsure to what could not be told for SicTerm's, which stays.
        prune() {
          running=0 stuck=0 unsure=
          ! there "$root/owners" || mine "$root/owners" || { unsure=$root/owners; return 0; }
          for place in "$root"/* "$root"/.staging-??????; do
            there "$place" || continue
            name=${place##*/}
            case $name in
              .staging-*)
                [ -n "$(find "$place" -prune -mmin +60 2>/dev/null)" ] || continue
                if ! marked "$place"; then empty "$place" || unsure=$place; continue; fi ;;
              [!0-9]*|*[!0-9A-Za-z.-]*) continue ;;
              *)
                ! referenced "$name" || continue
                if ! owned "$place" "$name"; then empty "$place" || unsure=$place; continue; fi ;;
            esac
            drop "$place"
            case $? in 0) ;; 1) running=1 ;; 2) unsure=$place ;; *) stuck=1 ;; esac
          done
        }
        staged() {
          case $1 in *[!0-9A-Za-z.-]*) fail 24 ;; .staging-??????) ;; *) fail 24 ;; esac
        }

        """;

    /// <summary>version digest → whole, other or absent; and the version recorded for the instance.</summary>
    public static readonly string Check = Script("""
        version=$1 digest=$2 state=absent record=
        target=$root/$version
        if chain; then
          if whole "$target" "$version" "$digest"; then state=whole
          elif there "$target"; then state=other
          fi
          if there "$root/owners"; then
            mine "$root/owners" || fail 21 "$root/owners"
            ! file "$root/owners/$instance" || record=$(cat -- "$root/owners/$instance")
          fi
        fi
        printf '%s\0' "$state" "$record"
        """);

    /// <summary>version digest size, and the program on standard input → the staging folder's name, what the program calls itself, and its doctor's report.</summary>
    public static readonly string Stage = Script("""
        version=$1 digest=$2 size=$3
        shared "$home" || fail 21 "$home"
        folder shared "$home/.local"
        folder shared "$home/.local/share"
        folder mine "$root"
        chmod 700 -- "$root" || fail 20 "$root"
        stage=$(mktemp -d "$root/.staging-XXXXXX") || fail 20 "$root"
        trap 'rm -rf -- "$stage"' EXIT
        trap 'exit 1' HUP INT TERM
        # Its mark first: whatever interrupts this, what is left can be told for SicTerm's.
        printf 'sicterm %s\n' "$version" >"$stage/.sicterm-owned" || fail 29
        set -C
        cat >"$stage/sic" || fail 29
        set +C
        [ "$(stat -c %s -- "$stage/sic")" = "$size" ] || fail 24
        sum=$(sha256sum <"$stage/sic") && [ "${sum%% *}" = "$digest" ] || fail 24
        chmod 755 -- "$stage/sic" && mkdir -- "$stage/extract" && printf '%s  sic\n' "$digest" >"$stage/sic.sha256" || fail 29
        DOTNET_BUNDLE_EXTRACT_BASE_DIR=$stage/extract
        export DOTNET_BUNDLE_EXTRACT_BASE_DIR
        product=$("$stage/sic" --version </dev/null) || fail 25
        report=$("$stage/sic" doctor --json </dev/null) || [ -n "$report" ] || fail 25
        # One that unpacked anything else could never be taken out again.
        known "$stage" || fail 25 "It unpacks files that are not known."
        trap - EXIT
        printf '%s\0' "${stage##*/}" "$product" "$report"
        """);

    /// <summary>The staging folder's name, which goes → discarded.</summary>
    public static readonly string Discard = Script("""
        staged "$1"
        chain && marked "$root/$1" && drop "$root/$1" || fail 28
        printf '%s\0' discarded
        """);

    /// <summary>
    /// version digest and a staging folder's name, or nothing for a version that is there → installed. The staging folder takes the
    /// version's name. A version that is there and not whole is mended where it is, only when it is SicTerm's own, holds nothing else, and
    /// nothing runs from it: its mark is held alone from before the first change to after the last, and the program takes the other's
    /// place in one step, so that there is one under that name at every moment, and a mending cut short is only to be done again. Then the
    /// version is recorded for the instance, and those nobody has any more go.
    /// </summary>
    public static readonly string Commit = Script("""
        version=$1 digest=$2 stage=$3
        chain || fail 21 "$root"
        if [ -n "$stage" ]; then
          staged "$stage"
          stage=$root/$stage
          owned "$stage" "$version" && known "$stage" || fail 24
          trap '! there "$stage" || drop "$stage"' EXIT
        fi
        folder mine "$root/owners"
        for record in "$root/owners/.$instance" "$root/owners/$instance"; do
          ! there "$record" || file "$record" || fail 31 "$record"
        done
        lock
        # A connection that ends is no reason to stop half-way.
        trap '' HUP INT TERM
        target=$root/$version
        if ! whole "$target" "$version" "$digest"; then
          [ -n "$stage" ] && whole "$stage" "$version" "$digest" || fail 24
          if there "$target" && ! empty "$target"; then
            owned "$target" "$version" && known "$target" || fail 26 "$target"
            exec 8<"$target/.sicterm-owned"
            flock -n -x 8 || fail 27
            mv -f -T -- "$stage/sic" "$target/sic" && mv -f -T -- "$stage/sic.sha256" "$target/sic.sha256" || fail 29
            clear "$target" && mv -T -- "$stage/extract" "$target/extract" && chmod 700 -- "$target" || fail 29
            whole "$target" "$version" "$digest" || fail 29
            exec 8<&-
          else
            mv -T -- "$stage" "$target" || fail 29
          fi
        fi
        printf '%s\n' "$version" >"$root/owners/.$instance" && mv -f -T -- "$root/owners/.$instance" "$root/owners/$instance" || fail 29
        prune
        printf '%s\0' installed
        """);

    /// <summary>
    /// → removed. The instance's sockets, its record and the versions nobody has any more go, and with the last record what sic kept in the user's
    /// state folder; the user's own folders, and whatever has none of SicTerm's names, stay. What has one and cannot be told for SicTerm's is
    /// left as it is too, and the removal is not done; in the state folder it is left and no more.
    /// </summary>
    public static readonly string Remove = Script("""
        # The instance's folder in the first folder given, the others being those that one is in: all of them shared, or mine for the runtime folder. Nothing in it is touched unless all of it is what a bridge leaves there.
        sockets() {
          kind=$1
          shift
          sicterm=$1/sicterm
          at=$sicterm/$instance
          there "$at" || return 0
          for place in "$@"; do "$kind" "$place" || fail 31 "$place"; done
          for place in "$sicterm" "$at"; do mine "$place" || fail 31 "$place"; done
          # Twelve digits of a launch's id, as sic run names its own (LinuxBridge.SupervisorSocket).
          hex='[0-9a-f][0-9a-f][0-9a-f][0-9a-f]'
          odd=$(find "$at" -mindepth 1 ! \( -user "$uid" \( -type s \( -name c.sock -o -name "r$hex$hex$hex.sock" \) -o -type f -name lock \) \) 2>&1) && [ -z "$odd" ] || fail 31 "$at"
          if [ -f "$at/lock" ]; then
            exec 8<"$at/lock"
            flock -n -x 8 || fail 27
          fi
          for socket in "$at/c.sock" "$at"/r$hex$hex$hex.sock; do
            [ -L "$socket" ] || [ ! -S "$socket" ] || rm -f -- "$socket" || fail 28
          done
          rm -f -- "$at/lock" && rmdir -- "$at" || fail 28
          exec 8<&-
          rmdir -- "$sicterm" 2>/dev/null || :
        }
        # What sic keeps in the user's state folder for every SicTerm here: the settings it starts agents with, the links it gives them to what they are asked, and copies of databases a read left. Each is known by its name; anything else there stays, and so does the folder it is in.
        # It is only a tidying: what cannot be told for SicTerm's, or does not go, is left, and the removal goes on.
        # Called with the lock held and no other SicTerm recorded: without the helper's folder nothing says whether another one is there.
        kept() {
          state=$home/.local/state/sicterm
          for place in "$home" "$home/.local" "$home/.local/state"; do shared "$place" || return 0; done
          mine "$state" || return 0
          hex='[0-9a-f][0-9a-f][0-9a-f][0-9a-f]'
          hex=$hex$hex$hex$hex
          if mine "$state/limits"; then
            # The second of each pair is one whose writing was cut short.
            for place in "$state"/limits/claude-settings-$hex.json "$state"/limits/claude-settings-$hex.json.$hex$hex.tmp "$state"/limits/agy-settings-$hex.json "$state"/limits/agy-settings-$hex.json.$hex$hex.tmp; do
              ! file "$place" || rm -f -- "$place"
            done
            rmdir -- "$state/limits" 2>/dev/null || :
          fi
          if mine "$state/tasks"; then
            # Links alone, and never what they lead to. The second is one whose making was cut short.
            for place in "$state"/tasks/$hex$hex "$state"/tasks/$hex$hex.$hex$hex.tmp; do
              [ ! -L "$place" ] || rm -f -- "$place"
            done
            rmdir -- "$state/tasks" 2>/dev/null || :
          fi
          if mine "$state/sqlite-copies"; then
            for place in "$state"/sqlite-copies/sic-copy-$hex$hex; do
              ! empty "$place" || continue
              mine "$place" && file "$place/sicterm-copy" || continue
              odd=$(find "$place" -mindepth 1 ! \( -type f -user "$uid" \( -name sicterm-copy -o -name copy.sqlite -o -name copy.sqlite-wal -o -name copy.sqlite-shm \) \) 2>&1) && [ -z "$odd" ] || continue
              rm -f -- "$place/copy.sqlite" "$place/copy.sqlite-wal" "$place/copy.sqlite-shm" && rm -f -- "$place/sicterm-copy" && rmdir -- "$place" || :
            done
            rmdir -- "$state/sqlite-copies" 2>/dev/null || :
          fi
          rmdir -- "$state" 2>/dev/null || :
        }
        [ -z "${XDG_RUNTIME_DIR:-}" ] || sockets mine "$XDG_RUNTIME_DIR"
        sockets shared "$home/.local/state" "$home" "$home/.local"
        if chain; then
          ! there "$root/owners" || mine "$root/owners" || fail 31 "$root/owners"
          for record in "$root/owners/.$instance" "$root/owners/$instance"; do
            ! there "$record" || file "$record" || fail 31 "$record"
          done
          lock
          rm -f -- "$root/owners/.$instance" "$root/owners/$instance" || fail 28
          prune
          [ "$running" = 0 ] || fail 27
          [ -z "$unsure" ] || fail 31 "$unsure"
          [ "$stuck" = 0 ] || fail 28
          rmdir -- "$root/owners" 2>/dev/null || :
          there "$root/owners" || kept
          if [ -z "$(find "$root" -mindepth 1 -maxdepth 1 ! -name .lock)" ]; then rm -f -- "$root/.lock" && rmdir -- "$root" || fail 28; fi
        fi
        printf '%s\0' removed
        """);


    // The lines end as a shell has them, whatever this file's do.
    private static string Script(string body) => (Start + body).ReplaceLineEndings("\n");

    /// <summary>What a script's exit code says, with the one thing it named; anything else is WSL's own, or the shell's.</summary>
    internal static string Describe(int code, string error)
    {
        var named = HostText.Line(error.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault()) ?? "";
        return code switch
        {
            20 => "The distribution's home folder cannot be written to: " + named + ".",
            21 => "A folder the Linux helper goes in is a link, or belongs to another user, or is open to others: " + named + ".",
            22 => "The distribution has no " + named + " command, which SicTerm requires.",
            23 => "Another SicTerm is changing the Linux helper in this distribution.",
            24 => "The Linux helper did not arrive whole in the distribution.",
            25 => "The Linux helper does not run in this distribution." + (named.Length > 0 ? " " + named : ""),
            26 => "A folder that is not SicTerm's is in the Linux helper's place: " + named + ".",
            27 => "The Linux helper is still running in this distribution.",
            28 => "The Linux helper's files could not all be removed.",
            29 => "The Linux helper could not be written in the distribution.",
            30 => UserChanged,
            31 => "Something in the place of the Linux helper's files could not be told for SicTerm's, and stays: " + named + ".",
            _ => "The distribution's shell failed (exit code " + code + ")." + (named.Length > 0 ? " " + named : "")
        };
    }
}
