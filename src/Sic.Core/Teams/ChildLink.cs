using Sic.Core.State;

namespace Sic.Core.Teams;

/// <summary>What a look for the session that begins with a sub-agent's first request came to.</summary>
public enum ChildFound
{
    /// <summary>It did not run to its end: a file or a database could not be read. Nothing is known.</summary>
    Unread,
    /// <summary>It ran to its end, and no session begins so.</summary>
    Nothing,
    /// <summary>More than one does, so which is the sub-agent's cannot be told.</summary>
    Several,
    One
}

/// <summary><see cref="ChildFound"/>, and for <see cref="ChildFound.One"/> the session.</summary>
/// <param name="Source">Its transcript, for one on this PC.</param>
public readonly record struct ChildSearch(ChildFound Found, string? Session = null, TranscriptSource? Source = null);

/// <summary>
/// Which conversation a sub-agent's pane goes on with. One whose agent names its session itself (Codex, Antigravity) is known in two ways
/// only: it begins with the sub-agent's first request, or the user chose it with Link. Its record names it from then on, and names none before. A
/// link by the folder and the time is a guess, which another session begun there answers as well, and stays one, after a restart too.
/// </summary>
public static class ChildLink
{
    /// <summary>Whether an agent names its session itself, so that a sub-agent's has to be found.</summary>
    public static bool NamesItself(string tool) => tool is "codex" or "agy";

    /// <summary>Whether the pane is a sub-agent's whose conversation is not known: it is looked for before a resume.</summary>
    public static bool MustSearch(SavedPane pane) => pane.Team is { Problem: null, Child: { SessionId: null, Tool: var tool } } && NamesItself(tool);

    /// <summary>
    /// Whether a new session in the pane is found by its first request, whatever else began in its folder: that several did, which the folder and the time
    /// cannot tell apart, is then nothing that went wrong.
    /// </summary>
    public static bool IsFoundByRequest(SavedPane pane) => pane.Team is { Problem: null, Child.Tool: var tool } && NamesItself(tool);

    /// <summary>Whether the pane's link is a guess.</summary>
    public static bool IsGuess(SavedPane pane) => pane.SessionId is not null && MustSearch(pane);

    /// <summary>
    /// The session a sub-agent is in, for certain: the one its pane is linked to, where the transcript its replies are read from is that one's, or, with no transcript known, where the pane is proved to be in it. Else the
    /// one known to be its own, which its pane is not linked to while another has it, unless the transcript is of yet another. Null when neither is so.
    /// </summary>
    /// <param name="linked">The session its pane is linked to.</param>
    /// <param name="known">The one known to be its own, for an agent that names its session itself.</param>
    /// <param name="proved">Whether the pane is proved to be in a session.</param>
    public static string? CertainSession(string tool, string? linked, string? known, TranscriptSource? transcript, Func<string, bool> proved)
    {
        var read = transcript?.SessionOf(tool);
        if (linked is not null && (transcript is not null ? Same(read, linked) : proved(linked))) return linked;
        return known is not null && (read is null || Same(read, known)) ? known : null;

        static bool Same(string? one, string other) => string.Equals(one, other, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The pane once its session has begun again: that session does not begin with the first request, so no look finds it. While its conversation is not
    /// known the pane counts as one that has saved something: it is not begun a third time as if nothing were lost, and Link says which is its own. Its
    /// record says when that was, for a conversation begun since that may be it (<see cref="ClosedSubAgents"/>).
    /// </summary>
    public static SavedPane BeganAgain(SavedPane pane, DateTimeOffset at) => MustSearch(pane) ? pane with { Unsaved = false, Team = pane.Team! with { Again = new(at) } } : pane;

    /// <summary>Whether a resume can be asked for, with the pane's conversation removed or not: a guess that was removed is not known to be the sub-agent's.</summary>
    public static bool MayResume(SavedPane pane, bool removed) => !removed || IsGuess(pane);

    /// <summary>
    /// The pane as it is resumed: with the conversation its record or <paramref name="search"/> names, which the record names from then on. A pane that
    /// went on to another on purpose keeps that one. One that never saved any, where the look found none either, is returned as it is, to begin again
    /// under the same limits. Whichever it is, no other pane may have it: two agents would go on with it.
    /// </summary>
    /// <param name="search">What the look for its first request came to (<see cref="MustSearch"/>).</param>
    /// <param name="held">Whether another pane has a session, and not by a guess.</param>
    /// <exception cref="TeamRefusal">Which conversation is the sub-agent's is not known, or another pane has it. It can be tried again.</exception>
    public static SavedPane ForResume(SavedPane pane, ChildSearch search, Func<string, bool> held)
    {
        if (pane.Team is not { Problem: null } team) return pane;
        if ((team.Child.SessionId is not null ? pane.SessionId ?? team.Child.SessionId : search.Session) is not { } own)
        {
            if (!MustSearch(pane) || search.Found == ChildFound.Nothing && pane is { SessionId: null, Unsaved: true }) return pane;
            throw Refused(pane, search.Found switch
            {
                ChildFound.Unread => "its agent's history could not be read, so its conversation is not known.",
                ChildFound.Nothing => "no conversation that begins with its first request was found.",
                _ => "its conversation could not be told from another's."
            });
        }
        if (held(own)) throw Refused(pane, "its conversation is open in another pane.");
        return pane.SessionId is not null && team.Child.SessionId is not null ? pane : pane with { SessionId = own, Team = team.Naming(own) };
    }

    private static TeamRefusal Refused(SavedPane pane, string why) => new(TeamRefusal.Unavailable, TeamResume.NameOf(pane) + " was not resumed: " + why);
}
