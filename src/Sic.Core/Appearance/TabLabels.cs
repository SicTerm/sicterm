using System.Text.RegularExpressions;
using Sic.Core.State;

namespace Sic.Core.Appearance;

/// <summary>
/// What a tab and a pane are called. A pane's name is its conversation's local name when it has one, else the name given to
/// the pane itself, else the conversation's own title. A tab's name is its own once it has been given one; until then the tab
/// is called after its first pane, so a tab of one pane and that pane are always called the same. The tab strip and the pane
/// headers also drop the harness name from a title (new sessions are titled "Claude Code · repo"), since the agent tile beside
/// the name already says which harness runs there, and the width goes to the folder or purpose instead.
/// </summary>
public static class TabLabels
{
    /// <summary>The harness names as the app spells them in the titles it generates.</summary>
    public static IReadOnlyList<string> AgentNames { get; } = ["Claude Code", "Antigravity", "Codex", "OpenCode", "Grok", "PowerShell"];

    /// <summary>The key a conversation's local name and color are kept under: agent and exact session ID.</summary>
    public static string Key(string agentId, string sessionId) => agentId + ":" + sessionId;

    /// <summary>
    /// The pane's name: the conversation's local name, the pane's own, or the conversation's title, in that order; a title made
    /// from the first request (<see cref="SavedPane.TitleFromPrompt"/>) shows with its polite opening trimmed
    /// (<see cref="ShortenPromptTitle"/>), while the catalog and the hover card keep the request as written.
    /// </summary>
    public static string PaneTitle(SavedPane pane, IReadOnlyDictionary<string, string> names)
    {
        if (pane.SessionId is { } id && names.TryGetValue(Key(pane.AgentId, id), out var local)) return local;
        if (pane.CustomTitle is { } own) return own;
        return pane.TitleFromPrompt ? ShortenPromptTitle(pane.Title) : pane.Title;
    }

    /// <summary>
    /// The name a pane goes by, by the title ladder: a name given by hand (the conversation's local name or the pane's own); a
    /// title its agent gave, saved on the pane (a sub-agent's role is saved so too); then <paramref name="liveTitle"/>, the
    /// title its agent set on its terminal, fenced (null when Auto-name sessions is off or the pane is an active sub-agent); then
    /// a saved title made from the first request, its opening trimmed; and else the title SicTerm made, agent and folder.
    /// </summary>
    public static string PaneName(SavedPane pane, IReadOnlyDictionary<string, string> names, string? liveTitle)
    {
        var byHand = pane.CustomTitle is not null || pane.SessionId is { } id && names.ContainsKey(Key(pane.AgentId, id));
        return !byHand && liveTitle is not null && AwaitsAgentTitle(pane) ? liveTitle : PaneTitle(pane, names);
    }

    /// <summary>Whether the pane's saved title is no agent's own: the one SicTerm made, a placeholder, or one made from the first request.</summary>
    public static bool AwaitsAgentTitle(SavedPane pane) => IsDefaultTitle(pane.Title) || pane.TitleFromPrompt;

    /// <summary>
    /// Whether a title from the pane's conversation in the catalog is saved on the pane (with its mark,
    /// <paramref name="fromPrompt"/>): one that differs from the pane's in words or mark, and, when made from the request, only
    /// over a title that is no agent's own or is the same words; a title its agent gave is never replaced by one made so.
    /// </summary>
    public static bool TakesHistoryTitle(SavedPane pane, string title, bool fromPrompt)
    {
        if (title == pane.Title && fromPrompt == pane.TitleFromPrompt) return false;
        return !fromPrompt || AwaitsAgentTitle(pane) || title == pane.Title;
    }

    /// <summary>
    /// Polite openings a request may start with that say nothing of it, longest first: taken off a title made from the request.
    /// "What are the" stays out of the questions' rule below, since what follows it is a name of the thing asked about.
    /// </summary>
    private static readonly string[] Openers =
    [
        "Can you please ", "Could you please ", "Would you please ", "Can you ", "Could you ", "Would you ", "Please ", "Help me ",
        "I want you to ", "I need you to ", "I'd like you to ", "I’d like you to ", "What are the "
    ];

    /// <summary>Greetings a request may open with, before a comma or "!" ("Hey, …"), or before an opener ("Hi can you …").</summary>
    private static readonly string[] Greetings = ["Hey", "Hi", "Hello"];

    /// <summary>
    /// A title made from a request, as a tab shows it: a greeting ("Hey, ", "Hi, ", "Hello, ") and up to two of the
    /// <see cref="Openers"/> taken off its start ("Can you please help me fix the build?" → "Fix the build"), its first letter
    /// made a capital, and its closing "?" taken off when an opener was. Only English openings that leave the request standing
    /// are known: "What is", "What does", "Why", "How" and the like stay, since "Why does X crash?" without them says less.
    /// A title left under three characters, or one with no such opening, is returned as it was.
    /// </summary>
    public static string ShortenPromptTitle(string title)
    {
        ArgumentNullException.ThrowIfNull(title);
        var original = title.Trim();
        var rest = original;
        var greeted = false;
        foreach (var greeting in Greetings)
        {
            if (!rest.StartsWith(greeting, StringComparison.OrdinalIgnoreCase) || rest.Length <= greeting.Length) continue;
            var after = rest[greeting.Length..];
            if (after[0] is ',' or '!') { rest = after[1..].TrimStart(); greeted = true; }
            else if (after[0] == ' ' && StartsWithOpener(after.TrimStart()) is not null) { rest = after.TrimStart(); greeted = true; }
            break;
        }
        var opened = false;
        for (var pass = 0; pass < 2 && StartsWithOpener(rest) is { } opener; pass++)
        {
            rest = rest[opener.Length..].TrimStart();
            opened = true;
        }
        if (!greeted && !opened) return original;
        rest = rest.TrimEnd();
        if (opened) rest = rest.TrimEnd('?').TrimEnd();
        if (rest.Length < 3) return original;
        return char.ToUpper(rest[0], System.Globalization.CultureInfo.InvariantCulture) + rest[1..];
    }

    private static string? StartsWithOpener(string text) => Openers.FirstOrDefault(opener => text.StartsWith(opener, StringComparison.OrdinalIgnoreCase));

    /// <summary>The tab's name: its own, or its first pane's.</summary>
    public static string TabTitle(SavedTab tab, IReadOnlyDictionary<string, string> names) =>
        tab.CustomTitle is { } own ? own : tab.Panes.Count > 0 ? PaneTitle(tab.Panes[0], names) : tab.Title;

    /// <summary>
    /// A sub-agent's role and its state in the team, each for a badge of its own, so that a narrow header can leave out the role and
    /// keep the state. The role is whole, whatever it contains ("Docs · API"), and null while the title already says it; the state
    /// is that of one not joined to its lead (<paramref name="notJoined"/>, from the team spine), never read from the role.
    /// </summary>
    public static (string? Role, string? State) TeamWords(string? role, string title, bool notJoined)
    {
        if (string.IsNullOrWhiteSpace(role)) return (null, null);
        var words = role.Trim();
        return (words.Equals(title.Trim(), StringComparison.OrdinalIgnoreCase) ? null : words, notJoined ? Teams.TeamRejoin.NotJoined : null);
    }

    /// <summary>A message in lines of at most <paramref name="most"/> characters, broken at spaces where there are any, for a menu, which wraps nothing.</summary>
    public static string Lines(string text, int most)
    {
        var lines = new List<string>();
        for (var rest = text.Trim(); rest.Length > 0;)
        {
            var space = rest.Length <= most ? rest.Length : rest.LastIndexOf(' ', most);
            var at = space > 0 ? space : most;
            lines.Add(rest[..at].TrimEnd());
            rest = rest[at..].TrimStart();
        }
        return string.Join('\n', lines);
    }

    /// <summary>Whether a name may be given: one line of 1 to 120 characters once trimmed.</summary>
    public static bool IsValidName(string name) => name.Trim() is { Length: >= 1 and <= 120 } trimmed && !trimmed.Any(char.IsControl);

    /// <summary>The most characters of a tab's name on the strip: 28, and the selected tab's 60 while Expand selected tab is on. The room there is may leave fewer (<see cref="TabFit"/>).</summary>
    public static int TabCharacters(bool expandSelected, bool selected) => expandSelected && selected ? 60 : 28;

    /// <summary>The characters a title may be cut after: spaces and the separators titles are built from.</summary>
    private static readonly char[] WordBreaks = [' ', '-', '_', '/', '\\', '.', ',', ';', ':', '·', '|', '–', '—'];

    /// <summary>
    /// <paramref name="title"/> in at most <paramref name="maxLength"/> characters: whole when it fits; otherwise cut at the last
    /// word break in the back half of the room, with "…" after it, so a word is not cut in two; and cut hard only when no such
    /// break exists (one long word, a path without separators).
    /// </summary>
    public static string TruncateWords(string title, int maxLength)
    {
        ArgumentNullException.ThrowIfNull(title);
        if (maxLength < 2) maxLength = 2;
        title = title.Trim();
        if (title.Length <= maxLength) return title;
        // The ellipsis takes one character of the room, so the kept text ends at index maxLength - 2 at most.
        var room = maxLength - 1;
        var cut = title.LastIndexOfAny(WordBreaks, room);
        if (cut >= maxLength / 2)
        {
            var kept = title[..cut].TrimEnd(WordBreaks);
            if (kept.Length >= maxLength / 2) return kept + "…";
        }
        return title[..room].TrimEnd() + "…";
    }

    /// <summary>
    /// Whether a title says nothing of the conversation: empty, OpenCode's "New session - &lt;time&gt;", the catalog's "Untitled
    /// conversation", "Untitled session" and "Untitled &lt;agent&gt; session", or a
    /// title an agent made of the earlier task pointer alone ("Task file gvdsxu").
    /// </summary>
    public static bool IsPlaceholderTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return true;
        var trimmed = title.Trim();
        if (trimmed.StartsWith("New session - ", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("New session", StringComparison.OrdinalIgnoreCase)) return true;
        if (trimmed.Equals("Untitled conversation", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("Untitled session", StringComparison.OrdinalIgnoreCase)) return true;
        if (AgentNames.Any(name => trimmed.Equals("Untitled " + name + " session", StringComparison.OrdinalIgnoreCase))) return true;
        return Sessions.ConversationTitles.IsLegacyTaskTitle(trimmed);
    }

    /// <summary>
    /// Whether a pane's title is still the one SicTerm makes for a new session, "&lt;Agent&gt; · &lt;folder&gt;", or a placeholder:
    /// a title the agent's own (live or from its history) may stand in for.
    /// </summary>
    public static bool IsDefaultTitle(string? title) =>
        IsPlaceholderTitle(title) || AgentNames.Any(name => title!.StartsWith(name + " · ", StringComparison.Ordinal) && title.Length > name.Length + 3);

    public static string WithoutAgentName(string title)
    {
        foreach (var name in AgentNames)
        {
            var prefix = name + " · ";
            if (title.StartsWith(prefix, StringComparison.Ordinal) && title.Length > prefix.Length) return title[prefix.Length..];
            if (title == "Untitled " + name + " session") return "Untitled session";
        }
        return title;
    }
}
