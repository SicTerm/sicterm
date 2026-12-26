using Sic.Core.Hosts;

namespace Sic.Core.Teams;

/// <summary>
/// The options that take an agent out of the folder it is started in, or its work off this terminal. A sub-agent's folder is checked and shown
/// before it is started, and may be a worktree made for it, so no option of its own may name another (<see cref="TeamLaunch.RefuseUnfit"/>).
/// </summary>
internal static class LaunchFolder
{
    /// <param name="Away">Options that always take it elsewhere.</param>
    /// <param name="Folder">Options whose value is the folder it works in.</param>
    /// <param name="Grouped">The short options without a value, which may stand before another in one word: <c>-cw</c> is <c>-c -w</c>.</param>
    private sealed record Options(string[] Away, string[] Folder, string Grouped = "");

    private static readonly Dictionary<string, Options> Known = new(StringComparer.Ordinal)
    {
        ["codex"] = new(["--worktree", "--cloud", "--remote"], ["--cd", "-C"]),
        ["claude"] = new(["--worktree", "-w", "--tmux", "--cloud", "--remote", "--teleport", "--bg", "--background", "--desktop"], [], "cphv"),
        ["opencode"] = new(["--server"], []),
        ["agy"] = new(["--remote-agent", "--project", "--new-project"], []),
        ["grok"] = new(["--worktree", "-w", "--worktree-ref", "--ref", "--restore-code"], ["--cwd"])
    };

    /// <summary>OpenCode's options that take a value. Any other word without a dash is a folder to work in, or a command of its own.</summary>
    private static readonly HashSet<string> OpenCodeValues = new(StringComparer.Ordinal)
        { "--model", "-m", "--variant", "--agent", "--session", "-s", "--prompt", "-p", "--server", "--port", "--hostname", "--log-level" };

    /// <summary>What a refusal calls OpenCode's folder, which has no option's name.</summary>
    internal const string Bare = "a folder to work in";

    /// <summary>
    /// The first of <paramref name="arguments"/> that takes the agent elsewhere, by its name alone; null when none does. One that names the folder
    /// it is started in, <c>-C .</c>, takes it nowhere.
    /// </summary>
    /// <param name="host">Where the agent runs, which says how a folder is written; null for this PC.</param>
    internal static string? Leaves(string tool, IReadOnlyList<string> arguments, HostTarget? host)
    {
        if (!Known.TryGetValue(tool, out var options)) return null;
        for (var i = 0; i < arguments.Count; i++)
        {
            var word = arguments[i];
            if (NameIn(tool, options, word) is { } name)
            {
                if (options.Away.Contains(name)) return name;
                var value = word.StartsWith("--", StringComparison.Ordinal) ? word.IndexOf('=') is > 0 and var at ? word[(at + 1)..] : null
                    : word.Length > name.Length ? word[name.Length..].TrimStart('=') : null;
                if (!Stays(value ?? arguments.ElementAtOrDefault(++i), host)) return name;
            }
            else if (tool == "opencode")
            {
                if (OpenCodeValues.Contains(word)) i++;
                else if (!word.StartsWith('-') && !Stays(word, host)) return Bare;
            }
        }
        return null;
    }

    /// <summary>Whether <paramref name="name"/> is an option of the tool's that would take it elsewhere, or a word that is none (<see cref="SavedStart"/>), which for OpenCode is a folder.</summary>
    internal static bool Names(string tool, string name, bool unnamed) =>
        unnamed ? tool == "opencode" : Known.TryGetValue(tool, out var options) && NameIn(tool, options, name) is not null;

    /// <summary>Whether <paramref name="folder"/> is the one it is started in. A backslash separates folders on Windows alone; elsewhere it is part of a name.</summary>
    private static bool Stays(string? folder, HostTarget? host) => folder is "." or "./" || folder == ".\\" && host is null or { IsLocal: true };

    /// <summary>
    /// An option of Antigravity's given with one dash as the same with two, which it takes alike: <c>-mode=auto</c> is <c>--mode=auto</c>. Any other
    /// tool's word, and any word that is no option, as it is, a number below zero among them (<c>-10</c>). What SicTerm keeps or refuses of a
    /// sub-agent's options is then decided once for both.
    /// </summary>
    internal static string LongForm(string tool, string word) => tool == "agy" && word is ['-', var first, _, ..] && char.IsAsciiLetter(first) ? "-" + word : word;

    /// <summary>The option of <paramref name="options"/> that <paramref name="word"/> gives, in whichever way the tool takes it; null for none.</summary>
    private static string? NameIn(string tool, Options options, string word)
    {
        if (word.Length < 2 || word[0] != '-') return null;
        IEnumerable<string> all = options.Away.Concat(options.Folder);
        if (word.StartsWith("--", StringComparison.Ordinal) || tool == "agy")
        {
            // Antigravity may take a long option with one dash as well.
            var name = "--" + word.Split('=', 2)[0].TrimStart('-');
            if (name.Length == 2) return null;
            return all.FirstOrDefault(option => option.Equals(name, StringComparison.OrdinalIgnoreCase));
        }
        var rest = word.AsSpan(1).TrimStart(options.Grouped);
        foreach (var option in all) if (option.Length == 2 && rest.Length > 0 && rest[0] == option[1]) return option;
        return null;
    }
}
