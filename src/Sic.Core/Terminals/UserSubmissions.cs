using Sic.Core.Teams;

namespace Sic.Core.Terminals;

/// <summary>What the user's Enters in one process of a pane sent, as their own keys tell, and where Antigravity's transcript stood at the newest.</summary>
public sealed class UserSubmissions(string tool, Func<TranscriptSource?>? agySource = null)
{
    private readonly DraftLine? _draft = DraftLine.ForTool(tool);

    /// <summary>Follows a key, and says what an Enter sent.</summary>
    public DraftSubmit Feed(TerminalInput key)
    {
        if (!key.TakesControl || _draft is null) return DraftSubmit.Empty;
        var submitted = _draft.Feed(key.Data, key.Enter);
        // A plain Enter (for example, answering a permission question) belongs to no new line.
        if (key.Enter && submitted != DraftSubmit.Empty) EnteredFrom = tool == "agy" ? AgyPromptPosition.Capture(agySource?.Invoke()) : null;
        return submitted;
    }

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
