using Sic.Core.Teams;

namespace Sic.Core.Terminals;

/// <summary>What the user's Enters in one process of a pane sent, as their own keys tell, and where Antigravity's transcript stood at the newest.</summary>
public sealed class UserSubmissions(string tool, Func<TranscriptSource?>? agySource = null)
{
    private readonly DraftLine? _draft = DraftLine.ForTool(tool);

    /// <summary>
    /// Whether a key about to be followed may be the answer to a prompt by its shape and by the line it goes to: it is one such a key is
    /// (<see cref="TerminalInput.MayAnswer"/>), the first in the line, or the Enter after one character. A y in the middle of a sentence is not.
    /// </summary>
    public bool MayAnswer(TerminalInput key) => _draft is not null && key.MayAnswer && _draft.Length <= (key.Enter ? 1 : 0);

    /// <summary>Follows a key, and says what an Enter sent.</summary>
    /// <param name="answers">The program says that it waits for the user: a key that answers a prompt is no text of the line's, and an Enter there sends none.</param>
    public DraftSubmit Feed(TerminalInput key, bool answers = false)
    {
        if (!key.TakesControl || _draft is null) return DraftSubmit.Empty;
        if (answers && (key.Enter || key.MayAnswer))
        {
            if (key.Enter) _draft.Feed(key.Data, enter: true);
            return DraftSubmit.Empty;
        }
        var submitted = _draft.Feed(key.Data, key.Enter);
        // A plain Enter (for example, answering a permission question) belongs to no new line.
        if (key.Enter && submitted != DraftSubmit.Empty) EnteredFrom = tool == "agy" ? AgyPromptPosition.Capture(agySource?.Invoke()) : null;
        return submitted;
    }

    /// <summary>The keys followed since the last line were the answer to a prompt that was only found after them: they are in no line.</summary>
    public void Answered() => _draft?.Feed("\u0003");

    /// <summary>Where Antigravity's transcript ended at the newest Enter that submitted something; null for another agent, and when that is not known.</summary>
    public AgyPromptPosition? EnteredFrom { get; private set; }

    /// <summary>
    /// Whether a prompt dated in the whole second of an Enter is that Enter's, by its place: behind where the transcript ended then, <paramref name="from"/>, or in
    /// one made since. Antigravity rounds down to whole seconds, so the time alone does not tell it from the prompt before.
    /// </summary>
    internal static bool InItsSecond(DateTimeOffset entered, AgyPromptPosition? from, DateTimeOffset stamp, AgyPromptPosition? position, DateTimeOffset now)
    {
        if (stamp.UtcTicks % TimeSpan.TicksPerSecond != 0 || stamp.ToUnixTimeSeconds() != entered.ToUnixTimeSeconds() || position is null) return false;
        if (from is not { } start) return position.CreatedTicks > entered.UtcTicks && position.CreatedTicks <= now.UtcTicks;
        return position.CreatedTicks == start.CreatedTicks && position.Offset >= start.Offset
            && string.Equals(position.Path, start.Path, StringComparison.OrdinalIgnoreCase);
    }
}
