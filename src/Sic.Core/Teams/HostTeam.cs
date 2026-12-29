using Sic.Core.Agents;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.Sessions;

namespace Sic.Core.Teams;

/// <summary>Where a sub-agent is to run, from what its lead asked for. The host a lead names is taken as named or refused: no other agent is put in its place.</summary>
public static class SpawnTarget
{
    /// <summary>
    /// The host named, else the one the profile's own agent is on, else the lead's. Only whether it can be named at all is judged here; that it
    /// is turned on, its folder and the rest are <see cref="TeamPolicy"/>'s.
    /// </summary>
    /// <param name="named">The host as the lead gave it, in <see cref="HostTarget"/>'s words; null when it gave none.</param>
    /// <exception cref="TeamRefusal">It names no host, one that cannot have sub-agents, or another than the profile's agent is on.</exception>
    public static HostTarget Of(string? named, string? profileId, HostTarget lead, IEnumerable<TeamProfile> profiles, IReadOnlyList<AgentDefinition> agents)
    {
        var profile = profiles.FirstOrDefault(item => item.Id == profileId);
        var bound = agents.FirstOrDefault(agent => agent.Id == profile?.Agent)?.Host;
        var target = bound ?? lead;
        if (named is not null)
        {
            if (!HostTarget.TryParse(named, out var asked)) throw new TeamRefusal(TeamRefusal.BadRequest, "The host is local, or a WSL distribution as wsl:<name>.");
            if (bound is not null && bound != asked) throw new TeamRefusal(TeamRefusal.BadRequest, profile!.Name + "'s agent is on " + bound + ", not on " + asked + ".");
            target = asked;
        }
        if (target.Kind == HostKind.Ssh) throw new TeamRefusal(TeamRefusal.HostNotAllowed, "Sub-agents on SSH hosts are not available.");
        return target;
    }

    /// <summary>
    /// Refuses a profile that has no agent on <paramref name="target"/>, saying why. It is asked where the profiles there
    /// (<see cref="TeamProfiles.On"/>) leave it out; one of no profile at all is left to <see cref="TeamPolicy.Spawn"/>.
    /// </summary>
    public static void CheckProfile(HostTarget target, string? profileId, IEnumerable<TeamProfile> profiles, IReadOnlyList<AgentDefinition> agents)
    {
        var all = profiles.ToList();
        if (all.FirstOrDefault(item => item.Id == profileId) is not { } profile || TeamProfiles.On(target, all, agents).Any(item => item.Id == profileId)) return;
        var agent = agents.FirstOrDefault(item => item.Id == profile.Agent);
        var name = agent?.Name ?? profile.Agent;
        if (target.IsLocal) throw new TeamRefusal(TeamRefusal.BadRequest, profile.Name + "'s agent is on " + agent!.RunsOn + ", not on " + target + ".");
        var tool = agent?.ToolId ?? profile.Agent;
        if (!TeamProfiles.HostTools.Contains(tool)) throw new TeamRefusal(TeamRefusal.ToolUnsupported, name + " cannot be a sub-agent in WSL yet. Claude Code and Codex can.");
        throw agents.Any(item => item.RunsOn == target && item.ToolId == tool)
            ? new TeamRefusal(TeamRefusal.BadRequest, profile.Name + " starts " + name + " on " + (agent?.RunsOn ?? HostTarget.Local) + " alone. A built-in profile starts the agent on " + target + ".")
            : new TeamRefusal(TeamRefusal.AgentOff, name + " was not found on " + target + ".");
    }

    /// <summary>
    /// The folders a sub-agent may open in or under: on its lead's own host the lead's folder and the one listed that holds it, and on another
    /// the folders listed for that host alone.
    /// </summary>
    public static List<string> Roots(HostTarget target, HostTarget lead, string leadFolder, string? leadRoot, IEnumerable<string> listed) => target == lead
        ? leadRoot is null ? [leadFolder] : [leadFolder, leadRoot]
        : [.. listed.Where(folder => target.IsLocal ? !HostPath.NamesHost(folder) : HostPath.TryParseHostKey(folder, out var there) && there.Host == target)];

    /// <summary>The nearest of <paramref name="roots"/> that holds <paramref name="folder"/> by name, as its host writes it; null for a folder on this PC, or none.</summary>
    public static string? RootOf(string folder, IEnumerable<string> roots) => !HostPath.TryParseHostKey(folder, out var wanted) ? null
        : roots.Select(root => HostPath.TryParseHostKey(root, out var held) && held.Holds(wanted) ? held.Path : null).OfType<string>().MaxBy(path => path.Length);

    /// <summary>
    /// The folder of a sub-agent on <paramref name="target"/>, as folders are compared across hosts. One on another host than its lead's has to
    /// be named: a folder is never matched to one on another host by its name.
    /// </summary>
    public static string Folder(string? named, HostTarget target, HostTarget lead, string leadFolder)
    {
        if (named is { Length: > 0 })
            return HostPath.TryParseHostKey(named, out var key) ? key.Host == target ? key.Key : "" : target.IsLocal && !lead.IsLocal ? "" : HostPath.KeyOf(target, named);
        return target == lead ? leadFolder : throw new TeamRefusal(TeamRefusal.FolderNotAllowed, "A sub-agent on " + target + " needs its folder there, in or under one added to SicTerm for " + target + ".");
    }
}

/// <summary>A sub-agent's options on another host, checked as they will be started and before anything of the host is asked.</summary>
/// <param name="Agent">The agent, of its own options only those a sub-agent keeps.</param>
/// <param name="Profile">The profile's options, less those SicTerm gives in another form there.</param>
/// <param name="Mode">Codex's sandbox (<see cref="CodexConfinement"/>); null for Claude Code, and for Codex with none (<see cref="Unconfined"/>).</param>
public sealed record HostChildOptions(AgentDefinition Agent, string[] Profile, string? Mode)
{
    /// <summary>Codex · YOLO, which is started with no sandbox at all.</summary>
    public bool Unconfined { get; private init; }

    /// <param name="yolo">YOLO mode is on. Only then is a YOLO profile started, and only SicTerm's own for Codex, unchanged (<see cref="TeamProfiles.StartsYolo"/>), is started outside <see cref="CodexConfinement"/>.</param>
    /// <exception cref="TeamRefusal">The agent cannot be a sub-agent there, or not with these options.</exception>
    public static HostChildOptions Check(AgentDefinition agent, TeamProfile profile, ICollection<string>? ignored = null, bool yolo = false)
    {
        if (!yolo && TeamProfiles.IsYolo(profile.Id)) throw new TeamRefusal(TeamRefusal.YoloOff, YoloLaunch.OffText);
        if (!TeamProfiles.HostTools.Contains(agent.ToolId)) throw new TeamRefusal(TeamRefusal.ToolUnsupported, agent.Name + " cannot be a sub-agent in WSL yet. Claude Code and Codex can.");
        TeamLaunch.RefuseCustomClaudeSettings(agent.ToolId, agent.Arguments, profile.Arguments);
        TeamLaunch.RefuseChangedYolo(agent.ToolId, profile);
        // As they are in Settings: what a sub-agent is not given is refused here too, where it says that the agent is to ask another.
        if (agent.ToolId == "codex") CodexConfinement.RefuseReviewer(agent.Arguments);
        var own = TeamLaunch.CheckFollowerOptions(agent.ToolId, agent.Arguments, profile.Arguments, ignored, agent.Host);
        if (agent.ToolId != "codex") return new(agent with { Arguments = own }, [.. profile.Arguments], null);
        if (TeamProfiles.StartsYolo(profile, "codex")) return new(agent with { Arguments = own }, [.. profile.Arguments], null) { Unconfined = true };
        var (mode, kept, asked) = CodexConfinement.Take(own, profile.Arguments);
        return new(agent with { Arguments = kept }, asked, mode);
    }

    /// <summary>The folders Claude Code's options give it beside its own, as they are written there.</summary>
    internal static IReadOnlyList<string> AddedFolders(IReadOnlyList<string> arguments)
    {
        var added = new List<string>();
        for (var i = 0; i < arguments.Count; i++)
        {
            var parts = arguments[i].Split('=', 2);
            if (!parts[0].Equals("--add-dir", StringComparison.OrdinalIgnoreCase)) continue;
            if (parts.Length == 2) added.Add(parts[1]);
            // It takes every word up to the next option.
            while (i + 1 < arguments.Count && !arguments[i + 1].StartsWith('-')) added.Add(arguments[++i]);
        }
        return added;
    }

    /// <summary>What a trial is told of the options, so that it is of the sub-agent that will start (<see cref="SandboxAsk"/>).</summary>
    internal SandboxAsk Ask(string pane, string folder, string? drives)
    {
        string[] given = [.. Agent.Arguments, .. Profile];
        return new(pane, Agent.ToolId, Agent.Executable, HostPath.NormalizePosix(Agent.HistoryDirectory) ?? "", folder, Unconfined ? CodexConfinement.Unconfined : Mode, drives)
        {
            Options = Agent.ToolId == "codex" ? CodexConfinement.ForTrial(given) : null,
            Added = Agent.ToolId == "claude" && AddedFolders(given) is { Count: > 0 } added ? added : null
        };
    }

    /// <summary>The profile's options as the sub-agent of <paramref name="pane"/> is started with them.</summary>
    /// <param name="briefs">The folder the panes' brief folders are in there (<see cref="TeamHost.CheckAsync"/>).</param>
    public IReadOnlyList<string> For(string briefs, string pane) => Mode is null ? Profile : [.. Profile, .. CodexConfinement.Options(Mode, briefs, pane)];

    /// <summary>The folder of the pane's briefs, for an agent that is told in its own options to read there (<see cref="LinuxLaunchPlan.Briefs"/>); null for Codex, which <see cref="For"/> tells.</summary>
    public string? BriefsOf(string briefs, string pane) => Agent.ToolId == "claude" ? LinuxTaskFiles.FolderOf(briefs, pane) : null;
}

/// <summary>Folders of a host as they were found in one look, for <see cref="TeamPolicy"/>. What was not looked at is not known.</summary>
public sealed class HostFolders : IHostRuntime
{
    private readonly IReadOnlyDictionary<string, HostFolderFact>? _found;

    private HostFolders(HostTarget host, IReadOnlyDictionary<string, HostFolderFact>? found) => (Host, _found) = (host, found);

    public HostTarget Host { get; }

    /// <summary>Folders by their names alone, for the look before the host is asked anything: each is taken to be there and no link.</summary>
    public static HostFolders ByName(HostTarget host) => new(host, null);

    internal static HostFolders Of(HostTarget host, IEnumerable<HostFolderFact> found) => new(host, found.DistinctBy(fact => fact.Path).ToDictionary(fact => fact.Path, StringComparer.Ordinal));

    public string? FullPath(string? path) => HostPath.NormalizePosix(path);

    public HostFolder Look(string path) => _found is null ? HostFolder.Found : _found.GetValueOrDefault(path)?.Found switch
    {
        BridgeStat.Folder => HostFolder.Found,
        BridgeStat.Missing => HostFolder.Missing,
        _ => HostFolder.Unavailable
    };

    public string? Resolve(string path) => _found is null ? path : _found.GetValueOrDefault(path) is { Found: BridgeStat.Folder, Resolved: { } resolved } ? HostPath.NormalizePosix(resolved) : null;

    public string UserHome => throw new NotSupportedException();
    public string TempFolder => throw new NotSupportedException();
}

/// <summary>What a sub-agent on another host is started in, once it was shown to hold there.</summary>
/// <param name="Briefs">The folder the panes' brief folders are in.</param>
/// <param name="Folder">The folder itself, no link on the way to it, which it still has to be as the agent is started.</param>
/// <param name="Worktree">The worktree the folder is in, where one was made for it.</param>
public sealed record HostPlace(string Briefs, string Folder, TeamWorktree? Worktree);

/// <summary>
/// What SicTerm does on another host for the sub-agents there (<see cref="HostWork"/>), over the bridge there is. Nothing here makes a bridge or
/// starts a host, and an answer is taken only when it is what was asked for, whatever else it says.
/// </summary>
/// <param name="clock">How far the host's clock is from this PC's now (<see cref="HostBridgeManager.ClockSampleAsync"/>); null when that cannot be told.</param>
public sealed class TeamHost(IHostStreams hosts, HostTarget host, Func<CancellationToken, Task<BridgeClockSample?>> clock)
{
    /// <summary>The most folders of one look.</summary>
    private const int MostFolders = 32;

    /// <summary>How long a short answer may take, and one that git or a trial of the agent's sandbox is behind.</summary>
    internal TimeSpan AnswerLimit { get; init; } = TimeSpan.FromSeconds(20);
    internal TimeSpan WorkLimit { get; init; } = TimeSpan.FromSeconds(90);

    public HostTarget Host => host;

    /// <summary>The folder and the roots as the host has them now, with every folder between, so that a missing one can be told from one that cannot be opened.</summary>
    public async Task<HostFolders> LookAsync(string folderKey, IEnumerable<string> rootKeys, CancellationToken cancellationToken = default)
    {
        if (!HostPath.TryParseHostKey(folderKey, out var folder) || folder.Host != host) return HostFolders.Of(host, []);
        var roots = rootKeys.Select(key => HostPath.TryParseHostKey(key, out var root) && root.Host == host && root.Holds(folder) ? root.Path : null).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        if (roots.Count == 0) return HostFolders.Of(host, []);
        var paths = new List<string> { folder.Path };
        paths.AddRange(roots);
        var nearest = roots.Min(root => root.Length);
        for (var path = folder.Path; path.LastIndexOf('/') is > 0 and var cut && cut >= nearest;) paths.Add(path = path[..cut]);
        var asked = paths.Distinct(StringComparer.Ordinal).Take(MostFolders).ToList();
        var found = (await AskAsync(new() { Folders = asked }, AnswerLimit, cancellationToken).ConfigureAwait(false)).Folders;
        return HostFolders.Of(host, (found ?? throw Unexpected()).Where(fact => fact is not null && asked.Contains(fact.Path)));
    }

    /// <summary>
    /// Makes what a sub-agent is started in, and shows by a trial in that very folder that the agent holds there: a worktree has the settings of the
    /// commit it was made from, which need not be those of the folder it was made of. A worktree of a start that is refused goes again.
    /// </summary>
    /// <param name="folder">The folder as it was allowed, and <paramref name="resolved"/> where it led then.</param>
    /// <param name="role">For a worktree, whose it is; null to start in the folder itself.</param>
    /// <param name="kept">Told of a worktree that was made and stays although the start failed, with why: nobody else knows of it.</param>
    /// <exception cref="TeamRefusal">It cannot be made, or the agent does not hold there.</exception>
    public async Task<HostPlace> PrepareAsync(HostChildOptions options, string pane, string folder, string resolved, string? role, string? summary, string? drives, Action<TeamWorktree, string>? kept = null, CancellationToken cancellationToken = default)
    {
        var worktree = role is null ? null : await CreateWorktreeAsync(folder, resolved, role, summary, kept, cancellationToken).ConfigureAwait(false);
        try
        {
            var final = worktree?.WorkingDirectory ?? resolved;
            return new(await CheckAsync(options, pane, final, drives, cancellationToken).ConfigureAwait(false), final, worktree);
        }
        catch
        {
            if (worktree is not null && await DropWorktreeAsync(worktree, CancellationToken.None).ConfigureAwait(false) is { Removed: false } left) kept?.Invoke(worktree, left.Reason);
            throw;
        }
    }

    /// <summary>Shows, by a trial there, that the agent holds what SicTerm needs of a sub-agent; the folder the panes' brief folders are in.</summary>
    /// <param name="folder">The folder it is started in, no link on the way to it.</param>
    /// <exception cref="TeamRefusal">It does not, or it could not be shown.</exception>
    public async Task<string> CheckAsync(HostChildOptions options, string pane, string folder, string? drives, CancellationToken cancellationToken = default)
    {
        var answer = await AskAsync(new() { Sandbox = options.Ask(pane, folder, drives) }, WorkLimit, cancellationToken).ConfigureAwait(false);
        return answer.Briefs is { } briefs && BridgeProtocol.IsStatPath(briefs) && briefs.EndsWith("/" + HostWork.StateFolder + "/" + HostWork.BriefsFolder, StringComparison.Ordinal) ? briefs : throw Unexpected();
    }

    /// <summary>Writes a brief in the pane's own folder there, and returns it with the line that points the sub-agent at it (<see cref="TaskFiles.Write"/>).</summary>
    /// <param name="tool">The sub-agent's tool: Codex is given the path through its pane's link (<see cref="LinuxTaskFiles.PathOf"/>), which is then the brief's path wherever it is asked for.</param>
    public async Task<TaskFile> WriteBriefAsync(string pane, string tool, string from, string role, string text, string? nonce = null, TeamVoice? voice = null, bool followUp = false, string? summary = null, string? rules = null, CancellationToken cancellationToken = default)
    {
        nonce ??= TeamIds.NewNonce();
        var linked = tool == "codex";
        var (name, body, ask) = TaskFiles.Compose(from, role, text, nonce, voice, followUp, summary, rules);
        // The first pointer is on the agent's command line, which every user there can read: neither it nor the file's name says what the task is.
        if (!followUp) (name, ask) = (TaskFiles.FileName(role, null, nonce), "");
        var written = await WriteFileAsync(pane, name, body, linked, cancellationToken).ConfigureAwait(false);
        return new(written, nonce, TaskFiles.Pointer(written, from, role, ask, followUp));
    }

    /// <summary>Writes a file as it is to stand in the pane's own folder there; its path, as the agent is given it.</summary>
    /// <param name="linked">For Codex: the path goes through the pane's link (<see cref="LinuxTaskFiles.PathOf"/>).</param>
    internal async Task<string> WriteFileAsync(string pane, string name, string body, bool linked, CancellationToken cancellationToken = default)
    {
        var written = (await AskAsync(new() { Brief = new(pane, name, body, linked) }, AnswerLimit, cancellationToken).ConfigureAwait(false)).Brief;
        return BridgeProtocol.IsStatPath(written) && written!.EndsWith("/" + HostWork.StateFolder + "/" + LinuxTaskFiles.PathOf(pane, name, linked), StringComparison.Ordinal) ? written : throw Unexpected();
    }

    /// <summary>Removes the briefs of a pane that never ran. Of no matter when it cannot be: they go by their age.</summary>
    public Task DropBriefsAsync(string pane) => QuietlyAsync(new() { DropBriefs = pane });

    /// <summary>Removes old briefs, but for those of <paramref name="active"/> panes.</summary>
    public Task PruneBriefsAsync(IEnumerable<string> active) => QuietlyAsync(new() { PruneBriefs = [.. active] });

    private async Task QuietlyAsync(HostAsk ask)
    {
        try { await AskAsync(ask, AnswerLimit, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception exception) when (exception is TeamRefusal or IOException) { }
    }

    /// <summary>Makes a worktree there of the repository <paramref name="folder"/> is in (<see cref="TeamWorktrees.Create(string, string, TeamWorktrees.Place, string?, string?)"/>), while it still leads to <paramref name="resolved"/>.</summary>
    /// <param name="kept">Told of a worktree that was made and stays although this is refused, with why.</param>
    public async Task<TeamWorktree> CreateWorktreeAsync(string folder, string resolved, string role, string? summary, Action<TeamWorktree, string>? kept = null, CancellationToken cancellationToken = default)
    {
        var made = (await AskAsync(new() { Worktree = new(folder, resolved, role, summary) }, WorkLimit, cancellationToken, refused =>
        {
            if (refused is { Worktree: { } left, Dropped: { Removed: false, Reason: { } why } } && IsMade(left)) kept?.Invoke(left, HostText.Line(why));
        }).ConfigureAwait(false)).Worktree;
        return made is not null && IsMade(made) ? made : throw Unexpected();
    }

    private bool IsMade(TeamWorktree made) =>
        !(!BridgeProtocol.IsStatPath(made.RepoRoot) || !BridgeProtocol.IsStatPath(made.WorktreePath) || !BridgeProtocol.IsStatPath(made.WorkingDirectory) || !TeamWorktrees.IsSafeBranchName(made.Branch)
            || !made.WorktreePath.Contains("/" + HostWork.StateFolder + "/" + HostWork.WorktreesFolder + "/", StringComparison.Ordinal)
            || made.WorkingDirectory != made.WorktreePath && !TeamWorktrees.IsUnderRoot(made.WorkingDirectory, made.WorktreePath, host));

    /// <summary>Removes a worktree there when nothing in it would be lost. One the host cannot be asked about now is kept.</summary>
    public async Task<WorktreeCleanupResult> DropWorktreeAsync(TeamWorktree worktree, CancellationToken cancellationToken = default)
    {
        try
        {
            return (await AskAsync(new() { DropWorktree = worktree }, WorkLimit, cancellationToken).ConfigureAwait(false)).Dropped is { Reason: { } why } dropped
                ? dropped with { Reason = HostText.Line(why) } : new(false, "Kept worktree: it could not be checked on " + host + ".");
        }
        catch (Exception exception) when (exception is TeamRefusal or IOException) { return new(false, "Kept worktree: it could not be checked on " + host + " now."); }
    }

    /// <summary>The reads of one sub-agent's transcript there.</summary>
    /// <param name="who">The sub-agent as it is known now, its start by this PC's clock (<see cref="ChildAsk.Launched"/>).</param>
    /// <param name="found">Told where the transcript was found.</param>
    public IChildReads ReadsOf(ChildAsk who, Action<string>? found = null) => new HostChildReads(this, who, found);

    /// <summary>The Codex session there that began with the first brief of <paramref name="team"/>'s pane, as <see cref="TranscriptTail.FindChildSession"/> finds one on this PC.</summary>
    /// <param name="history">The agent's history home there.</param>
    /// <exception cref="IOException">It could not be looked for now: nothing is known of it.</exception>
    public async Task<ChildSearch> FindSessionAsync(SavedTeam team, string history, CancellationToken cancellationToken = default)
    {
        if (team.Child.Tool != "codex") return default;
        if (await clock(cancellationToken).ConfigureAwait(false) is not { } sample) throw new HostUnavailableException(host + "'s clock could not be read.");
        var reply = await ReadAsync(new(ChildAsk.Find, team.Child.Tool, history, Launched: new HostTimes(sample).NoLater(team.StartedAt)) { Pane = team.PaneId, Nonce = team.Nonce }, cancellationToken).ConfigureAwait(false);
        return new(reply.Found ?? ChildFound.Unread, reply is { Found: ChildFound.One, Path: { } path } ? CodexSessionIndex.SessionIdOf(path) : null);
    }

    /// <summary>What the first request of a Codex session there carries, as <see cref="TranscriptTail.FirstMarker"/> reads it on this PC.</summary>
    /// <param name="history">The agent's history home there.</param>
    /// <exception cref="OldHelperException">The helper there does not know the question.</exception>
    /// <exception cref="IOException">It could not be asked for now.</exception>
    public async Task<(bool Read, string? Marker)> FirstMarkerAsync(string history, string session, CancellationToken cancellationToken = default)
    {
        try { return await ReadAsync(new(ChildAsk.First, "codex", history, session), cancellationToken).ConfigureAwait(false) is { Read: true, Marker: var marker } ? (true, marker is not null && SavedTeam.IsMarker(marker) ? marker : null) : default; }
        catch (HostUnavailableException exception) when (exception.Message.Contains(ChildAsk.NotAsked, StringComparison.Ordinal)) { throw new OldHelperException(host, exception); }
    }

    /// <summary>
    /// When Claude Code ran a Stop hook there that nothing has followed (<see cref="TranscriptTail.StopHookRan"/>), for one whose report was lost
    /// with the bridge: by this PC's clock, and as such a report's own time is told (<see cref="HostHookTime"/>). Null when there is none, or it cannot be told.
    /// </summary>
    /// <param name="who">The sub-agent, its start by this PC's clock.</param>
    public async Task<DateTimeOffset?> StopHookRanAsync(ChildAsk who, CancellationToken cancellationToken = default)
    {
        try
        {
            if (who is not { Tool: "claude", Launched: { } launched } || await clock(cancellationToken).ConfigureAwait(false) is not { } sample) return null;
            var reply = await ReadAsync(who with { Operation = ChildAsk.Stop, Launched = new HostTimes(sample).NoLater(launched) }, cancellationToken).ConfigureAwait(false);
            return reply.StoppedAt is { } ran ? HostHookTime.Earliest(ran, sample, launched, DateTimeOffset.UtcNow) : null;
        }
        catch (IOException) { return null; }
    }

    // ---- asking ----

    // What the host may refuse with. Anything else it says of itself is only that it could not be done.
    private static readonly HashSet<string> Reasons = new(StringComparer.Ordinal) { TeamRefusal.BadRequest, TeamRefusal.FolderNotAllowed, TeamRefusal.ToolUnsupported, TeamRefusal.Unavailable };

    private async Task<HostReply> AskAsync(HostAsk ask, TimeSpan limit, CancellationToken cancellationToken, Action<HostReply>? refused = null)
    {
        HostReply reply;
        try { reply = await HostExchange.AskAsync<HostAsk, HostReply>(hosts, host, BridgeKind.Host, ask, limit, cancellationToken).ConfigureAwait(false); }
        catch (HostUnavailableException exception) { throw new TeamRefusal(TeamRefusal.Unavailable, exception.Message); }
        if (reply.Problem is not null) refused?.Invoke(reply);
        if (reply.Problem is { } problem) throw new TeamRefusal(reply.Reason is { } reason && Reasons.Contains(reason) ? reason : TeamRefusal.Unavailable, HostText.Line(problem, 1000));
        return reply;
    }

    private TeamRefusal Unexpected() => new(TeamRefusal.Unavailable, host + " did not answer as SicTerm's helper does.");

    /// <exception cref="IOException">It could not be read now: nothing is known of the transcript.</exception>
    private async Task<ChildReply> ReadAsync(ChildAsk ask, CancellationToken cancellationToken)
    {
        try { return (await AskAsync(new() { Child = ask }, AnswerLimit, cancellationToken).ConfigureAwait(false)).Child ?? throw Unexpected(); }
        catch (TeamRefusal refusal) { throw new HostUnavailableException(refusal.Message); }
    }

    private sealed class HostChildReads(TeamHost owner, ChildAsk who, Action<string>? found) : IChildReads
    {
        private string? _path = who.Path;

        private async Task<(ChildReply Reply, HostTimes Times)> AskAsync(string operation, Func<ChildAsk, HostTimes, ChildAsk>? with, CancellationToken cancellationToken)
        {
            // Without the clocks' difference no time can be asked for or read, and Codex's rollout is found by when it was begun.
            var sample = await clockOf(cancellationToken).ConfigureAwait(false);
            if (sample is not { } known) throw new HostUnavailableException(owner.Host + "'s clock could not be read.");
            var times = new HostTimes(known);
            var ask = who with { Operation = operation, Path = _path, Launched = who.Launched is { } launched ? times.NoLater(launched) : null };
            var reply = await owner.ReadAsync(with is null ? ask : with(ask, times), cancellationToken).ConfigureAwait(false);
            if (reply.Path is { } path && HostPath.NormalizePosix(path) == path && path != _path) found?.Invoke(_path = path);
            return (reply, times);
        }

        private readonly Func<CancellationToken, Task<BridgeClockSample?>> clockOf = owner.Clock;

        public async Task<ChildStand?> StandsAsync(CancellationToken cancellationToken) =>
            await AskAsync(ChildAsk.Stands, null, cancellationToken).ConfigureAwait(false) is { Reply: { Path: not null } reply } ? new(reply.Position, reply.Stamp) : null;

        public async Task<MarkedTurn?> MarkedAsync(TurnExpectation expect, CancellationToken cancellationToken)
        {
            var (reply, times) = await AskAsync(ChildAsk.Marked, (ask, _) => ask with { Expect = expect }, cancellationToken).ConfigureAwait(false);
            return Local(reply.Marked, times);
        }

        public async Task<HandBackRead?> TakeoverAsync(ChildTurns turns, TurnExpectation expect, CancellationToken cancellationToken)
        {
            var (reply, times) = await AskAsync(ChildAsk.Takeover, (ask, times) => ask with
            {
                // A record counts as an Enter's only when it is certain to be no older, whichever way the clocks' difference is off.
                Expect = expect, Submitted = [.. turns.Submitted().Select(line => new SubmittedLine(times.NoEarlier(line.Start), times.NoEarlier(line.Sent), line.Queued, line.Until is { } until ? times.NoLater(until) : null))]
            }, cancellationToken).ConfigureAwait(false);
            return Local(reply.Marked, times) is { } marked && reply is { Handed: { } handed, Requests: { } requests }
                ? new(marked, new([.. requests.Where(line => line is not null).Select(line => Local(line, times))], handed.Reply, HostText.Line(handed.Model), handed.Closed, times.Here(handed.LastRequestAt)) { End = handed.End, Failure = QuotaSignals.ClaudeError(handed.Failure) }) : null;
        }

        public async Task<SelfRead?> AfterAsync(TurnExpectation from, CancellationToken cancellationToken)
        {
            var (reply, times) = await AskAsync(ChildAsk.After, (ask, _) => ask with { Expect = from }, cancellationToken).ConfigureAwait(false);
            return reply.Read == true ? new(reply.Reply is { } line ? Local(line, times) : null) { Failure = QuotaSignals.ClaudeError(reply.Failure), Began = reply.Began == true } : null;
        }

        public async Task<TranscriptMessage?> LastReplyAsync(DateTimeOffset since, CancellationToken cancellationToken)
        {
            var (reply, times) = await AskAsync(ChildAsk.Last, (ask, times) => ask with { Since = times.NoEarlier(since) }, cancellationToken).ConfigureAwait(false);
            return reply.Reply is { } line ? Local(line, times) : null;
        }

        public async Task<QuotaStop?> QuotaAsync(DateTimeOffset since, QuotaSuspicion why, bool noReply, CancellationToken cancellationToken) =>
            (await AskAsync(ChildAsk.Quota, (ask, times) => ask with { Since = times.NoEarlier(since), Why = why.ToString(), NoReply = noReply }, cancellationToken).ConfigureAwait(false)).Reply.Quota is { } stop
                ? new QuotaStop(QuotaSource.Limits, stop.Pool, stop.ResetsAt).Sanitized() : null;

        // Told with where the transcript stands: a helper of an older SicTerm says nothing of it, and answers all the same.
        public async Task<string?> FailureAsync(CancellationToken cancellationToken) =>
            QuotaSignals.ClaudeError((await AskAsync(ChildAsk.Stands, null, cancellationToken).ConfigureAwait(false)).Reply.Failure);

        public async Task<bool?> OverAsync(DateTimeOffset stoppedAt, CancellationToken cancellationToken) => (await AskAsync(ChildAsk.Over, (ask, times) => ask with { Since = times.NoEarlier(stoppedAt) }, cancellationToken).ConfigureAwait(false)).Reply.Over;

        public async Task<bool?> QuestionAsync(TurnRecord turn, CancellationToken cancellationToken) => (await QuestionsAsync(turn, cancellationToken).ConfigureAwait(false)).Open;

        public async Task<QuestionRead> QuestionsAsync(TurnRecord turn, CancellationToken cancellationToken)
        {
            var (reply, times) = await AskAsync(ChildAsk.Question, (ask, _) => ask with { Expect = TranscriptTail.QuestionFrom(who.Tool, turn) }, cancellationToken).ConfigureAwait(false);
            var answered = new List<AnsweredQuestion>();
            foreach (var question in reply.Answered ?? [])
                if (question is not null && times.Here(question.AskedAt) is { } asked && times.Here(question.AnsweredAt) is { } at) answered.Add(new(asked, at));
            return new(reply.Question, answered);
        }

        /// <exception cref="OldHelperException">The helper there does not know the question.</exception>
        public async Task<RejoinRead?> RejoinAsync(IReadOnlyList<SavedTurn> turns, CancellationToken cancellationToken)
        {
            ChildReply reply;
            try { (reply, _) = await AskAsync(ChildAsk.Rejoin, (ask, _) => ask with { Turns = turns }, cancellationToken).ConfigureAwait(false); }
            catch (HostUnavailableException exception) when (exception.Message.Contains(ChildAsk.NotAsked, StringComparison.Ordinal)) { throw new OldHelperException(owner.Host, exception); }
            return reply.Rejoin is { Stands: not null, Turns: { } read } rejoin
                ? rejoin with { Turns = [.. read.Where(turn => turn is not null).Select(turn => turn with { Model = HostText.Line(turn.Model) })] } : null;
        }

        public async Task<IReadOnlyList<TranscriptMessage>> MessagesAsync(CancellationToken cancellationToken)
        {
            var (reply, times) = await AskAsync(ChildAsk.Messages, null, cancellationToken).ConfigureAwait(false);
            return [.. (reply.Messages ?? []).Where(line => line is not null).Select(line => Local(line, times))];
        }

        private static TranscriptMessage Local(TranscriptLine line, HostTimes times) => line.Message(times.Here(line.At), HostText.Line(line.Model));

        private static MarkedTurn? Local(MarkedTurn? turn, HostTimes times) => turn is null ? null : turn with { Model = HostText.Line(turn.Model), At = times.Here(turn.At), LaterAt = times.Here(turn.LaterAt), Failure = QuotaSignals.ClaudeError(turn.Failure) };
    }

    private Func<CancellationToken, Task<BridgeClockSample?>> Clock => clock;
}

/// <summary>
/// Times between this PC's clock and a host's, by one look at how far apart they are. The look is right within half its trip, so a time handed on
/// is moved by that much the way that takes in less: a limit from below later, one from above earlier.
/// </summary>
internal readonly record struct HostTimes(BridgeClockSample Sample)
{
    /// <summary>A time of the host's by this PC's clock, as near as it is known.</summary>
    public DateTimeOffset? Here(DateTimeOffset? there) => there is { } time ? Moved(time, -(Int128)Sample.Offset) : null;

    /// <summary>A time of this PC's by the host's clock, and no earlier than it was. Up to the next whole millisecond, which is what a transcript has.</summary>
    public DateTimeOffset NoEarlier(DateTimeOffset here)
    {
        var there = Moved(here, (Int128)Sample.Offset + Sample.Uncertainty);
        var past = there.Ticks % TimeSpan.TicksPerMillisecond;
        return past == 0 || there.Ticks > DateTimeOffset.MaxValue.Ticks - TimeSpan.TicksPerMillisecond ? there : there.AddTicks(TimeSpan.TicksPerMillisecond - past);
    }

    /// <summary>A time of this PC's by the host's clock, and no later than it was.</summary>
    public DateTimeOffset NoLater(DateTimeOffset here) => here == DateTimeOffset.MaxValue ? here : Moved(here, (Int128)Sample.Offset - Sample.Uncertainty);

    private static DateTimeOffset Moved(DateTimeOffset time, Int128 microseconds) =>
        new((long)Int128.Clamp(time.UtcTicks + microseconds * TimeSpan.TicksPerMicrosecond, DateTimeOffset.MinValue.Ticks, DateTimeOffset.MaxValue.Ticks), TimeSpan.Zero);
}

/// <summary>When a hook of a sub-agent's on another host fired, by this PC's clock.</summary>
public static class HostHookTime
{
    /// <summary>
    /// The earliest the hook can have fired by this PC's clock: that is what is held against a turn's start and the user's own messages, so a
    /// hook of an earlier turn is never taken for a later one's. Null, and the hook says nothing, when the clocks' difference is not known, when
    /// it may have fired before the sub-agent was started, or when it is ahead of this PC's clock by more than a hook here may be
    /// (<see cref="ChildTurns.HookClockSkew"/>). How far off the look may be only ever narrows what is taken.
    /// </summary>
    public static DateTimeOffset? Earliest(DateTimeOffset firedThere, BridgeClockSample? sample, DateTimeOffset launched, DateTimeOffset now)
    {
        if (sample is not { } known || new HostTimes(known).Here(firedThere) is not { } near) return null;
        var off = TimeSpan.FromMicroseconds(known.Uncertainty);
        if (near.UtcTicks < off.Ticks || near.UtcTicks > DateTimeOffset.MaxValue.Ticks - off.Ticks) return null;
        var (earliest, latest) = (near - off, near + off);
        return earliest >= launched && latest <= now + ChildTurns.HookClockSkew ? earliest : null;
    }
}
