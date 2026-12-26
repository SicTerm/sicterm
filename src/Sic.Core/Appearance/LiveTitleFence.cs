namespace Sic.Core.Appearance;

/// <summary>
/// The title an agent sets on its terminal (OSC 0 or 2), fenced before a pane may go by it. Only agents' panes listen
/// (<see cref="Agents"/>; never PowerShell's, whose title is whatever ran last). A title is cleaned of the spinner and status
/// glyphs agents put before it and of the mark OpenCode puts before every title, and refused when it says nothing of the conversation: an agent's or a shell's name, a path,
/// a status word or two characters. A title that passes is <see cref="Candidate"/> until it has stood unchanged for
/// <see cref="StabilityDelay"/>; only then is it <see cref="Adopted"/>, so a title that flickers while an agent works never
/// shows. The fence is display-only: what it adopts is held in memory, never saved with the pane or in the catalog, and the
/// caller ignores it while the pane has a name given by hand, a title from the agent's history, or is a sub-agent.
/// Thread-safe: titles arrive with the terminal's output, and the window advances the fence on its own timer.
/// </summary>
public sealed class LiveTitleFence(string agentId)
{
    /// <summary>How long a title must stand unchanged before the pane goes by it.</summary>
    public static readonly TimeSpan StabilityDelay = TimeSpan.FromSeconds(3);

    /// <summary>The agents whose panes listen to their terminal's title.</summary>
    public static IReadOnlySet<string> Agents { get; } = new HashSet<string>(["claude", "codex", "opencode", "agy", "grok"], StringComparer.Ordinal);

    /// <summary>Names that say which program runs, not what the conversation is about.</summary>
    private static readonly HashSet<string> Generic = new(StringComparer.OrdinalIgnoreCase)
    {
        "Claude Code", "Claude", "Codex", "OpenAI Codex", "OpenCode", "Antigravity", "agy", "Grok", "Grok Build", "PowerShell", "pwsh", "Windows PowerShell",
        "Terminal", "cmd", "cmd.exe", "pwsh.exe", "powershell.exe", "claude.exe", "codex.exe", "opencode.exe", "agy.exe", "grok.exe", "node", "node.exe"
    };

    /// <summary>Words that say only what the agent is doing.</summary>
    private static readonly HashSet<string> StatusWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "Working", "Thinking", "Idle", "Ready", "Needs you", "Waiting", "Running", "Done", "Busy", "Loading", "Starting"
    };

    /// <summary>Glyphs agents put before a title to show they are busy or waiting; braille spinner cells are matched by range.</summary>
    private static readonly HashSet<char> StatusGlyphs = ['✳', '✶', '✻', '✽', '✢', '·', '•', '●', '○', '◐', '◓', '◑', '◒', '◉', '⏳', '⌛', '▶', '▸', '►', '★', '☆', '⚡', '✓', '✔', '✗', '✘', '…', '*', '-', '|', '/', '\\'];

    private readonly object _gate = new();
    private string? _candidate;
    private DateTimeOffset _candidateSince;
    private string? _adopted;

    public string AgentId { get; } = agentId;

    /// <summary>Whether this pane's agent is one whose terminal title may name it.</summary>
    public bool Enabled => Agents.Contains(AgentId);

    /// <summary>The last title offered that passed the fence, waiting to have stood for <see cref="StabilityDelay"/>.</summary>
    public string? Candidate { get { lock (_gate) return _candidate; } }

    /// <summary>The title the pane may go by: one that passed the fence and stood unchanged long enough; null until then.</summary>
    public string? Adopted { get { lock (_gate) return _adopted; } }

    /// <summary>
    /// A title the terminal set. One the fence refuses changes nothing, so a status word between two settings of the same
    /// title does not restart its wait; one that passes becomes the candidate, its wait starting now unless it is the
    /// candidate already.
    /// </summary>
    public void Offer(string? raw, DateTimeOffset now)
    {
        if (!Enabled || Clean(raw, AgentId) is not { } title) return;
        lock (_gate)
        {
            if (string.Equals(_candidate, title, StringComparison.Ordinal)) return;
            _candidate = title;
            _candidateSince = now;
        }
    }

    /// <summary>Adopts the candidate once it has stood for <see cref="StabilityDelay"/>; true when <see cref="Adopted"/> changed.</summary>
    public bool Advance(DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_candidate is null || string.Equals(_candidate, _adopted, StringComparison.Ordinal) || now - _candidateSince < StabilityDelay) return false;
            _adopted = _candidate;
            return true;
        }
    }

    /// <summary>Forgets every title: a new process in the pane (a resume, a fresh session) starts with none.</summary>
    public void Reset()
    {
        lock (_gate) { _candidate = null; _adopted = null; }
    }

    /// <summary>A terminal title as any agent's pane may go by it (<see cref="Clean(string?, string?)"/> with no agent's own marks taken off).</summary>
    public static string? Clean(string? raw) => Clean(raw, null);

    /// <summary>
    /// A terminal title as a pane of <paramref name="agentId"/> may go by it, or null: the leading spinner and status glyphs taken
    /// off, then the mark that agent puts before every title (OpenCode's leading "OC | "), and the rest trimmed; refused when what
    /// is left is shorter than three characters, a program's name, a
    /// path, a status word or a placeholder ("New session - …"). Other agents' titles keep every character past the glyphs.
    /// </summary>
    public static string? Clean(string? raw, string? agentId)
    {
        if (raw is null) return null;
        // A path is judged whole first: its leading slash would otherwise be taken for an ASCII spinner's.
        if (IsPath(raw.Trim())) return null;
        var start = 0;
        while (start < raw.Length && (char.IsWhiteSpace(raw[start]) || IsStatusGlyph(raw[start]))) start++;
        var title = raw[start..].Trim();
        if (agentId == "opencode") title = WithoutOpenCodeMark(title);
        if (title.Length < 3 || title.Length > 200 || title.Any(char.IsControl)) return null;
        if (Generic.Contains(title) || IsPath(title) || TabLabels.IsPlaceholderTitle(title)) return null;
        var word = title.TrimEnd('.', '…', ' ');
        if (StatusWords.Contains(word)) return null;
        return title;
    }

    /// <summary>OpenCode's terminal title without the "OC | " it starts every title with.</summary>
    private static string WithoutOpenCodeMark(string title) =>
        title.StartsWith("OC | ", StringComparison.Ordinal) ? title["OC | ".Length..].Trim() : title;

    private static bool IsStatusGlyph(char character) => character is >= '\u2800' and <= '\u28FF' || StatusGlyphs.Contains(character)
        // Other symbols (dingbats, geometric shapes, emoji halves) before the words are decoration too.
        || char.IsSurrogate(character) || char.GetUnicodeCategory(character) is System.Globalization.UnicodeCategory.OtherSymbol or System.Globalization.UnicodeCategory.MathSymbol;

    private static bool IsPath(string title) =>
        title.StartsWith('~') || title.StartsWith('/') || title.StartsWith(@"\\", StringComparison.Ordinal)
        || title.Length >= 3 && char.IsAsciiLetter(title[0]) && title[1] == ':' && title[2] is '\\' or '/';
}
