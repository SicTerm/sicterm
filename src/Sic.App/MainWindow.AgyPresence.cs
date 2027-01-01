using Sic.Core.Agents;
using Sic.Core.Teams;

namespace Sic.App;

/// <summary>What is shown of one launch of an Antigravity lead (<see cref="AgyDisplayPresence"/>), and when it was last looked at. The window's thread alone uses it.</summary>
/// <param name="team">The launch's team record.</param>
/// <param name="stamp">What the lead's rest rests on, as it is now.</param>
internal sealed class AgyPresenceWatch(object team, string tool, Func<AgyDisplayStamp> stamp)
{
    internal object Team => team;
    internal AgyDisplayPresence Rest { get; } = new(tool);
    internal AgyDisplayStamp Stamp => stamp();
    /// <summary>What the transcripts in its folder said of whose they are, kept from one look to the next.</summary>
    internal AgyLeadMarks Marks { get; } = new();
    internal bool Looking { get; set; }
    /// <summary>By <see cref="Environment.TickCount64"/>: when the next look is due, and when its transcript is read again though nothing seems to have changed.</summary>
    internal long LookDue { get; set; }
    internal long ReadDue { get; set; }

    internal PaneState Shown(PaneState state) => state == PaneState.Working ? Rest.Shown(state, stamp()) : state;
}

/// <summary>
/// An Antigravity lead whose reply is done and whose waiting command runs on is shown at rest, though agy reports work for as long as that runs. Looked at with the
/// presence, twice a second at most, and only while it reports work.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>Between two looks; between two reads of a transcript until its reply has settled; and after that, where its end alone is looked at meanwhile. In milliseconds.</summary>
    private const int AgyLookEvery = 400, AgyReadEvery = 1000, AgyReadAtRestEvery = 10_000;

    /// <summary>Called with each read of the pane's presence, before what it shows is read.</summary>
    private void LookAtAgyPresence(SessionPane pane)
    {
        // Its own launch with a waiting command, on this PC: a sub-agent has none, and no other agent has this carrier.
        if (_paneTeams.GetValueOrDefault(pane.Descriptor.Id) is not { LeadId: null, Tool: "agy", Carrier: AgyStandby carrier } team || !pane.IsRunning) { pane.AgyPresence = null; return; }
        if (pane.AgyPresence is not { } watch || !ReferenceEquals(watch.Team, team))
            pane.AgyPresence = watch = new(team, team.Tool, () => new(pane.CurrentStamp, carrier.Conversation, pane.Presence.Reported, pane.Presence.Timing?.WorkingSince, pane.UserInput.Count, team.Wake.InFlight?.Message.Id));
        if (pane.Presence.Reported != ProgramState.Working) { watch.Rest.Forget(); return; }
        if (watch.Looking || Environment.TickCount64 < watch.LookDue) return;
        _ = SeeAgyPresenceAsync(pane, team, carrier, watch);
    }

    private async Task SeeAgyPresenceAsync(SessionPane pane, PaneTeam team, AgyStandby carrier, AgyPresenceWatch watch)
    {
        watch.Looking = true;
        try
        {
            var (stamp, before) = (watch.Stamp, watch.Shown(PaneState.Working));
            var reply = watch.Rest.Reply;
            // Rest that a key or a wake has ended is looked for as at first, not as seldom as while it stood.
            if (reply is null) watch.ReadDue = Math.Min(watch.ReadDue, Environment.TickCount64 + AgyReadEvery);
            var (home, seat) = (pane.Descriptor.HistoryDirectory, StandbyFiles.Seat(_options.DataDirectory, pane.Descriptor.Id));
            // Asked first, as it costs next to nothing: a lead at work has no command that waits, and its transcript need not be read.
            string?[] known = reply is { } last ? [last.Session] : [carrier.Conversation, team.Conversation.SessionId, pane.Descriptor.SessionId];
            var (waits, stands) = await Task.Run(() => (Waits(seat, known), reply is { } seen && AgyWritten(home, seen.Session)?.Length == seen.Turn.End));
            // Launched again or changed meanwhile, nothing more is read for it.
            if (Now() != stamp || !waits) watch.Rest.Forget();
            else
            {
                // The transcript ends where it did: read again only now and then, as the reply settles.
                if (stands && Environment.TickCount64 < watch.ReadDue) return;
                if (reply is not null && !stands)
                {
                    // Something was written behind the reply: shown as reported at once, and read at once.
                    watch.Rest.Forget();
                    watch.ReadDue = 0;
                    Repaint();
                }
                if (Environment.TickCount64 < watch.ReadDue) return;
                await watch.Rest.LookAsync(stamp, Now, FindAsync, ConfirmAsync, () => DateTimeOffset.UtcNow);
            }
            watch.ReadDue = Environment.TickCount64 + (watch.Rest.AtRest ? AgyReadAtRestEvery : AgyReadEvery);
            Repaint();

            // Null once this launch is over.
            AgyDisplayStamp? Now() => ReferenceEquals(pane.AgyPresence, watch) && pane.IsRunning && WakeTeamLive(pane.Descriptor.Id, team, pane) ? watch.Stamp : null;

            // Not as the carrier looks (SeeAgyAsync), which learns the lead's process for its wakes: what is only shown leaves the pane's record as it is.
            Task<AgySeen?> FindAsync()
            {
                var lead = new AgyDisplayLead(pane.Descriptor with { SessionId = team.Conversation.SessionId ?? pane.Descriptor.SessionId }, team.StatusLineAtLaunch ? pane.Descriptor.SessionId : null,
                    _options.DataDirectory, team.LaunchedAt, pane.AgentProcess, team.ProcessReadAt, OtherSessionsOf(pane), team.LeadMark);
                return Task.Run(() => lead.See(watch.Marks));
            }

            // After the transcript was read: what holds the place now did so when the reply was there.
            Task<AgyDisplayLook?> ConfirmAsync(AgySeen now)
            {
                var entered = pane.RunInput.EnteredAt is { } pressed ? DateTimeOffset.UtcNow - TimeProvider.System.GetElapsedTime(pressed) : (DateTimeOffset?)null;
                return Task.Run(() => AgyWritten(home, now.Session) is { } written && written.Length == now.Turn.End
                    ? new AgyDisplayLook(now, Waits(seat, [now.Session]), written.At, entered) : (AgyDisplayLook?)null);
            }

            void Repaint()
            {
                if (watch.Shown(PaneState.Working) == before) return;
                before = watch.Shown(PaneState.Working);
                if (!_closing && ReferenceEquals(pane.AgyPresence, watch) && HostOf(pane) is { } host) RefreshPresence(host);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            watch.Rest.Forget();
            Diagnostics.Log($"presence: whether {pane.Descriptor.Id} rests could not be told: " + exception.Message);
        }
        finally
        {
            watch.Looking = false;
            watch.LookDue = Environment.TickCount64 + AgyLookEvery;
        }

        static bool Waits(string seat, string?[] conversations) => conversations.Distinct(StringComparer.OrdinalIgnoreCase).Any(id => id is { Length: > 0 } && StandbyFiles.Held(seat, id) == true);
    }

    /// <summary>How long a conversation's transcript is and when it was last written, by the open file: its folder may say so later. Null when it cannot be read.</summary>
    private static (long Length, DateTimeOffset At)? AgyWritten(string home, string session)
    {
        try
        {
            using var file = File.OpenHandle(TranscriptTail.AgyTranscript(home, session), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return (RandomAccess.GetLength(file), File.GetLastWriteTimeUtc(file));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }
}
