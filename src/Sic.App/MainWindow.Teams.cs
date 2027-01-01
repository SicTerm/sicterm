using System.IO.Pipes;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sic.App.Controls;
using Sic.Core.Agents;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.Limits;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Path = System.IO.Path;

namespace Sic.App;

/// <summary>
/// Agent teams: a lead pane's agent starts sub-agents in panes beside it and works with them, over SicTerm's control pipe
/// (Sic.Core.Teams). Claude Code, Codex and OpenCode panes started while Settings → SicTeams → Let agents direct other panes is
/// on get SicTerm's tools as an MCP server for that session alone (Antigravity through SicTerm's plugin), and the pane variables the server needs; a pane directs only once
/// its header's Direct switch is on and the user has allowed sub-agents in its conversation. A sub-agent opens beside its lead, or in
/// a tab of its own past a tab's room, and stays open when it finishes; its lead's close leaves it a pane nothing directs. Typing into
/// a sub-agent waiting on a prompt answers the prompt and leaves its lead in control; typing into one otherwise, or Take over,
/// hands it to the user until Hand back. A click counts as typing only while its lead's send is under way there. Every rule is TeamPolicy's; this file gathers the facts and carries out the answer.
/// Of a team only each sub-agent's record is saved, with its pane (MainWindow.TeamRecord.cs): when SicTerm has quit, the panes come back with no
/// lead and the limits they were started with.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>What SicTerm knows of one pane's part in agent teams.</summary>
    private sealed class PaneTeam
    {
        public required string Token { get; init; }
        public required string Tool { get; init; }
        /// <summary>The run of its pane it was made for or in: the end of an earlier one, which may come later than this was made, is not its own (<see cref="TeamEndedWith"/>). Null when it goes by the pane alone.</summary>
        public Sic.Core.Sessions.Runtime.RunKey? Run { get; init; }
        /// <summary>For a sub-agent, where SicTerm started it, kept while its pane is gone or not made yet (<see cref="OwnChild"/>).</summary>
        public HostTarget? RunsOn { get; init; }
        /// <summary>Started with SicTerm's tools, so it may direct sub-agents once Direct is on.</summary>
        public bool Equipped { get; init; }
        /// <summary>For an equipped lead, whether its agent loaded SicTerm's tools (MainWindow.TeamTools.cs); null otherwise.</summary>
        public TeamToolsCheck? Tools { get; init; }
        /// <summary>Team Comms has said this launch's tools are missing, and not yet that they connected.</summary>
        public bool ToolsNoted { get; set; }
        /// <summary>For a lead, the results it does not take up, and what is shown of them now (MainWindow.HeldResults.cs).</summary>
        public HeldResults Held { get; } = new();
        public HeldNotice? HeldShown { get; set; }
        /// <summary>For a lead, what a start of a sub-agent begins by on another thread: Direct, the conversation, and that this launch is not over.</summary>
        public LeadStanding Standing { get; } = new();
        public bool DirectOn { get => Standing.DirectOn; set => Standing.DirectOn = value; }
        /// <summary>Cancelled as this record is put aside: the pane was launched again or closed, or is of no team now.</summary>
        public CancellationTokenSource TokenLifetime { get; } = new();
        public PaneTeam() => TokenLifetime.Token.Register(Standing.End);
        public TeamConversation Conversation { get => Standing.Conversation; set => Standing.Conversation = value; }
        public bool Confirmed => Conversation.Consent is not null;
        public string? ApprovedTier => Conversation.Consent?.Tier;
        /// <summary>For a sub-agent, the pane that started it; null once that pane is gone.</summary>
        public string? LeadId { get; set; }
        /// <summary>For a sub-agent, the conversation of its lead that started it, or that it was joined to again: the only one that gets its results (<see cref="TeamWake.IsElsewhere"/>). Null when that was not known.</summary>
        public string? LeadConversation { get; set; }
        /// <summary>For a sub-agent, the launch of its lead (<see cref="Generation"/>) it was started in; null for one that was joined again.</summary>
        public long? LeadLaunch { get; set; }
        public TeamProfile? Profile { get; init; }
        public SpawnEffort? Effort { get; init; }
        /// <summary>A request to this sub-agent that is about to be sent, for its record (RecordRequestAsync); null once its turn has begun, or it was not sent.</summary>
        public SavedTurn? SendingRequest { get; set; }
        public string? Role { get; init; }
        public ChildTurns? Turns { get; init; }
        public string? BriefFolder { get; init; }
        public string? Nonce { get; set; }
        /// <summary>The path of the first task's brief on another host, by which Codex's transcript there is found.</summary>
        public string? HostBrief { get; set; }
        public DateTimeOffset LaunchedAt { get; init; }
        /// <summary>The isolated git worktree created for this sub-agent when started with <c>worktree: true</c>; null otherwise.</summary>
        public TeamWorktree? Worktree { get; init; }
        /// <summary>The worktree a sub-agent was given before it was resumed, once it is joined to its lead again: known well enough to show it, not to remove it.</summary>
        public SavedWorktree? WorktreeBefore { get; init; }
        /// <summary>The sub-agent's worktree, whether SicTerm would remove it or not.</summary>
        public SavedWorktree? WorktreeShown => SavedWorktree.Of(Worktree) ?? WorktreeBefore;
        /// <summary>For a sub-agent joined to its lead again (MainWindow.TeamRejoin.cs), the conversations the two were joined in; null for one that was never apart. The lead's changes only as the user has a fresh lead take over (MainWindow.LeadContinuation.cs).</summary>
        public (SavedConversation Lead, SavedConversation Child)? Joined { get; set; }
        /// <summary>For a lead that took over from the conversation before it, what went over, until its agent has named its own conversation (LearnConversation); null for any other.</summary>
        public LeadTransfer? Transfer { get; set; }
        /// <summary>For a lead, the newest checkpoint it left in this launch, which is kept nowhere else.</summary>
        public LeadCheckpoint? Checkpoint { get; set; }
        /// <summary>For a lead, whether it asked that the user be offered a fresh one.</summary>
        public ContinuationRequest Continuation { get; } = new();
        /// <summary>The line the user submitted that the pane's conversation was last looked at after (CheckJoinsAsync).</summary>
        public DateTimeOffset? JoinCheckedAt { get; set; }
        /// <summary>For a lead, the look for that conversation, one for all its calls.</summary>
        public LeadLook LeadLook { get; } = new();
        /// <summary>Its lead's close is ending its pane, and sees to its worktree.</summary>
        public bool ClosedByLead { get; set; }
        /// <summary>
        /// The sub-agent's own transcript, once known: a Stop hook names it, OpenCode's is its session in opencode.db, and the others
        /// are found by the task's nonce.
        /// </summary>
        public TranscriptSource? Transcript { get; set; }
        /// <summary>
        /// For a Codex or Antigravity lead started with SicTerm's tools, the mark of this launch (<see cref="TeamSkill.NewMark"/>): in
        /// the rules its MCP server hands Codex, and in ls's answer, so its own session's record names this pane (<see cref="LeadSession"/>).
        /// </summary>
        public string? LeadMark { get; init; }
        /// <summary>A sub-agent from AddChild until its pane has started or failed; it counts as running meanwhile.</summary>
        public bool Launching { get; set; }
        /// <summary>Whether that start has begun its process.</summary>
        public FirstLaunch FirstLaunch { get; } = new();
        /// <summary>For a lead, sub-agent starts allowed whose pane AddChild has not made yet; each counts as running and as a pane.</summary>
        public int Reserved { get; set; }
        /// <summary>One charge per question or start without a question, including denied questions.</summary>
        public List<DateTimeOffset> Spawns { get; init; } = [];
        /// <summary>For a lead, one charge per message sent to one of its sub-agents (the send cap, TeamLimits.SendsPerHour).</summary>
        public List<DateTimeOffset> Sends { get; init; } = [];
        /// <summary>For a lead, the send cap was reached and said on the bar and in a notification; cleared by the next send that goes.</summary>
        public bool SendCapShown { get; set; }
        public int Checking;
        /// <summary>Asks the watch on this sub-agent's session for a read now (ConfirmTurnEnd): a wait, or a hand-back.</summary>
        public LookSignal Looks { get; } = new();
        /// <summary>
        /// The pane's session was linked by the folder and the time alone, not by evidence that names the pane (a launch mark, a
        /// status line, the user's own pick): consent and wake treat that session as unknown (RefreshLeadSessionAsync).
        /// </summary>
        public bool LinkGuessed;
        /// <summary>
        /// For a sub-agent whose agent names its session itself, the one known to be its own: it begins with its first request (LinkVerified), the user
        /// linked it, or its process went on to it from there. Null while a link of its pane is only a guess.
        /// </summary>
        public string? KnownSession { get; set; }
        /// <summary>For a sub-agent whose pane closed or went on to a session of the user's own, the conversation it left, as the catalog names it, for what Team Comms says of it after that; null until then, or when it was not known.</summary>
        public string? LeftConversation { get; set; }
        /// <summary>The one look for its transcript under way (TranscriptAsync).</summary>
        public SingleFlight<TranscriptSource?> TranscriptSearch { get; } = new();
        /// <summary>1 while a send to this sub-agent is under way, from before its first await until it is submitted or withdrawn (SendAsync).</summary>
        public int Sending;
        /// <summary>Whether its agent still has the rules it was given (RulesOf); null until first asked.</summary>
        public RulesDelivery? Rules { get; set; }
        /// <summary>For a lead, whether this launch resumed a conversation or is not the pane's first: ls may have told its agent things that nothing here knows of.</summary>
        public bool Resumed { get; init; }
        /// <summary>How far that send is, from its typing on: until its turn begins, a click counts as typing (<see cref="TeamPolicy.InputCounts"/>).</summary>
        public SendStep SendStep;
        /// <summary>When the user last clicked in its program (<see cref="Environment.TickCount64"/>), for the next send's wait.</summary>
        public long? ClickedAt;
        /// <summary>The lead's <c>wait</c> calls on this sub-agent in flight: while any is, a turn whose end was reported keeps being confirmed (ConfirmTurnEnd).</summary>
        public int Waiters;
        /// <summary>Whether its lead's waits on the open turn were told of other work that may start meanwhile.</summary>
        public ParallelWork Parallel { get; } = new();
        /// <summary>For a sub-agent on another host, where its transcript was last found there, or its Stop hook said it is: a hint, checked at each read.</summary>
        public string? HostTranscript { get; set; }
        /// <summary>For a sub-agent on another host, what its transcript last said of a question of its own (MainWindow.WslTeams.cs).</summary>
        public (string Turn, QuestionRead Read, DateTimeOffset At)? HostQuestion { get; set; }
        /// <summary>1 while the transcript of its open turn is watched for an end no report tells of (WatchFailure).</summary>
        public int FailureWatched;
        /// <summary>1 while a key that may have answered a prompt is looked into (SettleKey).</summary>
        public int KeySettling;
        /// <summary>For Antigravity, what its screen has shown of its usage limit (WatchAgyQuota).</summary>
        public AgyQuotaWatch AgyQuota { get; } = new();
        /// <summary>1 while <see cref="HostQuestion"/> is kept up.</summary>
        public int QuestionWatched;
        /// <summary>For a Claude Code sub-agent on another host, the looks for a Stop whose report was lost.</summary>
        public LostStopSearch LostStop { get; } = new();
        /// <summary>Whether its transcript is watched for a turn its background work begins (WatchBackgroundWork).</summary>
        public bool BackgroundWatched;
        /// <summary>The turn a look for a typed sign of its usage limit is under way for (CheckQuota); null when none is.</summary>
        public string? QuotaCheckingTurn;
        /// <summary>When the plan of this sub-agent, stopped at its limit, was last looked at for a reset (RefreshLimitsReached).</summary>
        public DateTimeOffset PlanLookedAt;
        /// <summary>A number new with each team record, so a wake key or proof of an earlier launch never matches this one.</summary>
        public long Generation { get; } = Interlocked.Increment(ref s_teamGenerations);
        /// <summary>For a lead, what its wakes have used, carried across relaunches of the pane beside <see cref="Spawns"/> and <see cref="Sends"/>.</summary>
        public WakeLedger WakeLedger { get; init; } = new();
        private LeadWake? _wake;
        /// <summary>For a lead, this launch's wake state machine (MainWindow.TeamWake.cs) over <see cref="WakeLedger"/>.</summary>
        public LeadWake Wake => _wake ??= new LeadWake(WakeLedger);
        /// <summary>For a Claude Code lead, its hooks that wait for a wake (MainWindow.LeadHook.cs).</summary>
        public LeadWaiters? Hooks => Carrier as LeadWaiters;
        /// <summary>For an OpenCode lead, SicTerm's plugin in it (MainWindow.OpenCodeWake.cs).</summary>
        public OpenCodeLink? OpenCode => Carrier as OpenCodeLink;
        /// <summary>For a lead, its own way to be woken (WakeCarrierOf); null for one SicTerm cannot wake.</summary>
        public IWakeCarrier? Carrier { get; init; }
        /// <summary>What the carrier said when it was last asked; at work until then.</summary>
        public WakeHold? CarrierHold { get; set; } = new(WakeReason.Working);
        /// <summary>The lead's plan budget as it was last read for a wake.</summary>
        public WakeBudget WakeBudget => Wake.Budget;
        /// <summary>For a lead, its pane's user-input count as this launch began.</summary>
        public long InputAtLaunch { get; init; }
        /// <summary>
        /// This launch's safety state, read on any thread right before a wake goes: bumped on every transition that makes one
        /// unsafe, and retired before the pane's close or exit types anything.
        /// </summary>
        public WakeSafety Safety { get; } = new();
        /// <summary>For a Claude Code or Antigravity lead, whether this launch was given SicTerm's status line (it may be turned off since).</summary>
        public bool StatusLineAtLaunch { get; init; }
        /// <summary>Whether the lead's last root report said it rests, since when, and whether it said that its turn failed.</summary>
        public bool LeadRests, LeadFailed;
        public DateTimeOffset? LeadRestedAt;
        /// <summary>For a lead, whether the user stopped its last turn, by its own reports.</summary>
        public EscapeStop Stop { get; } = new();
        /// <summary>For a lead, when a turn of its last ended with a failure.</summary>
        public DateTimeOffset? LeadFailedAt;
        /// <summary>A scan for a wake runs, another is to follow, the user's click is still to be answered by one, and the look while results are ready is due (ScanWakeAsync).</summary>
        public bool WakeScanning, WakeRescan, WakePressed, WakeLook;
        /// <summary>Nothing could be sent: until then no wake is tried by itself.</summary>
        public DateTimeOffset WakeRetryAt;
        /// <summary>When the reading the lead's process was last learned from was written (LearnLeadProcess).</summary>
        public DateTimeOffset ProcessReadAt;
    }

    private static long s_teamGenerations;

    private readonly Dictionary<string, PaneTeam> _paneTeams = new(StringComparer.Ordinal);
    /// <summary>The limits Settings → SicTeams sets, as they are now.</summary>
    private TeamLimits TeamLimitsNow => TeamLimits.From(_preferences.TeamRunningLimit, _preferences.TeamHourlyLimit, _preferences.TeamSendLimit, _preferences.TeamWakeLimit);

    /// <summary>Settings → SicTeams' voice, as it is now: read for each lead's rules and each sub-agent's brief.</summary>
    private TeamVoice TeamVoiceNow => TeamVoice.From(_preferences);
    private string? _teamPipe;

    private static readonly string TeamVersion = typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0";

    /// <summary>sic.exe in its own folder beside SicTerm.exe, the folder put first on the PATH of SicTerm's panes.</summary>
    private static string CliFolder => Path.Combine(AppContext.BaseDirectory, "cli");
    private static string CliPath => Path.Combine(CliFolder, "sic.exe");

    private List<TeamProfile> Profiles => TeamProfiles.Merge(_preferences.TeamProfiles, ToolOfAgent, _preferences.AllowYoloMode);

    /// <summary>Settings → SicTeams → Mode as it is: the default permission ceiling (<see cref="TeamTiers"/>).</summary>
    private string TeamModeNow => TeamTiers.DefaultCeiling(_preferences.TeamDefaultCeiling, _preferences.AllowYoloMode);

    /// <summary>Opens the control pipe for this data folder; it closes with the window. A pipe already held (another copy) is logged and left.</summary>
    private void StartTeamServer()
    {
        var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
        _teamPipe = TeamPipe.Name(_options.DataDirectory, sid);
        var host = new TeamBridge(this);
        _ = Task.Run(() => ServeTeamPipeAsync(_teamPipe, host, _lifetime.Token));
        _ = Task.Run(() => PruneTaskFilesAsync(_options.DataDirectory, _lifetime.Token));
        _comms.Added += OnCommsAdded;
        _comms.Dropped += _commsOpened.Drop;
    }

    /// <summary>Old task files go at start and every hour after (TaskFiles.PruneAll): a week in the data folder, a day under %TEMP%.</summary>
    private static async Task PruneTaskFilesAsync(string dataDirectory, CancellationToken stop)
    {
        using var hourly = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                if (TaskFiles.PruneAll(dataDirectory, Path.GetTempPath(), DateTimeOffset.UtcNow) is > 0 and var removed)
                    Diagnostics.Log($"teams: {removed} old task files removed");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        while (await NextTick(hourly, stop).ConfigureAwait(false));

        static async Task<bool> NextTick(PeriodicTimer timer, CancellationToken stop)
        {
            try { return await timer.WaitForNextTickAsync(stop).ConfigureAwait(false); }
            catch (OperationCanceledException) { return false; }
        }
    }

    private static async Task ServeTeamPipeAsync(string name, ITeamHost host, CancellationToken stop)
    {
        var first = true;
        while (!stop.IsCancellationRequested)
        {
            NamedPipeServerStream server;
            try
            {
                server = new NamedPipeServerStream(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Diagnostics.Log("teams: the control pipe could not be opened: " + exception.Message);
                return;
            }
            first = false;
            try { await server.WaitForConnectionAsync(stop).ConfigureAwait(false); }
            catch (OperationCanceledException) { await server.DisposeAsync().ConfigureAwait(false); return; }
            catch (IOException) { await server.DisposeAsync().ConfigureAwait(false); continue; }
            _ = Task.Run(async () =>
            {
                await using (server)
                {
                    try { await TeamServer.ServeAsync(server, host, stop, HostTarget.Local).ConfigureAwait(false); }
                    catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException) { }
                }
            });
        }
    }

    /// <summary>The pipe's calls, carried to the UI thread, where SicTerm's panes are.</summary>
    private sealed class TeamBridge(MainWindow window) : ITeamHost
    {
        public string ServerName => "SicTerm " + TeamVersion;
        public Task<TeamCaller?> AuthenticateAsync(string pane, string token) => window.OnUi(() => window.TeamCallerOf(pane, token));
        public async Task<JsonNode?> CallAsync(TeamCaller caller, string method, JsonObject parameters, CancellationToken cancellationToken) =>
            method is OpenCodeWake.State or OpenCodeWake.Wait or OpenCodeWake.Send ? await window.OpenCodeCallAsync(caller.PaneId, caller.Process, method, parameters, cancellationToken)
                : await window.WithWakeNoteAsync(caller.PaneId, method, await window.TeamCallAsync(caller.PaneId, method, parameters, cancellationToken));
        public void Greeted(TeamCaller caller, string client)
        {
            if (client == TeamProtocol.McpClient) window.DispatcherQueue.TryEnqueue(() => window.ToolsGreeted(caller));
        }
    }

    private Task<T> OnUi<T>(Func<T> work) => OnUi(() => Task.FromResult(work()));

    /// <summary>For work without a result. Without this one, a task it returns would be the result, and its caller would go on before it is done.</summary>
    private Task OnUi(Func<Task> work) => OnUi(async () => { await work(); return true; });

    private Task<T> OnUi<T>(Func<Task<T>> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
            {
                try { done.SetResult(await work()); }
                catch (Exception exception) { done.SetException(exception); }
            }))
            done.SetException(new TeamRefusal(TeamRefusal.Unavailable, "SicTerm is closing."));
        return done.Task;
    }

    private SessionPane? PaneById(string id) => AllPanes.FirstOrDefault(pane => pane.Descriptor.Id == id);

    /// <summary>The caller a pane and token stand for, its Direct switch as it is now; null for no such pane.</summary>
    private TeamCaller? TeamCallerOf(string paneId, string? token = null)
    {
        if (!_paneTeams.TryGetValue(paneId, out var team) || (token is not null && !string.Equals(team.Token, token, StringComparison.Ordinal))) return null;
        if (PaneById(paneId) is not { IsRunning: true } pane) return null;
        return new TeamCaller(paneId, team.Tool, IsChild: team.LeadId is not null, DirectOn: team.DirectOn && team.Equipped) { Host = pane.Descriptor.RunsOn, TokenLifetime = team.TokenLifetime.Token };
    }

    /// <summary>A team pane as it is named to agents (<see cref="TeamIds.Pane"/>), with the host it runs on; one closed since is on its agent's.</summary>
    private string TeamPaneName(string paneId) => TeamIds.Pane(paneId, PaneById(paneId) is { } pane ? pane.Descriptor.Host
        : _preferences.Agents.FirstOrDefault(agent => agent.Id == _commsAgents.GetValueOrDefault(paneId))?.Host);

    private async Task<JsonNode?> TeamCallAsync(string paneId, string method, JsonObject parameters, CancellationToken cancellationToken)
    {
#if SICTERM_TEST_RIG
        // The isolated live test rig refuses every delegation tool its run's allowlist leaves out (configure_teams, MainWindow.Rig.cs).
        RigGateTool(paneId, method);
#endif
        var named = TakeCodexCall(paneId, parameters);
        // Whose call it is, is taken as it arrives: the looks below take a while.
        var (call, submitted) = await OnUi(() => (Arrived(paneId, named), SubmittedSince(paneId, DateTimeOffset.MinValue)));
        if (method is TeamProtocol.List or TeamProtocol.Wait or TeamProtocol.Read or TeamProtocol.Send or TeamProtocol.Close or TeamProtocol.EndTurn or TeamProtocol.Tasks or TeamProtocol.Checkpoint)
            await OnUi(() => CheckJoinsAsync(paneId, Text(parameters, "pane"), cancellationToken, notes: method == TeamProtocol.Tasks));
        // ls asks the carrier for more, and settles then (ListAsync).
        if (method is TeamProtocol.Spawn or TeamProtocol.Wait or TeamProtocol.Read or TeamProtocol.Send or TeamProtocol.Close or TeamProtocol.EndTurn or TeamProtocol.Tasks or TeamProtocol.Checkpoint)
            await OnUi(async () => { await SeeConversationAsync(paneId, always: method is TeamProtocol.Spawn or TeamProtocol.Tasks or TeamProtocol.Checkpoint); Settle(call); });
        if (method == TeamProtocol.WaitAck) return await OnUi(() => WaitWritten(paneId, parameters));
        if (method == TeamProtocol.Wait && WaitAny.Asked(parameters, out var panes)) return await WaitOnAnyAsync(call, panes, parameters, cancellationToken);
        if (method == TeamProtocol.Wait)
        {
            var receipt = WaitReceipt.Asked(parameters);
            // The checks on the UI thread; the wait itself off it, so a long wait holds nothing up.
            // While a wait is in flight, a turn whose end was reported keeps being confirmed from the transcript (ConfirmTurnEnd), however
            // long the agent takes to write its reply: each wait counts itself on the sub-agent and starts a look if none runs.
            var (turns, turn, seconds, waited, key, kept, waitedId) = await OnUi(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                CheckStillThere(call);
                var (_, id, child) = OwnChild(call, Text(parameters, "pane"), TeamPolicy.Observe);
                var turnId = Text(parameters, "turn") ?? throw new TeamRefusal(TeamRefusal.BadRequest, "wait needs the turn spawn or send returned.");
                var hold = parameters["timeout_sec"] is JsonValue value && value.TryGetValue<int>(out var asked) ? asked : TeamLaunch.DefaultWaitSeconds;
                CountWait(paneId, +1);
                // Registered before the turn's end is confirmed, so a wake never races the wait that is collecting the same result.
                // Counted per key and thread-safe: a wake's write already queued refuses once this wait is on its result.
                var waitHold = _wakeWaits.Hold(new WakeKey(id, child.Generation, turnId), paneId);
                // Nor does a wait on any beside this one give it.
                var reserved = child.Turns!.Reserve(turnId);
                Interlocked.Increment(ref child.Waiters);
                try
                {
                    ConfirmTurnEnd(id, child, ask: true);
                    if (child.Turns!.Current?.Id == turnId) FindLostStop(id, child, now: true);
                }
                catch
                {
                    waitHold.Dispose();
                    reserved?.Dispose();
                    Interlocked.Decrement(ref child.Waiters);
                    CountWait(paneId, -1);
                    throw;
                }
                _waitCalls.Add(call);
                return (child.Turns!, turnId, Math.Clamp(hold, 1, TeamLaunch.MaxWaitSeconds), child, waitHold, reserved, id);
            });
            // Of several waits on the turn, the one that is to tell the lead of an upgrade prompt has it to itself.
            AttentionHold? prompt = null;
            try
            {
                // Direct may be off by the time there is an answer, and one joined again its lead's no more, whose wait ends with the join, as it does once the lead is in another
                // conversation: nothing is told or counts as told before that was looked at.
                using var held = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, waited.Joined is null ? CancellationToken.None : waited.TokenLifetime.Token, call.Left);
                try { await turns.WaitAsync(turn, TimeSpan.FromSeconds(seconds), held.Token, collect: false, claim: own => prompt = own).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
                return await OnUi(async () =>
                {
                    if (waited.Joined is not null) await CheckWaitedAsync(call, Text(parameters, "pane"), waitedId, waited, cancellationToken);
                    await SeeConversationAsync(paneId);
                    call.ThrowIfLeft();
                    CheckConversation(call, waited);
                    CheckWaitingLead(paneId);
                    cancellationToken.ThrowIfCancellationRequested();
                    // The prompt it was kept for may be gone, and another there.
                    prompt = turns.KeepAttention(prompt, turn);
                    var result = turns.Answer(turn, collect: !receipt);
                    var tells = turns.TellsPrompt(prompt, receipt, ref result);
                    return WithReceipt(receipt, TeamProtocol.WithRulesNote(WaitReply(call, waited, result), RulesNoteOf(call)), waitedId, waited, tells);
                });
            }
            finally
            {
                Interlocked.Decrement(ref waited.Waiters);
                // Ended at once, on any thread, however the wait ended (answer, timeout, cancellation or error).
                key.Dispose();
                kept?.Dispose();
                prompt?.Dispose();
                // After the wait, whatever it answered: what it left uncollected is looked at again for a wake.
                // Nor does the reading of a reply raise a change of the turns, which its record is to have too.
                DispatcherQueue.TryEnqueue(() => { _waitCalls.Remove(call); CountWait(paneId, -1); QueueWakeScan(paneId); NoteTeam(waitedId); });
            }
        }
        if (method == TeamProtocol.HookLead) return await LeadHookAsync(paneId, parameters, cancellationToken).ConfigureAwait(false);
        if (method == TeamProtocol.Read)
        {
            var target = Text(parameters, "pane");
            // One the user worked with alone is theirs until the hand-back.
            (string Id, PaneTeam Child) Readable()
            {
                var (_, childId, child) = OwnChild(call, target, TeamPolicy.Observe);
                if (child.Turns!.ReadHeld) throw new TeamRefusal(TeamRefusal.TakenOver, "The user worked with this sub-agent while it had no lead. Its conversation can be read once it is handed back.");
                return (childId, child);
            }
            var (transcript, count, asked) = await OnUi(async () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (childId, child) = Readable();
                _comms.ObserveRead(paneId, childId, child.Role, child.Turns!);
                var turns = parameters["turns"] is JsonValue value && value.TryGetValue<int>(out var asked) ? asked : 4;
                return (await ReadsOfAsync(childId, child), Math.Clamp(turns, 1, 20), child);
            });
            if (transcript is null) return new JsonObject { ["messages"] = new JsonArray(), ["note"] = "The sub-agent has not written its transcript yet." };
            try
            {
                var messages = await Task.Run(() => transcript.MessagesAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
                // That took a while: it must still be this lead's, both in the conversations they were in, before any of it is told.
                await OnUi(async () =>
                {
                    await CheckJoinsAsync(paneId, target, cancellationToken);
                    await SeeConversationAsync(paneId);
                    return ReferenceEquals(Readable().Child, asked) ? true : throw new TeamRefusal(TeamRefusal.Exited, "The sub-agent changed while its conversation was read; nothing of it is told.");
                });
                return TeamProtocol.ReadJson(messages.TakeLast(count));
            }
            catch (IOException exception) when (transcript is not LocalChildReads) { throw new TeamRefusal(TeamRefusal.Unavailable, "The sub-agent's transcript could not be read now: " + exception.Message); }
        }
        return await OnUi(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return method switch
            {
                TeamProtocol.List => await ListAsync(call, parameters, cancellationToken),
                TeamProtocol.Spawn => await QueuedSpawnAsync(call, parameters, cancellationToken),
                TeamProtocol.Send => await SendAsync(call, parameters, cancellationToken),
                TeamProtocol.Close => await CloseChildAsync(call, parameters),
                TeamProtocol.EndTurn => await EndTurnAsync(call, parameters, cancellationToken),
                TeamProtocol.Tasks => TasksCall(call, parameters, submitted),
                TeamProtocol.Checkpoint => CheckpointCall(call, parameters, submitted),
                TeamProtocol.HookStop => await HookStopAsync(paneId, parameters),
                TeamProtocol.HookStopFailure => await HookStopFailureAsync(paneId, parameters),
                // The rules as Settings → SicTeams has them now, so a change there reaches every lead started after it, with the
                // pane's launch mark for a Codex lead, whose rollouts record them (LeadSession).
                TeamProtocol.Rules => new JsonObject { ["text"] = TeamSkill.RulesFor(TeamCallerOf(paneId), TeamVoiceNow, _paneTeams.GetValueOrDefault(paneId) is { Tool: "codex", LeadMark: { } mark } ? mark : null,
                    start: parameters["start"] is JsonValue start && start.TryGetValue<bool>(out var starts) && starts) },
                _ => throw new TeamRefusal(TeamRefusal.BadRequest, "No method " + method + ".")
            };
        });
    }

    /// <summary>Each lead's <c>wait</c> calls in flight, on the UI thread: a lead with one is at work.</summary>
    private readonly Dictionary<string, int> _leadWaits = new(StringComparer.Ordinal);

    private void CountWait(string leadId, int change)
    {
        var before = _leadWaits.GetValueOrDefault(leadId);
        var after = Math.Max(0, before + change);
        if (after == 0) _leadWaits.Remove(leadId); else _leadWaits[leadId] = after;
        if ((before == 0) != (after == 0)) QueueCommsRefresh();
    }

    private static string? Text(JsonObject parameters, string name) =>
        parameters[name]?.GetValueKind() == System.Text.Json.JsonValueKind.String ? parameters[name]!.GetValue<string>() : null;

    /// <summary>The caller and the sub-agent it names, once <paramref name="rule"/> allows; refused otherwise. Every tool finds its sub-agent here, so whose it is, is compared with whose call it is here alone.</summary>
    private (TeamCaller Caller, string ChildId, PaneTeam Child) OwnChild(LeadCall call, string? target, Func<bool, TeamCaller, ChildFacts?, TeamDecision> rule)
    {
        var paneId = call.Lead;
        var caller = TeamCallerOf(paneId) ?? throw new TeamRefusal(TeamRefusal.Unauthorized, "This pane is no longer running.");
        // A bare id is a pane on the caller's own host; a name with another host than the pane runs on names no pane.
        if (!TeamIds.TryParsePane(target, caller.Host, out var named, out var childId)) throw new TeamRefusal(TeamRefusal.BadRequest, "Name the sub-agent's pane, as spawn or ls gave it.");
        var child = _paneTeams.GetValueOrDefault(childId);
        DetachIfLeadGone(childId, child);
        if (child is not null && JoinEnded(childId, child) is { } ended)
        {
            EndJoin(childId, child, ended);
            child = null;
        }
        if (child is not null) TakeQuotaReset(childId, child);
        if (_paneTeams.GetValueOrDefault(paneId) is { LeadId: null } leads) LearnConversation(paneId, leads);
        // Where it runs is what SicTerm itself has of the pane, or of the sub-agent it started, never what the caller named.
        var runsOn = PaneById(childId)?.Descriptor.RunsOn ?? child?.RunsOn;
        var facts = child?.Turns is { } turns ? ChildFacts.Of(named, runsOn, childId, child.LeadId, turns.State, turns.Control, HostOn(runsOn)) : null;
        if (facts is not null) facts = facts with { Elsewhere = IsElsewhere(call, child!) };
        var decision = rule(_preferences.AllowAgentTeams, caller, facts);
        if (!decision.Allowed) throw decision.Reason == TeamRefusal.UnknownPane && UnjoinedPanes(paneId).FirstOrDefault(pane => pane.Descriptor.Id == childId) is { Descriptor.Team: { } record }
            ? TeamRejoin.Refusal(record.Role, NotJoinedReason(childId)) : decision.ToRefusal();
        return (caller, childId, child!);
    }

    /// <summary>
    /// Limit reached goes from a sub-agent once the limit it stopped at has reset, whoever asks: with the presence timer, since no event tells of it
    /// (<see cref="QuotaSignals.LookAt"/>).
    /// </summary>
    private void RefreshLimitsReached()
    {
        if (_paneTeams.Count == 0) return;
        var now = DateTimeOffset.UtcNow;
        foreach (var (id, child) in _paneTeams.ToArray())
        {
            if (child.Turns is not { } turns || PaneById(id) is not { } pane) continue;
            switch (QuotaSignals.LookAt(pane.LimitShown, turns.State, now - child.PlanLookedAt))
            {
                case LimitLook.TakeOff: TurnsChanged(id); break;
                case LimitLook.ReadPlan: child.PlanLookedAt = now; TakeQuotaReset(id, child); break;
            }
        }
    }

    /// <summary>
    /// A Codex sub-agent stopped at its usage limit takes a send again once SicTerm's reading of the plan it runs on shows that the limit has reset
    /// (<see cref="QuotaSignals.ResetSince"/>): its own record may not have known when, and a limit can be reset early. Looked at as its lead asks for it and now
    /// and then, by what is known then; the plan is read again for the next time. A login to another account since then says nothing of the one it runs on.
    /// Claude Code's reading does not say whose it is, and panes of several accounts write the one, so it frees none.
    /// </summary>
    private void TakeQuotaReset(string childId, PaneTeam child)
    {
        if (child is not { Tool: "codex", Turns: { State: ChildState.Quota, Current: { EndedAt: { } stoppedAt } turn } turns } || PaneById(childId)?.Descriptor is not { } pane) return;
        Sic.Core.Limits.LimitReading? reading = null;
        if (pane.Host is not null) reading = HostAgentInPane(pane) is { } there && Sic.Core.Limits.HostPlanSource.Of(there) is { } source ? _bridges.Readings.ForStop(source, _limitReadings.GetValueOrDefault(source.PlanId(ChatGptPlanId)), stoppedAt) : null;
        else if (AgentInPane(pane) is { } here && LocalAgentOf("codex") is { } codex && LocalAgents.ShareHome(codex, here))
        {
            if (!(_chatGptAccount.Current?.Since > stoppedAt)) reading = _limitReadings.GetValueOrDefault(ChatGptPlanId);
            _ = FreshenSpentPlanAsync("codex");
        }
        if (reading is null || !QuotaSignals.ResetSince(reading, stoppedAt, DateTimeOffset.UtcNow) || !turns.QuotaReset(turn.Id)) return;
        Diagnostics.Log($"teams: {childId} takes a send again: the usage limit {turn.Id} stopped at has reset, by the plan's own reading");
    }

    /// <summary>ls, once the lead's carrier has said whether the lead can be woken now.</summary>
    private async Task<JsonNode> ListAsync(LeadCall call, JsonObject parameters, CancellationToken cancellationToken)
    {
        var paneId = call.Lead;
        // Read while the carrier is asked, and none for a sub-agent, which starts nothing.
        IReadOnlyList<AgentDefinition> Eligible() => TeamCallerOf(paneId) is { IsChild: false } caller ? SpawnModels.Agents(caller.Host, Profiles, _preferences.Agents) : [];
        var asked = Eligible();
        var models = SpawnModels.ReadAsync(asked, _consultModels, cancellationToken);
        if (_paneTeams.GetValueOrDefault(paneId) is { LeadId: null, DirectOn: true } team)
        {
            // With usage limits hidden nothing says that a reading will follow the turn's end, so none of before it promises a wake.
            await AskCarrierAsync(team, budget: _preferences.TeamAutoWake, DateTimeOffset.UtcNow);
            // Without the newest reading what there is may be from before a compaction, so all is given, as when it is asked for.
            if (WaitReceipt.Asked(parameters) && !await SeeContextNowAsync(paneId, team, cancellationToken)) parameters["full"] = true;
            cancellationToken.ThrowIfCancellationRequested();
        }
        // Settings may have changed meanwhile.
        var known = await SpawnModels.CurrentAsync(models, asked, Eligible, _consultModels, cancellationToken);
        Settle(call);
        return List(call, parameters, known);
    }

    /// <summary>
    /// The newest reading of a lead's context window, by which ls may leave the rules out: a compaction since the last one shows in it. An agent tells of a response a
    /// moment after the calls in it, and after a rest that is the only word of it there is: it is waited for shortly (<see cref="RulesDelivery.SeeNowAsync"/>), and without it the rules are given. A distribution's answer comes after the look that asks for it.
    /// </summary>
    /// <returns>Whether it was read in time.</returns>
    private Task<bool> SeeContextNowAsync(string paneId, PaneTeam team, CancellationToken cancellationToken) => RulesDelivery.SeeNowAsync(
        stop => PaneById(paneId)?.Descriptor.SessionId is { } session ? RefreshContextAsync(session, cancellationToken: stop) : Task.CompletedTask,
        () => PaneById(paneId) is { Descriptor.SessionId: not null } pane && (_hostContextAsking.Contains(paneId) || RulesOf(pane, team).WantsNewer(DateTimeOffset.UtcNow)),
        TimeProvider.System, cancellationToken);

    /// <param name="parameters">ls's own: whether it asks for everything (<see cref="RulesDelivery.AsksForAll"/>), and whether its caller sends the receipt back.</param>
    /// <param name="models">The models known of the agents here (<see cref="SpawnModels"/>); null leaves them out.</param>
    private JsonNode List(LeadCall call, JsonObject? parameters = null, JsonObject? models = null)
    {
        var paneId = call.Lead;
        var caller = TeamCallerOf(paneId) ?? throw new TeamRefusal(TeamRefusal.Unauthorized, "This pane is no longer running.");
        var lead = TeamPolicy.Lead(_preferences.AllowAgentTeams, caller);
        // A sub-agent never may direct (TeamPolicy.Lead), so it gets neither posture nor rules.
        var directing = caller.DirectOn && lead.Allowed;
        if (_paneTeams.GetValueOrDefault(paneId) is { LeadId: null } asks) LearnConversation(paneId, asks);
        // The notes of a plan at its limit are of this PC's accounts: a caller that may not see them causes no read of them either.
        var scope = new TeamHostScope(caller.Host, _preferences.Agents);
        var hintGroups = scope.SeesLimits ? KeptAgyGroups() : null;
        // Where each profile can start now: the hosts the caller reaches on which its agent is on. An agent not found, or switched off, has its
        // profiles listed as none agents may start, until it is found.
        var starts = TeamProfiles.Starts(caller.Host, HostChoices, Profiles, _preferences.Agents);
        // Made before the answer: a sub-agent whose usage limit has reset is taken off it here (TakeQuotaReset), and the slots, the reminder and the tasks are to say the same of it.
        var children = _paneTeams.Where(entry => entry.Value.LeadId == paneId && PaneById(entry.Key) is not null).Select(entry =>
        {
            var (id, child) = entry;
            var pane = PaneById(id)!;
            TakeQuotaReset(id, child);
            var item = new JsonObject
            {
                ["pane"] = TeamPaneName(id), ["host"] = pane.Descriptor.RunsOn.ToString(), ["role"] = child.Role, ["profile"] = child.Profile?.Id, ["agent"] = pane.Descriptor.AgentId,
                ["state"] = child.Turns!.State.ToString().ToLowerInvariant(), ["control"] = child.Turns.Control == ChildControl.User ? "user" : "lead",
                ["effort"] = child.Effort?.Report(),
                ["model_request"] = child.Effort?.ModelReport(),
                ["model"] = child.Turns.Model ?? child.Effort?.Model ?? child.Profile?.Model, ["model_verified"] = child.Turns.Model is not null,
                ["turns"] = child.Turns.Turns.Count, ["folder"] = pane.Descriptor.WorkingDirectory,
                // Every turn the lead has not heard the end of, the sub-agent's own among them (origin self), with wait's word for it now.
                ["pending_turns"] = new JsonArray([.. child.Turns.PendingTurns.Select(pending =>
                {
                    var turn = new JsonObject { ["turn"] = pending.Turn.Id, ["status"] = pending.Status, ["origin"] = pending.Turn.Self ? "self" : "lead" };
                    if (pending.Turn.Follows is { } follows) turn["follows"] = follows;
                    if (pending is { Status: WaitAnswer.Blocked, Turn.BlockedKind: { } waitsFor }) turn["kind"] = waitsFor;
                    return (JsonNode)turn;
                })])
            };
            if (child.WorktreeShown is { } wt) item["worktree"] = new JsonObject { ["path"] = wt.Path, ["branch"] = wt.Branch };
            if (TeamWake.NotHere(child.LeadConversation, call.Caller(LeadIsIn(paneId))) is { } notHere) item["auto_wake"] = notHere;
            return (JsonNode)item;
        }).ToArray();
        // Its sub-agents from before SicTerm was closed that it does not have again.
        var apart = UnjoinedPanes(paneId).Select(pane =>
        {
            var (id, record) = (pane.Descriptor.Id, pane.Descriptor.Team!);
            var item = new JsonObject { ["pane"] = TeamPaneName(id), ["host"] = pane.Descriptor.RunsOn.ToString(), ["role"] = record.Role, ["agent"] = pane.Descriptor.AgentId, ["reason"] = TeamRejoin.InList(NotJoinedReason(id)) };
            if (record.Worktree is { } wt) item["worktree"] = new JsonObject { ["path"] = wt.Path, ["branch"] = wt.Branch };
            return (JsonNode)item;
        }).ToArray();
        var answer = new JsonObject
        {
            ["pane"] = TeamPaneName(paneId), ["host"] = caller.Host.ToString(), ["direct"] = caller.DirectOn, ["may_direct"] = lead.Allowed, ["why_not"] = lead.Allowed ? null : lead.Message,
            // Live, as Direct is now: the rules a lead read as it started cannot follow the header's switch (PutIn, below).
            ["posture"] = null,
            // An Antigravity lead's launch mark: its transcript records this answer, which ties its conversation to this pane (LeadSession).
            [AgyHistoryReader.LeadMarkKey] = _paneTeams.GetValueOrDefault(paneId) is { Tool: "agy", LeadMark: { } mark } ? mark : null,
            // Whether SicTerm can wake this lead when results are ready, live as Settings → SicTeams has it (MainWindow.TeamWake.cs).
            ["auto_wake"] = directing && _paneTeams.GetValueOrDefault(paneId) is { } team && PaneById(paneId) is { } leadPane ? WakeStatusOf(paneId, team, leadPane).For(call, LeadIsIn(paneId)).Json() : null,
            // How many more sub-agents may run; null for a pane that may not direct.
            ["slots"] = SlotsFor(call)?.Json(),
            // Other approved work may start beside what is running; null while none runs, with no result to collect, or no more may.
            ["parallel"] = ParallelNoteOf(call),
            // The lead's own open tasks; null for one that noted none, and for a sub-agent.
            ["tasks"] = caller.IsChild ? null : TasksJson(call),
            ["children"] = new JsonArray(children),
            // Where else sub-agents may run, and the folders they may be given there; null while no distribution is on.
            ["hosts"] = HostsJson(caller.Host),
            ["profiles"] = new JsonArray([.. TeamProfiles.Presented(Profiles).Select(profile =>
            {
                var item = new JsonObject
                {
                    ["id"] = profile.Id, ["name"] = profile.Name, ["agent"] = profile.Agent, ["permission_mode"] = profile.PermissionMode,
                    ["model"] = TeamProfiles.ModelOf(profile, ToolOfAgent(profile.Agent)) ?? "the agent's default", ["agents_may_start"] = starts[profile.Id].MayStart
                };
                if (starts[profile.Id].Hosts is { } on) item["hosts"] = new JsonArray([.. on.Select(host => JsonValue.Create(host.ToString()))]);
                if (QuotaHintOf(scope, profile, hintGroups) is { } hint) item["quota"] = QuotaSignals.HintJson(hint);
                return (JsonNode)item;
            })])
        };
        // Of this PC's accounts, so for a lead here alone. Beside the profiles, never in them: it changes with every reading, and they are left out while they do not.
        if (PlanHeadroomFor(scope, directing) is { } headroom) answer["plan_headroom"] = headroom;
        if (models is not null) answer[SpawnModels.Field] = models;
        if (apart.Length > 0) answer["not_joined"] = new JsonArray(apart);
        // The whole rules, live as Settings → SicTeams has them, for leads that never read the server's instructions or read
        // them before a change; last, so the short facts above come first in any view that cuts a long answer. Left out, with the
        // posture, for a lead known to have them still, and so are the profiles and the models: nothing else of the answer ever is.
        return LeadRules(call, answer, TeamSkill.Posture(directing), TeamSkill.LsRules(directing, TeamVoiceNow), parameters ?? []);
    }

    /// <summary>
    /// The pool <paramref name="profile"/> would draw on, when SicTerm's kept reading of the account's plan shows it at its limit
    /// (<see cref="QuotaSignals.Hint"/>): advice for ls and spawn alone, since the reading may be stale or another account's. It
    /// is given from what is already known, with no file read on the window's thread; a spent pool is then read again in the
    /// background (<see cref="FreshenSpentPlanAsync"/>), so a fresher reading below the limit, or Codex logged in to another
    /// account since, clears the note for the next call. None, and nothing read again, for a caller or an agent on another host
    /// (<see cref="TeamHostScope.SeesLimitsOf"/>).
    /// </summary>
    private QuotaHint? QuotaHintOf(TeamHostScope scope, TeamProfile profile, AgyQuotaGroups? groups, string? model = null)
    {
        var agent = _preferences.Agents.FirstOrDefault(agent => agent.Id == profile.Agent);
        if (!scope.SeesLimitsOf(agent)) return null;
        var tool = agent?.ToolId ?? profile.Agent;
        var hint = QuotaSignals.Hint(tool, model ?? TeamProfiles.ModelOf(profile, tool), _limitReadings, groups, DateTimeOffset.UtcNow);
        if (hint is not null) _ = FreshenSpentPlanAsync(tool);
        return hint;
    }

    /// <summary>The tool an agent id starts as Settings → Agents defines it (<see cref="AgentDefinition.ToolId"/>); the id itself for one not there.</summary>
    private string ToolOfAgent(string agentId) => _preferences.Agents.FirstOrDefault(agent => agent.Id == agentId)?.ToolId ?? agentId;

    /// <summary>The tool a pane on this PC's Windows runs; null for a pane on another host, whose accounts, logs and databases are not this PC's.</summary>
    private string? LocalToolOf(SavedPane pane) => pane.Host is null ? ToolOfAgent(pane.AgentId) : null;

    /// <summary>
    /// The agent on this PC's Windows whose account and home stand for <paramref name="tool"/>: the one that runs, the built-in one first,
    /// else the built-in one or the first defined to start it (<see cref="LocalAgents.For"/>).
    /// </summary>
    private AgentDefinition? LocalAgentOf(string tool) => LocalAgents.For(_preferences.Agents, tool, AllPanes.Where(pane => pane.IsRunning).Select(pane => pane.Descriptor));

    /// <summary>The agent as the pane runs it, with the pane's own history home (<see cref="LocalAgents.InPane"/>); null for one not on this PC's Windows.</summary>
    private AgentDefinition? AgentInPane(SavedPane pane) => LocalAgents.InPane(_preferences.Agents, pane);

    /// <summary>Whether a host is turned on: this PC's Windows is, and a WSL2 distribution enabled in Settings → Agents.</summary>
    private bool HostOn(HostTarget? host) => host is null or { IsLocal: true } || WslHostOf(host) is { Enabled: true };

    /// <summary>Antigravity's quota groups as last read from beside its reading; null before the first read or when none are kept.</summary>
    private AgyQuotaGroups? _keptAgyGroups;
    private DateTimeOffset _keptAgyGroupsRead = DateTimeOffset.MinValue;
    private bool _keptAgyGroupsReading;

    /// <summary>
    /// Antigravity's quota groups for ls and spawn, as already known, with no file read on the window's thread: the file is read
    /// again in the background at most every few seconds, for the next call. A read that fails keeps the groups known before.
    /// </summary>
    private AgyQuotaGroups? KeptAgyGroups()
    {
        if (!_closing && !_keptAgyGroupsReading && DateTimeOffset.UtcNow - _keptAgyGroupsRead >= SpentPlanReread) _ = ReadKeptAgyGroupsAsync();
        return _keptAgyGroups;
    }

    private async Task ReadKeptAgyGroupsAsync()
    {
        _keptAgyGroupsReading = true;
        _keptAgyGroupsRead = DateTimeOffset.UtcNow;
        var data = _options.DataDirectory;
        try
        {
            var (read, groups) = await Task.Run(() => (AgyStatusLine.TryReadGroups(data, out var kept), kept));
            // A file that could not be read keeps the groups known before; none kept is an answer, and clears them.
            if (read) _keptAgyGroups = groups;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        finally { _keptAgyGroupsReading = false; }
    }

    // One ContentDialog at a time per window. Re-evaluate each request after its predecessors have answered. The gate is
    // held until the request is refused or has reserved its slot, never while a worktree or a pane is made.
    private readonly SemaphoreSlim _spawnGate = new(1, 1);
    /// <summary>Spawn requests waiting or being asked about, per lead and across the window; at most <see cref="SpawnQueueFor"/>.</summary>
    private readonly Dictionary<string, int> _pendingByLead = new(StringComparer.Ordinal);
    private int _pendingSpawns;
    /// <summary>
    /// Awaited by a spawn after its worktree and its last look at the lead's conversation, just before the launch is checked
    /// and its pane made; null except while the smoke checks a launch whose approval changes at that moment.
    /// </summary>
    private Func<Task>? _spawnCommitPause;
    /// <summary>Verification: runs on the worker that makes a sub-agent's process, right before its launch begins.</summary>
    private Action<FirstLaunch>? _launchBegins;

    private async Task<JsonNode?> QueuedSpawnAsync(LeadCall call, JsonObject parameters, CancellationToken stop)
    {
        var paneId = call.Lead;
        if (RecordsHeld) throw Quitting();
        var count = _pendingByLead.GetValueOrDefault(paneId);
        var (perLead, inWindow) = SpawnQueueFor(call, parameters);
        if (count >= perLead || _pendingSpawns >= inWindow)
            throw new TeamRefusal(TeamRefusal.Busy, "The SicTerm sub-agent queue is full. No sub-agent started.");
        _pendingByLead[paneId] = count + 1;
        _pendingSpawns++;
        var held = false;
        var pending = true;
        void Release()
        {
            if (!pending) return;
            pending = false;
            _pendingSpawns--;
            if (--_pendingByLead[paneId] == 0) _pendingByLead.Remove(paneId);
            if (held) _spawnGate.Release();
        }
        try
        {
            await _spawnGate.WaitAsync(stop);
            held = true;
            stop.ThrowIfCancellationRequested();
            return await SpawnAsync(call, parameters, stop, Release);
        }
        finally { Release(); }
    }

    /// <summary>No sub-agent is started, nor any further prepared, once SicTerm is to quit: it would come after the records were held, and after the agents were asked to exit.</summary>
    private static TeamRefusal Quitting() => new(TeamRefusal.Unavailable, QuittingText);

    private async Task<bool> RefreshLeadSessionAsync(SessionPane lead, PaneTeam team, CancellationToken stop)
    {
        // A session linked by a guess is not known to be this pane's: neither consent nor a wake rests on it.
        if (team.LinkGuessed) return false;
        var run = lead.CurrentRunKey;
        // Known before anything is answered: without it a Claude Code lead's conversation is not (LeadSession.Current).
        await LearnLeadProcessAsync(lead, team);
        stop.ThrowIfCancellationRequested();
        if (!lead.IsCurrentRun(run)) return false;
        var pane = lead.Descriptor;
        var process = lead.AgentProcess;
        var data = _options.DataDirectory;
        var others = AllPanes.Where(other => other != lead)
            .SelectMany(other => new[] { other.Descriptor.SessionId, _paneTeams.GetValueOrDefault(other.Descriptor.Id)?.Conversation.SessionId })
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var before = team.Conversation;
        var bound = pane with { SessionId = before.SessionId ?? pane.SessionId };
        var mark = team.LeadMark;
        var id = await Task.Run(() => LeadSession.Current(bound, team.Tool, data, team.LaunchedAt, process, others, mark), stop);
        stop.ThrowIfCancellationRequested();
        // Looked for by the process of the run before: it says nothing of the one there now.
        if (!lead.IsCurrentRun(run)) return false;
        if (team.Conversation != before || lead.Descriptor.SessionId != pane.SessionId)
            return id is not null && team.Conversation.SessionId == id;
        if (id is null) return false;
        team.Conversation = before.Observe(id);
        if (!string.Equals(before.SessionId, id, StringComparison.OrdinalIgnoreCase)) { LeadSessionChanged(lead.Descriptor.Id); QueueTeamNote(lead.Descriptor.Id); }
        return true;
    }

    private async Task<JsonNode?> SpawnAsync(LeadCall call, JsonObject parameters, CancellationToken stop, Action reserved)
    {
        var paneId = call.Lead;
        var lead = PaneById(paneId) ?? throw new TeamRefusal(TeamRefusal.Unauthorized, "This pane is no longer running.");
        var team = _paneTeams[paneId];
        var run = lead.CurrentRunKey;
        var role = TeamText.OneLine(Text(parameters, "role"), 60);
        var task = TeamText.Clean(Text(parameters, "task"));
        if (role.Length == 0 || task.Trim().Length == 0) throw new TeamRefusal(TeamRefusal.BadRequest, "spawn needs a role and a task.");
        var requestedEffort = SpawnEffort.Read(parameters);
        var requestedModel = SpawnModel.Read(parameters);
        var profileId = Text(parameters, "profile");
        if (parameters["host"] is not null && Text(parameters, "host") is null) throw new TeamRefusal(TeamRefusal.BadRequest, "The host is local, or a WSL distribution as wsl:<name>.");
        var useWorktree = parameters["worktree"]?.GetValueKind() == System.Text.Json.JsonValueKind.True;
        // The ask in a few words, the lead's own or taken from the task: it names the brief, the worktree and the handoff line.
        var summary = TaskFiles.SummaryOf(Text(parameters, "summary"), task);
        var policy = TeamPolicy.Lead(_preferences.AllowAgentTeams, TeamCallerOf(paneId)
            ?? throw new TeamRefusal(TeamRefusal.Unauthorized, "This pane is no longer running."));
        if (!policy.Allowed) throw policy.ToRefusal();
        // Where it is to run: named, the profile's own, or the lead's. Until the start is approved nothing is asked of another host, so its
        // folders are judged by their names alone; what is really there is looked at once it is connected for the start.
        var target = SpawnTarget.Of(Text(parameters, "host"), profileId, lead.Descriptor.RunsOn, Profiles, _preferences.Agents);
        var there = TeamPolicy.OnHost(TeamCallerOf(paneId)!, target, HostOn(target));
        if (!there.Allowed) throw there.ToRefusal();
        SpawnTarget.CheckProfile(target, profileId, Profiles, _preferences.Agents);
        List<TeamProfile> ProfilesThere() => ProfilesOn(target);
        // As folders are compared across hosts (HostPath.KeyOf): a lead on another host names its own host's paths. On this PC, the path as given.
        var folder = SpawnTarget.Folder(Text(parameters, "folder"), target, lead.Descriptor.RunsOn, lead.Descriptor.FolderKey);
        IHostRuntime runtime = target.IsLocal ? LocalHostRuntime.Instance : HostFolders.ByName(target);
        // The conversation SicTerm confirms the lead is in now; null when it cannot (no record of a switch, or history that could
        // not be read in full). An approval and Allow for the rest hold only for the conversation they were granted for, so an
        // unconfirmed start is always asked, under Once per conversation too, and Allow for the rest is not offered. Under Never the
        // lead's Direct is what allows a built-in, whichever conversation it is in (SpawnChoice.UnaskedTier).
        // The carrier finds it too, by its agent's own word: the sub-agent's results will be for that one (AddChild).
        await AskCarrierAsync(team);
        var canTrack = await RefreshLeadSessionAsync(lead, team, stop);
        var conversation = team.Conversation;
        // The approvals held are those of the conversation confirmed: none of them is the caller's when it is known to call from another (LeadCall.Confirmed). It is asked then, for this start alone.
        string? ConfirmedFor(bool tracked) => tracked ? call.Confirmed(conversation.SessionId, LeadIsIn(paneId)) : null;
        var confirmedFor = ConfirmedFor(canTrack);
        canTrack = confirmedFor is not null;
        // Only now: that look may have found the lead in another conversation, where the tasks of the one before are gone.
        CheckConversation();
        var listed = TaskNamed(call, parameters);
        var askedNow = false;
        team.Spawns.RemoveAll(time => DateTimeOffset.UtcNow - time >= TimeSpan.FromHours(1));
        DateTimeOffset? charged = null;
        void ChargeQuestion()
        {
            charged = DateTimeOffset.UtcNow;
            team.Spawns.Add(charged.Value);
        }
        // Part of every check, that of the launch right before the pane and its record are made and the one before its process included.
        void CheckConversation()
        {
            stop.ThrowIfCancellationRequested();
            if (RecordsHeld) throw Quitting();
            if (!ReferenceEquals(team.Conversation, conversation) || _paneTeams.GetValueOrDefault(paneId) != team || !lead.IsRunning || !lead.IsCurrentRun(run))
                throw ConversationEnded();
            // The approvals are those of the conversation the pane is in.
            if (LeftBehind(call)) throw InAnother();
        }
        static TeamRefusal ConversationEnded() => new(TeamRefusal.Unauthorized, "The directing conversation has ended.");
        static TeamRefusal InAnother() => new(TeamRefusal.OtherConversation, "This pane is in another conversation now. No sub-agent started.");

        async Task<T> Ask<T>(Func<Task<T>> show)
        {
            CheckConversation();
            try { return await show(); }
            catch (TeamRefusal) { throw; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                Diagnostics.Log("teams: confirmation failed: " + error.Message);
                throw new TeamRefusal(TeamRefusal.Unavailable, "SicTerm could not show the confirmation. No sub-agent started.");
            }
        }

        List<string> AllowedFolders() => SpawnTarget.Roots(target, lead.Descriptor.RunsOn, lead.Descriptor.FolderKey, RootFor(lead.Descriptor.FolderKey), Folders);

        // The access level this start has with no question: the default one, for a built-in under Never; null where it is asked about.
        string? UnaskedNow() => ProfilesThere().FirstOrDefault(item => item.Id == profileId) is { } asked && _preferences.Agents.FirstOrDefault(item => item.Id == asked.Agent) is { } its
            ? new SpawnChoice(asked, its, requestedEffort).UnaskedTier(_preferences) : null;
        // Else that of the approval, where one holds.
        string? TierNow() => UnaskedNow() ?? (conversation.Holds(confirmedFor, target) ? conversation.ConsentOn(target)!.Tier : null);

        // The named request always needs its switch. The profile that starts is the one the given ceiling resolves to: only
        // that of an approval that holds, or the one just granted, or the default one under Never, decides it.
        (TeamProfile Named, TeamProfile Profile, AgentDefinition Agent) Decide(string? tier)
        {
            CheckConversation();
            var caller = TeamCallerOf(paneId)!;
            var at = DateTimeOffset.UtcNow;
            var running = RunningChildrenOf(paneId, team);
            var lastHour = team.Spawns.Count(spawned => at - spawned < TimeSpan.FromHours(1))
                - (charged is { } whenShown && at - whenShown < TimeSpan.FromHours(1) ? 1 : 0);
            var profiles = ProfilesThere();
            var yolo = _preferences.AllowYoloMode;
            // A YOLO profile asked for while YOLO mode is off is not listed; the refusal says why rather than that there is none (TeamPolicy.Spawn).
            var named = profiles.FirstOrDefault(item => item.Id == profileId) ?? (yolo ? null : TeamProfiles.Yolo().FirstOrDefault(item => item.Id == profileId));
            var agent = _preferences.Agents.FirstOrDefault(item => item.Id == named?.Agent);
            // The new pane goes beside the lead, so the lead counts toward the panes running: only a pane resuming itself leaves itself out.
            var panes = LiveOrStarting(lead) + 1;
            var facts = new SpawnFacts(named, agent?.IsOn == true, folder, AllowedFolders(), running, lastHour, panes, agent?.ToolId,
                Host: target, HostOn: HostOn(target), Runtime: runtime, Yolo: yolo);
            var decision = TeamPolicy.Spawn(_preferences.AllowAgentTeams, TeamLimitsNow, caller, facts);
            if (!decision.Allowed) throw decision.ToRefusal();
            var profile = tier is not null
                ? TeamTiers.Resolve(named!, tier, profiles, agent!.ToolId) ?? throw NoProfile(named!, agent!, tier)
                : named!;
            TeamLaunch.RefuseCustomClaudeSettings(agent!.ToolId, agent.Arguments, profile.Arguments);
            return (named!, profile, agent);
        }

        static TeamRefusal SettingsChanged() => new(TeamRefusal.SettingsChanged,
            "The sub-agent settings changed during confirmation. No sub-agent started.");

        var (named, profile, definition) = Decide(TierNow());
        // Options no sub-agent on another host is given are refused before anything is asked.
        if (!target.IsLocal) HostChildOptions.Check(definition, profile, yolo: _preferences.AllowYoloMode);
        // The named profile's pin first, then the starting one's: a ceiling's substitute never lets a conflicting model through.
        var effort = SpawnEffort.ForStart(definition, named, profile, requestedEffort, requestedModel, ProfilesThere());
        var requested = new SpawnChoice(named, definition, requestedEffort);
        // The budget of the plan the sub-agent would draw on, by the model it would start with (the profile's, or the effort's), after
        // the count limits Decide applies; checked again before anything is asked, and at the launch itself (CheckLaunch). The budgets are of
        // this PC's plans: nothing of them is read before Decide has allowed the sub-agent its host and folder, nor for a lead or a
        // sub-agent on another host. The readings are loaded first, if no pane of their agent has run yet.
        var ownPlans = new TeamHostScope(lead.Descriptor.RunsOn, _preferences.Agents).SeesLimitsOf(definition);
        if (ownPlans) await LoadBudgetReadingsAsync();
        var provider = ownPlans ? await BudgetProviderAsync(definition, profile, effort.BudgetModel, null) : null;
        CheckConversation();
        void CheckBudget()
        {
            if (!ownPlans) return;
            var budget = TeamPolicy.Budget(BudgetOf(definition.ToolId, effort.BudgetModel ?? profile.Model, provider));
            if (!budget.Allowed) throw budget.ToRefusal();
        }
        CheckBudget();
        void CheckSettings()
        {
            CheckConversation();
            var current = ProfilesThere().FirstOrDefault(item => item.Id == profileId);
            var agent = _preferences.Agents.FirstOrDefault(item => item.Id == named.Agent);
            if (current is null || agent is not { IsOn: true } || !requested.Matches(current, agent)
                || !current.AllowSpawn) throw SettingsChanged();
        }

        // The conversation a question's answer is for: confirmed again once it is answered, and the same as when it opened.
        async Task<string?> AnsweredFor()
        {
            var tracked = await RefreshLeadSessionAsync(lead, team, stop);
            CheckConversation();
            return TeamConversation.Confirmed(confirmedFor, ConfirmedFor(tracked));
        }

        // The request decided anew by the settings as they are, before it is asked about: one that is refused by now is never asked.
        void DecideAgain()
        {
            var (namedNow, startsNow, agentNow) = Decide(TierNow());
            if (!requested.Matches(namedNow, agentNow)) throw SettingsChanged();
            (named, profile, definition) = (namedNow, startsNow, agentNow);
            if (!target.IsLocal) HostChildOptions.Check(definition, profile, yolo: _preferences.AllowYoloMode);
            effort = SpawnEffort.ForStart(definition, named, profile, requestedEffort, requestedModel, ProfilesThere());
            CheckBudget();
        }

        // The window shows one dialog at a time, and one before this question (the setup guide, say) may change what it is asked by: the switches, the
        // default ceiling, whether each start is asked at all. So all of it is read once the window is free, and nothing is awaited from there until the question is open.
        SpawnQuestion question;
        // The level it starts under with no question, as it was when that was decided; null once a question or an approval is what allows it.
        string? unasked;
        while (true)
        {
            DecideAgain();
            unasked = requested.UnaskedTier(_preferences);
            question = unasked is not null ? SpawnQuestion.None : conversation.QuestionFor(profile, definition, effort.ConsentModel, confirmedFor, _preferences.TeamSpawnPrompt);
            if (question == SpawnQuestion.None || !SpawnQuestionWaits(question)) break;
            await DialogsClosedAsync(stop);
            if (ownPlans) provider = await BudgetProviderAsync(definition, profile, effort.BudgetModel, null);
        }
        if (question == SpawnQuestion.First)
        {
            // The profiles and the default ceiling as the question shows them.
            var (original, ceilingBefore) = (ProfilesThere(), TeamModeNow);
            // Ticks and the ceiling start from the approval only where it holds; one granted elsewhere decides nothing here.
            var held = conversation.Holds(confirmedFor, target) ? conversation.ConsentOn(target) : null;
            var answer = await Ask(() => ConfirmFirstSpawnAsync(lead, named, definition, role, folder, SpawnTarget.RootOf(folder, AllowedFolders()), task, requestedEffort, requestedModel, useWorktree, held, canTrack, ChargeQuestion, stop));
            askedNow = true;
            var grantedFor = await AnsweredFor();
            CheckSettings();
            // The start resolves against the profiles as they are, saved as the default or not: a Manual only profile is never put in the
            // request's place.
            var answeredTier = answer.Consent.Tier;
            var saves = answer.SaveAsDefault;
            // The default the question said the save changes is the one it changes.
            if (saves && TeamModeNow != ceilingBefore) throw SettingsChanged();
            // A YOLO ceiling is one only while YOLO mode is on.
            if (answeredTier == TeamTiers.Yolo && !_preferences.AllowYoloMode) throw SettingsChanged();
            var shown = TeamTiers.Resolve(named, answeredTier, original, definition.ToolId) ?? throw NoProfile(named, definition, answeredTier);
            var profilesNow = ProfilesThere();
            profile = TeamTiers.Resolve(named, answeredTier, profilesNow, definition.ToolId) ?? throw SettingsChanged();
            if (profile.Id != shown.Id) throw SettingsChanged();
            effort = SpawnEffort.ForStart(definition, named, profile, requestedEffort, requestedModel, profilesNow);
            if (!answer.Consent.Covers(profile, definition, effort.ConsentModel))
            {
                if (TeamTiers.Level(profile, definition.ToolId) == TeamLevel.Custom) throw SpawnDeclined();
                throw SettingsChanged();
            }
            // The new approval replaces the old one with its own answer (plain Allow ends an earlier Allow for the rest), granted
            // for the conversation confirmed when the question opened and answered, or for this start alone.
            conversation.Approve(answer.Consent, grantedFor, answer.AllowRest, target);
            confirmedFor = grantedFor;
            if (saves)
            {
                SaveDefaultCeiling(answeredTier);
                _teamModeChanged?.Invoke();
                RefreshSettingsSummaries();
            }
        }
        else if (question == SpawnQuestion.Start)
        {
            var rest = await Ask(() => ConfirmNextSpawnAsync(lead, named, profile, conversation.ConsentOn(target)!.Tier, definition, role, folder, SpawnTarget.RootOf(folder, AllowedFolders()), task, effort, useWorktree, canTrack, ChargeQuestion, stop));
            askedNow = true;
            var answeredFor = await AnsweredFor();
            CheckSettings();
            conversation.Allowed(answeredFor, rest, target);
            confirmedFor = answeredFor;
        }

        if (askedNow && ownPlans) provider = await BudgetProviderAsync(definition, profile, effort.BudgetModel, null);
        // Every check in full while the gate still holds the other requests, so the counts are final when the slot is taken.
        CheckSettings();
        CheckBudget();
        var granted = unasked is not null ? null : conversation.ConsentOn(target) ?? throw SettingsChanged();
        var startTier = granted?.Tier ?? unasked!;
        var decided = Decide(startTier);
        if (decided.Profile.Id != profile.Id || granted?.Covers(decided.Profile, decided.Agent, effort.ConsentModel) == false)
            throw SettingsChanged();
        TeamWorktree? worktree = null;
        var ignored = new List<string>();
        var options = target.IsLocal ? null : HostChildOptions.Check(definition, profile, ignored, _preferences.AllowYoloMode);
        // As its host writes it, from here on.
        if (!HostPath.TrySplit(folder, out _, out var ownFolder) || ownFolder.Length == 0) throw new TeamRefusal(TeamRefusal.FolderNotAllowed, "The folder is no full path on " + target + ".");
        var targetFolder = ownFolder;
        // By the approvals as they are now. A start no question covered needs the one held to be for the conversation confirmed now and nothing else to ask
        // (Every time chosen meanwhile, say): otherwise the lead's retry goes through the queue and is asked. One that Never allows needs Never, and the default
        // level to start this profile, still; and one that was approved is decided anew once Never would allow it, by the default level and not by that approval.
        bool Approved(TeamProfile starts, AgentDefinition agent) => granted is null ? requested.StartsUnasked(starts.Id, _preferences) is not null
            : requested.UnaskedTier(_preferences) is null && conversation.StillAllows(granted, starts, agent, effort.ConsentModel)
                && (askedNow || conversation.QuestionFor(starts, agent, effort.ConsentModel, confirmedFor, _preferences.TeamSpawnPrompt) == SpawnQuestion.None);
        // Run again just before the pane is made, after the worktree and a fresh look at the lead's conversation: the switches,
        // the settings, the policy, and the approval as the conversation holds it now. A launch whose approval was revoked (a new
        // conversation), or replaced by one that does not cover it too (another start's question answered meanwhile), does not start
        // (TeamConversation.StillAllows). It runs once more just before the process is created (LaunchStillAllowed).
        void CheckLaunch()
        {
            var leadNow = TeamPolicy.Lead(_preferences.AllowAgentTeams, TeamCallerOf(paneId)
                ?? throw new TeamRefusal(TeamRefusal.Unauthorized, "This pane is no longer running."));
            if (!leadNow.Allowed) throw leadNow.ToRefusal();
            CheckSettings();
            confirmedFor = call.Confirmed(confirmedFor, LeadIsIn(paneId));
            var profilesNow = ProfilesThere();
            var namedNow = profilesNow.First(item => item.Id == profileId);
            var agentNow = _preferences.Agents.First(item => item.Id == named.Agent);
            // The host as the spawn was allowed it, asked again with the folder: reached, turned on and answering now.
            var place = TeamPolicy.Place(TeamCallerOf(paneId)!, agentNow.Host, HostOn(agentNow.Host), runtime, folder, AllowedFolders());
            if (!place.Allowed) throw place.ToRefusal();
            // On another host the look above has said so, and the launch there checks it again as it enters the folder.
            if (target.IsLocal && !Directory.Exists(targetFolder)) throw new TeamRefusal(TeamRefusal.FolderNotAllowed, "The folder does not exist: " + targetFolder);
            var startsNow = TeamTiers.Resolve(namedNow, startTier, profilesNow, agentNow.ToolId);
            if (startsNow is null || startsNow.Id != profile.Id || !Approved(startsNow, agentNow)) throw SettingsChanged();
            TeamLaunch.RefuseCustomClaudeSettings(agentNow.ToolId, agentNow.Arguments, startsNow.Arguments);
            CheckBudget();
        }
        // The terminal asks this just before it creates the process, the last moment a start can be stopped: every check above,
        // again. What refused is kept, so the lead hears it rather than that the terminal closed.
        TeamRefusal? launchRefused = null;
        bool LaunchStillAllowed()
        {
            if (stop.IsCancellationRequested || !lead.IsRunning || !lead.IsCurrentRun(run) || !ReferenceEquals(team.Conversation, conversation)) return false;
            try { CheckLaunch(); return true; }
            catch (TeamRefusal refusal) { launchRefused = refusal; return false; }
            catch (OperationCanceledException) { return false; }
        }
        // On the worker that makes the process, right before it: an answer to another start's question since the check above, which leaves this one out, comes first here, and nothing is made.
        // So does a switch turned off since (of the profile named, of the one that starts in its place, of their agent, of SicTeams, or the lead's Direct), and a lead that went on to another
        // conversation, was launched again or was closed (SpawnChoice.TryBegin). Of the window only the lead's own record is read here, never the panes.
        bool GoneOn() => call.LeftBehind(team.Carrier?.Conversation);
        string? NotBegun(FirstLaunch launch)
        {
            _launchBegins?.Invoke(launch);
            if ((granted is null ? requested.TryBeginUnasked(_preferences, team.Standing, conversation, launch, profile.Id, () => !GoneOn())
                : requested.TryBegin(_preferences, team.Standing, conversation, launch, profile.Id, granted.Tier, (starts, agent) => !GoneOn() && Approved(starts, agent))) is { } begun)
                return begun ? null : QuittingText;
            launchRefused = !team.Standing.IsIn(conversation) ? ConversationEnded() : GoneOn() ? InAnother()
                : TeamPolicy.Lead(_preferences.AllowAgentTeams, new TeamCaller(paneId, team.Tool, IsChild: false, team.DirectOn)) is { Allowed: false } off ? off.ToRefusal()
                : TeamProfiles.IsYolo(profile.Id) && !_preferences.AllowYoloMode ? new TeamRefusal(TeamRefusal.YoloOff, YoloLaunch.OffText) : SettingsChanged();
            return launchRefused.Message;
        }
        stop.ThrowIfCancellationRequested();
        if (charged is null) team.Spawns.Add(DateTimeOffset.UtcNow);
        // The lead holds the slot until AddChild takes it over, and the next request is decided meanwhile.
        team.Reserved++;
        var reservation = true;
        void PassReservation()
        {
            if (!reservation) return;
            reservation = false;
            team.Reserved--;
        }
        reserved();

        SessionPane pane;
        string turn;
        var childId = Guid.NewGuid().ToString("N");
        // The start's own hold on another host's bridge, which a hold of the pane's follows.
        HostBridgeLease? bridge = null;
        HostSpawn? hosted = null;
        // On a worktree of this PC's, until the sub-agent's pane is in it or the start came to nothing.
        IDisposable? starting = null;
        try
        {
            if (options is not null)
            {
                // Approved, so its distribution may be started for it, as for a start of the user's own.
                (var on, bridge) = await ConnectForSpawnAsync(target, stop);
                var host = TeamHostOf(target);
                var found = await host.LookAsync(folder, AllowedFolders(), stop);
                runtime = found;
                CheckLaunch();
                var real = found.Resolve(ownFolder) ?? throw new TeamRefusal(TeamRefusal.FolderNotAllowed, "The folder cannot be opened: " + HostText.Line(ownFolder, HostText.LogLength));
                // The worktree first, and then the trial in the folder the sub-agent is started in.
                var place = await host.PrepareAsync(options, childId, ownFolder, real, useWorktree ? role : null, summary, on.Drives,
                    (tree, reason) => DispatcherQueue.TryEnqueue(() => NoteWorktreeKept(paneId, childId, role, target, tree, reason)), stop);
                hosted = new(host, options, place.Briefs, place.Folder);
                worktree = place.Worktree;
            }
            else if (useWorktree)
            {
                // A linked worktree is made of its main checkout's repository, which has to be a folder the sub-agent may work in as well.
                var roots = AllowedFolders();
                worktree = await Task.Run(() => MakeWorktree(folder, role, summary, paneId, childId, main => TeamPolicy.CheckFolder(main, roots).Allowed,
                    (tree, reason) => DispatcherQueue.TryEnqueue(() => NoteWorktreeKept(paneId, childId, role, target, tree, reason)), claim => starting = claim));
            }
            if (worktree is not null) { targetFolder = worktree.WorkingDirectory; SeparateCopies.Remember(worktree, target); }
            // Where the folder leads, links followed, is kept with the pane: a resume starts nothing once it leads elsewhere.
            var leadsTo = hosted?.RealFolder ?? await Task.Run(() => LocalHostRuntime.Instance.Resolve(targetFolder))
                ?? throw new TeamRefusal(TeamRefusal.FolderNotAllowed, "The folder cannot be opened: " + targetFolder);
            // The conversation as its evidence stands now: a move made meanwhile ends this launch (CheckConversation, in
            // CheckLaunch), and evidence gone unknown stops a start that no question covered just now.
            var stillTracked = await RefreshLeadSessionAsync(lead, team, stop);
            confirmedFor = ConfirmedFor(stillTracked);
            if (confirmedFor is null && !askedNow && granted is not null)
                throw new TeamRefusal(TeamRefusal.SettingsChanged, "SicTerm could not confirm the lead's conversation before the start. No sub-agent started.");
            if (_spawnCommitPause is { } pause) await pause();
            stop.ThrowIfCancellationRequested();
            (pane, turn) = await StartChildAsync(lead, childId, profile, definition, role, targetFolder, leadsTo, task, ignored, effort, worktree, summary, hosted, CheckLaunch, PassReservation,
                LaunchStillAllowed, stop, NotBegun, call.Caller(LeadIsIn(paneId)));
        }
        catch (Exception error)
        {
            starting?.Dispose();
            // Only a start that never made its process gets here: once it runs, the worktree is the sub-agent's (StartChildAsync).
            if (worktree is not null) _ = DropUnusedWorktreeAsync(paneId, childId, role, target, worktree);
            // A refusal of the final check reaches StartChildAsync as a terminal closed before it started.
            if (launchRefused is { } refusal && error is OperationCanceledException or TeamRefusal { Reason: TeamRefusal.Unavailable }) throw refusal;
            throw;
        }
        finally { PassReservation(); bridge?.Dispose(); starting?.Dispose(); }
        Diagnostics.Log($"teams: {lead.Descriptor.Id} started {pane.Descriptor.Id} ({profile.Id}, {role}" + (worktree is null ? "" : $", worktree {worktree.Branch}") + ")");
        _commsAgents[paneId] = lead.Descriptor.AgentId;
        _commsAgents[pane.Descriptor.Id] = definition.Id;
        _comms.Add(paneId, CommsKind.Task, pane.Descriptor.Id, role, task, profile: profile.Id, turn: turn, model: effort.ModelLabel, detail: effort.Label, via: worktree is null ? "task file" : "task file · worktree " + worktree.Branch, summary: summary, saidIn: SaidIn(call));
        var response = new JsonObject
        {
            ["pane"] = TeamPaneName(pane.Descriptor.Id), ["turn"] = turn, ["host"] = target.ToString(), ["profile"] = profile.Id, ["agent"] = definition.Id, ["role"] = role,
            ["permission_mode"] = profile.PermissionMode, ["model"] = effort.Model ?? "the agent's default", ["folder"] = targetFolder,
            ["effort"] = effort.Report()
        };
        PutOnTask(call, listed, pane.Descriptor.Id, role, response);
        Started(call, response);
        if (effort.ModelReport() is { } modelRequest) response["model_request"] = modelRequest;
        if (profile.Id != profileId)
        {
            response["requested_profile"] = profileId;
            response["substitution"] = $"{profileId} started as {profile.Id} under the {TeamTiers.ShortLabel(startTier)} ceiling.";
        }
        if (ignored.Count > 0) response["ignored_options"] = new JsonArray([.. ignored.Select(name => JsonValue.Create(name))]);
        if (worktree is not null) response["worktree"] = new JsonObject { ["path"] = worktree.WorktreePath, ["branch"] = worktree.Branch };
        // Started all the same, since the kept reading may be stale; the lead hears that its pool looked spent.
        var scope = new TeamHostScope(lead.Descriptor.RunsOn, _preferences.Agents);
        if (QuotaHintOf(scope, profile, scope.SeesLimits ? KeptAgyGroups() : null, effort.LaunchModel) is { } hint)
        {
            response["warning"] = QuotaSignals.SpawnWarning;
            response["quota"] = QuotaSignals.HintJson(hint);
        }
        return response;
    }

    /// <summary>Settings → SicTeams' Mode and profile switches shown again as they are saved, once the page is built; null before.</summary>
    private Action? _teamModeChanged;

    /// <summary>
    /// Opens the sub-agent in its lead's tab while the tab holds fewer than <see cref="PaneLayout.MaxPanes"/> panes and one has
    /// the room: the first to the lead's right, each later one in the roomiest of the lead's sub-agents, split along its longer
    /// side, so they tile rather than halve the last one again and again (<see cref="PaneLayout.SubAgentSplit"/>); else in a tab
    /// of its own. Room is judged on the tab's tree laid out at the content area's size, as a tab not showing, and a pane just
    /// added, are not laid out yet. The task goes in a file the agent can read, and the agent starts with one line pointing at
    /// it, its profile's options, and, for Claude Code, a Stop hook that reports each turn's end.
    /// </summary>
    /// <remarks>
    /// <paramref name="commit"/> runs first, with nothing awaited between it and the pane being made, and throws to refuse.
    /// <paramref name="reserved"/> hands the lead's reserved slot to the new sub-agent once AddChild counts it. A pane in a tab
    /// not showing starts headless, as a Resume all does, so a start never waits on a tab nobody selects; <paramref name="stop"/>
    /// (the lead giving up) ends any wait for the page, and the pane, its worktree and its counts go with it.
    /// <paramref name="leadsTo"/> is where the folder leads, links followed. The pane has the sub-agent's record from the moment it is made, and
    /// the record is on disk before the agent runs.
    /// <paramref name="hosted"/>, for one on another host, is what was found and made ready there; its folder and its brief are that host's.
    /// <paramref name="notBegun"/> is the last question before the process is made, asked on the worker that makes it: why it is not, or null once its launch has begun.
    /// <paramref name="calledIn"/> is the conversation the call came from (<see cref="LeadCall.Caller"/>), whose sub-agent it is, where the pane goes meanwhile notwithstanding; null while that is not known.
    /// </remarks>
    private async Task<(SessionPane Pane, string Turn)> StartChildAsync(SessionPane lead, string paneId, TeamProfile profile, AgentDefinition definition, string role, string folder, string leadsTo, string task, List<string> ignored, SpawnEffort effort, TeamWorktree? worktree, string summary,
        HostSpawn? hosted, Action commit, Action reserved, Func<bool> stillCurrent, CancellationToken stop, Func<FirstLaunch, string?>? notBegun = null, string? calledIn = null)
    {
        commit();
        var tool = definition.ToolId;
        // Refused before any pane or tab is made: Claude Code takes one --settings, and SicTerm's hooks need it.
        TeamLaunch.RefuseCustomClaudeSettings(tool, definition.Arguments, profile.Arguments);
        // And so is a YOLO profile the user changed that would still run without prompts or a sandbox, or one with YOLO mode turned off meanwhile.
        _ = TeamLaunch.TakesYolo(tool, profile, _preferences.AllowYoloMode);
        var adapter = AgentAdapters.Of(tool);
        var now = DateTimeOffset.UtcNow;
        var sessionId = FreshStart.NewIdentity(tool, now);
        var saved = new SavedPane(paneId, definition.Id, role, folder, definition.HistoryDirectory, sessionId, Unsaved: true, Host: definition.Host);
        var host = HostOf(lead) ?? throw new TeamRefusal(TeamRefusal.Unavailable, "The directing pane's tab has closed.");
        // The first turn ends on the reply to the request that carries the brief's nonce.
        var nonce = TeamIds.NewNonce();
        // One on another host has its briefs there, in the folder of its pane (TeamHost.WriteBriefAsync).
        var briefs = hosted is null ? TaskFiles.NewChildFolder(adapter, _options.DataDirectory, Path.GetTempPath()) : null;
        saved = saved with { Team = SavedTeam.AtStart(saved, lead.Descriptor.Id, OwnerOf(lead, _paneTeams[lead.Descriptor.Id], calledIn ?? LeadIsIn(lead.Descriptor.Id), ofLaunch: true), definition, profile, effort, leadsTo, nonce, now, briefs, worktree) };
        var siblings = host.Panes.Where(pane => _paneTeams.GetValueOrDefault(pane.Descriptor.Id)?.LeadId == lead.Descriptor.Id).Select(pane => pane.Descriptor.Id).ToList();
        var (width, height) = TabContentArea();
        var spot = host.Closing ? null : PaneLayout.SubAgentSplit(PaneLayout.Arrange(host.Content.Tree, width, height, PaneSplitter.GrabSize), lead.Descriptor.Id, siblings, PaneSplitter.GrabSize);
        SessionPane pane;
        if (spot is { Pane: var targetId, Direction: var direction } && host.Panes.FirstOrDefault(each => each.Descriptor.Id == targetId) is { } target) pane = AddPane(host, saved, target, direction);
        else
        {
            // A tab of its own, beside its lead's and in the lead's workspace: by the rule its folder alone would decide, and it may have
            // been started in another listed folder, away from its team. After a restart the tab is grouped by its folder like any
            // other, a worktree counting as its repository (SeparateCopies.ShownFolder).
            try { RequirePlace(saved.FolderKey); }
            catch (InvalidOperationException exception) { throw new TeamRefusal(TeamRefusal.Unavailable, exception.Message + " No sub-agent started."); }
            var leadWorkspace = WorkspaceOf(host);
            var leadShown = ReferenceEquals(leadWorkspace, _workspace);
            var leadIndex = leadWorkspace is null ? -1 : leadShown ? _tabs.TabItems.IndexOf(host.Item) : leadWorkspace.Parked.IndexOf(host.Item);
            // After the lead's tab and the tabs of its sub-agents already there, so a team's tabs stand together (MainWindow.TeamSpine.cs).
            int? besideLead = leadIndex >= 0 ? AfterLeadTabs(leadShown ? _tabs.TabItems.OfType<TabViewItem>().ToList() : leadWorkspace!.Parked, leadIndex, lead.Descriptor.Id) : null;
            var made = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), role, [saved]), select: false, at: leadShown ? besideLead : null);
            pane = made.Panes[0];
            if (leadWorkspace is null) PlaceTab(made, follow: false);
            else
            {
                try { MoveTabToWorkspace(made, leadWorkspace, at: besideLead, follow: false, remember: false); }
                catch (InvalidOperationException exception)
                {
                    Diagnostics.Log("teams: the sub-agent's tab stays where its folder puts it: " + exception.Message);
                    PlaceTab(made, follow: false);
                }
            }
        }
        SaveLayout();
        var child = AddChild(lead.Descriptor.Id, saved.Id, tool, profile, role, now, worktree, effort, briefs, calledIn);
        child.Launching = true;
        reserved();
        var turns = child.Turns!;
        // From the transcript's start: a new session, so no earlier request is there (and a Grok session takes the id SicTerm gives it).
        var turn = turns.Begin(new TurnExpectation(nonce));
        // The pane's one start from here on, the save before it and the cleanup after it among it: Resume all, or a start by hand, joins it.
        ExceptionDispatchInfo? failed = null;
        await pane.ResumeOnceAsync(async () =>
        {
            try { await LaunchAsync(); }
            catch (Exception exception) { failed = ExceptionDispatchInfo.Capture(exception); }
            return pane.IsRunning;
        });
        failed?.Throw();
        if (Searched(child)) _ = WatchForTranscriptAsync(saved.Id, child);
        return (pane, turn);

        string? Held() => notBegun is null ? child.FirstLaunch.TryBegin() ? null : QuittingText : notBegun(child.FirstLaunch);

        async Task LaunchAsync()
        {
            var unsent = false;
            try
            {
                var from = TeamAgentName(lead.Descriptor.AgentId) + " (lead)";
                var origin = new StartRequest("a sub-agent started by " + lead.Label, now);
                // Read once, so that what is recorded is what the brief says.
                var voice = TeamVoiceNow;
                ChildHasRules(saved.Id, child, voice);
                // No sub-agent runs whose limits are not on disk: a SicTerm that ended then would leave a conversation that nothing limits.
                await SavedTeam.RequireOnDiskAsync(_saveLayout.SaveNowAsync(), RecordLimit, stop);
                if (hosted is not null)
                {
                    var brief = await hosted.Team.WriteBriefAsync(saved.Id, tool, from, role, task, nonce, voice, summary: summary, cancellationToken: stop);
                    (child.Nonce, child.HostBrief) = (brief.Nonce, brief.Path);
                    TeamChanged(saved.Id);
                    // By this its session is found: not what began while the distribution was asked about its theme.
                    var launchedAt = now;
                    Task BeginAsync(TerminalLaunchRequest launch)
                    {
                        launchedAt = DateTimeOffset.UtcNow;
                        return pane.StartAsync(launch, origin, () => stillCurrent() && !CloseDecided(pane), HeadlessGrid(pane), takeSpare: () => _terminalPool?.Take(launch.Light), cancellationToken: stop, refusal: Held, takeKeyboard: false);
                    }
                    await StartInWslAsync(pane, BeginAsync,
                        on => HostChildPlan(hosted, on, pane, sessionId, brief, effort),
                        // The pane and its token go only to an agent whose hooks report with them.
                        adapter.TurnSignal == TurnSignal.StopHook ? new LaunchTeam(saved.Id, child.Token) : null, hosted.RealFolder);
                    try { BindCreated(pane, definition, launchedAt); }
                    catch (Exception exception) when (pane.IsRunning) { Diagnostics.Log($"teams: warning: {saved.Id} started, but its session was not linked: {exception.Message}"); }
                    return;
                }
                using var plugin = await AgyStartTurnAsync(definition.Id, definition.Host, quiet: true, stop: stop);
                // By this its session is found: not what began while the plugin was being changed.
                var begun = plugin is null ? now : DateTimeOffset.UtcNow;
                var file = TaskFiles.Write(child.BriefFolder!, from, role, task, nonce: nonce, voice: voice, summary: summary);
                child.Nonce = file.Nonce;
                var arguments = new List<string>(profile.Arguments);
                var (made, light) = await Task.Run(() => MadeForChild(definition, profile.Arguments, folder, child.BriefFolder));
                arguments.AddRange(made);
                if (adapter.FirstPrompt is null) throw new TeamRefusal(TeamRefusal.ToolUnsupported, definition.Name + " takes no first message at launch.");
                // OpenCode's goes with SicTerm's plugin, which says here what came of it (OpenCodeStart).
                var startWord = tool == "opencode" ? Path.Combine(child.BriefFolder!, OpenCodeStart.WordName(nonce)) : null;
                // The pointer goes as the first message, which the builder puts after every option.
                var request = AgentLaunchBuilder.Build(AgentDetection.PowerShellPath, definition, folder, newSessionId: adapter.AssignsSessionId ? sessionId : null, extraArguments: arguments,
                    firstPrompt: file.Pointer, follower: true, ignoredOptions: ignored, effort: effort, light: light, startWord: startWord, yolo: TeamLaunch.TakesYolo(tool, profile, _preferences.AllowYoloMode));
                pane.TeamEnvironment = ChildEnvironment(saved.Id, child.Token, tool);
                pane.PathPrepend = File.Exists(CliPath) ? [CliFolder] : null;
                TeamChanged(saved.Id);
                try
                {
                    // The keyboard stays where the user has it: the next key typed there would land in the sub-agent and take it over.
                    await pane.StartAsync(request, origin, () => stillCurrent() && !CloseDecided(pane), HeadlessGrid(pane),
                        takeSpare: () => _terminalPool?.Take(request.Light), cancellationToken: stop, refusal: Held, takeKeyboard: false);
                }
                catch (Exception exception) when (pane.IsRunning)
                {
                    // The process runs, so the sub-agent, its pane and its worktree are its own: a step after the launch that failed
                    // (the focus, the settings) is a warning, and the start still succeeds.
                    Diagnostics.Log($"teams: warning: {saved.Id} started, but a step after its launch failed: {exception.Message}");
                }
                if (startWord is not null)
                {
                    unsent = true;
                    if (await OpenCodeStart.HeldAsync(startWord, () => pane.IsRunning, stop) is { } held) throw new TeamRefusal(TeamRefusal.Unavailable, held);
                    unsent = false;
                }
                try { BindCreated(pane, definition, begun); }
                catch (Exception exception) when (pane.IsRunning) { Diagnostics.Log($"teams: warning: {saved.Id} started, but its session was not linked: {exception.Message}"); }
            }
            // A refusal, of this PC's or another host's, leaves no pane behind either, nor does an OpenCode whose first prompt was not sent.
            catch (Exception exception) when (!pane.IsRunning || unsent)
            {
                if (hosted is not null) _ = hosted.Team.DropBriefsAsync(saved.Id);
                await TakeStartBackAsync(pane);
                if (exception is TeamRefusal) throw;
                throw new TeamRefusal(TeamRefusal.Unavailable, definition.Name + " did not start: " + (hosted is null ? exception.Message : HostText.Line(exception.Message, HostText.LogLength)));
            }
            finally { child.Launching = false; }
        }
    }

    /// <summary>
    /// Closes the pane of a sub-agent whose start came to nothing, its program with it where that runs. It is no lead's from here on, and still a sub-agent's for the
    /// keyboard: until it has gone, its record says so (<see cref="LeadIdOf"/>).
    /// </summary>
    private async Task TakeStartBackAsync(SessionPane pane)
    {
        if (_paneTeams.Remove(pane.Descriptor.Id, out var removed)) removed.TokenLifetime.Cancel();
        if (HostOf(pane) is { } host) await ClosePaneAsync(host, pane, decided: true);
    }

    /// <summary>
    /// The settings file for a Claude Code sub-agent: the status line, when on, the Stop hook that reports each turn's end, and the
    /// StopFailure hook that reports a turn ended at the usage limit.
    /// </summary>
    /// <remarks>
    /// The brief is read without a question by a Read rule for this sub-agent's folder alone: its full path, forward slashed, as
    /// the file is read (a short path's 8.3 names match nothing; a space is fine inside the parentheses). An added directory
    /// (--add-dir) made Claude Code ask whether to trust it instead, answering No, exit by default (December 15, 2026). The rule goes
    /// before --settings, since --allowedTools takes every word up to the next option and would take the first message too.
    /// </remarks>
    private (string[] Arguments, LightLaunch? Light) ClaudeChildArguments(AgentDefinition agent, string directory, string? taskFolder, LightLaunch? light)
    {
        if (TeamLaunch.HasSettingsOption(agent.Arguments))
        {
            Diagnostics.Log("teams: Claude Code's own arguments give --settings, so its sub-agent has no Stop hook and its turns cannot be told to end");
            return ([], null);
        }
        string? statusLine = null;
        var helper = Path.Combine(AppContext.BaseDirectory, ClaudeStatusLine.ExecutableName);
        if (_preferences.ShowUsageLimits && File.Exists(helper))
            statusLine = ClaudeStatusLine.SettingsJson(ClaudeStatusLine.Command(helper, _options.Isolated ? _options.DataDirectory : null, ShortPath), ClaudeStatusLine.UserStatusLine(agent.HistoryDirectory, directory));
        var settings = TeamLaunch.ClaudeChildSettings(statusLine, TeamLaunch.HookCommand(CliPath, ShortPath), TeamLaunch.StopFailureCommand(CliPath, ShortPath));
        string[] readTasks = taskFolder is null ? [] : ["--allowedTools", TaskFiles.ClaudeReadRule(taskFolder)];
        var (arguments, told) = LightLaunch.Compose(light, settings, json => [.. readTasks, "--settings", ClaudeStatusLine.WriteSettings(_options.DataDirectory, json!, "claude-team-settings-")]);
        return (arguments!, told);
    }

    /// <summary>
    /// Makes <paramref name="paneId"/> a sub-agent of <paramref name="leadId"/>: its token, its turns (by its agent's way of ending
    /// them), its place in the lead's team, and its turns' changes shown. No turn is begun.
    /// </summary>
    private PaneTeam AddChild(string leadId, string paneId, string tool, TeamProfile? profile, string role, DateTimeOffset now, TeamWorktree? worktree = null, SpawnEffort? effort = null, string? briefs = null, string? calledIn = null)
    {
        var turns = new ChildTurns(AgentAdapters.Of(tool).TurnSignal);
        if (PaneById(paneId) is { } its) turns.Conversation = () => its.Descriptor.SessionId;
        var child = new PaneTeam
        {
            Token = TeamIds.NewToken(), Tool = tool, LeadId = leadId, LeadConversation = calledIn ?? LeadIsIn(leadId), Profile = profile, Role = role, Turns = turns, LaunchedAt = now, Worktree = worktree, Effort = effort,
            RunsOn = PaneById(paneId)?.Descriptor.RunsOn, Run = PaneById(paneId)?.CurrentRunKey,
            // One on another host has its briefs there, in the folder of its pane (TeamHost.WriteBriefAsync).
            BriefFolder = PaneById(paneId) is { Descriptor.RunsOn.IsLocal: false } ? null : briefs ?? TaskFiles.NewChildFolder(AgentAdapters.Of(tool), _options.DataDirectory, Path.GetTempPath())
        };
        _paneTeams.GetValueOrDefault(paneId)?.TokenLifetime.Cancel();
        _paneTeams[paneId] = child;
        child.LeadLaunch = _paneTeams.GetValueOrDefault(leadId)?.Generation;
        _teamMembers.AddMember(leadId, paneId);
        turns.Changed += () => DispatcherQueue.TryEnqueue(() => TurnsChanged(paneId));
        if (PaneById(paneId) is { } pane) PassFromNewSubAgent(pane);
        return child;
    }

    /// <summary>
    /// A sub-agent's variables: the pipe and token only for one whose Stop hook reports with them (Claude Code). An Antigravity
    /// sub-agent loads SicTerm's plugin too, which offers its tools wherever both are set, and a sub-agent directs nothing.
    /// </summary>
    private Dictionary<string, string?> ChildEnvironment(string paneId, string token, string tool) => tool == "grok"
        // A Grok sub-agent is given none of SicTerm's variables, and every inherited one is taken away (AgentLaunchBuilder's
        // Grok environment does the same): it reports nothing to SicTerm and finds its brief by the path in its first message.
        ? TeamVariables.Inherited.Concat(GrokLaunch.LegacyTeamVariables).ToDictionary(name => name, _ => (string?)null)
        : TeamEnvironment(paneId, token, withPipe: AgentAdapters.Of(tool).TurnSignal == TurnSignal.StopHook);

    /// <summary>The variables a pane needs to use SicTerm's tools: its id, the pipe and its token (unless <paramref name="withPipe"/> is off), and the data folder.</summary>
    private Dictionary<string, string?> TeamEnvironment(string paneId, string token, bool withPipe = true) => new()
    {
        [TeamVariables.Pane] = paneId, [TeamVariables.Pipe] = withPipe ? _teamPipe : null, [TeamVariables.Token] = withPipe ? token : null, [TeamVariables.Data] = _options.DataDirectory
    };

    /// <summary>Makes <paramref name="team"/> the pane's. However its launch ends, by another in the pane or the pane's close too, nothing of its carrier's is left.</summary>
    private void Leads(string paneId, PaneTeam team)
    {
        _paneTeams[paneId] = team;
        if (team.Carrier is { } carrier) team.TokenLifetime.Token.Register(carrier.End);
    }

    /// <summary>
    /// The options and variables that give a lead its tools, for a pane of an agent that can lead started while the setting is on; none
    /// otherwise, and none for a sub-agent, which directs nothing, its lead open or not. Called as the pane's launch is built.
    /// </summary>
    /// <param name="run">The run its record was made for, which the launch is to begin (<see cref="TerminalLaunchRequest.Run"/>); null when none was made.</param>
    private string[]? LeadArguments(SessionPane? pane, AgentDefinition definition, out Sic.Core.Sessions.Runtime.RunKey? run, bool resume = false, bool statusLine = false)
    {
        run = null;
        if (pane is null) return null;
        var existing = _paneTeams.GetValueOrDefault(pane.Descriptor.Id);
        if (existing?.LeadId is not null || pane.Descriptor.Team is not null) return null;
        // An agent asked for a second opinion directs nothing, and is told nothing of teams.
        if (pane.Descriptor.Consult is not null) { pane.TeamEnvironment = Sic.Core.Consult.ConsultProfiles.Environment(pane.Descriptor.Id, definition.ToolId); return null; }
        // Before a run is reserved and the record there is put aside: the pane would refuse the start too (SessionPane.FolderProblem), but only after both.
        if (WorktreeGoing(pane.Descriptor) is { } going) throw new InvalidOperationException(going);
        existing?.TokenLifetime.Cancel();
        pane.TeamEnvironment = null;
        var adapter = AgentAdapters.Of(definition);
        var equipped = EquipsLead(pane, definition);
        if (!equipped && existing is null) return null;
        // Before there is a record: the exit of the program before may be on its way still, and is not this launch's.
        run = pane.ReserveRun();
        var team = new PaneTeam
        {
            Run = run,
            Token = TeamIds.NewToken(), Tool = definition.ToolId, Equipped = equipped, DirectOn = existing?.DirectOn ?? false,
            Tools = equipped ? TeamToolsCheck.For(definition.ToolId) : null, Resumed = resume || existing is not null,
            LaunchedAt = DateTimeOffset.UtcNow, Spawns = existing?.Spawns ?? [], Sends = existing?.Sends ?? [], SendCapShown = existing?.SendCapShown ?? false,
            // The wake charges, and the results a wake was for outlive the launch, so a relaunch neither resets the hourly cap nor wakes for the same again.
            WakeLedger = existing?.WakeLedger ?? new(), InputAtLaunch = pane.UserInput.Count, StatusLineAtLaunch = statusLine, Carrier = equipped ? WakeCarrierOf(pane, definition.ToolId) : null,
            Conversation = existing?.Conversation.Relaunch(pane.Descriptor.SessionId, resume && existing.Tool == definition.ToolId)
                ?? new(pane.Descriptor.SessionId),
            // New with each launch, so a session's record of it names this launch of this pane alone.
            LeadMark = equipped && definition.ToolId is "codex" or "agy" ? TeamSkill.NewMark() : null,
            Transfer = existing?.Transfer is { IsPending: true } waits ? waits : null,
            Checkpoint = resume ? existing?.Checkpoint : null
        };
        Leads(pane.Descriptor.Id, team);
        if (!equipped) { ShowTeamBadges(pane); return null; }
        var environment = TeamEnvironment(pane.Descriptor.Id, team.Token);
        // OpenCode's server, and the plugin it is woken by, come in a config layer in this pane's environment alone, beside any the user passes there.
        if (team.OpenCode is { } link) (environment[TeamLaunch.OpenCodeConfigVariable], link.Without) = OpenCodeLeadLayer(pane.Descriptor, OpenCodeStart.WithModel([.. definition.Arguments], Environment.GetEnvironmentVariable(TeamLaunch.OpenCodeConfigVariable)));
        else if (adapter.LeadChannel == LeadChannel.EnvConfig)
            environment[TeamLaunch.OpenCodeConfigVariable] = TeamLaunch.OpenCodeConfigContent(CliPath, OpenCodeStart.WithModel([.. definition.Arguments], Environment.GetEnvironmentVariable(TeamLaunch.OpenCodeConfigVariable)));
        pane.TeamEnvironment = environment;
        pane.PathPrepend = [CliFolder];
        ShowTeamBadges(pane);
        return adapter.LeadChannel switch
        {
            // Claude Code also gets a line at the end of its system prompt, so it reaches for spawn, not its hidden Agent tool;
            // a sub-agent never comes here (it has a lead, above).
            LeadChannel.McpConfigFile => TeamLaunch.ClaudeLeadArguments(CliPath, definition.Arguments),
            LeadChannel.McpOverrides => TeamLaunch.CodexMcpArguments(CliPath),
            // The plugin's server is already in every agy session, and OpenCode's is in its environment: the pane's variables are all.
            _ => []
        };
    }

    /// <summary>Every pane SicTerm starts gets the cli folder first on its PATH, so <c>sic search</c> and the rest work in it.</summary>
    private void GiveCliPath(SessionPane pane) { if (File.Exists(CliPath)) pane.PathPrepend = [CliFolder]; }

    /// <summary>How many more times a send presses Enter while the sub-agent's turn is still starting (SendAsync).</summary>
    private const int SendEnterRetries = 2;

    /// <summary>
    /// A send, with the sub-agent reserved for it from before its first await until it is submitted or withdrawn: a second send
    /// meanwhile is refused, so two messages are never typed into one input box together.
    /// </summary>
    private async Task<JsonNode?> SendAsync(LeadCall call, JsonObject parameters, CancellationToken cancellationToken)
    {
        // Allowed first, the sub-agent's host included, before anything of this PC's plans is read for it; the rule is run again once the
        // reads are done (SendReservedAsync).
        var (caller, reservedId, reserved) = OwnChild(call, Text(parameters, "pane"), TeamPolicy.Send);
        if (Interlocked.CompareExchange(ref reserved.Sending, 1, 0) != 0)
            throw new TeamRefusal(TeamRefusal.Busy, "Another message to this sub-agent is being sent; this one was not sent.");
        try
        {
            var run = RunOf(reservedId);
            var descriptor = PaneById(reservedId)?.Descriptor;
            string? provider = null;
            // Readings of the plans a budget is set for, loaded if no pane of their agent has run yet; for this PC's leads and sub-agents alone.
            if (caller.Host.IsLocal && descriptor is { Host: null })
            {
                await LoadBudgetReadingsAsync();
                provider = await BudgetProviderAsync(AgentInPane(descriptor), reserved.Profile, reserved.Effort?.BudgetModel, descriptor.SessionId);
                // The one reserved is the one it is sent to: started again meanwhile, it is another, which another send may have reserved.
                if (!ReferenceEquals(OwnChild(call, Text(parameters, "pane"), TeamPolicy.Send).Child, reserved) || Restarted(reservedId, run))
                    throw new TeamRefusal(TeamRefusal.Exited, "The sub-agent's process ended or was replaced before the message was sent; nothing was sent.");
            }
            return await SendReservedAsync(call, parameters, cancellationToken, provider, DateTimeOffset.UtcNow + TeamPolicy.LongestClickWait);
        }
        finally
        {
            reserved.SendStep = SendStep.None;
            Interlocked.Exchange(ref reserved.Sending, 0);
        }
    }

    /// <summary>Verification: runs while a send's line rests, before the last checks and its Enter.</summary>
    private Func<Task>? _sendEnterPause;

    private static TimeSpan ClickHeld(PaneTeam child) => TeamPolicy.ClickHeld(child.ClickedAt, Environment.TickCount64);

    /// <summary>
    /// Waits until the user has clicked nothing in the sub-agent for <see cref="TeamPolicy.ClickHold"/>. The send's own rule is run again
    /// meanwhile, so a takeover refuses it at once.
    /// </summary>
    private async Task ClicksRestAsync(LeadCall call, JsonObject parameters, PaneTeam child, int freezes, DateTimeOffset until, CancellationToken cancellationToken)
    {
        while (ClickHeld(child) is { Ticks: > 0 } held)
        {
            if (DateTimeOffset.UtcNow + held > until)
                throw new TeamRefusal(TeamRefusal.Unavailable, "The user is clicking in this sub-agent, so nothing was typed into it; the message was not sent. Send again shortly.");
            await Task.Delay(held < TimeSpan.FromSeconds(1) ? held : TimeSpan.FromSeconds(1), cancellationToken);
            if (SendCalledOff(freezes)) throw new TeamRefusal(TeamRefusal.Unavailable, "SicTerm is closing; the message was not sent.");
            OwnChild(call, Text(parameters, "pane"), TeamPolicy.Send);
        }
    }

    /// <param name="clicksUntil">When it stops waiting for the user's clicks to rest (<see cref="ClicksRestAsync"/>).</param>
    private async Task<JsonNode?> SendReservedAsync(LeadCall call, JsonObject parameters, CancellationToken cancellationToken, string? provider, DateTimeOffset clicksUntil)
    {
        var paneId = call.Lead;
        var (_, childId, child) = OwnChild(call, Text(parameters, "pane"), TeamPolicy.Send);
        var pane = PaneById(childId)!;
        // The run alone, not its conversation: the look for the transcript below may be what links the pane to its own.
        var run = pane.CurrentRunKey;
        var message = TeamText.Clean(Text(parameters, "message"));
        if (message.Trim().Length == 0) throw new TeamRefusal(TeamRefusal.BadRequest, "send needs a message.");
        var listed = TaskNamed(call, parameters);
        // What the user asks of every sub-agent goes with it when it is due that again. It has lines of its own, so the message is a task file then.
        var voice = TeamVoiceNow;
        var due = TeammateRulesDue(pane, child, voice);
        var rules = RulesDelivery.AfterMessage(voice.CustomTeammateInstructions, due);
        var inline = rules is null && TeamText.FitsInline(message);
        var lead = PaneById(paneId)!;
        var from = TeamAgentName(lead.Descriptor.AgentId) + " (lead)";
        if (pane.Terminal is not { } terminal) throw new TeamRefusal(TeamRefusal.Exited, "This sub-agent has exited.");
        CheckSendLimits(paneId, child, provider);
        // Every message carries a nonce of its own (in the typed line's sender bracket, or in its task file's name), and its reply is
        // looked for only after where the sub-agent's transcript stands now (TurnExpectation): no earlier request, however alike in
        // words, and no work the sub-agent began on its own, can end this turn. A session SicTerm knows must be readable now, or
        // nothing is sent; a Grok session must be known too, and every message to Grok goes as a task file. For the others a
        // transcript not known yet gives the start, and the nonce alone tells the request.
        var grok = child.Tool == "grok";
        var freezes = _recordFreezes;
        await ClicksRestAsync(call, parameters, child, freezes, clicksUntil, cancellationToken);
        long? baseline = null, stamp = null;
        var known = false;
        // Whether work the sub-agent's background tasks began, which it does not report, is under way: looked for in the same read.
        var (generation, began) = (child.Turns!.EndGeneration, DateTimeOffset.UtcNow);
        bool? over = null;
        TaskFile? written = null;
        if (await ReadsOfAsync(childId, child) is { } source)
        {
            try
            {
                if (await Task.Run(() => source.StandsAsync(cancellationToken), cancellationToken) is { } stand) (known, baseline, stamp) = (true, stand.Position, stand.Stamp);
                if (child.Turns.MayBeginUnreported && child.Turns.LastStopAt is { } stopped) over = await Task.Run(() => source.OverAsync(stopped, cancellationToken), cancellationToken);
            }
            catch (IOException exception) when (Elsewhere(child)) { throw new TeamRefusal(TeamRefusal.Unavailable, "The sub-agent's session could not be read just now; nothing was sent. " + exception.Message); }
            // On another host the task file is written before the checks below too, so that nothing is awaited after them.
            if (Elsewhere(child) && !inline) written = await TeamHostOf(child.RunsOn!).WriteBriefAsync(childId, child.Tool, from, child.Role ?? "", message, followUp: true, rules: rules, cancellationToken: cancellationToken);
        }
        cancellationToken.ThrowIfCancellationRequested();
        // The read was awaited, and so may the look for the transcript have been: the lead may have closed (its sub-agents detached), the user
        // may have taken the sub-agent over, it may have begun work or a prompt, or its process may have ended or been replaced meanwhile. The
        // send's own rule is run again, and the same sub-agent must still be this lead's, before anything is typed; from here to the typing
        // nothing is awaited.
        var (_, againId, again) = OwnChild(call, Text(parameters, "pane"), TeamPolicy.Send);
        if (againId != childId || !ReferenceEquals(again, child) || !ReferenceEquals(again.Turns, child.Turns) || again.LeadId != paneId)
            throw new TeamRefusal(TeamRefusal.Exited, "The sub-agent changed while its session was read; nothing was sent.");
        if (!ReferenceEquals(PaneById(childId), pane) || !ReferenceEquals(pane.Terminal, terminal) || !pane.IsRunning || !pane.IsCurrentRun(run))
            throw new TeamRefusal(TeamRefusal.Exited, "The sub-agent's process ended or was replaced while its session was read; nothing was sent.");
        // Clicked during the read: from the start again, once that rests too.
        if (ClickHeld(child) > TimeSpan.Zero) return await SendReservedAsync(call, parameters, cancellationToken, provider, clicksUntil);
        if (child.Turns.BeforeSend(over, generation, began) is { } unsure)
        {
            BackgroundTurnBegan(childId, child);
            throw unsure;
        }
        if (grok && baseline is null)
            throw new TeamRefusal(TeamRefusal.Unavailable, "The Grok sub-agent's session could not be read just now, so its reply could not be told from earlier ones; nothing was sent. Send again shortly.");
        if (known && baseline is null)
            throw new TeamRefusal(TeamRefusal.Unavailable, "The sub-agent's session could not be read just now, so its reply could not be told from earlier ones; nothing was sent. Send again shortly.");
        string line, marker;
        if (!grok && inline)
        {
            marker = TeamIds.NewNonce();
            line = TeamText.FollowUp(from, message, marker);
        }
        else
        {
            var file = written ?? (child.BriefFolder is { } briefs ? TaskFiles.Write(briefs, from, child.Role ?? "", message, followUp: true, rules: rules)
                : throw new TeamRefusal(TeamRefusal.Unavailable, "The sub-agent's session could not be read just now; nothing was sent. Send again shortly."));
            // The pointer names its sender and the sub-agent's role itself ("[From … → …] Follow-up: …").
            line = file.Pointer;
            marker = file.Nonce;
        }
        // The line first, typed as plain text on one line (an escape would interrupt an agent that has not turned on bracketed paste),
        // then the state checked again, then Enter on its own after a pause, as AgentExit sends its command: a prompt that appeared
        // meanwhile is never answered by it, and an Enter close behind typed text is not read as a newline. Refused, the line is cleared.
        // The send cap and budget once more after the awaits above, and the send charged from here, so two sends under way at once
        // never both pass at the limit; a send withdrawn below gives its charge back.
        CheckSendLimits(paneId, child, provider);
        var charge = ChargeSend(paneId);
        var expect = new TurnExpectation(marker, baseline ?? 0, stamp);
        // What the program says, as it is read and before this thread is told of it: a prompt there is never answered by this message's Enter.
        var output = terminal.Watch;
        // The reports this thread has been told of are the turns' to judge (ChildTurns.State): only a prompt newer than those is one it cannot know.
        var guard = new EnterGuard(output, child.Tool == "agy" ? child.AgyQuota : null);
        guard.Heard(pane.Heard);
        // For Antigravity, what its screen has shown of a limit until now, which is not this turn's. One followed only from here on has not shown what stands there.
        var followed = child.Tool == "agy" ? output?.Screen : null;
        if (child.Tool == "agy" && output is not null && followed is null && !Elsewhere(child)) output.Screen = new DrawnText();
        bool Before() => child.AgyQuota.Before(followed!.Lines(), child.Turns!.Current is { } earlier ? new AgyQuotaRecords(FindTranscript(childId, child), earlier) : null);
        var based = followed is null || Before();
        try
        {
            if (SendCalledOff(freezes)) throw new TeamRefusal(TeamRefusal.Unavailable, "SicTerm is closing; the message was not sent.");
            child.SendStep = SendStep.Typed;
            if (!await terminal.WriteAsync(line)) throw new TeamRefusal(TeamRefusal.Exited, "The sub-agent's session stopped before the message was sent; it was not sent.");
            // The request's number and marker are on disk before its Enter, so a SicTerm that ends here knows after a restart what may have been
            // sent. Written while the line rests, and before the checks below, after which nothing is awaited.
            var recording = RecordRequestAsync(childId, child, expect);
            await Task.Delay(AgentExit.EnterPause);
            var recorded = await recording;
            if (_sendEnterPause is { } rest) await rest();
            // Output nothing has read yet may hold a prompt.
            for (var look = 0; output is { Held: true } && look < 10; look++) await Task.Delay(100);
            // It was in the middle of a frame before.
            if (!based) Before();
            guard.Heard(pane.Heard);
            // Its line is left to the exit command, which clears the input box itself.
            if (SendCalledOff(freezes)) throw new TeamRefusal(TeamRefusal.Unavailable, "SicTerm is closing; the message was not sent.");
            // The last moment before Enter: the state, and the send cap and budget once more (a reading or a setting may have
            // changed during the pause), this send's own charge aside.
            TeamRefusal? refused = null;
            if (_paneTeams.GetValueOrDefault(childId) != child || child.LeadId != paneId || PaneById(paneId) is null)
                refused = new TeamRefusal(TeamRefusal.Exited, "The sub-agent is no longer this lead's; the message was not sent.");
            else if (!pane.IsCurrentRun(run))
                refused = new TeamRefusal(TeamRefusal.Exited, "The sub-agent's process was replaced before the message was sent; it was not sent.");
            else if (child.Turns!.State is not ChildState.Idle || cancellationToken.IsCancellationRequested || child.Turns.Control != ChildControl.Lead || !pane.IsRunning)
                refused = new TeamRefusal(child.Turns.Control == ChildControl.User ? TeamRefusal.TakenOver : child.Turns.State == ChildState.Blocked ? TeamRefusal.Blocked : TeamRefusal.Busy,
                    "The sub-agent's state changed before the message was sent; it was not sent.");
            // The window may not have been told of it yet.
            else if (!guard.Free())
                refused = new TeamRefusal(guard.Asks ? TeamRefusal.Blocked : TeamRefusal.Unavailable, guard.Asks ? "The sub-agent began to wait on the user before the message was sent; it was not sent."
                    : "The sub-agent's output could not be read in time to tell whether it waits on the user; the message was not sent. Send again shortly.");
            else if (!recorded) refused = new TeamRefusal(TeamRefusal.Unavailable, "The message could not be saved with the sub-agent's record, so it was not sent.");
            // Work of the sub-agent's own took the number meanwhile, and ended.
            else if (child.SendingRequest is { } sending && sending.Number != child.Turns.LastTurn + 1)
                refused = new TeamRefusal(TeamRefusal.Busy, "The sub-agent's state changed before the message was sent; it was not sent.");
            else
            {
                try { CheckSendLimits(paneId, child, provider, ownCharge: charge); }
                catch (TeamRefusal limit) { refused = limit; }
            }
            if (refused is not null)
            {
                // Withdrawn with the agent's own line-clearing keys, never its exit: where none is known (Grok), the line stays typed.
                var clear = AgentInput.ClearDraft(child.Tool, pane.Descriptor.Host);
                if (pane.IsRunning && pane.IsCurrentRun(run) && clear is not null) await terminal.WriteAsync(clear);
                throw new TeamRefusal(refused.Reason, refused.Message + (clear is null ? " The typed line was left in its input box." : ""));
            }
        }
        catch
        {
            UnchargeSend(paneId, charge);
            NoteNotSent(childId, child);
            throw;
        }
        var turn = child.Turns.Begin(expect);
        child.SendStep = SendStep.Entered;
        child.SendingRequest = null;
        // The Enter may not have reached the terminal (the write failed, or the session had stopped). Its turn is taken back, with its
        // charge, only while the agent shows no sign of having taken it (ChildTurns.Withdraw; a takeover
        // meanwhile included, so Hand back never reopens it). Otherwise the message went: the send stands, its charge with it.
        bool Unsent()
        {
            if (!child.Turns.Withdraw(turn)) return false;
            UnchargeSend(paneId, charge);
            NoteNotSent(childId, child);
            return true;
        }
        GuardedWrite pressed;
        // Looked at once more with the pane's input held, right before the byte.
        try { pressed = await terminal.WriteGuardedAsync("\r", guard.Free); }
        catch (Exception exception)
        {
            if (Unsent())
            {
                Diagnostics.Log($"teams: {childId} {turn} was not sent; its Enter failed: " + exception.Message);
                throw;
            }
            // Written before it failed (a flush, say), and taken: the turn is the agent's.
            Diagnostics.Log($"teams: {childId} took {turn} although its Enter reported a failure: " + exception.Message);
            pressed = GuardedWrite.Written;
        }
        if (pressed == GuardedWrite.RejectedBeforeWrite)
        {
            // Not a byte went, so there is no such turn, whatever the sub-agent has shown since: a prompt that came up at this moment is of its own.
            if (!child.Turns.Withdraw(turn, unwritten: true)) Diagnostics.Log($"teams: {childId} {turn} is over although its Enter was not written");
            UnchargeSend(paneId, charge);
            NoteNotSent(childId, child);
            var clear = AgentInput.ClearDraft(child.Tool, pane.Descriptor.Host);
            if (pane.IsRunning && pane.IsCurrentRun(run) && clear is not null) await terminal.WriteAsync(clear);
            throw new TeamRefusal(!pane.IsRunning || !pane.IsCurrentRun(run) ? TeamRefusal.Exited : guard.Asks ? TeamRefusal.Blocked : TeamRefusal.Unavailable,
                (!pane.IsRunning || !pane.IsCurrentRun(run) ? "The sub-agent's session stopped before the message was sent; it was not sent." : guard.Asks
                    ? "The sub-agent began to wait on the user before the message was sent; it was not sent." : "The message's Enter could not be written just now; it was not sent. Send again shortly.")
                + (clear is null ? " The typed line was left in its input box." : ""));
        }
        if (pressed != GuardedWrite.Written)
        {
            if (Unsent()) throw new TeamRefusal(TeamRefusal.Exited, "The sub-agent's session stopped before the message was sent; it was not sent.");
            Diagnostics.Log($"teams: {childId} took {turn} although its Enter was not written");
        }
        // An agent that reports its state says when the turn begins; one still starting after a while took the Enter as a newline,
        // or let it go by (Codex 0.178 under load), so it is pressed again, up to twice, AgentExit.EnterRetry apart.
        // Never for Grok: an Enter pressed again could land on a permission card whose selected row may be an approval.
        if (AgentAdapters.Of(child.Tool).TurnSignal == TurnSignal.StatusAndTranscript && child.Tool != "grok")
        {
            for (var retry = 1; retry <= SendEnterRetries; retry++)
            {
                await Task.Delay(AgentExit.EnterRetry, cancellationToken);
                // What the first one led to may be half drawn, or be an upgrade prompt that is not counted as one yet.
                for (var look = 0; look < 10 && !guard.FreeAgain() && !guard.Asks; look++) await Task.Delay(100, cancellationToken);
                if (child.Turns.State != ChildState.Starting || child.Turns.Control != ChildControl.Lead || !pane.IsRunning || !pane.IsCurrentRun(run) || SendCalledOff(freezes)) break;
                if (await terminal.WriteGuardedAsync("\r", guard.FreeAgain) == GuardedWrite.RejectedBeforeWrite) break;
                Diagnostics.Log($"teams: {childId} had not begun {turn}; Enter pressed again ({retry} of {SendEnterRetries})");
            }
        }
        // It has them now, whole; with none to give, what it is to be told of later counts from here.
        if (due != RulesDue.None && pane.IsCurrentRun(run)) ChildHasRules(childId, child, voice);
        var answer = new JsonObject { ["pane"] = TeamPaneName(childId), ["turn"] = turn };
        PutOnTask(call, listed, childId, child.Role, answer);
        Diagnostics.Log($"teams: {paneId} sent {childId} {turn} ({message.Length} characters)");
        _comms.Add(paneId, CommsKind.Message, childId, child.Role ?? "", message, profile: child.Profile?.Id, turn: turn, via: !grok && inline ? "typed line" : "task file", saidIn: SaidIn(call, child));
        return Started(call, answer);
    }

    /// <summary>
    /// The plan <paramref name="tool"/> draws on, when a fresh reading puts it at or above its budget in Settings → SicTeams
    /// (<see cref="TeamBudget.Check"/>); from what is already known, with no file read on the window's thread.
    /// </summary>
    private BudgetBreach? BudgetOf(string tool, string? model, string? provider) =>
        TeamBudget.Check(tool, model, _preferences.TeamBudgets, _limitReadings, tool == "agy" ? KeptAgyGroups() : null, DateTimeOffset.UtcNow, provider);

    private Task<string?> BudgetProviderAsync(AgentDefinition? agent, TeamProfile? profile, string? model, string? session) =>
        agent is { Host: null, ToolId: "opencode" } && profile is not null
            && (_preferences.TeamBudgets.ContainsKey(ChatGptPlanId) || _preferences.TeamBudgets.ContainsKey(ClaudePlan))
            ? Task.Run(() => TeamBudget.ProviderOf(agent, model, session))
            : Task.FromResult<string?>(null);

    /// <summary>
    /// The kept reading of each plan a budget is set for that SicTerm has not loaded yet: usage readings are loaded as an agent's
    /// panes run, so a budget checked first (a Grok sub-agent's first start, say) would find none and hold nothing back. Read off
    /// the window's thread; a plan already loaded is left as it is. Antigravity's usage groups are loaded with it when unknown,
    /// since its budget finds a model's pool through them. ChatGPT's is checked against Codex's present login every time, loaded or
    /// not, since no ChatGPT pane may be running to notice a login change: through the account gate its bar's readings take
    /// (<see cref="PublishChatGpt"/>), which sets aside a reading taken before that login and keeps none begun before a change.
    /// </summary>
    private async Task LoadBudgetReadingsAsync()
    {
        bool Budgeted(string plan) => _preferences.TeamBudgets.TryGetValue(plan, out var percent) && TeamBudget.Clamp(percent) is not null;
        if (Budgeted(GeminiPlan) && _keptAgyGroups is null && !_closing) await ReadKeptAgyGroupsAsync();
        var wanted = _preferences.TeamBudgets.Keys.Where(plan => plan != ChatGptPlanId && Budgeted(plan) && !_limitReadings.ContainsKey(plan)).ToList();
        var chatGptBudget = Budgeted(ChatGptPlanId);
        if (wanted.Count == 0 && !chatGptBudget) return;
        var chatGptLoaded = _limitReadings.ContainsKey(ChatGptPlanId);
        var data = _options.DataDirectory;
        var codexHome = LocalAgentOf("codex")?.HistoryDirectory;
        var (started, known) = (_chatGptAccount.Generation, _chatGptAccount.Current);
        var now = DateTimeOffset.UtcNow;
        var (read, login, chatGpt) = await Task.Run(() =>
        {
            var found = new Dictionary<string, LimitReading>(StringComparer.Ordinal);
            PlanAccount? account = null;
            LimitReading? plan = null;
            if (chatGptBudget)
            {
                try
                {
                    // The account as the auth file says now; a reading counts from it, and is kept only once the gate takes it.
                    account = codexHome is null ? null : CodexAccount.Observe(known, data, codexHome, now);
                    if (!chatGptLoaded) plan = ChatGptPlan.Read(data) is { } kept ? account is null ? kept : account.Owned(kept) : null;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }
            foreach (var wantedPlan in wanted)
            {
                try
                {
                    var reading = wantedPlan switch
                    {
                        ClaudePlan => ClaudeStatusLine.Read(data),
                        GeminiPlan => AgyStatusLine.Read(data),
                        GrokPlan => GrokUsage.Read(data, now),
                        _ => null
                    };
                    if (reading is not null) found[wantedPlan] = reading;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }
            return (found, account, plan);
        });
        if (_closing) return;
        foreach (var (plan, reading) in read)
            if (!_limitReadings.ContainsKey(plan)) _limitReadings[plan] = reading;
        // A login other than the one published: a loaded reading taken before it is set aside. A reading not loaded is kept under it.
        if (chatGptBudget && ((login is not null && login != known) || chatGpt is not null)
            && PublishChatGpt(started, login, _limitReadings.ContainsKey(ChatGptPlanId) ? null : chatGpt)) RenderLimits();
    }

    /// <summary>
    /// A send to <paramref name="child"/> refused when its lead has reached its hourly send limit, or the sub-agent's plan its
    /// budget. The first refusal at the limit says so on the bar and, while SicTerm is not in front, in a notification; once only,
    /// until a send goes again.
    /// </summary>
    private void CheckSendLimits(string leadId, PaneTeam child, string? provider, DateTimeOffset? ownCharge = null)
    {
        var lead = _paneTeams[leadId];
        // A send already charged (ownCharge, checked again at its Enter) is not counted against itself.
        var sent = TeamLimits.LastHourBesides(lead.Sends, DateTimeOffset.UtcNow, ownCharge);
        // The model the session itself reports first: an id or a name, Antigravity's pool follows either (AgyQuotaGroups.ModelKey).
        // A sub-agent on another host draws on no plan of this PC's.
        var decision = TeamPolicy.SendLimits(TeamLimitsNow, sent, child.RunsOn is { IsLocal: false } ? null
            : BudgetOf(child.Tool, child.Turns?.Model ?? child.Effort?.BudgetModel ?? child.Profile?.Model, provider));
        if (decision.Allowed) return;
        if (decision.Reason == TeamRefusal.SendLimit && !lead.SendCapShown)
        {
            lead.SendCapShown = true;
            ShowSendCap(leadId);
        }
        Diagnostics.Log($"teams: {leadId} send refused ({decision.Reason})");
        throw decision.ToRefusal();
    }

    /// <summary>A send charged against its lead's hourly limit, as it is typed; given back (<see cref="UnchargeSend"/>) when it is withdrawn.</summary>
    private DateTimeOffset ChargeSend(string leadId)
    {
        var at = DateTimeOffset.UtcNow;
        var lead = _paneTeams[leadId];
        lead.Sends.Add(at);
        lead.SendCapShown = false;
        return at;
    }

    private void UnchargeSend(string leadId, DateTimeOffset charge) => _paneTeams.GetValueOrDefault(leadId)?.Sends.Remove(charge);

    /// <summary>
    /// The send limit reached: a warning on the bar, and a Windows notification while SicTerm is not in front (Settings → SicTeams →
    /// Notify when a sub-agent waits, and Windows' Do not disturb, hold it back); a click goes to the lead's pane.
    /// </summary>
    private void ShowSendCap(string leadId)
    {
        if (PaneById(leadId) is not { } lead) return;
        var limit = TeamLimitsNow.SendsPerHour;
        var title = "Sub-agent messages paused";
        var text = TeamAgentName(lead.Descriptor.AgentId) + " in “" + lead.Label + "” reached its limit of " + limit + " messages to sub-agents in an hour. "
            + "The limit is in Settings → SicTeams.";
        Notify(InfoBarSeverity.Warning, title, text);
        if (!_preferences.TeamNotifications || WindowInView || _tray is null) return;
        var shown = _tray.Notify(title, text, () => DispatcherQueue.TryEnqueue(() =>
        {
            ShowFromTray();
            if (PaneById(leadId) is { } target) GoToPane(target);
        }));
        Diagnostics.Log($"teams: notification for {leadId} at its send limit: {(shown ? "shown" : "not taken")}");
    }

    /// <summary>
    /// Where the sub-agent's transcript stands as it begins <paramref name="turnId"/>, work of its own: kept with the turn
    /// (<see cref="ChildTurns.SelfStarted"/>), so its reply is looked for only after it and no earlier words are taken for it.
    /// </summary>
    private void CaptureSelfStart(string childId, PaneTeam child, string turnId)
    {
        var run = RunOf(childId);
        _ = Capture();

        async Task Capture()
        {
            try
            {
                if (await ReadsOfAsync(childId, child) is not { } source || child.Turns is not { } turns) return;
                if (await Task.Run(() => source.StandsAsync()) is { Position: { } position } stand && !Restarted(childId, run) && turns.SelfStarted(turnId, position, stand.Stamp))
                    Diagnostics.Log($"teams: {childId} began {turnId} on its own; its transcript stood at {position}");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Whether the sub-agent shows a question of its own its transcript records open (<see cref="TranscriptTail.QuestionOpen"/>):
    /// only for the open turn, the lead's or one the sub-agent began on its own, or the lead's turn a takeover holds (an Enter there
    /// may answer the question rather than ask anything, ChildTurns.UserSubmitted), read from where it began (its send's baseline, or
    /// where its own work began), so a question of an earlier turn never counts.
    /// </summary>
    private bool QuestionShown(string childId, PaneTeam child)
    {
        if (MayAsk(child) is not { } open) return false;
        if (Elsewhere(child)) return HostQuestionShown(childId, child, open);
        if (FindTranscript(childId, child) is not { } transcript) return false;
        try { return TranscriptTail.QuestionFor(child.Tool, transcript, open); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// <see cref="QuestionShown"/>, for a key pressed at <paramref name="key"/> that waits to be settled: also a question that was open then and has been answered since, which no look may
    /// have seen open.
    /// </summary>
    private bool QuestionTookKey(string childId, PaneTeam child, DateTimeOffset key)
    {
        if (MayAsk(child) is not { } open) return false;
        if (Elsewhere(child)) return HostQuestionShown(childId, child, open) || child.HostQuestion is { } seen && seen.Turn == open.Id && seen.Read.Answered.Any(question => question.OpenAt(key));
        if (FindTranscript(childId, child) is not { } transcript) return false;
        try { return TranscriptTail.QuestionsFor(child.Tool, transcript, open).TookKeyAt(key); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>The turn a question of the sub-agent's own would be of; null when none is open or held by a takeover.</summary>
    private static TurnRecord? MayAsk(PaneTeam child) => child.Turns?.Current is { } open
        && (open.Status is TurnStatus.Working or TurnStatus.Blocked || open is { Status: TurnStatus.Interrupted, EndedBy: "taken_over", Expect: not null }) ? open : null;

    /// <summary>The pane's End turn: the user ends the sub-agent's open turn with no reply (<see cref="ChildTurns.End"/>), and Team Comms says so.</summary>
    private void EndTurnByUser(string childId, string turnId)
    {
        if (_paneTeams.GetValueOrDefault(childId) is not { LeadId: { } leadId, Turns: { } turns } child) return;
        if (turns.End(turnId, byUser: true) != TurnEndResult.Ended) return;
        Diagnostics.Log($"teams: the user ended {childId} {turnId} with no reply");
        _comms.Add(leadId, CommsKind.TurnEnded, childId, child.Role ?? "", TeamCommsLog.EndedWords(child.Role ?? "", turnId, byUser: true), turn: turnId);
        TeamChanged(childId);
    }

    /// <summary>
    /// <c>end_turn</c>: the lead ends its sub-agent's open turn that no evidence will end (<see cref="ChildTurns.End"/>), so the
    /// sub-agent takes a send again without its pane being closed. Answers the turn's state after, and the sub-agent's.
    /// </summary>
    private async Task<JsonNode> EndTurnAsync(LeadCall call, JsonObject parameters, CancellationToken cancellationToken)
    {
        var paneId = call.Lead;
        var (_, childId, child) = OwnChild(call, Text(parameters, "pane"), TeamPolicy.EndTurn);
        var turnId = Text(parameters, "turn") ?? throw new TeamRefusal(TeamRefusal.BadRequest, "end_turn needs the turn spawn, send or ls gave.");
        var turns = child.Turns!;
        if (turns.Turns.All(turn => turn.Id != turnId)) throw new TeamRefusal(TeamRefusal.UnknownTurn, "This sub-agent has no turn " + turnId + ".");
        // A question of the agent's own that only its transcript shows (Codex's request_user_input) is the user's to answer, as a
        // reported prompt is. The count is taken before that read, so a turn that changed meanwhile is not ended.
        var (generation, run) = (turns.EndGeneration, RunOf(childId));
        if (turns.Current is { Status: TurnStatus.Working } open && open.Id == turnId && await QuestionOpenAsync(childId, child, open, cancellationToken))
            throw new TeamRefusal(TeamRefusal.Blocked, "This sub-agent is waiting on the user, who alone answers it.");
        // That took a while: it must still be this lead's.
        if (!ReferenceEquals(OwnChild(call, Text(parameters, "pane"), TeamPolicy.EndTurn).Child, child) || Restarted(childId, run))
            throw new TeamRefusal(TeamRefusal.Exited, "The sub-agent changed during the check; nothing was ended.");
        switch (turns.End(turnId, byUser: false, generation))
        {
            case TurnEndResult.Changed:
                throw new TeamRefusal(TeamRefusal.Busy, "The sub-agent's state changed during the check; nothing was ended. Call ls, then end_turn again if the turn is still open.");
            case TurnEndResult.TakenOver: throw new TeamRefusal(TeamRefusal.TakenOver, "The user has control of this sub-agent until it is handed back.");
            case TurnEndResult.Blocked: throw new TeamRefusal(TeamRefusal.Blocked, "This sub-agent is waiting on the user, who alone answers it.");
            case TurnEndResult.NotOpen: throw new TeamRefusal(TeamRefusal.TurnEnded, turnId + " is not open; wait gives its answer.");
        }
        Diagnostics.Log($"teams: {paneId} ended {childId} {turnId} with no reply");
        _comms.Add(paneId, CommsKind.TurnEnded, childId, child.Role ?? "", TeamCommsLog.EndedWords(child.Role ?? "", turnId, byUser: false), turn: turnId, saidIn: SaidIn(call, child));
        // A stop at the usage limit held for the turn ends it at quota instead (ChildTurns.End); wait gives its details.
        var atQuota = turns.Turns.FirstOrDefault(item => item.Id == turnId)?.Status == TurnStatus.Quota;
        return new JsonObject
        {
            ["pane"] = TeamPaneName(childId), ["turn"] = turnId,
            ["status"] = atQuota ? WaitAnswer.Quota : WaitAnswer.Interrupted, ["kind"] = atQuota ? null : WaitAnswer.EndedByLead,
            ["state"] = turns.State.ToString().ToLowerInvariant(),
            ["next"] = atQuota ? "The turn stopped at the usage limit; call wait with it for the details."
                : turns.State == ChildState.Idle ? "The sub-agent takes a send again." : "The sub-agent still reports work of its own; send once ls shows it idle."
        };
    }

    private async Task<JsonNode?> CloseChildAsync(LeadCall call, JsonObject parameters)
    {
        var paneId = call.Lead;
        var (_, childId, closing) = OwnChild(call, Text(parameters, "pane"), TeamPolicy.Close);
        var name = TeamPaneName(childId);
        // Only the close under way says whether its lead closed it (ClosedByLead): a second one would find the pane still open, and take that back.
        if (closing.ClosedByLead) throw new TeamRefusal(TeamRefusal.Busy, "The sub-agent is being closed already.");
        closing.ClosedByLead = true;
        try { if (PaneById(childId) is { } pane && HostOf(pane) is { } host) await ClosePaneAsync(host, pane, decided: true); }
        finally { closing.ClosedByLead = PaneById(childId) is null; }
        // Said once it is so: the user's own question about closing the pane may be open, and may be cancelled. With the lead gone too, its lines are.
        if (closing.ClosedByLead && PaneById(paneId) is not null)
            _comms.Add(paneId, CommsKind.Closed, childId, closing.Role ?? "", (closing.Role ?? "The sub-agent") + " closed by its lead.", profile: closing.Profile?.Id, saidIn: SaidIn(call, closing));
        Diagnostics.Log($"teams: {paneId} " + (closing.ClosedByLead ? "closed " : "asked to close, and did not, ") + childId);
        var response = new JsonObject { ["pane"] = name, ["closed"] = closing.ClosedByLead };
        QueueCommsRefresh();
        if (TasksFor(call).Open.Where(task => task.Pane == childId && task.State == LeadTaskState.Running).Select(task => task.Id).ToList() is { Count: > 0 } left)
            response["next"] = string.Join(", ", left) + " on the task list still " + (left.Count == 1 ? "says" : "say") + " running; set the state with tasks.";
        if (closing.WorktreeBefore is { } earlier)
        {
            const string Kept = "it was made before the sub-agent was resumed";
            if (closing.ClosedByLead) NoteWorktreeKept(paneId, childId, closing.Role, closing.RunsOn, earlier, Kept, SaidIn(call, closing));
            if (Elsewhere(closing)) response["worktree_host"] = closing.RunsOn!.ToString();
            response["worktree_removed"] = false;
            response["worktree_path"] = earlier.Path;
            response["worktree_branch"] = earlier.Branch;
            response["worktree_note"] = TeamWorktrees.KeptPrefix + Kept + ".";
        }
        if (closing.Worktree is { } wt)
        {
            // A pane the user is closing already is still open here, and its agent may still write: its own end says where the worktree is.
            var cleanup = closing.ClosedByLead ? await DropWorktreeAsync(closing.RunsOn ?? HostTarget.Local, wt, childId) : new(false, "Kept worktree: the sub-agent's pane is still open.");
            if (closing.ClosedByLead && !cleanup.Removed) NoteWorktreeKept(paneId, childId, closing.Role, closing.RunsOn, wt, cleanup.Reason, SaidIn(call, closing));
            if (Elsewhere(closing)) response["worktree_host"] = closing.RunsOn!.ToString();
            Diagnostics.Log($"teams: worktree {wt.Branch} for {childId}: {TeamWorktrees.LogWords(cleanup.Reason)}");
            response["worktree_removed"] = cleanup.Removed;
            response["worktree_path"] = wt.WorktreePath;
            response["worktree_branch"] = wt.Branch;
            response["worktree_note"] = cleanup.Reason;
        }
        return response;
    }

    /// <summary>
    /// A Claude Code Stop asks for transcript verification of the reply and model. Only the pane itself may say so
    /// (its token); the hook's session must be a GUID, and the pane's own once that is known
    /// (<see cref="QuotaSignals.StopHookSession"/>), and the time it fired must not be before the turn began nor ahead of SicTerm's
    /// clock (<see cref="ChildTurns.StopHookFired"/>). A report without that time, from another session or of an earlier turn
    /// changes nothing, its transcript path included.
    /// </summary>
    private async Task<JsonNode?> HookStopAsync(string paneId, JsonObject parameters)
    {
        if (_paneTeams.GetValueOrDefault(paneId) is not { Turns: { } turns } child) return new JsonObject { ["noted"] = false };
        // Only an agent whose turns end by a Stop hook reports one; from any other, the report and its transcript path are ignored.
        if (AgentAdapters.Of(child.Tool).TurnSignal != TurnSignal.StopHook)
        {
            Diagnostics.Log($"teams: {paneId} reported a Stop, which its agent does not send; ignored");
            return new JsonObject { ["noted"] = false };
        }
        var run = RunOf(paneId);
        if (await HookFiredAsync(paneId, child, parameters) is not { } firedAt)
        {
            Diagnostics.Log($"teams: {paneId} reported a Stop without a time that can be told; ignored");
            return new JsonObject { ["noted"] = false };
        }
        if (Restarted(paneId, run))
        {
            Diagnostics.Log($"teams: {paneId} reported a Stop of the run before; ignored");
            return new JsonObject { ["noted"] = false };
        }
        if (!QuotaSignals.StopHookSession(Text(parameters, "session_id"), PaneById(paneId)?.Descriptor.SessionId))
        {
            Diagnostics.Log($"teams: {paneId} reported a Stop without a session id or from another session; ignored");
            return new JsonObject { ["noted"] = false };
        }
        var background = parameters["background"] is JsonValue count && count.TryGetValue<int>(out var running) && running > 0;
        if (!turns.StopHookFired(firedAt, background))
        {
            Diagnostics.Log($"teams: {paneId} reported a Stop while blocked, exited or outside the current turn; ignored");
            return new JsonObject { ["noted"] = false };
        }
        var pane = PaneById(paneId)?.Descriptor;
        if (!Elsewhere(child)) child.Transcript = TranscriptTail.ClaudeTranscript(pane?.HistoryDirectory, pane?.SessionId, Text(parameters, "transcript_path"));
        // Only a hint there: each read checks that the file is the session's own (HostWork).
        else if (Text(parameters, "transcript_path") is { } named && HostPath.NormalizePosix(named) == named) child.HostTranscript = named;
        // The pipe token is also available to the sub-agent. Never take reply text or a model from the hook.
        if (turns.Current is { Self: true, Status: TurnStatus.Working } self && self.SelfStart?.Stamp is null) CaptureSelfStart(paneId, child, self.Id);
        ConfirmTurnEnd(paneId, child);
        return new JsonObject { ["noted"] = true };
    }

    /// <summary>
    /// A Claude Code sub-agent's StopFailure hook: at the usage limit (<see cref="QuotaSignals.FromClaudeStopFailure"/>) the lead's
    /// open turn stops there when the hook is that turn's; on any other error type Claude Code names it ends as error
    /// (<see cref="ChildTurns.ErrorFired"/>). Only the pane itself may say so (its token); the hook's
    /// session must be the pane's own when both are known (<see cref="QuotaSignals.SameSession"/>); and the time it fired must not
    /// be before the turn began (<see cref="ChildTurns.QuotaHitFired"/>), so a late report of an earlier turn never ends a newer one.
    /// A report without that time, or of an error type not in <see cref="QuotaSignals.ClaudeErrors"/>, changes nothing.
    /// </summary>
    private async Task<JsonNode?> HookStopFailureAsync(string paneId, JsonObject parameters)
    {
        if (_paneTeams.GetValueOrDefault(paneId) is not { Turns: { } turns } child || turns.Current is null) return new JsonObject { ["noted"] = false };
        if (AgentAdapters.Of(child.Tool).TurnSignal != TurnSignal.StopHook)
        {
            Diagnostics.Log($"teams: {paneId} reported a StopFailure, which its agent does not send; ignored");
            return new JsonObject { ["noted"] = false };
        }
        var error = QuotaSignals.ClaudeError(Text(parameters, "error"));
        var run = RunOf(paneId);
        if (error is null || await HookFiredAsync(paneId, child, parameters) is not { } firedAt || Restarted(paneId, run) || turns.Current is not { } turn) return new JsonObject { ["noted"] = false };
        if (!QuotaSignals.SameSession(Text(parameters, "session_id"), PaneById(paneId)?.Descriptor.SessionId))
        {
            Diagnostics.Log($"teams: {paneId} reported a StopFailure from another session; {turn.Id} left open");
            return new JsonObject { ["noted"] = false };
        }
        // A non-quota failure ends the turn only when no prompt is waiting on the user.
        if (QuotaSignals.FromClaudeStopFailure(error) is not { } stop)
        {
            var failed = turns.ErrorFired(error, firedAt);
            Diagnostics.Log(failed ? $"teams: {paneId} ended {turn.Id} on an error ({error}, StopFailure hook)" : $"teams: {paneId} reported a StopFailure ({error}) while blocked or outside the open turn {turn.Id}; ignored");
            return new JsonObject { ["noted"] = failed };
        }
        var hit = turns.QuotaHitFired(stop, firedAt);
        Diagnostics.Log(hit ? $"teams: {paneId} stopped {turn.Id} at its usage limit (StopFailure hook)" : $"teams: {paneId} reported a StopFailure that is not {turn.Id}'s; left open");
        return new JsonObject { ["noted"] = hit };
    }

    /// <summary>
    /// The sub-agent's own transcript as far as it is known: the one a Stop hook named, OpenCode's session in its database, Grok's in its session's
    /// folder. Any other is looked for from here (<see cref="TranscriptAsync"/>), and known a moment later.
    /// </summary>
    private TranscriptSource? FindTranscript(string childId, PaneTeam child)
    {
        // A path of another host's is never opened on this PC, whatever it names here (ReadsOf).
        if (Elsewhere(child)) return null;
        var saved = PaneById(childId)?.Descriptor;
        if (child.Transcript is null)
        {
            // Under the id SicTerm gave it at launch: no search, and nothing but that id is read.
            if (child is { Tool: "opencode" or "grok", Nonce: not null } && saved is { HistoryDirectory: { Length: > 0 } home, SessionId: { } session })
                return child.Transcript = child.Tool == "opencode" ? new(Path.Combine(home, OpenCodeHistoryReader.DatabaseName), session)
                    : GrokHistoryReader.DatabasePath(home, session) is { } grokDatabase ? new(grokDatabase, session) : null;
            if (Searched(child)) _ = TranscriptAsync(childId, child);
        }
        // Claude Code's is checked to be the session SicTerm started it with, whoever named it.
        return child.Tool == "claude" ? TranscriptTail.ClaudeTranscript(saved?.HistoryDirectory, saved?.SessionId, child.Transcript?.Path) : child.Transcript;
    }

    private static bool Searched(PaneTeam child) => child.Transcript is null && !Elsewhere(child) && (child.Tool == "claude" || child.Nonce is not null && ChildLink.NamesItself(child.Tool));

    /// <summary>
    /// The same once it was looked for: Claude Code's by the session SicTerm started it with, before a Stop names it; the others' by their first
    /// request, by which the pane is linked too (<see cref="LinkVerified"/>). Folders and files are read off the window's thread, by one look at a time
    /// for each sub-agent, and what was found is taken only while it is still that sub-agent.
    /// </summary>
    private async Task<TranscriptSource?> TranscriptAsync(string childId, PaneTeam child)
    {
        if (Searched(child)) await child.TranscriptSearch.RunAsync(SearchAsync);
        return Searched(child) ? null : FindTranscript(childId, child);

        async Task<TranscriptSource?> SearchAsync()
        {
            if (PaneById(childId)?.Descriptor is not { HistoryDirectory: { Length: > 0 } home } saved) return null;
            var run = RunOf(childId);
            var (tool, folder, nonce, since) = (child.Tool, Path.GetFileName(child.BriefFolder ?? ""), child.Nonce ?? "", child.LaunchedAt);
            var found = await Task.Run(() => tool != "claude" ? TranscriptTail.FindChildSession(tool, home, folder, nonce, since)
                : TranscriptTail.FindClaudeSession(home, saved.SessionId) is { } file ? new(ChildFound.One, saved.SessionId, new(file)) : default);
            if (found.Source is not { } source || _closing || child.Transcript is not null || _paneTeams.GetValueOrDefault(childId) != child || Restarted(childId, run)
                || PaneById(childId)?.Descriptor is not { } now || now.HistoryDirectory != home || tool == "claude" && now.SessionId != saved.SessionId) return null;
            child.Transcript = source;
            if (tool != "claude" && found.Session is { } session) LinkVerified(childId, child, session);
            return source;
        }
    }

    /// <summary>Looks for a new sub-agent's transcript until it is there, so that a question of its first turn can be seen as one (<see cref="QuestionShown"/>), and its pane is linked by more than a guess.</summary>
    private async Task WatchForTranscriptAsync(string childId, PaneTeam child)
    {
        try
        {
            while (Searched(child) && _paneTeams.GetValueOrDefault(childId) == child && PaneById(childId) is { IsRunning: true })
            {
                if (await TranscriptAsync(childId, child) is not null) return;
                await Task.Delay(TranscriptLook, child.TokenLifetime.Token);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>How often <see cref="WatchForTranscriptAsync"/> looks.</summary>
    private static readonly TimeSpan TranscriptLook = TimeSpan.FromSeconds(2);

    /// <summary>
    /// A status report ended a turn of an agent whose turns end so: the transcript is read for a reply written since the turn
    /// began, a few times over a few seconds while the agent finishes writing it, after a look at the agent's own typed record of
    /// a stop at its usage limit (<see cref="QuotaSignals.Read"/>), which outranks any partial reply. Nothing found by then, the
    /// agent's own windows are read once for a limit reached (Codex's rollout); the turn stays open, and is looked at again every
    /// <see cref="LaterLook"/> while the lead has a <c>wait</c> on the sub-agent in flight, so a reply written late still ends it.
    /// An agent whose transcript alone ends its turns (Grok) reports nothing: its session is watched for as long as the lead's turn
    /// is open, waited on or not (<see cref="TranscriptWatch"/>), so its reply reaches a wait and an auto-wake alike.
    /// <paramref name="ask"/>, for a wait, has it read at once, as a turn a hand-back reopened is.
    /// </summary>
    private void ConfirmTurnEnd(string paneId, PaneTeam child, bool ask = false)
    {
        // Its end pending, or reopened at a hand-back: what the user did meanwhile may settle it with no Stop or report to come.
        if (child.Turns is not { Settling: true } turns || turns.Current is not { } turn) return;
        if (turns.Signal == TurnSignal.Transcript && (ask || turns.Reopened(turn.Id))) child.Looks.Ask();
        if (Interlocked.Exchange(ref child.Checking, 1) == 1) return;
        // Work of the sub-agent's own is known, and ended, by its reports, so it is looked for as any other agent's is.
        var watch = turns.Signal == TurnSignal.Transcript && !turn.Self ? new TranscriptWatch() : null;
        _ = Task.Run(async () =>
        {
            var stopped = false;
            try
            {
                TranscriptSource? transcript = null;
                IChildReads? reads = null;
                // Whether the turn's end can be taken from the last Stop: one that left background work running says nothing by itself, since a
                // Stop hook may have continued the turn, and the transcript tells (ChildTurns.OverUnshown).
                async Task<bool> Over(IChildReads read, long generation, DateTimeOffset began)
                {
                    if (!turns.OverUnshown) return true;
                    if (turns.LastStopAt is not { } stopped || await read.OverAsync(stopped).ConfigureAwait(false) is not { } over) return false;
                    if (turns.ShowOver(over, generation, began) && !over) Diagnostics.Log($"teams: {paneId} went on with {turn.Id} after its Stop");
                    return over;
                }
                // The count the last look began at, when that look read the transcript in full and found no new reply for a turn
                // of the sub-agent's own: only then is that turn void (an unreadable transcript says nothing about a reply).
                long? foundNothing = null;
                bool Stopped(QuotaStop? stop, QuotaSuspicion why = QuotaSuspicion.Stopped) => stop is not null && turns.QuotaHit(stop, turn.Id, why);
                // Whether this look settled the turn: its reply confirmed, or its stop at the usage limit taken. A stale read settles nothing,
                // and the next look reads again.
                async Task<bool> Look()
                {
                    // Taken before the read: a change that bears on the end while the read runs makes its reply stale (ChildTurns.TryConfirm).
                    var generation = turns.EndGeneration;
                    var began = DateTimeOffset.UtcNow;
                    foundNothing = null;
                    // A stop at the usage limit held across a takeover is final, whichever request it cut off and whatever the
                    // transcript's times say (ChildTurns.TryEndAtTakeoverQuota).
                    if (turns.Reopened(turn.Id) && turns.TakeoverQuotaPending && turns.TryEndAtTakeoverQuota(turn.Id, generation))
                    {
                        Diagnostics.Log($"teams: {paneId} stopped {turn.Id} at its usage limit around a takeover (StopFailure hook)");
                        return true;
                    }
                    GrokSession? snapshot = null;
                    // On another host every read is asked of it: one that cannot be made ends the look, and nothing else (IChildReads).
                    if (Elsewhere(child)) reads = await OnUi(() => ReadsOf(paneId, child)).ConfigureAwait(false);
                    else
                    {
                        transcript = await OnUi(() => TranscriptAsync(paneId, child)).ConfigureAwait(false);
                        // No transcript found yet: nothing ends the turn, a marked one included (a Stop alone never does); the next look tries again.
                        if (transcript is null) return false;
                        // Grok's session is read and verified once for everything this look asks of it; unreadable, it says nothing.
                        snapshot = child.Tool == "grok" ? TranscriptTail.GrokSnapshot(transcript) : null;
                        if (child.Tool == "grok" && snapshot is null) return false;
                        reads = new LocalChildReads(child.Tool, transcript, snapshot);
                    }
                    if (reads is not { } read || await read.StandsAsync().ConfigureAwait(false) is not { } stand) return false;
                    // Grok reports no work: its session holding the lead's request shows that it took it (ChildTurns.RequestTaken).
                    if (snapshot is not null && turn.Expect is { } sent && TranscriptTail.GrokRequestTaken(snapshot, sent)) turns.RequestTaken(turn.Id);
                    // Where the transcript stands while this turn is open: everything so far is this turn's or earlier, so work the
                    // sub-agent begins on its own after it starts here (ChildTurns.TranscriptAt; kept only if nothing changed meanwhile).
                    if (stand.Position is { } standing && (stand.Stamp is not null || !TranscriptTail.FileBacked(child.Tool))) turns.TranscriptAt(standing, stand.Stamp, generation);
                    // Its own record that the turn failed (TurnFailure), in the same read as the reply, outranks what is there of one and needs no report.
                    async Task<bool> Failed(string failure, int requests = 0)
                    {
                        if (!await TurnFailure.EndAsync(read, turns, turn, generation, failure, requests).ConfigureAwait(false)) return false;
                        Diagnostics.Log($"teams: {paneId} ended {turn.Id} on an error by its own record ({failure})");
                        return true;
                    }
                    async Task<bool> StoppedByRecord()
                    {
                        // Read the way the turn looks stopped now: an error the agent reported while the user had it (OpenCode's failed turn)
                        // is read as an error, as it would have been under the lead.
                        var why = turns.QuotaSuspect is { } suspect && suspect.Turn == turn.Id ? suspect.Why : QuotaSuspicion.Stopped;
                        if (!Stopped(await read.QuotaAsync(turn.StartedAt, why, noReply: false).ConfigureAwait(false), why)) return false;
                        Diagnostics.Log($"teams: {paneId} stopped {turn.Id} at its usage limit ({child.Tool}'s own record)");
                        return true;
                    }
                    // Confirmed only while this turn is still the open one: a read that took a while never ends a newer turn.
                    if (turn.Expect is not { } expect)
                    {
                        // Where work of its own began. A file-backed position with no file stamp (read before the session's file existed) is no
                        // position: unknown, as one never read is.
                        var self = turn.Self && turns.Current is { } latest && latest.Id == turn.Id ? latest : null;
                        var start = self?.SelfStart is { Stamp: null } && TranscriptTail.FileBacked(child.Tool) ? null : self?.SelfStart;
                        var since = start is { } from ? await read.AfterAsync(from).ConfigureAwait(false) : null;
                        if (self is not null && TurnFailure.OfOwn(self, since) is { } failure) return await Failed(failure).ConfigureAwait(false);
                        if (!await Over(read, generation, began).ConfigureAwait(false)) return false;
                        if (await StoppedByRecord().ConfigureAwait(false)) return true;
                        // Work the sub-agent began on its own: only what it wrote after where its transcript stood as that work began,
                        // and never words an earlier turn already ended with.
                        if (turn.Self)
                        {
                            if (self is null) return false;
                            // Where it began was read only after it began (SelfStartLate), or is not known: a reply dated since it began counts
                            // first, since one written before that read lies before it.
                            if ((start is null || self.SelfStartLate)
                                && await read.LastReplyAsync(turn.StartedAt).ConfigureAwait(false) is { At: { } at } dated && at >= turn.StartedAt
                                && !turns.KnownReply(turn.Id, dated.Text))
                                return turns.TryConfirm(turn.Id, generation, dated.Text, dated.Model);
                            // No position, or one that no longer stands (the file replaced or cut): nothing is taken as none.
                            if (since is null) return false;
                            if (since.Reply is not { } own || turns.KnownReply(turn.Id, own.Text))
                            {
                                foundNothing = generation;
                                return false;
                            }
                            return turns.TryConfirm(turn.Id, generation, own.Text, own.Model);
                        }
                        if (await read.LastReplyAsync(turn.StartedAt).ConfigureAwait(false) is not { } reply) return false;
                        return turns.TryConfirm(turn.Id, generation, reply.Text, reply.Model);
                    }
                    // A turn reopened at a hand-back: its answer and what followed it, from one read of the transcript to its end, so
                    // the two never disagree; a read that fails settles nothing. Any other: the reply to the request that carries this
                    // turn's marker, after where the transcript stood at the send.
                    MarkedTurn? answer;
                    HandBackTurn? handed = null;
                    if (turns.Reopened(turn.Id))
                    {
                        if (await read.TakeoverAsync(turns, expect).ConfigureAwait(false) is not { } takeover) return false;
                        (answer, handed) = (takeover.Marked, takeover.HandedBack);
                    }
                    else answer = await read.MarkedAsync(expect).ConfigureAwait(false);
                    // Hand-back option D: the user sent the sub-agent messages of their own while it was theirs. The turn ends with
                    // the newest reply, flagged user_redirected with those messages, once the work after the newest of them has ended;
                    // whether the marked request itself was answered does not matter.
                    if (handed is { Requests.Count: > 0 })
                    {
                        if (handed.Failure is { } failure) return await Failed(failure, handed.Requests.Count).ConfigureAwait(false);
                        // A typed record of a stop at the usage limit (OpenCode's failed idle, which no reply read shows) is authoritative: read
                        // first, so a partial reply written before the stop never ends the turn as done.
                        if (await StoppedByRecord().ConfigureAwait(false)) return true;
                        var redirected = turns.TryEndRedirected(turn.Id, generation, handed.Reply, handed.Model, handed.Requests, handed.Closed, handed.End);
                        if (redirected) Diagnostics.Log($"teams: {paneId} ended {turn.Id} after a takeover with {handed.Requests.Count} message(s) of the user's own; " + (handed.Reply is null ? "no reply" : "done"));
                        return redirected;
                    }
                    if (answer?.Failure is { } failed) return await Failed(failed).ConfigureAwait(false);
                    // Cut off before a reply, or overtaken by a request typed within it: by the user during a takeover (a reopened
                    // turn), or by the agent itself (Codex's turn_aborted).
                    if (answer is { Aborted: true })
                    {
                        var ended = turns.Reopened(turn.Id) ? turns.TryAbandon(turn.Id, generation) : turns.TryEndCutOff(turn.Id, generation);
                        if (ended) Diagnostics.Log($"teams: {paneId} ended {turn.Id} before replying; interrupted");
                        return ended;
                    }
                    // A reply its own turn end, or a later turn's start, has closed is final.
                    if (answer is { Closed: true, Reply: { } closedReply }) return turns.TryConfirmClosed(turn.Id, generation, closedReply, answer.Model, answer.End);
                    // A later request came first, with no reply between: interrupted.
                    if (answer is { Superseded: true })
                    {
                        var ended = turns.Reopened(turn.Id) ? turns.TryAbandon(turn.Id, generation) : turns.TryEndUnanswered(turn.Id, generation);
                        if (ended) Diagnostics.Log($"teams: {paneId} found {turn.Id} overtaken by a later request with no reply; interrupted");
                        return ended;
                    }
                    if (await StoppedByRecord().ConfigureAwait(false)) return true;
                    if (!await Over(read, generation, began).ConfigureAwait(false)) return false;
                    if (answer is { Reply: { } replied }) return turns.TryConfirm(turn.Id, generation, replied, answer.Model, answer.End);
                    // Closed by its own end with no words: interrupted, never done with nothing.
                    if (answer is { Closed: true })
                    {
                        var ended = turns.Reopened(turn.Id) ? turns.TryAbandon(turn.Id, generation) : turns.TryEndUnanswered(turn.Id, generation);
                        if (ended) Diagnostics.Log($"teams: {paneId} closed {turn.Id} with no reply; interrupted");
                        return ended;
                    }
                    return false;
                }
                if (watch is not null)
                {
                    // Ends with the turn, a takeover (a hand-back starts it again), the process or the team, never on a count of looks.
                    if (await watch.RunAsync(child.Looks, () => turns.Settling && turns.Current?.Id == turn.Id,
                            () => transcript is null ? null : TranscriptTail.ChangeStamp(child.Tool, transcript), Look, child.TokenLifetime.Token).ConfigureAwait(false))
                        Diagnostics.Log($"teams: {paneId} ended {turn.Id} by its session's own record");
                    return;
                }
                for (var attempt = 0; ; attempt++)
                {
                    // The first looks come close together while the agent finishes writing; the later ones only while a wait is in flight, or while
                    // its other Stop hooks may still run, whose end comes with no report.
                    if (attempt >= FirstLooks.Length && Volatile.Read(ref child.Waiters) == 0 && (!turns.OverUnshown || child.TokenLifetime.IsCancellationRequested)) return;
                    await Task.Delay(attempt < FirstLooks.Length ? FirstLooks[attempt] : LaterLook).ConfigureAwait(false);
                    if (!turns.Settling || turns.Current?.Id != turn.Id) return;
                    try { if (await Look().ConfigureAwait(false)) return; }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { foundNothing = null; }
                    if (attempt != FirstLooks.Length - 1) continue;
                    // On another host a read that cannot be made says nothing, and the later looks go on.
                    async Task<QuotaStop?> LimitReached()
                    {
                        if (!Elsewhere(child)) return QuotaSignals.Read(child.Tool, transcript, turn.StartedAt, QuotaSuspicion.Stopped, noReply: true, DateTimeOffset.UtcNow);
                        try { return reads is null ? null : await reads.QuotaAsync(turn.StartedAt, QuotaSuspicion.Stopped, noReply: true).ConfigureAwait(false); }
                        catch (IOException) { foundNothing = null; return null; }
                    }
                    if (turns.EndPending && Stopped(await LimitReached().ConfigureAwait(false)))
                    {
                        Diagnostics.Log($"teams: {paneId} stopped {turn.Id} at its usage limit ({child.Tool}'s own windows, no reply)");
                        return;
                    }
                    // A turn the sub-agent began on its own whose transcript, read in full from where it began, shows no new reply after
                    // all the first looks holds nothing for the lead.
                    if (turn.Self && foundNothing is { } read && turns.TryVoid(turn.Id, read))
                    {
                        Diagnostics.Log($"teams: {paneId} ended {turn.Id}, begun by the sub-agent itself, with no new reply; void");
                        return;
                    }
                    // A reopened turn with no reply yet stays open: only a cut-off or a later request ends it (a reply may come late).
                    Diagnostics.Log($"teams: {paneId} reported the end of {turn.Id}, but no reply was found in its transcript yet");
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            // SicTerm is closing, or the sub-agent is no longer its lead's: nothing is started again.
            catch (Exception exception) when (exception is TeamRefusal or OperationCanceledException) { stopped = true; }
            finally
            {
                Interlocked.Exchange(ref child.Checking, 0);
                // A wait that began as this look was ending found it still running and started none: it is started now. So is the watch
                // of a turn the lead sent, or one a hand-back reopened, as the watch before it was ending.
                if (!stopped && !child.TokenLifetime.IsCancellationRequested && turns.Settling
                    && (Volatile.Read(ref child.Waiters) > 0 || turns is { Signal: TurnSignal.Transcript, Current.Self: false })) DispatcherQueue.TryEnqueue(() => ConfirmTurnEnd(paneId, child));
            }
        });
    }

    /// <summary>
    /// A sub-agent's turn has ended and background work of its goes on: what that work's end begins is a turn of its own that no report tells of,
    /// since it reports work throughout. Its transcript is looked at every <see cref="LaterLook"/> until one is under way, or its state says more.
    /// </summary>
    private void WatchBackgroundWork(string childId, PaneTeam child)
    {
        if (child is not { Tool: "claude", LeadId: not null, Turns: { MayBeginUnreported: true } turns } || child.BackgroundWatched) return;
        child.BackgroundWatched = true;
        _ = Watch();

        async Task Watch()
        {
            try
            {
                (long, DateTime)? seen = null;
                while (true)
                {
                    await Task.Delay(LaterLook, child.TokenLifetime.Token);
                    if (_closing || _paneTeams.GetValueOrDefault(childId) != child || !turns.MayBeginUnreported) return;
                    var (generation, began) = (turns.EndGeneration, DateTimeOffset.UtcNow);
                    if (turns.LastStopAt is not { } stopped || ReadsOf(childId, child) is not { } reads) continue;
                    // This PC's file is read again only once it was written.
                    var path = Elsewhere(child) ? null : child.Transcript?.Path;
                    bool? over = null;
                    try
                    {
                        (over, seen) = await Task.Run(async () =>
                        {
                            (long, DateTime)? now = path is not null && new FileInfo(path) is { Exists: true } file ? (file.Length, file.LastWriteTimeUtc) : null;
                            return now is not null && now == seen ? (null, seen) : (await reads.OverAsync(stopped).ConfigureAwait(false), now);
                        });
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
                    if (over != false || !turns.ShowOver(false, generation, began)) continue;
                    BackgroundTurnBegan(childId, child);
                    return;
                }
            }
            catch (OperationCanceledException) { }
            finally { child.BackgroundWatched = false; }
        }
    }

    /// <summary>A turn background work began was found under way: where it starts is looked for when it is not known.</summary>
    private void BackgroundTurnBegan(string childId, PaneTeam child)
    {
        if (child.Turns!.Current is not { Self: true, Status: TurnStatus.Working } own) return;
        Diagnostics.Log($"teams: {childId} began {own.Id} on its own after its background work");
        if (own.SelfStart?.Stamp is null) CaptureSelfStart(childId, child, own.Id);
    }

    /// <summary>
    /// Codex reports nothing as a turn of its ends on an error, a usage limit among them: only its rollout says so. The end of that is looked at for as
    /// long as a turn is open and the lead's, on this PC every two seconds and on another host every <see cref="LaterLook"/>. A turn the user holds is
    /// looked at as it is handed back (<see cref="ConfirmTurnEnd"/>).
    /// </summary>
    private void WatchFailure(string childId, PaneTeam child)
    {
        if (child is not { Tool: "codex", LeadId: not null } || Open() is null || Interlocked.Exchange(ref child.FailureWatched, 1) == 1) return;
        _ = Watch();

        TurnRecord? Open() => child.Turns is { Control: ChildControl.Lead, Current: { Status: TurnStatus.Working or TurnStatus.Blocked } open } ? open : null;

        async Task Watch()
        {
            try
            {
                while (!_closing && _paneTeams.GetValueOrDefault(childId) == child && Open() is { } turn)
                {
                    var generation = child.Turns!.EndGeneration;
                    if (ReadsOf(childId, child) is { } reads)
                    {
                        try
                        {
                            if (await Task.Run(() => TurnFailure.TakeAsync(reads, child.Turns, turn, generation, child.TokenLifetime.Token), child.TokenLifetime.Token) is { } failure)
                                Diagnostics.Log($"teams: {childId} ended {turn.Id} on an error by its own record ({failure})");
                        }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
                    }
                    await Task.Delay(Elsewhere(child) ? LaterLook : 2000, child.TokenLifetime.Token);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception exception) when (exception is not OutOfMemoryException) { Diagnostics.Log("teams: failed turns of " + childId + " are not looked for: " + exception.Message); }
            finally { Interlocked.Exchange(ref child.FailureWatched, 0); }
        }
    }

    /// <summary>
    /// Antigravity says nowhere but on its screen that it stopped at its usage limit, or asks for an upgrade there: that is followed in what it draws, shown or not, for as
    /// long as a turn is open and the lead's (<see cref="AgyQuotaWatch"/>). What was drawn before its first turn is not known, nor needed.
    /// </summary>
    private void WatchAgyQuota(string childId, PaneTeam child)
    {
        if (child is not { Tool: "agy", LeadId: not null } || Elsewhere(child) || Open() is null || Interlocked.Exchange(ref child.FailureWatched, 1) == 1) return;
        _ = Watch();

        TurnRecord? Open() => child.Turns is { Control: ChildControl.Lead, Current: { Status: TurnStatus.Working or TurnStatus.Blocked } open } ? open : null;

        async Task Watch()
        {
            try
            {
                while (!_closing && _paneTeams.GetValueOrDefault(childId) == child && Open() is { } turn)
                {
                    if (PaneById(childId)?.Terminal?.Watch is { } output)
                    {
                        var drawn = output.Screen ??= new DrawnText();
                        var (turns, source) = (child.Turns!, FindTranscript(childId, child));
                        var pool = AgyQuotaWatch.PoolOf(turns.Model ?? child.Effort?.Model ?? child.Profile?.Model, _limitReadings.GetValueOrDefault("gemini"), KeptAgyGroups());
                        var did = await Task.Run(() =>
                        {
                            var generation = turns.EndGeneration;
                            return child.AgyQuota.Look(turns, turn, generation, drawn.Lines(), new AgyQuotaRecords(source, turn), pool);
                        }, child.TokenLifetime.Token);
                        if (did is not null) Diagnostics.Log($"teams: {childId} {turn.Id}: {did}, by its screen or its transcript");
                    }
                    await Task.Delay(AgyQuotaWatch.Every, child.TokenLifetime.Token);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception exception) when (exception is not OutOfMemoryException) { Diagnostics.Log("teams: the usage limit of " + childId + " is not looked for: " + exception.Message); }
            finally { Interlocked.Exchange(ref child.FailureWatched, 0); }
        }
    }

    /// <summary>
    /// A key that prompts are answered with went into a sub-agent at work that has shown none (<see cref="InputOutcome.Unsure"/>): a prompt is looked for, in what the
    /// agent reports and in its transcript, for <see cref="ChildTurns.UnsureGrace"/>. With none, or when its turn ends first, the user has taken the sub-agent over, and is told so.
    /// </summary>
    /// <param name="asks">Its agent asks questions of its own that only its transcript, or its screen, shows.</param>
    private async void SettleKey(string childId, PaneTeam child, bool asks)
    {
        if (Interlocked.Exchange(ref child.KeySettling, 1) == 1) return;
        try
        {
            while (!_closing && _paneTeams.GetValueOrDefault(childId) == child)
            {
                var key = child.Turns!.UnsureSince;
                var outcome = child.Turns.SettleUnsure(asks && key is { } pressed && (child.AgyQuota.Showing || QuestionTookKey(childId, child, pressed)), key);
                if (outcome == InputOutcome.TakeOver)
                {
                    Diagnostics.Log(TeamPolicy.TakeoverLine(childId, InputSource.Typing, "key with no prompt found"));
                    NotifyBriefly("You took over " + (child.Role is { Length: > 0 } role ? role : "the sub-agent"), "Your key went to a sub-agent at work that showed no prompt. Hand back in its header returns it to its lead.");
                }
                // It was an answer: no text of the next line's.
                if (outcome is null or InputOutcome.BlockedAssist && child.Turns.Control == ChildControl.Lead) PaneById(childId)?.Submissions?.Answered();
                if (outcome != InputOutcome.Unsure) return;
                await Task.Delay(250, child.TokenLifetime.Token);
            }
        }
        catch (OperationCanceledException) { }
        finally { Interlocked.Exchange(ref child.KeySettling, 0); }
    }

    /// <summary>When ConfirmTurnEnd looks at the transcript after a turn's end is reported, in milliseconds after each look before.</summary>
    private static readonly int[] FirstLooks = [300, 1000, 2000, 4000, 8000];

    /// <summary>How often ConfirmTurnEnd looks again after its first looks, while the lead waits on the sub-agent.</summary>
    private const int LaterLook = 5000;

    /// <summary>
    /// A sub-agent reported an error, or waits on a prompt that is not a permission, during its lead's turn: its own records are
    /// read a few times over a few seconds, while it finishes writing them, for a stop at its usage limit
    /// (<see cref="QuotaSignals.Read"/>). Nothing found changes nothing; a turn that ends or moves on meanwhile ends the look, and
    /// a stop found is taken only if the turn still looks stopped as it is taken (<see cref="ChildTurns.QuotaHit"/>). One look runs
    /// per turn: a look still unwinding for an earlier turn never holds up the next turn's.
    /// </summary>
    private void CheckQuota(string paneId, PaneTeam child)
    {
        if (child.Turns is not { QuotaSuspect: { Why: not QuotaSuspicion.Stopped } suspect } turns || turns.Current is not { } turn || turn.Id != suspect.Turn
            || !ClaimQuotaCheck(child, turn.Id)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                foreach (var delay in new[] { 300, 1500, 4000 })
                {
                    await Task.Delay(delay).ConfigureAwait(false);
                    if (turns.QuotaSuspect is not { } still || still.Turn != turn.Id || still.Why == QuotaSuspicion.Stopped) return;
                    QuotaStop? stop;
                    if (Elsewhere(child))
                    {
                        try { stop = await OnUi(() => ReadsOf(paneId, child)).ConfigureAwait(false) is { } reads ? await reads.QuotaAsync(turn.StartedAt, still.Why, noReply: false).ConfigureAwait(false) : null; }
                        catch (IOException) { continue; }
                    }
                    else stop = QuotaSignals.Read(child.Tool, await OnUi(() => TranscriptAsync(paneId, child)).ConfigureAwait(false), turn.StartedAt, still.Why, noReply: false, DateTimeOffset.UtcNow);
                    if (stop is not null
                        && turns.QuotaHit(stop, turn.Id, still.Why))
                    {
                        Diagnostics.Log($"teams: {paneId} stopped {turn.Id} at its usage limit ({child.Tool}, after {still.Why.ToString().ToLowerInvariant()})");
                        return;
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or TeamRefusal) { }
            finally { Interlocked.CompareExchange(ref child.QuotaCheckingTurn, null, turn.Id); }
        });
    }

    /// <summary>Takes the quota look for <paramref name="turnId"/>: false while one for that turn runs; a look for an earlier turn gives way.</summary>
    private static bool ClaimQuotaCheck(PaneTeam child, string turnId)
    {
        while (true)
        {
            var running = Volatile.Read(ref child.QuotaCheckingTurn);
            if (running == turnId) return false;
            if (ReferenceEquals(Interlocked.CompareExchange(ref child.QuotaCheckingTurn, turnId, running), running)) return true;
        }
    }

    /// <summary>
    /// A sub-agent's turns changed: its header's badges follow, and Team Comms reads what happened (a reply, a prompt, a
    /// takeover); a prompt only the user answers is also a notification while SicTerm is not in front.
    /// </summary>
    private void TurnsChanged(string childId)
    {
        TeamChanged(childId);
        if (_paneTeams.GetValueOrDefault(childId) is not { LeadId: { } lead, Turns: { } turns } child) return;
        JoinAnyWaits(lead, childId, child);
        // That look may have found its join ended.
        if (_paneTeams.GetValueOrDefault(childId) != child) return;
        NoteTeam(childId);
        foreach (var entry in _comms.Observe(lead, childId, child.Role ?? "", turns))
        {
            if (entry.Kind is CommsKind.Blocked or CommsKind.Quota) NotifyBlocked(childId, entry);
            HearAttention(childId, entry);
        }
        QueueCommsRefresh();
        // A turn whose end became pending by any path, or one a hand-back reopened, is read for at once.
        if (turns.Settling) ConfirmTurnEnd(childId, child);
        WatchBackgroundWork(childId, child);
        WatchHostQuestion(childId, child);
        WatchFailure(childId, child);
        WatchAgyQuota(childId, child);
        // A result the lead has not collected may be ready for a wake, or one a wake was for collected or taken over.
        QueueWakeScan(lead);
    }

    /// <summary>The team events of a pane, wired once as it is made.</summary>
    private void WireTeam(SessionPane pane)
    {
        pane.ContextRead = reading => { if (_paneTeams.GetValueOrDefault(pane.Descriptor.Id) is { } team) SeeContext(pane, team, reading); else pane.ContextNote = null; };
        // Read live control at the press. A hand-back or takeover can precede the next header refresh.
        pane.ConsumeFocusingClick = () =>
        {
            var team = _paneTeams.GetValueOrDefault(pane.Descriptor.Id);
            return TeamPolicy.ConsumeFocusingClick(team?.LeadId, team?.Turns?.Control);
        };
        pane.ProgramReported += (source, status) =>
        {
            // A lead's own root report: its raw state for auto-wake, before presence turns a selected pane's error into idle.
            if (status.Id is null && _paneTeams.GetValueOrDefault(source.Descriptor.Id) is { LeadId: null, Equipped: true } leadTeam)
            {
                LeadReported(source.Descriptor.Id, leadTeam, status.State);
                // At work or at rest, it has written of its conversation.
                if (UnjoinedPanes(source.Descriptor.Id).Count > 0) QueueJoins();
            }
            if (status.Id is not null || _paneTeams.GetValueOrDefault(source.Descriptor.Id) is not { Turns: { } turns } child) return;
            var before = turns.EndGeneration;
            turns.Reported(status.State, status.Kind, source.Heard, source.CurrentRunKey.Generation);
            // At rest with no Stop reported: it is on its way, or was lost. A state said again is no news.
            if (turns.EndGeneration != before) FindLostStop(source.Descriptor.Id, child, now: false);
            // Where it began, when not known as it began: none, or a file position with no stamp, which marks nothing.
            if (turns.Current is { Self: true, Status: TurnStatus.Working or TurnStatus.Blocked } self
                && (self.SelfStart is null || (self.SelfStart.Stamp is null && TranscriptTail.FileBacked(child.Tool)))) CaptureSelfStart(source.Descriptor.Id, child, self.Id);
            ConfirmTurnEnd(source.Descriptor.Id, child);
            CheckQuota(source.Descriptor.Id, child);
        };
        pane.UserTyped += (source, input, kind, key) =>
        {
            if (_paneTeams.GetValueOrDefault(source.Descriptor.Id) is not { Turns: { } turns } child) return;
            if (input == InputSource.Click) child.ClickedAt = Environment.TickCount64;
            // Text from another pane goes only into a sub-agent the user has (MainWindow.SendSelection.cs). One handed back in the instant since it was written stays with its lead.
            if (input == InputSource.Insert && child.LeadId is { } leader && PaneById(leader) is not null) return;
            if (!TeamPolicy.InputCounts(input, child.SendStep, turns.State)) return;
            // A key that would take the sub-agent over is first checked against a question of its own its transcript shows open
            // (Codex's request_user_input asks without reporting blocked): answering it helps the lead's turn. Only the transcript
            // since the lead's open turn was sent is read, so a question of an earlier turn never counts.
            // An upgrade prompt of Antigravity's is on its screen for some looks before it counts, and this key may put it away before the first: the screen is read as it is now.
            bool Asked() => child.AgyQuota.Takes(key, source.Terminal?.Watch?.Screen?.Lines(), () => new AgyQuotaRecords(FindTranscript(source.Descriptor.Id, child), turns.Current!)) || QuestionShown(source.Descriptor.Id, child);
            Func<bool>? question = child.LeadId is not null && child.Tool is "claude" or "codex" or "agy" ? Asked : null;
            // A message on its way types into the same line: a key among it is no answer that may be waited on.
            var outcome = turns.UserInput(child.SendStep == SendStep.None ? key : key with { MayAnswer = false }, question);
            source.KeyOutcome = outcome;
            if (outcome == InputOutcome.TakeOver) Diagnostics.Log(TeamPolicy.TakeoverLine(source.Descriptor.Id, input, kind));
            else if (outcome == InputOutcome.Unsure) SettleKey(source.Descriptor.Id, child, question is not null);
        };
        // An Enter after a line typed while the sub-agent is the user's: a request of their own may be running, which the hand-back
        // waits on (ChildTurns.UserSubmitted); an Enter on an empty line, or at a prompt, is none. Any other line, in a lead too, may have
        // moved the pane to another conversation. Whose it is was told once, for the key, and all of that goes by it: one still looked into (SettleKey) waits with it.
        pane.UserEntered += (source, enter) =>
        {
            var id = source.Descriptor.Id;
            var child = _paneTeams.GetValueOrDefault(id) is { Turns: not null } known ? known : null;
            bool Answers() => LeadSession.Waits(enter.Key.Prompt?.State ?? source.Presence.Reported, child is null ? null : () => QuestionShown(id, child));
            void Sent()
            {
                // A turn can end, and settle it, on any thread.
                if (!DispatcherQueue.HasThreadAccess) { DispatcherQueue.TryEnqueue(Sent); return; }
                if (!source.IsCurrentRun(enter.Run)) return;
                source.Proof.Entered(enter.Submitted, enter.Waits, enter.At, enter.From);
                if (enter.Submitted == DraftSubmit.Empty) return;
                _submittedAt[id] = (enter.At, enter.From);
                QueueJoins();
            }
            // What Antigravity's screen says of a limit now is no answer to what this sends, if it sends anything.
            var stood = child is { Tool: "agy" } && enter.Submitted != DraftSubmit.Empty ? child.AgyQuota.Entered(source.Terminal?.Watch?.Screen?.Lines()) : null;
            if (child is not null) child.Turns!.UserEntered(enter.Key, enter.Outcome, enter.Submitted, Answers, () => { stood?.Invoke(); Sent(); });
            else if (enter.Submitted == DraftSubmit.Empty || LeadSession.Submits(enter.Submitted, Answers)) Sent();
        };
        pane.ProcessExited += (_, _) => QueueJoins();
        pane.ProcessExited += (source, run) => TeamEndedWith(source, run)?.Carrier?.End();
        pane.TitleReported += (source, title) =>
        {
            if (_paneTeams.GetValueOrDefault(source.Descriptor.Id)?.OpenCode is not { } link) return;
            var before = link.Conversation;
            link.Titled(title);
            if (before == link.Conversation) return;
            _paneTeams[source.Descriptor.Id].Safety.Bump();
            QueueWakeScan(source.Descriptor.Id);
        };
        pane.ProcessExited += (source, _) =>
        {
            if (RecordsHeld || source.Descriptor.Team is not { Again.Until: null } record) return;
            source.KeepTeam(record.AgainUntil(DateTimeOffset.UtcNow));
            SaveLayout();
        };
        pane.ProcessExited += (source, run) =>
        {
            if (TeamEndedWith(source, run) is not { Turns: { } turns } child) return;
            turns.Exited();
            // A sub-agent its lead closed has its line already.
            if (child.LeadId is { } lead && !CloseDecided(source)) _comms.ObserveExit(lead, source.Descriptor.Id, child.Role ?? "");
        };
        ChildTurns? LiveChild(SessionPane source) =>
            _paneTeams.GetValueOrDefault(source.Descriptor.Id) is { LeadId: not null, Turns: { State: not ChildState.Exited } turns } ? turns : null;
        pane.ExtendingMenu += (source, menu) =>
        {
            if (LiveChild(source) is not { } turns) return;
            source.AddTeamControlItem(menu, turns.Control == ChildControl.User);
            // A turn of the lead's (or the sub-agent's own) still open while the lead drives it: the user may end it, so a turn no
            // evidence will end never keeps the sub-agent from its lead's next send.
            // While the sub-agent is the user's, the lead's turn the takeover holds may be ended too: Hand back then does not reopen it.
            if (turns.Current is { } open && (turns.Control == ChildControl.Lead
                    ? open.Status is TurnStatus.Working or TurnStatus.Blocked
                    : open is { Status: TurnStatus.Interrupted, EndedBy: "taken_over", Expect: not null }))
                source.AddTeamEndTurnItem(menu, () => EndTurnByUser(source.Descriptor.Id, open.Id));
        };
        pane.TeamControlRequested += (source, target) =>
        {
            // Honor the action shown even if control changed while the menu was open.
            if (LiveChild(source) is not { } turns || turns.Control == target) return;
            if (target == ChildControl.User)
            {
                source.Chosen = true;
                turns.TakeOver();
                Diagnostics.Log(TeamPolicy.TakeoverLine(source.Descriptor.Id, null));
            }
            else turns.HandBack();
            // Handed back looking stopped (an error or a prompt reported while the user had it): read for a stop at the usage limit
            // as when it is reported under the lead.
            if (target == ChildControl.Lead && _paneTeams.GetValueOrDefault(source.Descriptor.Id) is { } handed) CheckQuota(source.Descriptor.Id, handed);
            TeamChanged(source.Descriptor.Id);
        };
        pane.LeadRosterRequested += (source, anchor) => ShowLeadRoster(source, anchor);
        pane.DirectToggled += (source, on) =>
        {
            if (_paneTeams.GetValueOrDefault(source.Descriptor.Id) is { Equipped: true } team)
            {
                team.DirectOn = on;
                if (!on) team.Carrier?.TakeBack();
                // A Claude Code lead's hook waits on while it is off: one ended now would leave the lead without any until its next turn.
                team.Safety.Bump();
                QueueWakeScan(source.Descriptor.Id);
                // What came during a wait on all while it was off was left out of it.
                if (on) foreach (var (id, child) in _paneTeams.Where(entry => entry.Value.LeadId == source.Descriptor.Id).ToArray()) JoinAnyWaits(source.Descriptor.Id, id, child);
            }
            TeamChanged(source.Descriptor.Id);
            QueueCommsRefresh();
        };
        // Before the first exit byte, for a pane close, a tab close or a quit alike: nothing wakes it again.
        pane.ExitStarting += RetireWake;
        pane.HeldClicked += source => AnswerHeld(source.Descriptor.Id);
        // Any session change or process replacement of a lead: no wake goes on what was seen of the one before.
        pane.IdentityChanged += changed => LeadSessionChanged(changed.Descriptor.Id);
        // Whoever's conversation it is, a lead's or a sub-agent's, the records name it.
        pane.IdentityChanged += changed => { QueueTeamNote(changed.Descriptor.Id); QueueJoins(); };
        // A session a distribution's pane has had is no other pane's new one, whether this one closes or goes on to another (BindCreatedOnHostAsync).
        // One restored or opened from Sessions has its session already, and may never change it.
        _hostCreations.Take(pane.Descriptor);
        pane.IdentityChanged += changed => _hostCreations.Take(changed.Descriptor);
        pane.IdentityChanged += ReadContextOfSession;
        pane.UserTyped += (source, _, _, _) =>
        {
            // A lead that does not say where it is has no sub-agent joined again once it is used (JoinEnded).
            if (_paneTeams.GetValueOrDefault(source.Descriptor.Id) is { LeadId: null } typedInto && !LeadTells(typedInto)
                && _paneTeams.Values.Any(child => child.Joined is not null && child.LeadId == source.Descriptor.Id)) QueueJoins();
        };
        // After the handlers above, so the Direct switch is already set when the tools check reads it.
        WireTeamTools(pane);
        WireLeadContinuation(pane);
        WireCodexWake(pane);
        // One that comes back with a sub-agent's record shows whose work it is and what it is limited to.
        if (pane.Descriptor.Team is not null) ShowTeamBadges(pane);
        // Once it is in its tab.
        DispatcherQueue.TryEnqueue(QueueJoins);
        pane.Disposed += source =>
        {
            var id = source.Descriptor.Id;
            KeepClosed(source);
            _teamStarts.Remove(id);
            _notJoined.Remove(id);
            _submittedAt.Remove(id);
            QueueJoins();
            var leadOf = _paneTeams.GetValueOrDefault(id)?.LeadId;
            // Only its lead's close looks at its worktree; any other leaves it where it is.
            if (_paneTeams.GetValueOrDefault(id) is { LeadId: { } leader, WorktreeShown: { } tree, ClosedByLead: false } ended)
                NoteWorktreeKept(leader, id, ended.Role, ended.RunsOn, tree, "its pane was not closed by its lead", new(Child: ended.LeftConversation));
            CloseMembership(id);
            _leadWaits.Remove(id);
            if (_paneTeams.Remove(id, out var removed)) removed.TokenLifetime.Cancel();
            _orphans.Remove(id);
            QueueCommsRefresh();
            // Nothing directs its sub-agents now.
            // The closing pane is still in its tab as it is disposed (ClosePaneAsync removes it after), so it is named as gone.
            foreach (var (childId, child) in _paneTeams.Where(entry => entry.Value.LeadId == id).ToArray()) DetachIfLeadGone(childId, child, closingLead: id);
            // A sub-agent's close: its lead's chip counts one fewer.
            if (leadOf is not null && PaneById(leadOf) is { } leadPane) ShowTeamBadges(leadPane);
            RefreshTeamMarks();
        };
    }

    /// <summary>
    /// Makes a worktree on this PC, where they are kept (<see cref="TeamWorktrees.Place.Durable"/>), and saves its record before anything is started in it.
    /// Not on the window's thread.
    /// </summary>
    /// <param name="claimed">Given the claim on it, before its record is saved: until then nothing can remove it, and from then on the user could, being clean and with no pane in it.</param>
    private TeamWorktree MakeWorktree(string folder, string role, string? summary, string leadId, string childId, Func<string, bool> allowed, Action<TeamWorktree, string>? kept = null, Action<IDisposable>? claimed = null) =>
        TeamWorktrees.Create(folder, role, TeamWorktrees.Place.Durable(_options.DataDirectory) with { Allowed = allowed }, summary: summary, kept: kept,
            record: made =>
            {
                claimed?.Invoke(_worktreeClaims.Start(made.Worktree.WorktreePath) ?? throw new IOException("The new worktree is claimed already."));
                return new WorktreeRecords(_options.DataDirectory).Keep(made, role, DateTimeOffset.UtcNow, leadId, childId);
            });

    /// <summary>A start that failed before its sub-agent ran: its worktree goes, and Team Comms says so when it does not.</summary>
    private async Task DropUnusedWorktreeAsync(string leadId, string childId, string role, HostTarget host, TeamWorktree worktree)
    {
        var cleanup = await DropWorktreeAsync(host, worktree, childId);
        if (!cleanup.Removed) NoteWorktreeKept(leadId, childId, role, host, worktree, cleanup.Reason);
    }

    /// <summary>
    /// Says in Team Comms that a sub-agent's worktree stays, why and where; in a notice when the team's last pane has gone meanwhile, and
    /// its lines with it. A quit says nothing: neither would be seen.
    /// </summary>
    /// <param name="saidIn">The conversations that is of, where the panes do not tell them any more.</param>
    private void NoteWorktreeKept(string leadId, string childId, string? role, HostTarget? host, SavedWorktree worktree, string reason, CommsSaidIn? saidIn = null)
    {
        Diagnostics.Log($"teams: worktree {worktree.Branch} of {childId} was kept: {TeamWorktrees.LogWords(reason)}");
        if (_closing || _exitDecided) return;
        var words = TeamCommsLog.WorktreeKeptWords(role ?? "", reason, worktree.Path, host is { IsLocal: false } ? host.Name : null);
        if (PaneById(leadId) is null && !_teamMembers.Retains(leadId)) Notify(InfoBarSeverity.Informational, "Worktree kept", words);
        else
        {
            _keptWorktrees.Add(leadId, host ?? HostTarget.Local, worktree.Path, words);
            _comms.Add(leadId, CommsKind.Worktree, childId, role ?? "", words, detail: worktree.Path, saidIn: saidIn);
        }
    }

    private void NoteWorktreeKept(string leadId, string childId, string? role, HostTarget? host, TeamWorktree worktree, string reason, CommsSaidIn? saidIn = null) =>
        NoteWorktreeKept(leadId, childId, role, host, SavedWorktree.Of(worktree)!, reason, saidIn);

    private readonly KeptWorktrees _keptWorktrees = new();

    /// <summary>The worktrees a team leaves behind, in a notice as its last pane closes and its lines in Team Comms go; one no longer there is left out.</summary>
    private void ShowKeptWorktrees(string leadId)
    {
        if (_keptWorktrees.Take(leadId, Directory.Exists) is { } kept && !_closing && !_exitDecided) Notify(InfoBarSeverity.Informational, kept.Title, kept.Text);
    }

    /// <summary>
    /// A sub-agent whose lead is gone is out of <see cref="_paneTeams"/> from then on, so nothing directs it,
    /// but kept as an orphan (F4), its role muted in its header and its team's lines shown while it is open. Its pane keeps its record,
    /// and with it the limits it was started with, at every later start too. <paramref name="closingLead"/>
    /// is a lead being disposed, gone although its tab still holds it for a moment.
    /// </summary>
    private void DetachIfLeadGone(string childId, PaneTeam? child, string? closingLead = null)
    {
        if (child?.LeadId is not { } leadId || (leadId != closingLead && PaneById(leadId) is not null)) return;
        // A request that waits for its Enter is not sent now (SendReservedAsync).
        child.SendingRequest = null;
        NoteTeam(childId);
        // Its pane alone does not tell it for certain.
        var conversation = ConversationOfChild(childId);
        if (_paneTeams.Remove(childId, out var removed)) removed.TokenLifetime.Cancel();
        _orphans[childId] = (leadId, child.Role ?? "");
        _notJoined[childId] = new("its lead was closed", null, null);
        ForgetStartAtWork(childId, child);
        if (child.WorktreeShown is { } tree) NoteWorktreeKept(leadId, childId, child.Role, child.RunsOn, tree, "its lead's pane is closed", new(Child: conversation));
        if (PaneById(childId) is { } pane) ShowTeamBadges(pane);
    }

    /// <summary>The header's team parts for <paramref name="pane"/>: a lead's Direct switch, or a sub-agent's badges and control.</summary>
    private void ShowTeamBadges(SessionPane pane)
    {
        if (_paneTeams.GetValueOrDefault(pane.Descriptor.Id) is not { } team)
        {
            // One whose lead is gone, or not back since a restart, keeps its role, muted, and shows the permission mode it is held to, with no
            // control and no Waiting on: nothing directs it (F4). A record that cannot be read says nothing here; its resume says why.
            var record = pane.Descriptor.Team is { Problem: null } kept ? kept : null;
            var role = record?.Role ?? _orphans.GetValueOrDefault(pane.Descriptor.Id).Role;
            pane.ShowTeam(role is { Length: > 0 }
                ? new SessionPane.TeamBadges(false, false, role, record?.Start.ModeShown(pane.Descriptor.AgentId), null, false, null, Spine: SpineState.Orphaned, NotJoined: NotJoinedReason(pane.Descriptor.Id)) : null);
            return;
        }
        if (team.Turns is { } turns)
        {
            var spine = TeamSpine.Of(new SpineFacts(IsFollower: team.LeadId is { } lead && PaneById(lead) is not null, State: turns.State, Control: turns.Control));
            var state = turns.State;
            pane.ShowTeam(new SessionPane.TeamBadges(false, false, team.Role, team.Profile?.PermissionMode, turns.Model ?? team.Effort?.Model ?? team.Profile?.Model, turns.Model is not null,
                state == ChildState.Exited ? null : turns.Control == ChildControl.User,
                state switch { ChildState.Blocked => TeamCommsLog.WaitingLabel(_preferences.TeamUserName), ChildState.Quota => QuotaSignals.HeaderBadge, _ => null }, spine,
                QuotaStopped: state == ChildState.Quota));
        }
        else if (team.Equipped && _preferences.AllowAgentTeams)
        {
            var (spine, pips) = LeadSpine(pane, team);
            pane.ShowTeam(new SessionPane.TeamBadges(true, team.DirectOn, null, null, null, false, null, Spine: spine, Pips: pips, ToolsMissing: ToolsMissingShown(team), Held: team.HeldShown));
        }
        else pane.ShowTeam(null);
    }

    /// <summary>Settings → SicTeams → Let agents direct other panes: takes effect for panes started from now on; the Direct switches follow.</summary>
    private void SetAllowAgentTeams(bool on)
    {
        _preferences.AllowAgentTeams = on;
        if (on) EndSicTeamsNotice();
        SavePreferences();
        foreach (var pane in AllPanes) ShowTeamBadges(pane);
        WakeSwitchesChanged();
        QueueCommsRefresh();
    }

    /// <summary>A profile's Agents may start it switch.</summary>
    private void SetProfileSpawn(string id, bool on)
    {
        // The YOLO profiles among them whichever way YOLO mode is, so that what the user set of them is kept.
        _preferences.TeamProfiles = TeamProfiles.ToSave([.. TeamProfiles.Merge(_preferences.TeamProfiles, ToolOfAgent, yolo: true).Select(profile => profile.Id == id ? profile with { AllowSpawn = on } : profile)], ToolOfAgent);
        SavePreferences();
    }

    /// <summary>
    /// The default permission ceiling (<see cref="TeamTiers.DefaultCeiling"/>), as Settings → SicTeams → Mode, the setup guide and the consent question's
    /// Save as default set it. No profile's switch changes with it.
    /// </summary>
    private void SaveDefaultCeiling(string tier)
    {
        _preferences.TeamDefaultCeiling = TeamTiers.DefaultCeiling(tier, _preferences.AllowYoloMode);
        SavePreferences();
    }

    private static string UserProfile => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>SicTerm's Antigravity plugin, for this copy's sic.exe.</summary>
    private static AgyPluginState AgyPluginHere => AgyPlugin.State(UserProfile, CliPath);

    /// <summary>The Antigravity agent on this PC's Windows that is on, whose agy installs and removes the plugin; null when there is none.</summary>
    private AgentDefinition? AgyAgentOn => LocalAgents.Of(_preferences.Agents).FirstOrDefault(agent => agent.ToolId == "agy" && AgentOn(agent.Id));

    /// <summary>Whether the plugin's Install, Update and Remove can run: an Antigravity agent is on and this copy's sic.exe is there.</summary>
    private bool AgyPluginActionable => AgyAgentOn is not null && File.Exists(CliPath);

    /// <summary>The plugin's state in full, for the tooltip beside its word in Settings → SicTeams and the setup guide.</summary>
    private string AgyPluginExplanation(AgyPluginState state) => state switch
    {
        AgyPluginState.Installed => "Installed. Antigravity panes started from now on, while Let agents direct other panes is on, show Direct and may lead sub-agents. Antigravity loads it in every session; outside such a pane it offers nothing.",
        AgyPluginState.Elsewhere => "Installed for another copy of SicTerm, or for one since moved. Install points it at this copy.",
        AgyPluginState.Outdated => "Installed, but not as this SicTerm has it: its rules for Antigravity leads, or its hook that keeps them ready to be woken, are missing or out of date. Antigravity panes still lead; Update brings both in. Update works once every Antigravity pane is closed.",
        AgyPluginState.Disabled => "Antigravity plugin is disabled — enable it with agy plugin enable sicterm. Antigravity loads none of it while it is off, so Antigravity panes do not lead.",
        _ => AgyAgentOn is null
            ? _detection.GetValueOrDefault("agy")?.Available == true ? "Antigravity is switched off in Settings → Agents; the plugin is installed and removed with it on." : "Antigravity is not detected."
            : "Not installed. Antigravity takes SicTerm's tools only through a plugin, which Antigravity loads in every session; outside a directing SicTerm pane it offers nothing."
    };

    /// <summary>The turns of the plugin's changes and of Antigravity's starts, one of the two at a time.</summary>
    private readonly AgyPluginTurns _agyPluginTurns = new();

    /// <summary>An Antigravity plugin install or remove is running: one at a time, its buttons off in Settings and the setup guide alike.</summary>
    private bool _agyPluginBusy => _agyPluginTurns.Changing;

    /// <summary>
    /// The turn of a session's start, for as long as it takes to run (<see cref="AgyPluginTurns"/>): one of Antigravity's on this PC waits for a change of its plugin that is under
    /// way, a minute at most. Null, at once, for any other agent and for a shell. Every way SicTerm starts Antigravity asks for it.
    /// </summary>
    /// <param name="quiet">Nothing is said of the wait: one of several, or not started from the window.</param>
    private async Task<IDisposable?> AgyStartTurnAsync(string agentId, HostTarget? host, bool quiet = false, CancellationToken stop = default)
    {
        if (host is not null || ToolOfAgent(agentId) != "agy") return null;
        if (_agyPluginTurns.Changing && !quiet) NotifyBriefly("Antigravity's plugin is being updated", "Antigravity starts once that is done.");
        return await _agyPluginTurns.StartAsync(stop);
    }

    /// <summary>Settings → SicTeams' lead agents and the setup guide's, whichever are built, brought up to date.</summary>
    private void RefreshAgyPluginViews()
    {
        _sicTeamsLeadsRefresh?.Invoke();
        _guideLeadsRefresh?.Invoke();
    }

    /// <summary>
    /// The Antigravity plugin's Install (or Update) and Remove, from Settings → SicTeams' lead agents and the setup guide's step 2, with a notice of how it went.
    /// </summary>
    private async Task RunAgyPluginAsync(bool installing)
    {
        if (await ChangeAgyPluginAsync(installing) is not { } run) return;
        if (run.Problem is { } problem) ShowError(problem);
        else NotifyBriefly(installing ? "Antigravity plugin installed" : "Antigravity plugin removed", installing ? "Antigravity panes started from now on may lead." : "Antigravity panes no longer lead.");
    }

    /// <summary>How an install or a remove of the plugin went: what kept it from being done, or null; and whether that was an open Antigravity session.</summary>
    private sealed record AgyPluginRun(string? Problem, bool InUse = false);

    /// <summary>
    /// Installs or removes the plugin by agy's own <c>agy plugin</c>; nothing of agy's is written otherwise. It runs for a click, and by itself only to update an older SicTerm's
    /// plugin at a launch (<see cref="Sic.Core.Shell.UpgradeGate"/>). Null when one runs already, or there is no agy to run. No Antigravity session of SicTerm's starts meanwhile, and with
    /// one starting it is in use.
    /// </summary>
    private async Task<AgyPluginRun?> ChangeAgyPluginAsync(bool installing)
    {
        if (_agyPluginBusy || AgyAgentOn is not { } agy) return null;
        if (_agyPluginTurns.TryChange() is not { } turn) return new(AgyPlugin.InUseMessage(installing), InUse: true);
        try
        {
            RefreshAgyPluginViews();
            var bundle = AgyPlugin.BundleFolder(_options.DataDirectory);
            if (installing) await Task.Run(() => AgyPlugin.WriteBundle(bundle, CliPath, TeamVersion));
            var (exit, output) = await RunAgyAsync(agy, installing ? ["plugin", "install", bundle] : ["plugin", "uninstall", AgyPlugin.Name]);
            Diagnostics.Log($"teams: agy plugin {(installing ? "install" : "uninstall")} exited {exit}: {output.ReplaceLineEndings(" ").Trim()}");
            var state = AgyPluginHere;
            if (installing ? state == AgyPluginState.Installed : state == AgyPluginState.Absent)
            {
                if (installing) NoteAgyPluginInstalled();
                return new(null);
            }
            // An open agy session holding the plugin's folder gets words of its own; the raw output is in the log above.
            if (exit != 0 && AgyPlugin.FailedInUse(output)) return new(AgyPlugin.InUseMessage(installing), InUse: true);
            // agy took the plugin but not its rules folder or its hooks: it leads, without them.
            if (installing && exit == 0 && state == AgyPluginState.Disabled) return new("Antigravity plugin installed but disabled in Antigravity: agy plugin enable sicterm turns it on. Antigravity panes do not lead while it is off.");
            if (installing && exit == 0 && state == AgyPluginState.Outdated) return new("Antigravity plugin installed, but agy did not copy its rules (" + AgyPlugin.RulesPath(AgyPlugin.Name) + ") or its hook (" + AgyPlugin.HooksPath(AgyPlugin.Name) + ") as SicTerm wrote them. Antigravity panes still lead, but may end a turn without being ready to be woken.");
            return new("agy plugin " + (installing ? "install" : "uninstall") + " did not take (exit code " + exit + "): " + output.Trim());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            return new("agy plugin " + (installing ? "install" : "uninstall") + " failed: " + exception.Message);
        }
        finally
        {
            turn.Dispose();
            if (!_closing) RefreshAgyPluginViews();
        }
    }

    /// <summary>Runs agy with <paramref name="arguments"/> in PowerShell, as detection finds it (the user's profile loaded), hidden; its exit code and output.</summary>
    private static async Task<(int Exit, string Output)> RunAgyAsync(AgentDefinition agy, string[] arguments)
    {
        // Another host's executable is a name of its own there: never one for this PC's PowerShell to run.
        if (agy.Host is { } elsewhere) throw new InvalidOperationException(agy.Name + " runs on " + elsewhere + ".");
        var executable = agy.Executable;
        static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
        var script = "[Console]::OutputEncoding=New-Object System.Text.UTF8Encoding $false; & " + Quote(executable) + " " + string.Join(' ', arguments.Select(Quote)) + " 2>&1; exit $LASTEXITCODE";
        var start = new System.Diagnostics.ProcessStartInfo(AgentDetection.PowerShellPath)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8
        };
        start.ArgumentList.Add("-NoLogo");
        start.ArgumentList.Add("-EncodedCommand");
        start.ArgumentList.Add(Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script)));
        using var process = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("PowerShell did not start.");
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw new TimeoutException("agy did not finish within 60 seconds."); }
        return (process.ExitCode, await output + await errors);
    }
}
