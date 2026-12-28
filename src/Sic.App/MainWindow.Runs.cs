using Sic.Core.Sessions.Runtime;

namespace Sic.App;

/// <summary>
/// The run a pane named by its saved id is in, for what waits and goes on by that id. A pane's team record is made before its process: a lead's under the
/// run its start is prepared as, a sub-agent's while the pane is in the run before, so a watch begun then goes by its record, and takes the run anew at each look.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>The run <paramref name="paneId"/> is in; null for no such pane.</summary>
    private RunKey? RunOf(string paneId) => PaneById(paneId)?.CurrentRunKey;

    /// <summary>
    /// Whether <paramref name="paneId"/> is in another run than <paramref name="run"/>, which <see cref="RunOf"/> gave: started again since, or opened again as
    /// another pane with that id. Not so for one that has closed, which every caller tells by itself.
    /// </summary>
    private bool Restarted(string paneId, RunKey? run) => PaneById(paneId) is { } pane && !(run is { } its && pane.IsCurrentRun(its));

    /// <summary>
    /// The team record that the end of <paramref name="run"/> is the end of; null when the pane has none, or has one made for a later start. A program's exit can
    /// come once the next launch has its record, whose token, wake and turns are not for it to end.
    /// </summary>
    private PaneTeam? TeamEndedWith(SessionPane pane, RunKey run) =>
        _paneTeams.GetValueOrDefault(pane.Descriptor.Id) is { } team && (team.Run is not { } its || its.EndedBy(run)) ? team : null;

    /// <summary>
    /// A start of <paramref name="pane"/> came to nothing, and no other is under way: what its launch made to wake it goes. One refused before it began leaves no
    /// run reserved either, and the record made for that run is over; it stays the pane's only for what the next launch takes from it (<see cref="LeadArguments"/>).
    /// </summary>
    private void EndUnstarted(SessionPane pane)
    {
        pane.AbandonRun(pane.CurrentRunKey);
        if (_paneTeams.GetValueOrDefault(pane.Descriptor.Id) is not { } team) return;
        team.Carrier?.End();
        if (team is not { LeadId: null, Run: { } its } || its.Generation <= pane.CurrentRunKey.Generation) return;
        team.TokenLifetime.Cancel();
        pane.TeamEnvironment = null;
    }
}
