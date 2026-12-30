using Sic.Core.Agents;
using Sic.Core.Teams;
using Sic.Core.Terminals;

namespace Sic.Core.Consult;

/// <summary>
/// Whether a pane is known to be in the conversation it is linked to. A link alone does not say so: a session an agent named itself may have been linked by its
/// folder and the time, and /clear, /new or a pick from a list moves a pane on, which not every agent tells of. Known is what the process was started with by its
/// id, what a status line of the pane reported, what began with a marker of SicTerm's, and what the user linked; and once the user has submitted something, only
/// what was reported since, or a conversation that holds their message.
/// </summary>
public sealed class PaneProof
{
    private string? _session;
    private string _tool = "";
    private DateTimeOffset _at;
    private DateTimeOffset? _submitted;
    /// <summary>Where Antigravity's transcript ended then.</summary>
    private AgyPromptPosition? _from;
    private bool _new;
    /// <summary>The last line may have opened a list, in which an Enter on an empty line picks a conversation.</summary>
    private bool _list;

    /// <summary>
    /// The pane began a new conversation and nothing was submitted in it since, so that it has no transcript yet says nothing is asked there. Of any other, a resumed
    /// one or one started on a request, a transcript that is not found is one that cannot be read.
    /// </summary>
    public bool IsEmpty => _new && _submitted is null;

    /// <summary>The pane's process is started.</summary>
    /// <param name="named">The conversation its command line names; null when the agent names its own.</param>
    public void Began(string tool, string? named, DateTimeOffset at) => (_tool, _session, _at, _submitted, _from, _list, _new) = (tool, named, at, null, null, false, false);

    /// <summary>That start began a new conversation with nothing asked in it.</summary>
    public void BeganEmpty() => _new = true;

    /// <summary>That start began a conversation of the agent's own naming, whatever the pane was linked to before.</summary>
    public void NamesItsOwn() => _session = null;

    /// <summary>The pane was in <paramref name="session"/> at that time, by a report of its own or the user's word.</summary>
    public void Proved(string session, DateTimeOffset at)
    {
        if (at < _at) return;
        (_session, _at) = (session, at);
    }

    /// <summary>The conversation the process began by itself was found by what only it can hold. Says nothing against one that is known already.</summary>
    public void ProvedFromStart(string session) => _session ??= session;

    /// <summary>The user pressed Enter in the pane.</summary>
    /// <param name="blocked">The agent said it waits for an answer, which this is.</param>
    /// <param name="at">When, taken before the agent was given the key.</param>
    /// <param name="from">For Antigravity, where its transcript ended then (<see cref="UserSubmissions.EnteredFrom"/>).</param>
    public void Entered(DraftSubmit submitted, bool blocked, DateTimeOffset at, AgyPromptPosition? from = null)
    {
        if (blocked) return;
        // OpenCode and Grok open their lists of conversations by keys as well, which no line shows.
        if (submitted == DraftSubmit.Empty && !_list && _tool is not ("opencode" or "grok")) return;
        (_submitted, _from) = (at, submitted == DraftSubmit.Empty ? null : from);
        if (submitted != DraftSubmit.Empty) _list = submitted == DraftSubmit.Uncertain;
    }

    /// <summary>Whether the pane was known to be in <paramref name="linked"/> last, whatever the user has submitted since: only then is it worth reading what tells the rest.</summary>
    public bool Names(string? linked) => linked is not null && Same(linked, _session);

    /// <summary>Whether the pane is in <paramref name="linked"/> for certain.</summary>
    public bool Holds(string? linked) => linked is not null && Same(linked, _session) && (_submitted is not { } submitted || _at >= submitted);

    /// <summary>
    /// <see cref="Holds(string?)"/>, also by the conversation's own <paramref name="messages"/>: it holds what the user submitted last, a request dated no earlier than that.
    /// One from just before may be what a /clear came after. Antigravity dates by the whole second, and of the second of the Enter only a request written
    /// behind where the transcript ended then counts (<see cref="UserSubmissions.InItsSecond"/>).
    /// </summary>
    /// <param name="off">How far the messages' times may be off from this PC's; null when that is not known, and they then prove nothing.</param>
    public bool Holds(string? linked, IReadOnlyList<TranscriptMessage> messages, TimeSpan? off)
    {
        if (Holds(linked)) return true;
        if (linked is null || !Same(linked, _session) || _submitted is not { } submitted) return false;
        if (off is not { } most || !messages.Any(IsIt)) return false;
        _at = submitted;
        return true;

        // Codex writes the answer to a question of its own as a message that asks for nothing. What an older helper read does not say whose it is.
        bool IsIt(TranscriptMessage message) => message is { Role: "user", Unmarked: false, At: { } at } && (message.IsUserPrompt || _tool == "codex")
            && (at - most >= submitted || _tool == "agy" && UserSubmissions.InItsSecond(submitted, _from, at, message.PromptPosition, DateTimeOffset.MaxValue));
    }

    /// <summary>Whether two ids name the same conversation; two that are not known do. OpenCode tells its ids apart by their case, and the others' are GUIDs.</summary>
    public static bool Same(string? left, string? right) =>
        string.Equals(left, right, OpenCodeSessionIds.IsValid(left ?? "") || OpenCodeSessionIds.IsValid(right ?? "") ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
}
