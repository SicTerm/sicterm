using System.Text.RegularExpressions;

namespace Sic.RigDriver;

/// <summary>What <c>--wsl-teams</c> was asked to do.</summary>
/// <param name="Parts">The parts to run, in the order they run in (<see cref="WslTeamRules.Parts"/>).</param>
/// <param name="Parent">The folder of the distribution the run's own folder is made in; null for the home folder.</param>
/// <param name="PromptSeconds">How long an agent's question whether to trust its folder may wait for a person's answer.</param>
internal sealed record WslTeamOptions(string Distribution, IReadOnlyList<string> Parts, string? Parent, int PromptSeconds);

/// <summary>
/// The rules of a <c>--wsl-teams</c> run that need no distribution, compiled into the tests too, and the scripts it runs in one. Everything it
/// makes there is in one folder of its own, <c>sicterm-team-check-</c> and 32 digits, with a note in it (<see cref="Note"/>) of what else is the
/// run's, so that a later run can take out what one that was killed left behind, and nothing else.
/// </summary>
internal static partial class WslTeamRules
{
    public const string Refusals = "refusals", Claude = "claude", Bridge = "bridge", Codex = "codex", Clean = "clean";

    /// <summary>Codex is the last, since its plan may run out. <see cref="Clean"/> is a run of its own.</summary>
    public static readonly IReadOnlyList<string> Parts = [Refusals, Claude, Bridge, Codex];

    public const string FolderPrefix = "sicterm-team-check-", Note = ".sicterm-team-check";

    /// <summary>The parts named, separated by commas, in the order they run in; every one of <see cref="Parts"/> for none.</summary>
    /// <exception cref="ArgumentException">One is not known, or clean is not alone.</exception>
    public static IReadOnlyList<string> ReadParts(string? named)
    {
        if (named is null) return Parts;
        var asked = named.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        if (asked.SetEquals([Clean])) return [Clean];
        if (asked.Count == 0 || !asked.IsSubsetOf(Parts)) throw new ArgumentException("--wsl-parts is " + string.Join(", ", Parts) + ", separated by commas, or clean alone.");
        // The bridge is cut under the claude part's sub-agent, so that an agent is started, and its folder asked about, once.
        if (asked.Contains(Bridge)) asked.Add(Claude);
        return [.. Parts.Where(asked.Contains)];
    }

    /// <summary>A name as wsl.exe has it, and never one of its options.</summary>
    public static bool IsDistribution(string name) => name.Length is > 0 and <= 64 && !name.StartsWith('-') && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or ' ');

    /// <summary>A folder named in full, with nothing in it that could lead elsewhere.</summary>
    public static bool IsParent(string path) => path.StartsWith('/') && path.Length > 1 && !path.Any(char.IsControl) && !path.Split('/')[1..].Any(part => part is "" or "." or "..");

    [GeneratedRegex(@"do\s*you\s*trust|trust\s*(this|the)\s*(folder|director|project|workspace|contents|files)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrustQuestion();

    /// <summary>Whether an agent's screen asks if its folder is to be trusted. It is only told of: the answer is a person's.</summary>
    public static bool AsksForTrust(string? screen) => screen is not null && TrustQuestion().IsMatch(screen);

    /// <summary>Whether a word is on a screen, where a narrow pane may have broken it over two lines.</summary>
    public static bool Shows(string? screen, string word) => screen is not null && string.Concat(screen.Where(c => !char.IsWhiteSpace(c))).Contains(word, StringComparison.Ordinal);

    /// <summary>
    /// The task: its parts with a word between them, since <see cref="Shows"/> passes over what is only space and the task itself is on the screen too.
    /// </summary>
    public static string Join(string first, string second) => $"Join these two parts into one word and reply with that word alone: {first} and {second}";

    /// <summary>Long enough to be still written when the bridge is cut a moment after it was sent.</summary>
    public static string Long(string first, string second) => $"Write the numbers from 1 to 80, each on a line of its own. Then join these two parts into one word and end your reply with that word: {first} and {second}";

    /// <summary>The same with the word in a new file of the current folder.</summary>
    public static string Write(string first, string second, string file) => $"Join these two parts into one word: {first} and {second}. Write that word to a new file named {file} in the current folder, then reply with that word alone.";

    /// <summary>Two parts no reply can have joined unless the task was read: neither the task nor the screen it is typed on holds the whole word.</summary>
    public static (string First, string Second, string Whole) NewWord()
    {
        var (first, second) = ("k" + Hex(9), "q" + Hex(9));
        return (first, second, first + second);
        static string Hex(int length) => System.Security.Cryptography.RandomNumberGenerator.GetHexString(length, lowercase: true);
    }

    /// <summary>Windows' own part of a session of WSL's, which wsl.exe may leave behind for a moment.</summary>
    public static bool IsWindowsOwn(string process) => process is "wslhost" or "wslrelay";

    // ---- the scripts, each given to /bin/sh on its standard input with its arguments beside it ----

    /// <summary>parent key → the home folder and the run's own, a line each. The note has the folders of SicTerm's that were there before.</summary>
    public const string MakeFolder = """
        umask 077
        p=${1:-$HOME}
        p=$(cd -- "$p" 2>/dev/null && pwd -P) || { echo "The folder cannot be opened: $1" >&2; exit 4; }
        d=$p/sicterm-team-check-$2
        mkdir -- "$d" || exit 5
        for k in "$HOME/.local/state" "$HOME/.local/state/sicterm" "$HOME/.local/state/sicterm/briefs" "$HOME/.local/state/sicterm/tasks" "$HOME/.local/state/sicterm/worktrees" "$HOME/.local/share/sicterm" "$HOME/.local/state/sicterm/limits" "$HOME/.local/state/sicterm/sqlite-copies"; do
          [ ! -e "$k" ] || printf 'kept=%s\n' "$k"
        done >"$d/.sicterm-team-check"
        mkdir -- "$d/claude" "$d/codex" "$d/outside" || exit 5
        printf '%s\n%s\n' "$HOME" "$d"
        """;

    /// <summary>folder line → the line added to the run's note.</summary>
    public const string AddNote = """
        [ -f "$1/.sicterm-team-check" ] && printf '%s\n' "$2" >>"$1/.sicterm-team-check"
        """;

    /// <summary>
    /// folder → two repositories in it: one with a folder that was never committed, and one whose own Codex settings give sandbox_mode. The
    /// author is named for these commits alone, and no hook or signing of the user's runs.
    /// </summary>
    public const string MakeRepositories = """
        umask 077
        cd -- "$1" || exit 3
        command -v git >/dev/null || { echo "git is not in the distribution." >&2; exit 6; }
        g() { r=$1; shift; git -C "$r" -c user.name=check -c user.email=check@localhost -c commit.gpgsign=false -c core.hooksPath=/dev/null "$@" >/dev/null || exit 7; }
        mkdir repo repo/new pinned pinned/.codex || exit 5
        echo one >repo/file
        g repo init -q
        g repo add file
        g repo commit -q -m one
        echo two >repo/new/file
        printf 'sandbox_mode = "workspace-write"\n' >pinned/.codex/config.toml
        g pinned init -q
        g pinned add .codex/config.toml
        g pinned commit -q -m one
        """;

    /// <summary>folder → the worktrees and branches of its repositories, and the briefs, their links and the worktrees SicTerm keeps for the user.</summary>
    public const string ListWork = """
        for r in repo pinned; do
          git -C "$1/$r" worktree list --porcelain
          git -C "$1/$r" for-each-ref --format='%(refname)'
        done
        for k in briefs tasks worktrees; do
          find "$HOME/.local/state/sicterm/$k" -mindepth 1 -maxdepth 3 2>/dev/null | sort
        done
        """;

    /// <summary>instance → the process that was ended: the bridge that holds this run's lock, and no other SicTerm's.</summary>
    public const string CutBridge = """
        p=$(for l in $(find /proc/[0-9]*/fd -lname "*/sicterm/$1/lock" 2>/dev/null); do q=${l#/proc/}; q=${q%%/*}; [ "$(tr '\0' '\n' <"/proc/$q/cmdline" 2>/dev/null | sed -n 2p)" = bridge ] && echo "$q"; done | sort -u | head -n 1)
        [ -n "$p" ] && kill -KILL "$p" && echo "$p"
        """;

    /// <summary>parent → the folders of earlier runs in it, a line each: known by their name and the note in them.</summary>
    public const string FindFolders = """
        p=${1:-$HOME}
        for d in "$p"/sicterm-team-check-*; do [ -d "$d" ] && [ ! -L "$d" ] && [ -f "$d/.sicterm-team-check" ] && printf '%s\n' "$d"; done
        :
        """;

    /// <summary>
    /// folder → what the run left, a line each, and takes it out: <c>process</c>, <c>file</c>, <c>brief</c>, <c>kept</c> for what stays,
    /// <c>left</c> for a folder of SicTerm's that was not there before, which only a clean run takes out, and <c>removed</c> once the run's is gone. Only what is the run's by name goes: its folder, its instance's record and sockets, its panes' briefs.
    /// A session's supervisor of the run's own instance is asked to end, which ends what it started; any other process in the folder is only told of,
    /// and the folder then stays. What a sub-agent left beside its briefs goes with them, no link followed, and so does its own link to them.
    /// </summary>
    public const string Sweep = """
        d=$1
        k=${d##*/sicterm-team-check-}
        case $k in *[!0-9a-f]*) exit 3 ;; esac
        n=$d/.sicterm-team-check
        [ ${#k} = 32 ] && [ -d "$d" ] && [ ! -L "$d" ] && [ -O "$d" ] && [ -f "$n" ] && [ ! -L "$n" ] || exit 3
        i=$(sed -n 's/^instance=\([0-9a-f]*\)$/\1/p' "$n" | head -n 1)
        [ ${#i} = 20 ] || i=
        supervisors() {
          [ -n "$i" ] || return 0
          for p in /proc/[0-9]*; do
            [ -O "$p" ] && tr '\0' ' ' <"$p/cmdline" 2>/dev/null | grep -q -F -- " run --instance $i " && echo "${p#/proc/}"
          done
        }
        inside() {
          for p in /proc/[0-9]*; do
            [ "$p" != "/proc/$$" ] && w=$(readlink "$p/cwd" 2>/dev/null) || continue
            case $w in "$d"|"$d"/*) echo "${p#/proc/}" ;; esac
          done
        }
        gone() { t=0; while [ -n "$(supervisors; inside)" ]; do [ $t -lt "$1" ] || return 1; sleep 1; t=$((t + 1)); done; }
        if ! gone 5; then
          for p in $(supervisors; inside); do echo "process $p $(cat "/proc/$p/comm" 2>/dev/null)"; done | sort -u
          s=$(supervisors)
          [ -z "$s" ] || kill -TERM $s 2>/dev/null
          gone 10
        fi
        s=$HOME/.local/state/sicterm
        if [ -n "$i" ]; then
          for p in "$HOME/.local/share/sicterm/owners/$i" "$HOME/.local/share/sicterm/owners/.$i" "$s/$i" "${XDG_RUNTIME_DIR:-/nonexistent}/sicterm/$i"; do
            [ -e "$p" ] && [ ! -L "$p" ] || continue
            echo "file $p"
            if [ -d "$p" ]; then rm -f -- "$p/lock" "$p"/*.sock; rmdir -- "$p" || echo "kept $p"; else rm -f -- "$p"; fi
          done
        fi
        for q in $(sed -n 's/^pane=\([0-9a-f]*\)$/\1/p' "$n" | sort -u); do
          b=$s/briefs/$q
          [ ${#q} = 32 ] || continue
          [ ! -L "$s/tasks/$q" ] || rm -f -- "$s/tasks/$q"
          [ -d "$b" ] && [ ! -L "$b" ] && [ -d "$b/in" ] && [ ! -L "$b/in" ] && [ -f "$b/in/.sicterm-briefs" ] || continue
          echo "brief $b"
          find "$b" -mindepth 1 -maxdepth 1 ! -name in -exec rm -rf --one-file-system -- {} +
          rm -f -- "$b/in"/*.md "$b/in/.sicterm-briefs"
          rmdir -- "$b/in" "$b" || echo "kept $b"
        done
        for q in "$s/briefs" "$s/tasks" "$s/worktrees" "$s"; do grep -q -x -F -- "kept=$q" "$n" || rmdir -- "$q" 2>/dev/null; done
        for q in "$HOME/.local/share/sicterm" "$s/limits" "$s/sqlite-copies"; do [ ! -e "$q" ] || grep -q -x -F -- "kept=$q" "$n" || echo "left $q"; done
        if [ -n "$(inside)" ]; then echo "kept $d"; else rm -rf --one-file-system -- "$d" && echo "removed $d" || echo "kept $d"; fi
        """;
}
