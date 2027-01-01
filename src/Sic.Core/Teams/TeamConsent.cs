using Sic.Core.Agents;
using Sic.Core.Hosts;

namespace Sic.Core.Teams;

/// <summary>One possible launch. The options are copied before the question opens, including the agent's own settings.</summary>
public sealed class SpawnChoice
{
    public TeamProfile Profile { get; }
    public AgentDefinition Agent { get; }
    public TeamLevel Level { get; }

    public SpawnEffort? Preview { get; }
    public string? Problem { get; }
    private readonly string? _requestedEffort;

    public SpawnChoice(TeamProfile profile, AgentDefinition agent, string? requestedEffort = null)
    {
        Profile = profile with { Arguments = [.. profile.Arguments] };
        Agent = agent with { Arguments = [.. agent.Arguments] };
        Level = TeamTiers.Level(Profile, Agent.ToolId);
        _requestedEffort = requestedEffort;
        try
        {
            TeamLaunch.RefuseCustomClaudeSettings(Agent.ToolId, Agent.Arguments, Profile.Arguments);
            TeamLaunch.RefuseChangedYolo(Agent.ToolId, Profile);
            Preview = SpawnEffort.Resolve(Agent, Profile, requestedEffort);
        }
        catch (TeamRefusal refusal) { Problem = refusal.Message; }
    }

    /// <summary>
    /// What the question shows for this start: the launch with spawn's model, so the model and effort shown are the ones the child
    /// gets. <see cref="Preview"/>, without the model, stays what consent compares. The refusal's words instead when the model
    /// cannot start here (a pin of <paramref name="named"/>, the profile the lead asked for, or of this one).
    /// </summary>
    public (SpawnEffort? Shown, string? Problem) ShownFor(TeamProfile named, string? requestedModel, IEnumerable<TeamProfile>? profiles = null)
    {
        if (Preview is null || requestedModel is null) return (Preview, Problem);
        try { return (SpawnEffort.ForStart(Agent, named, Profile, _requestedEffort, requestedModel, profiles), null); }
        catch (TeamRefusal refusal) { return (null, refusal.Message); }
    }

    /// <summary>
    /// Whether a launch is still the one shown: the same profile and agent settings, on the same host. The host is part of what was
    /// approved, so an agent moved to another host is asked about again, whatever else stayed as it was.
    /// </summary>
    public bool Matches(TeamProfile profile, AgentDefinition agent) =>
        Profile.Id == profile.Id && Profile.Name == profile.Name && Profile.PermissionMode == profile.PermissionMode
        && Profile.Agent == profile.Agent && Profile.Arguments.SequenceEqual(profile.Arguments)
        && Agent.Id == agent.Id && Agent.ToolId == agent.ToolId && Agent.Executable == agent.Executable
        && Agent.HistoryDirectory == agent.HistoryDirectory && Agent.RunsOn == agent.RunsOn && Agent.Arguments.SequenceEqual(agent.Arguments);

    /// <summary>
    /// What this request starts as by <paramref name="settings"/> as they are now, under <paramref name="tier"/>, with the agent it starts: null once SicTeams, its agent or its own
    /// switch is off, once it is not the request it was (<see cref="Matches"/>), or once another profile than <paramref name="starts"/> would start, as
    /// when the one put in its place was switched off.
    /// </summary>
    public (TeamProfile Profile, AgentDefinition Agent)? StartsNow(string starts, string tier, State.AppPreferences settings)
    {
        string ToolOf(string id) => settings.Agents.FirstOrDefault(agent => agent.Id == id)?.ToolId ?? id;
        // With YOLO off its profiles are not among them, so none starts, whatever was approved while it was on.
        var profiles = TeamProfiles.On(Agent.RunsOn, TeamProfiles.Merge(settings.TeamProfiles, ToolOf, settings.AllowYoloMode), settings.Agents);
        var named = profiles.FirstOrDefault(profile => profile.Id == Profile.Id);
        var agent = settings.Agents.FirstOrDefault(agent => agent.Id == Agent.Id);
        if (!settings.AllowAgentTeams || named is not { AllowSpawn: true } || agent is not { IsOn: true } || !Matches(named, agent)) return null;
        return TeamTiers.Resolve(named, tier, profiles, agent.ToolId) is { } now && now.Id == starts ? (now, agent) : null;
    }

    /// <summary>
    /// The access level this request starts under with no question, by <paramref name="settings"/> as they are: the default one, while Ask before each sub-agent starts
    /// is Never and the profile is a built-in as SicTerm defines it. Null where it is asked about: with either of the other choices, and always for a custom profile.
    /// </summary>
    public string? UnaskedTier(State.AppPreferences settings) =>
        settings.TeamSpawnPrompt == SpawnPrompts.Never && Level != TeamLevel.Custom ? TeamTiers.DefaultCeiling(settings.TeamDefaultCeiling, settings.AllowYoloMode) : null;

    /// <summary>
    /// Whether this request may open a question once its turn comes, by what is known as it joins the queue (<see cref="TeamLimits.SpawnQueuePerLead"/>): not one that starts unasked
    /// (<see cref="UnaskedTier"/>), nor, with Once per conversation, one that an approval holding for <paramref name="confirmedFor"/> covers. Every other may: each one with Every time,
    /// a custom profile with Never, and one whose launch cannot be told.
    /// </summary>
    /// <param name="profiles">The profiles on the request's host.</param>
    public bool MayAsk(TeamConversation conversation, IReadOnlyList<TeamProfile> profiles, string? requestedModel, string? confirmedFor, State.AppPreferences settings)
    {
        if (UnaskedTier(settings) is not null) return false;
        if (settings.TeamSpawnPrompt != SpawnPrompts.Once || !conversation.Holds(confirmedFor, Agent.RunsOn)) return true;
        try
        {
            return TeamTiers.Resolve(Profile, conversation.ConsentOn(Agent.RunsOn)!.Tier, profiles, Agent.ToolId) is not { } starts
                || conversation.QuestionFor(starts, Agent, SpawnEffort.ForStart(Agent, Profile, starts, _requestedEffort, requestedModel, profiles).ConsentModel, confirmedFor, SpawnPrompts.Once) != SpawnQuestion.None;
        }
        catch (TeamRefusal) { return true; }
    }

    /// <summary>
    /// <see cref="StartsNow"/> for a start no question was asked for (<see cref="UnaskedTier"/>), under the default level as it is now: null too once Never is chosen no more, or the
    /// default was changed to one <paramref name="starts"/> is not what starts under.
    /// </summary>
    public (TeamProfile Profile, AgentDefinition Agent)? StartsUnasked(string starts, State.AppPreferences settings) =>
        UnaskedTier(settings) is { } tier && StartsNow(starts, tier, settings) is { } now && TeamTiers.Level(now.Profile, now.Agent.ToolId) != TeamLevel.Custom ? now : null;

    /// <summary>
    /// Begins <paramref name="launch"/> of this request, on the worker that makes its process, by the switches, the lead and the approval as they are at that moment
    /// (<see cref="StartsNow"/>, <see cref="LeadStanding"/>, <paramref name="approved"/>): none of them changes between that look and the beginning. A switch turned off
    /// before it counts, and the process is never made; one turned off after it finds the launch begun. An approval allows nothing once Never is chosen and the request is one that
    /// starts unasked (<see cref="UnaskedTier"/>): what holds then is the default level, not what was approved before, and the request is decided anew.
    /// </summary>
    /// <returns>As <see cref="TeamConversation.TryBegin"/>: null when it may not start, and nothing of it has begun.</returns>
    public bool? TryBegin(State.AppPreferences settings, LeadStanding lead, TeamConversation conversation, FirstLaunch launch, string starts, string tier, Func<TeamProfile, AgentDefinition, bool> approved)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(lead);
        return settings.WhileStartsStand(() => lead.TryBegin(conversation, launch, () => UnaskedTier(settings) is null && StartsNow(starts, tier, settings) is { } now && approved(now.Profile, now.Agent)));
    }

    /// <summary>
    /// <see cref="TryBegin"/> for a start no question was asked for: Never, the default level, the switches and the lead's Direct, which is what allows it, are all looked at
    /// in the same moment (<see cref="StartsUnasked"/>). No approval is, for there is none.
    /// </summary>
    /// <param name="holds">What else has to hold in that moment.</param>
    public bool? TryBeginUnasked(State.AppPreferences settings, LeadStanding lead, TeamConversation conversation, FirstLaunch launch, string starts, Func<bool> holds)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(lead);
        ArgumentNullException.ThrowIfNull(holds);
        return settings.WhileStartsStand(() => lead.TryBegin(conversation, launch, () => StartsUnasked(starts, settings) is not null && holds()));
    }

    // One agent can have several distinct launches below the ceiling, including different models at the same level.
    public static List<SpawnChoice> ForTier(IEnumerable<AgentDefinition> agents, IReadOnlyList<TeamProfile> profiles, string tier, string? requestedEffort = null)
    {
        var choices = new List<SpawnChoice>();
        foreach (var request in TeamProfiles.Presented(profiles.Where(item => item.AllowSpawn)))
        {
            var agent = agents.FirstOrDefault(item => item.Id == request.Agent);
            if (agent is not { IsOn: true } || !AgentAdapters.Of(agent).CanBeChild) continue;
            var resolved = TeamTiers.Resolve(request, tier, profiles, agent.ToolId);
            if (resolved is not null && !choices.Any(choice => choice.Profile.Id == resolved.Id))
                choices.Add(new SpawnChoice(resolved, agent, requestedEffort));
        }
        return choices;
    }

    /// <summary>
    /// What the question shows under the Read-only ceiling: the agents that are on and can be sub-agents, by name, split into those
    /// with a built-in Read-only profile agents may start (Codex · Read-only as SicTerm defines it) and those with none.
    /// </summary>
    public static (List<string> Covered, List<string> Uncovered) ReadOnlyCoverage(IEnumerable<AgentDefinition> agents, IReadOnlyList<TeamProfile> profiles)
    {
        var covered = new List<string>();
        var uncovered = new List<string>();
        foreach (var agent in agents)
        {
            if (agent is not { IsOn: true } || !AgentAdapters.Of(agent).CanBeChild) continue;
            var has = profiles.Any(item => item.AllowSpawn && item.Agent == agent.Id && TeamTiers.Level(item, agent.ToolId) == TeamLevel.ReadOnly);
            (has ? covered : uncovered).Add(agent.Name);
        }
        return (covered, uncovered);
    }
}

/// <summary>
/// One agent's line in the consent question: the built-ins Allow covers and the highest level among them. A custom profile is
/// never counted, since only its own tick covers it; nor is one that cannot start.
/// </summary>
public sealed record SpawnCoverage(AgentDefinition Agent, TeamLevel Highest, int Profiles)
{
    public string Text => $"up to {TeamTiers.LevelLabel(Highest)} ({Profiles} {(Profiles == 1 ? "profile" : "profiles")})";

    public static List<SpawnCoverage> Of(IEnumerable<SpawnChoice> choices) =>
        [.. choices.Where(choice => choice.Preview is not null && choice.Level != TeamLevel.Custom).GroupBy(choice => choice.Agent.Id)
            .Select(group => new SpawnCoverage(group.First().Agent, group.Max(choice => choice.Level), group.Count()))];

    /// <summary>The agent's name and line in one, for its icon's tooltip and a screen reader.</summary>
    public string Spoken => $"{Agent.Name} · up to {TeamTiers.LevelLabel(Highest)} · {Profiles} {(Profiles == 1 ? "profile" : "profiles")}";

    /// <summary>The agents by the highest level Allow covers of each, the highest level first; a level no agent reaches is left out.</summary>
    public static List<(TeamLevel Level, List<SpawnCoverage> Agents)> ByLevel(IEnumerable<SpawnCoverage> coverage) =>
        [.. coverage.GroupBy(item => item.Highest).OrderByDescending(group => group.Key).Select(group => (group.Key, group.ToList()))];

    /// <summary>
    /// The agents that are on and not in <see cref="Of"/>, by name. None: those with no built-in profile at or below <paramref name="tier"/>
    /// that agents may start; under Read-only, one with no profile agents may start at all as well (<see cref="SpawnChoice.ReadOnlyCoverage"/>).
    /// CannotStart: those that have one, but no built-in of theirs can start as the agent is set up (<see cref="SpawnChoice.Problem"/>).
    /// An agent with custom profiles alone is in neither under a ceiling that admits them, unless none of those can start.
    /// </summary>
    /// <param name="choices">What <see cref="SpawnChoice.ForTier"/> gives for the same agents, profiles and tier.</param>
    public static (List<string> None, List<string> CannotStart) Uncovered(IReadOnlyList<AgentDefinition> agents, IReadOnlyList<TeamProfile> profiles, IReadOnlyList<SpawnChoice> choices, string tier)
    {
        var none = tier == TeamTiers.ReadOnly ? SpawnChoice.ReadOnlyCoverage(agents, profiles).Uncovered : [];
        var cannotStart = new List<string>();
        foreach (var group in TeamProfiles.Presented(profiles.Where(item => item.AllowSpawn)).GroupBy(item => item.Agent))
        {
            var agent = agents.FirstOrDefault(item => item.Id == group.Key);
            if (agent is not { IsOn: true } || !AgentAdapters.Of(agent).CanBeChild || none.Contains(agent.Name)) continue;
            var available = choices.Where(item => item.Agent.Id == agent.Id).ToList();
            var builtIns = available.Where(item => item.Level != TeamLevel.Custom).ToList();
            if (builtIns.Any(item => item.Preview is not null)) continue;
            if (builtIns.Count == 0 && (available.Count == 0 || group.Any(item => TeamTiers.Level(item, agent.ToolId) != TeamLevel.Custom))) none.Add(agent.Name);
            else if (builtIns.Count > 0 || available.All(item => item.Preview is null)) cannotStart.Add(agent.Name);
        }
        return (none, cannotStart);
    }
}

/// <summary>
/// The custom profiles' ticks while a consent question is open. Its rows are made anew whenever the ceiling or Save as default changes;
/// what was ticked or unticked by hand holds through that, a ceiling that offers no custom profile included.
/// </summary>
public sealed class CustomTicks
{
    private readonly Dictionary<string, bool> _byHand = new(StringComparer.Ordinal);

    public void Set(string profileId, bool ticked) => _byHand[profileId] = ticked;

    /// <summary>Whether the profile's row is ticked: as set by hand, or else <paramref name="approved"/>, whether the approval that holds covers it.</summary>
    public bool IsTicked(string profileId, bool approved) => _byHand.GetValueOrDefault(profileId, approved);
}

/// <summary>
/// Only rendered built-ins at or below the ceiling and explicitly selected custom profiles have a decision; under Read-only no
/// custom profile has one, ticked or not (<see cref="TeamTiers.Resolve"/>).
/// </summary>
public sealed class TeamConsent(string tier, IEnumerable<SpawnChoice> shown, IEnumerable<string> checkedProfiles)
{
    public string Tier { get; } = tier;
    private readonly SpawnChoice[] _approved = [.. shown.Where(item => item.Preview is not null
        && (item.Level == TeamLevel.Custom
            ? TeamTiers.Ceiling(tier) != TeamLevel.ReadOnly && checkedProfiles.Contains(item.Profile.Id)
            : item.Level <= TeamTiers.Ceiling(tier)))];

    /// <summary>
    /// A different model requires a new question even if the profile's arguments haven't changed. Effort alone does not:
    /// <paramref name="consentModel"/> is <see cref="SpawnEffort.ConsentModel"/>, the launch model without an effort variant.
    /// </summary>
    public bool Covers(TeamProfile profile, AgentDefinition agent, string? consentModel) =>
        _approved.Any(item => item.Matches(profile, agent) && item.Preview!.ConsentModel == consentModel);
}

/// <summary>
/// Settings → SicTeams → Ask before each sub-agent starts (<see cref="State.AppPreferences.TeamSpawnPrompt"/>). With Never, a lead's Direct switch is what allows
/// its sub-agents: the built-in profiles that are on start at or below the default access level with no question, on Windows and in every distribution that is on, and
/// a higher request is lowered to it or refused (<see cref="SpawnChoice.UnaskedTier"/>). A custom profile is asked about as with Every time. The switches, folders, limits
/// and budgets hold as they do for any start.
/// </summary>
public static class SpawnPrompts
{
    public const string Every = "every", Once = "once", Never = "never";

    public static IReadOnlyList<string> Choices { get; } = [Every, Once, Never];

    public static string Label(string word) => word switch { Once => "Once per conversation", Never => "Never (while Direct is on)", _ => "Every time" };

    /// <summary>
    /// Whether a question offers Allow for the rest of this conversation: with Every time, for a conversation that can be confirmed (<paramref name="canTrack"/>). With Never only a
    /// custom profile is asked about, and that one for every start.
    /// </summary>
    public static bool OffersRest(string word, bool canTrack) => canTrack && word is not (Once or Never);

    /// <summary>One line under the choice made; the whole account is <see cref="Details"/>, its (i).</summary>
    public static string Caption(string word) => word switch
    {
        Once => "Asks once per conversation and on change.",
        Never => "Built-ins start unasked, up to the mode.",
        _ => "Asks before each sub-agent starts."
    };

    public const string Details =
        "Every time\nPrompts before each sub-agent starts, with an option to allow the rest of the conversation.\n\n" +
        "Once per conversation\nPrompts on the first sub-agent, and again only if the profile or model changes (effort alone doesn't re-prompt).\n\n" +
        "Never (while Direct is on)\nSwitching Direct on in a pane's header allows its sub-agents. Built-in profiles that are on start without a prompt at or below the mode, on Windows and in every WSL distribution that is on. " +
        "A higher request is lowered to the mode, or refused where nothing fits. Custom profiles prompt for every start. Direct is off again after a restart. With YOLO as the mode, built-in YOLO profiles start without a prompt too; an agent's own prompts and an organization's policies can still appear.\n\n" +
        "When history can't be verified\nEvery time and Once per conversation always prompt. This applies to OpenCode, Claude Code without SicTerm's status line, or unreadable lead history.";
}

/// <summary>The question a start needs before it runs.</summary>
public enum SpawnQuestion
{
    /// <summary>None: the approval holds for the conversation the lead is confirmed in, and nothing else asks.</summary>
    None,
    /// <summary>This start's own question, under the approval's ceiling.</summary>
    Start,
    /// <summary>The first question: the ceiling and the profiles, a new approval.</summary>
    First
}

/// <summary>
/// Consent belongs to a single conversation, including a resume of that same session. An approval records the conversation it
/// was granted for, the id SicTerm confirmed the lead was in both when its question opened and when it was answered, and it
/// covers a later start only while the lead is confirmed in that same conversation. One granted without that confirmation
/// covers only the start it was asked for. Allow for the rest follows the same rule. What was approved on one host says nothing of
/// another, so each host has its own approval and its own Allow for the rest.
/// </summary>
public sealed class TeamConversation(string? sessionId = null)
{
    public string? SessionId { get; private set; } = sessionId;
    private sealed record Approval(TeamConsent? Consent = null, string? GrantedFor = null, string? RestFor = null);
    private readonly Dictionary<HostTarget, Approval> _approvals = [];
    /// <summary>Every approval the user gave in this conversation, by host, those replaced since among them.</summary>
    private readonly HashSet<(HostTarget Host, TeamConsent Consent)> _given = [];
    /// <summary>Held as an answer changes the approvals, and as a launch begins by them on another thread.</summary>
    private readonly object _gate = new();
    private Approval On(HostTarget? host) => _approvals.GetValueOrDefault(host ?? HostTarget.Local) ?? new();

    /// <summary>The approval the first question for this PC last gave: the ceiling, the built-ins shown and the custom profiles ticked.</summary>
    public TeamConsent? Consent => ConsentOn(null);
    /// <summary>The conversation <see cref="Consent"/> was granted for; null when it was granted without a confirmed one.</summary>
    public string? GrantedFor => On(null).GrantedFor;
    /// <summary>The conversation Allow for the rest was given for, on this PC; null when it was not given.</summary>
    public string? RestFor => On(null).RestFor;

    /// <summary>The approval for sub-agents on <paramref name="host"/>, null for this PC's Windows.</summary>
    public TeamConsent? ConsentOn(HostTarget? host) => On(host).Consent;

    /// <summary>Allow for the rest on this PC, as it holds for this conversation's own id.</summary>
    public bool AllowRest => RestHolds(SessionId);

    /// <summary>
    /// The conversation a question's answer is for: the one confirmed when it opened (<paramref name="opened"/>), if the same one
    /// is confirmed when it is answered (<paramref name="answered"/>); null otherwise, either of them null included.
    /// </summary>
    public static string? Confirmed(string? opened, string? answered) => opened is not null && opened == answered ? opened : null;

    /// <summary>Whether the approval holds for <paramref name="confirmedFor"/>, the conversation the lead is confirmed in now.</summary>
    public bool Holds(string? confirmedFor, HostTarget? host = null) => On(host) is { Consent: not null, GrantedFor: { } granted } && granted == confirmedFor;

    public bool RestHolds(string? confirmedFor, HostTarget? host = null) => On(host).RestFor is { } rest && rest == confirmedFor;

    /// <summary>
    /// The question a start of <paramref name="profile"/> needs, the lead confirmed in <paramref name="confirmedFor"/> (null when
    /// SicTerm cannot confirm it). The first question unless an approval that holds for that conversation covers the start: so
    /// always while the conversation is unconfirmed, and after an approval granted without a confirmed one. Under Every time, the
    /// start's own question unless Allow for the rest holds too. None otherwise.
    /// </summary>
    public SpawnQuestion QuestionFor(TeamProfile profile, AgentDefinition agent, string? consentModel, string? confirmedFor, bool askEverySpawn)
    {
        if (!Holds(confirmedFor, agent.RunsOn) || !ConsentOn(agent.RunsOn)!.Covers(profile, agent, consentModel)) return SpawnQuestion.First;
        return askEverySpawn && !RestHolds(confirmedFor, agent.RunsOn) ? SpawnQuestion.Start : SpawnQuestion.None;
    }

    /// <summary>
    /// <see cref="QuestionFor(TeamProfile, AgentDefinition, string?, string?, bool)"/> by the choice made in Settings, a <see cref="SpawnPrompts"/> word. With Never what is asked about
    /// is a custom profile, for every start: an Allow for the rest given before Never was chosen counts for nothing.
    /// </summary>
    public SpawnQuestion QuestionFor(TeamProfile profile, AgentDefinition agent, string? consentModel, string? confirmedFor, string spawnPrompt)
    {
        var question = QuestionFor(profile, agent, consentModel, confirmedFor, askEverySpawn: spawnPrompt != SpawnPrompts.Once);
        return question == SpawnQuestion.None && spawnPrompt == SpawnPrompts.Never ? SpawnQuestion.Start : question;
    }

    /// <summary>
    /// The first question's answer: a new approval, granted for <paramref name="grantedFor"/> (<see cref="Confirmed"/>), with Allow
    /// for the rest when it was chosen. It replaces the earlier approval and any earlier Allow for the rest.
    /// </summary>
    public void Approve(TeamConsent consent, string? grantedFor, bool allowRest, HostTarget? host = null)
    {
        lock (_gate)
        {
            _approvals[host ?? HostTarget.Local] = new(consent, grantedFor, allowRest ? grantedFor : null);
            _given.Add((host ?? HostTarget.Local, consent));
        }
    }

    /// <summary>
    /// A start's own question answered with Allow, or with Allow for the rest (<paramref name="allowRest"/>), for
    /// <paramref name="confirmedFor"/>. It replaces any earlier Allow for the rest and leaves the approval as it was.
    /// </summary>
    public void Allowed(string? confirmedFor, bool allowRest, HostTarget? host = null)
    {
        lock (_gate) _approvals[host ?? HostTarget.Local] = On(host) with { RestFor = allowRest ? confirmedFor : null };
    }

    /// <summary>
    /// Takes back every approval given under the YOLO ceiling, on every host, those of starts still on their way among them: YOLO mode was turned off. The next start is asked about.
    /// </summary>
    public void WithdrawYolo()
    {
        lock (_gate)
        {
            foreach (var host in _approvals.Where(item => item.Value.Consent?.Tier == TeamTiers.Yolo).Select(item => item.Key).ToList()) _approvals.Remove(host);
            _given.RemoveWhere(item => item.Consent.Tier == TeamTiers.Yolo);
        }
    }

    /// <summary>
    /// Begins <paramref name="launch"/>, on whichever thread makes its process, unless <paramref name="allows"/>, which looks at the approvals held here, says no: no answer comes between
    /// the two. One given before that counts, and the process is never made; one given after finds the launch begun.
    /// </summary>
    /// <returns>Null when it was not allowed, and nothing of it has begun; otherwise what <see cref="FirstLaunch.TryBegin"/> says.</returns>
    public bool? TryBegin(FirstLaunch launch, Func<bool> allows)
    {
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentNullException.ThrowIfNull(allows);
        lock (_gate) return allows() ? launch.TryBegin() : null;
    }

    /// <summary>
    /// Whether a start approved by <paramref name="granted"/> may still go ahead: that approval was given in this conversation, for this host, and covers the
    /// profile, agent and model as they are now, a custom profile's tick included; and so does the one the conversation holds now, where another start's question
    /// was answered meanwhile. That answer can only take the start away, never allow it: it is not what the start was shown in. One that no question of its own
    /// was asked for rests on the approval alone, so <see cref="QuestionFor"/> has to find nothing to ask by the one held now as well.
    /// </summary>
    public bool StillAllows(TeamConsent granted, TeamProfile profile, AgentDefinition agent, string? consentModel) =>
        _given.Contains((agent.RunsOn, granted)) && granted.Covers(profile, agent, consentModel)
        && ConsentOn(agent.RunsOn) is { } now && (ReferenceEquals(now, granted) || now.Covers(profile, agent, consentModel));

    // Some agents assign the id only after the first message, and Link names it by hand.
    public void Bind(string id) => SessionId ??= id;

    public TeamConversation Observe(string id)
    {
        Bind(id);
        return SessionId == id ? this : new TeamConversation(id);
    }

    public TeamConversation Relaunch(string? id, bool resume) =>
        resume && id is not null && id == SessionId ? this : new TeamConversation(id);
}
