namespace Sic.Core.Teams;

/// <summary>What a look for a lead's conversation is of: once any of it has changed, what the look found is of before that.</summary>
/// <param name="Submitted">When the user last submitted a line in the lead's pane.</param>
/// <param name="Conversation">The one it is in as far as known, and <paramref name="Session"/> its id, which may be given to it later.</param>
/// <param name="Linked">The session its pane is linked to.</param>
public sealed record LeadPlace(DateTimeOffset Submitted, TeamConversation Conversation, string? Session, string? Linked);

/// <summary>
/// The look for the conversation a Codex or Antigravity lead is in since the user's last line there. A lead's calls share the one under way, and one that
/// ends after the lead's place has changed says nothing. Not thread-safe: called from the UI thread only.
/// </summary>
public sealed class LeadLook(TimeProvider? time = null)
{
    /// <summary>How often one look tries: the conversation is written to as the agent takes up what was submitted, a moment after.</summary>
    public const int Tries = 6;
    public static readonly TimeSpan Between = TimeSpan.FromMilliseconds(500);

    /// <summary>How long after a look that found nothing the next is made, for a call that wants it for the lead's tasks alone.</summary>
    public static readonly TimeSpan Pause = TimeSpan.FromSeconds(10);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private (LeadPlace Place, Task<bool?> Look)? _last;
    private (LeadPlace Place, long At)? _nothing;

    /// <summary>Whether the lead's conversation is known: it was looked for, or nothing is to be looked for. False when it was not found.</summary>
    /// <param name="now">The lead's place now; null when there is nothing to look for, as once it was found.</param>
    /// <param name="look">One try; null while it cannot be told.</param>
    /// <param name="found">Takes what was found, once for all who asked, in the place it was looked for in.</param>
    /// <param name="tasksOnly">It is wanted for the lead's tasks alone, and not looked for during <see cref="Pause"/>.</param>
    public async Task<bool> AskAsync(Func<LeadPlace?> now, Func<Task<string?>> look, Action<LeadPlace, string> found, bool tasksOnly)
    {
        while (now() is { } place)
        {
            if (_last is not { Look.IsCompleted: false } last || last.Place != place)
            {
                if (tasksOnly && _nothing is { } nothing && nothing.Place == place && _time.GetElapsedTime(nothing.At) < Pause) return false;
                _last = last = (place, LookAsync(place, now, look, found));
            }
            if (await last.Look.ConfigureAwait(true) is { } known) return known;
        }
        return true;
    }

    /// <summary>Whether it was found; null when the lead's place changed meanwhile.</summary>
    private async Task<bool?> LookAsync(LeadPlace place, Func<LeadPlace?> now, Func<Task<string?>> look, Action<LeadPlace, string> found)
    {
        for (var tries = 0; tries < Tries; tries++)
        {
            if (tries > 0) await Task.Delay(Between, _time).ConfigureAwait(true);
            if (now() != place) return null;
            var session = await look().ConfigureAwait(true);
            if (now() != place) return null;
            if (session is null) continue;
            found(place, session);
            return true;
        }
        _nothing = (place, _time.GetTimestamp());
        return false;
    }
}
