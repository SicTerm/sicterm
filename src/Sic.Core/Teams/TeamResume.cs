using Sic.Core.Agents;
using Sic.Core.Hosts;
using Sic.Core.State;
using Sic.Core.Terminals;

namespace Sic.Core.Teams;

/// <summary>
/// What a sub-agent's pane is started with again: the options of its first start, whatever Settings has now. Every start of a pane with a
/// team record goes by it, of its conversation or of a new one in its place, for as long as the pane has the record. What cannot be given as
/// it was refuses the start; the agent's own options never take its place.
/// </summary>
/// <param name="Team">The record.</param>
/// <param name="Agent">The agent, its options those it kept as a sub-agent then.</param>
/// <param name="Profile">The profile as it was then.</param>
/// <param name="Effort">The model and effort, chosen by the same rules from the same options.</param>
/// <param name="LeftOut">The names of options that gave it something and are not in Settings any more.</param>
/// <param name="Yolo">It was started under a YOLO profile as SicTerm defines it (<see cref="TeamProfiles.StartsYolo"/>), by its record and by what it is given again, and YOLO mode is on.</param>
/// <remarks>
/// Hooks, the status line, the rule that lets a brief be read, the variables and a distribution's confinement are not saved: whoever starts the
/// agent makes them new, as for a first start.
/// </remarks>
public sealed record TeamResume(SavedTeam Team, AgentDefinition Agent, TeamProfile Profile, SpawnEffort Effort, IReadOnlyList<string> LeftOut, bool Yolo = false)
{
    /// <summary>Whether its start is made only while YOLO mode is on: one under a YOLO profile the user changed too, which has nothing of YOLO's (<see cref="SavedPane.NeedsYolo"/>).</summary>
    private bool NeedsYolo => TeamProfiles.IsYolo(Profile.Id);

    /// <summary>The resume of <paramref name="pane"/>; null for a pane that is no sub-agent's, which starts with the agent's own options.</summary>
    /// <param name="agent">The pane's agent as it is in Settings; null when it is there no more.</param>
    /// <param name="profiles">The profiles as they are in Settings. Of these only an option saved by its mark is taken, and only unchanged.</param>
    /// <param name="layout">All that is open, every workspace of it, the pane among it.</param>
    /// <param name="yolo">YOLO mode is on in Settings. While it is off, a sub-agent started under a YOLO profile, changed by the user or not, is not resumed; it is never given less than its record says and called the same.</param>
    /// <exception cref="TeamRefusal">What it was limited to is not known, or cannot be given again.</exception>
    public static TeamResume? Of(SavedPane pane, AgentDefinition? agent, IEnumerable<TeamProfile> profiles, WorkspaceLayout layout, bool yolo = false)
    {
        if (pane.Team is not { } team) return null;
        if (SavedTeam.ProblemOf(pane, layout) is { } problem) throw Refused(pane, problem);
        if (!yolo && TeamProfiles.IsYolo(team.Start.ProfileId)) throw Refused(pane, "YOLO mode is off in Settings → SicTeams.");
        if (agent is null || agent.Id != pane.AgentId) throw Refused(pane, "Its agent is not in Settings any more.");
        if (agent.ToolId != team.Child.Tool) throw Refused(pane, "Its agent now starts another program.");
        if (agent.RunsOn != team.Child.RunsOn || pane.RunsOn != team.Child.RunsOn) throw Refused(pane, "It was started on " + HostName(team.Child.RunsOn) + ", and its agent or its pane is on another host.");
        if (!SavedTeam.SameFolder(team.Child.Host, team.Child.HistoryDirectory, agent.HistoryDirectory) || !SavedTeam.SameFolder(team.Child.Host, team.Child.HistoryDirectory, pane.HistoryDirectory))
            throw Refused(pane, "Its history folder is not the one it was started with.");
        if (!SavedTeam.SameFolder(team.Child.Host, team.WorkingDirectory, pane.WorkingDirectory)) throw Refused(pane, "Its folder is not the one it was started in.");
        return Guarded(pane, () =>
        {
            var (tool, start) = (agent.ToolId, team.Start);
            string[] now = [.. agent.Arguments, .. profiles.FirstOrDefault(item => item.Id == start.ProfileId)?.Arguments ?? []];
            var leftOut = new List<string>();
            var own = SavedStart.Words(tool, start.Agent, start.Salt, now, leftOut);
            // The agent it was defined for goes with it: on another host its own agent's id says nothing of whether it is a built-in.
            var profile = TeamProfiles.Renamed(new TeamProfile(start.ProfileId, start.ProfileName, agent.Id, SavedStart.Words(tool, start.Profile, start.Salt, now, leftOut), start.PermissionMode, false) { DefinedFor = start.DefinedFor });
            // As its first start would be now: it would run as widely as YOLO, and its header, which goes by the record, would not say so. An option left out above makes it no
            // YOLO profile that it was not.
            var wasYolo = start.StartsYolo(agent.Id, tool);
            TeamLaunch.RefuseChangedYolo(tool, profile, wasYolo);
            // An option kept by its mark says what it gives only now that it is found again.
            if (!start.Allows(tool, [.. own, .. profile.Arguments])) throw new ArgumentException("Its options let it do more without asking than that mode says.");
            // Codex goes back to what its conversation was last set to for whichever of the two is not named.
            if (tool == "codex" && !CodexConfinement.NamesItsLimits([.. own, .. profile.Arguments]))
                throw new ArgumentException("It was started without a sandbox and an approval option of its own, and Codex would take those last set in the conversation.");
            var kept = agent with { Arguments = own };
            return new TeamResume(team, kept, profile, SpawnEffort.Resolve(kept, profile, start.Effort, start.Model), leftOut, yolo && wasYolo && TeamProfiles.StartsYolo(profile, tool));
        });
    }

    /// <summary>Its start on this PC.</summary>
    /// <param name="leadsTo">Where the pane's folder leads now (<see cref="IHostRuntime.Resolve"/>); null when it cannot be opened.</param>
    /// <param name="resumeId">Exactly the conversation to go on with; null for a pane whose agent has saved none.</param>
    /// <param name="newSessionId">The id of a new session, for a tool that is given one.</param>
    /// <param name="made">What SicTerm makes new for a sub-agent of this tool: its hooks, status line, light theme and the rule to read its briefs.</param>
    /// <param name="light">How it is told that its terminal is light; null for a dark one.</param>
    /// <exception cref="TeamRefusal">It cannot be started with these options.</exception>
    public TerminalLaunchRequest OnWindows(SavedPane pane, string? leadsTo, string powerShell, string? resumeId, string? newSessionId = null, IReadOnlyList<string>? made = null, bool loadProfile = true, LightLaunch? light = null) => Guarded(pane, () =>
    {
        CheckFolder(leadsTo);
        TeamLaunch.RefuseCustomClaudeSettings(Agent.ToolId, Agent.Arguments, Profile.Arguments);
        return AgentLaunchBuilder.Build(powerShell, Agent, pane.WorkingDirectory, resumeId, newSessionId, loadProfile, [.. Profile.Arguments, .. made ?? []], follower: true, effort: Effort, restoring: true, light: light, yolo: Yolo) with { NeedsYolo = NeedsYolo };
    });

    private void CheckFolder(string? leadsTo)
    {
        if (leadsTo is null) throw new ArgumentException("Its folder cannot be opened.");
        if (!SavedTeam.SameFolder(Team.Child.Host, Team.ResolvedDirectory, leadsTo)) throw new ArgumentException("Its folder leads elsewhere than when it was started.");
    }

    /// <summary>Looks in its distribution for what <see cref="OnLinux"/> needs, as before a first start: where its folder leads, and by a trial there that its sandbox holds.</summary>
    /// <param name="drives">Where Windows' drives are in the distribution (<see cref="SavedWslHost.Drives"/>).</param>
    /// <exception cref="TeamRefusal">It cannot be a sub-agent there with these options, or that could not be shown.</exception>
    public async Task<HostResume> PrepareAsync(SavedPane pane, TeamHost host, string? drives, CancellationToken cancellationToken = default)
    {
        var key = HostPath.KeyOf(host.Host, pane.WorkingDirectory);
        string? leadsTo;
        try { leadsTo = (await host.LookAsync(key, [key], cancellationToken).ConfigureAwait(false)).Resolve(HostPath.NormalizePosix(pane.WorkingDirectory) ?? ""); }
        catch (TeamRefusal refusal) { throw Refused(pane, refusal); }
        var options = ForHost(pane, leadsTo);
        try { return new(options, await host.CheckAsync(options, pane.Id, leadsTo!, drives, cancellationToken).ConfigureAwait(false), leadsTo!); }
        catch (TeamRefusal refusal) { throw Refused(pane, refusal); }
    }

    /// <summary>Its options for the distribution it runs in, for the trial of its sandbox there and then for <see cref="OnLinux"/>.</summary>
    /// <param name="leadsTo">Where the pane's folder leads there now (<see cref="HostFolders.Resolve"/>); null when it cannot be opened. The launch is told the same (<see cref="Bridges.LaunchDescriptor.RealFolder"/>), and starts nothing once that changes.</param>
    /// <exception cref="TeamRefusal">It cannot be a sub-agent there with these options, or in that folder.</exception>
    public HostChildOptions ForHost(SavedPane pane, string? leadsTo) => Guarded(pane, () =>
    {
        CheckFolder(leadsTo);
        // There is a resume of a YOLO profile's, changed or not, only while YOLO mode is on (Of).
        return HostChildOptions.Check(Agent, Profile, yolo: TeamProfiles.IsYolo(Profile.Id));
    });

    /// <summary>Its start in its distribution, once the trial has held.</summary>
    /// <param name="options"><see cref="ForHost"/>'s.</param>
    /// <param name="briefs">The folder the panes' briefs are in there, as the trial found it (<see cref="HostPlace.Briefs"/>).</param>
    /// <exception cref="TeamRefusal">It cannot be started with these options.</exception>
    public LinuxLaunchPlan OnLinux(SavedPane pane, SavedWslHost on, HostChildOptions options, string briefs, string? resumeId, string? newSessionId = null, string? statusLinePane = null) => Guarded(pane, () =>
        LinuxLaunchPlan.Create(options.Agent, on, pane.WorkingDirectory, resumeId, newSessionId, options.For(briefs, pane.Id), effort: Effort, statusLinePane: statusLinePane,
            briefs: options.BriefsOf(briefs, pane.Id), follower: true, restoring: true, yolo: Yolo) with { NeedsYolo = NeedsYolo });

    /// <summary>The refusal of a resume, as the pane shows it.</summary>
    public static TeamRefusal Refused(SavedPane pane, string reason)
    {
        var mode = pane.Team is { Problem: null, Start.PermissionMode.Length: > 0 } known ? "its permission mode (" + known.Start.ModeShown(pane.AgentId) + ")" : "its permission mode";
        return new(TeamRefusal.ToolUnsupported, NameOf(pane) + " was not resumed: " + mode + " could not be applied. " + reason);
    }

    /// <summary>What a refusal calls the pane's sub-agent.</summary>
    internal static string NameOf(SavedPane pane) => pane.Team is { Problem: null, Role.Length: > 0 } team ? team.Role : pane.CustomTitle ?? pane.Title;

    private static T Guarded<T>(SavedPane pane, Func<T> make)
    {
        try { return make(); }
        catch (Exception exception) when (exception is ArgumentException or InvalidDataException or InvalidOperationException or TeamRefusal)
        {
            throw Refused(pane, exception);
        }
    }

    // The start's own refusals end by saying that nothing was started, which this one begins with.
    private static TeamRefusal Refused(SavedPane pane, Exception why) => Refused(pane, why.Message.Replace(" No sub-agent was started.", "", StringComparison.Ordinal));

    private static string HostName(HostTarget host) => host.IsLocal ? "this PC" : host.Name!;
}

/// <summary>What a sub-agent's resume in a distribution goes on with, once its sandbox was shown to hold there.</summary>
/// <param name="Briefs">The folder the panes' brief folders are in.</param>
/// <param name="Folder">Where its folder leads, which it still has to as the agent is started.</param>
public sealed record HostResume(HostChildOptions Options, string Briefs, string Folder);
