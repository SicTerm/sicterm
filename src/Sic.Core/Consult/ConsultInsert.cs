using Sic.Core.Teams;

namespace Sic.Core.Consult;

/// <summary>Where the pane that asked is, as far as an answer for its prompt goes.</summary>
public enum ConsultPlace
{
    /// <summary>In the conversation that was asked about.</summary>
    There,
    /// <summary>In another one.</summary>
    Elsewhere,
    /// <summary>It cannot be told.</summary>
    Unknown
}

/// <summary>When an answer may go into the prompt of the pane that asked: only when everything that speaks against it is known not to be so.</summary>
public static class ConsultInsert
{
    /// <summary>Where a pane is that is linked to <paramref name="linked"/> now.</summary>
    /// <param name="asked">Its conversation when it asked; null when it had none.</param>
    /// <param name="known">Whether it is in the linked one for certain (<see cref="PaneProof"/>).</param>
    /// <param name="empty">It began a new conversation, and nothing was submitted in it since (<see cref="PaneProof.IsEmpty"/>).</param>
    public static ConsultPlace Place(string? asked, string? linked, bool known, bool empty) =>
        linked is null ? asked is not null ? ConsultPlace.Elsewhere : empty ? ConsultPlace.There : ConsultPlace.Unknown
        : asked is not null && !PaneProof.Same(asked, linked) ? ConsultPlace.Elsewhere
        : known ? ConsultPlace.There : ConsultPlace.Unknown;

    /// <summary>Whether the agent waits for an answer to a question of its own; null when that cannot be told, which counts as if it did.</summary>
    /// <param name="found">Whether a transcript of its conversation was found.</param>
    /// <param name="shown">Whether that shows a question open; null when it could not be read for certain.</param>
    /// <param name="reports">Whether it reports its state itself: the agents whose transcripts show no question say so that way alone.</param>
    public static bool? Asks(string tool, bool found, bool? shown, bool reports, bool empty) =>
        !TranscriptTail.Asks(tool) ? reports ? false : null
        : found ? shown
        // A new conversation has no transcript until it is asked something. Of any other one, a resumed one untouched since included, none found is none read.
        : empty ? false : null;

    /// <summary>What a transcript on this PC shows of a question; null when it cannot be told.</summary>
    public static bool? Shown(string tool, TranscriptSource source) => TranscriptTail.QuestionKnown(tool, source, null);

    /// <summary>
    /// Whether an agent's question is left to the user to put in its prompt: OpenCode takes none at its launch in a distribution, and nothing tells its prompt from a
    /// sign-in or an empty screen, so SicTerm types nothing there by itself.
    /// </summary>
    public static bool ByHand(string tool, bool onHost) => onHost && tool == "opencode";

    /// <summary>Whether the question may go into the prompt as the user asks for it.</summary>
    /// <param name="consults">The pane still gives this second opinion.</param>
    /// <param name="ready">Its process runs, and its terminal takes text now rather than some time later.</param>
    public static bool TakesQuestion(bool consults, bool ready, bool blocked) => consults && ready && !blocked;

    /// <summary>Why an answer cannot go into the prompt now; null when it can.</summary>
    public static string? Off(bool running, ConsultPlace place, bool blocked, bool? asks) =>
        !running ? "Insert is off: the agent is not running."
        : place == ConsultPlace.Elsewhere ? "Insert is off: the pane is in another conversation now."
        : place == ConsultPlace.Unknown ? "Insert is off: the pane's conversation is not known for certain."
        : blocked || asks == true ? "Insert is off while the agent waits for an answer."
        : asks is null ? "Insert is off: whether the agent waits for an answer is not known."
        : null;
}
