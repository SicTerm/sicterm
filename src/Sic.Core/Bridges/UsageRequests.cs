using System.Text;
using Sic.Core.Agents;
using Sic.Core.Hosts;
using Sic.Core.Limits;
using Sic.Core.Sessions;

namespace Sic.Core.Bridges;

/// <summary>The one line of a <see cref="BridgeKind.UsageRead"/> request.</summary>
/// <param name="Session">For <see cref="Context"/>: the session.</param>
/// <param name="Sources">Where the catalog says the logs are, for Codex: the session's, or those whose plan readings count.</param>
/// <param name="Executable">For a <see cref="Plan"/> only the agent itself can tell: its program there, looked at again before it runs.</param>
/// <param name="Drives">The folder the Windows drives are mounted in, where that is known: nothing under it is run.</param>
/// <param name="Folder">For <see cref="Light"/>: the folder the agent is to start in; null for what the user's own settings say.</param>
public sealed record UsageRequest(string Operation, HistoryAgent Agent, string? Session = null, IReadOnlyList<string>? Sources = null, string? Executable = null, string? Drives = null, string? Folder = null)
{
    /// <summary>A session's model and context window, and the provider it draws on.</summary>
    public const string Context = "context";
    /// <summary>The windows of the agent's plan.</summary>
    public const string Plan = "plan";
    /// <summary>Whether the agent can be told of a light terminal, by its own settings and the login shell's variables there (<see cref="LightLaunch"/>).</summary>
    public const string Light = "light";
}

/// <summary>The one line of its answer: readings alone. A reading left out is not known; nothing stands in for it.</summary>
/// <param name="At">The host's clock as it answered, which every time in the answer is by, a window's reset excepted.</param>
/// <param name="Problem">It could not be read this time, and why; nothing else is said then.</param>
/// <param name="Context">As <see cref="ContextWindow.Serialize"/> writes it.</param>
/// <param name="Provider">The provider the session draws on, when it is one whose plan SicTerm shows (<see cref="UsageRequests.Providers"/>).</param>
/// <param name="Limits">As <see cref="UsageLimits.Serialize"/> writes it.</param>
/// <param name="Account">The hashed mark of the account Codex is logged in as there (<see cref="CodexAccount.Key"/>), never its id.</param>
/// <param name="Ahead">The times of Codex's records left out for being dated ahead of the host's clock (<see cref="UsageRequests.MostAhead"/>): they are no truer once it has caught up.</param>
/// <param name="Light">Whether the agent can be told of a light terminal. Nothing its settings or variables hold is said.</param>
/// <param name="Dark">What keeps it dark, in <see cref="LightLaunch"/>'s own words.</param>
/// <param name="Compactions">How often the session was compacted, by its agent's own records (<see cref="CompactionTracker"/>); null when that is not known.</param>
public sealed record UsageAnswer(DateTimeOffset At, string? Problem = null, string? Context = null, string? Provider = null, string? Limits = null, string? Account = null, IReadOnlyList<DateTimeOffset>? Ahead = null, bool? Light = null, string? Dark = null, int? Compactions = null)
{
    // Whose account it is is nobody's to log.
    public override string ToString() => nameof(UsageAnswer) + " { " + Problem + " }";
}

/// <summary>Runs an agent's own usage command and returns what it printed; null, with why, when it did not end well.</summary>
internal delegate Task<(string? Output, string? Problem)> RunUsageCommand(IReadOnlyDictionary<string, string> variables, string executable, IReadOnlyList<string> arguments, TimeSpan limit, CancellationToken cancellationToken);

/// <summary>
/// The host's side of what Windows asks of its agents' usage. SicTerm's own readers run here, where the files are, on one agent's history home
/// and in that tool's own form: there is no way to ask for a file as such, nor for a command. Grok's plan is told by the agent itself alone,
/// as on Windows: for it the agent's own program is run with the arguments written here.
/// </summary>
internal static class UsageRequests
{
    /// <summary>The providers a session is said to draw on; of any other nothing is said.</summary>
    public static readonly IReadOnlyList<string> Providers = [ChatGptPlan.CodexProvider, ClaudeStatusLine.Provider, ChatGptPlan.OpenCodeProvider];
    /// <summary>The most logs a request may name.</summary>
    internal const int MostSources = 32;
    /// <summary>The most of OpenCode's plugin lists looked through (a plugin has one for each account), and of Codex's logs of one day listed: far more than use leaves.</summary>
    internal const int MostPluginLists = 100, MostRolloutsADay = 5000;
    /// <summary>How far ahead of the host's clock a reading may be dated; one further ahead says nothing of when it was taken, and is left out.</summary>
    internal static readonly TimeSpan MostAhead = PlanAccount.OwnerSkew;

    public static async Task<UsageAnswer> AnswerAsync(UsageRequest request, ILinuxMachine machine, HostFiles files, RunUsageCommand run, CancellationToken cancellationToken)
    {
        try
        {
            var agent = AgentRequests.Definition(request.Agent, files);
            if (request.Sources is { Count: > MostSources }) return Failed("Not something SicTerm asks.");
            return (request.Operation, agent.ToolId) switch
            {
                (UsageRequest.Context, "codex" or "opencode" or "grok") => await Task.Run(() => Context(agent, request, files, cancellationToken), cancellationToken).ConfigureAwait(false),
                (UsageRequest.Plan, "codex") => await Task.Run(() => CodexPlan(agent, request, files, cancellationToken), cancellationToken).ConfigureAwait(false),
                (UsageRequest.Light, _) => await LightAsync(agent, request, machine, files, cancellationToken).ConfigureAwait(false),
                (UsageRequest.Plan, "grok") => await AskAsync(request, machine, run, GrokVariables(request.Agent.Home), ["usage", "--json"], GrokUsage.Timeout, GrokUsage.Parse, cancellationToken).ConfigureAwait(false),
                _ => Failed("Not something SicTerm asks.")
            };
        }
        catch (Exception exception) when (SqliteHistory.IsReadFailure(exception))
        {
            // A query ended because nobody waits for it any more is no failure to tell of.
            cancellationToken.ThrowIfCancellationRequested();
            return Failed(AgentRequests.Cut(exception.Message));
        }
    }

    private static async Task<UsageAnswer> LightAsync(AgentDefinition agent, UsageRequest request, ILinuxMachine machine, HostFiles files, CancellationToken cancellationToken)
    {
        if (request.Folder is { } folder && HostPath.NormalizePosix(folder) != folder || machine.Home is not { } home) return Failed("Not something SicTerm asks.");
        IReadOnlyDictionary<string, string>? login = null;
        // Only these two are told by variables, and the login shell takes its time.
        if (agent.ToolId is "grok" or "opencode")
        {
            (login, var problem) = await machine.LoginEnvironmentAsync(cancellationToken).ConfigureAwait(false);
            if (login is null) return Failed(problem);
        }
        // Settings the user has in OpenCode's variable stay here, and SicTerm's own would take their place: nothing puts the two together there.
        if (agent.ToolId == "opencode" && login?.GetValueOrDefault(LightLaunch.OpenCodeVariable) is { Length: > 0 } own && own != LightLaunch.OwnVariables("opencode")![LightLaunch.OpenCodeVariable])
            return new(DateTimeOffset.UtcNow, Light: false, Dark: "the variable " + LightLaunch.OpenCodeVariable + " is set");
        var light = LightLaunch.For(agent, request.Folder is null ? null : files.Local(request.Folder), name => login?.GetValueOrDefault(name), out var dark, files.Local(home));
        // Known before the terminal gets its color: a theme that is passed in a file needs one.
        if (light?.Setting is not null && machine.StateProblem(LinuxStatusLine.SettingsFolder) is not null) dark = "its settings could not be written";
        return new(DateTimeOffset.UtcNow, Light: dark is null, Dark: dark);
    }

    private static UsageAnswer Failed(string? problem) => new(DateTimeOffset.UtcNow, problem ?? "It could not be read.");

    private static UsageAnswer Context(AgentDefinition agent, UsageRequest request, HostFiles files, CancellationToken cancellationToken)
    {
        if (request.Session is not { } session) return Failed("Not something SicTerm asks.");
        if (!AgentLaunchBuilder.IsExactSessionId(agent.ToolId, session)) return Failed("Not a session's id.");
        var now = DateTimeOffset.UtcNow;
        var (reading, provider) = agent.ToolId switch
        {
            "codex" => (CodexReading(agent, session, request.Sources, files, now, cancellationToken), null),
            "grok" => (GrokContext.Read(session, agent.HistoryDirectory, now, cancellationToken), null),
            _ => (OpenCodeContext.Read(agent, session, now, MostPluginLists, cancellationToken), OpenCodeHistoryReader.Provider(agent, session, cancellationToken))
        };
        return new(DateTimeOffset.UtcNow, Context: reading is { HasContent: true } ? ContextWindow.Serialize(reading) : null, Provider: Known(provider), Compactions: CompactionsOf(agent, request, files, cancellationToken));
    }

    /// <summary>The sessions' places, kept as long as the helper runs, so that a log is read whole once.</summary>
    private static readonly CompactionTracker Compactions = new();
    /// <summary>How long a count may keep the rest of the answer waiting. A log that takes longer is gone on with at the next request.</summary>
    private static readonly TimeSpan CompactionsLimit = TimeSpan.FromSeconds(4);

    private static int? CompactionsOf(AgentDefinition agent, UsageRequest request, HostFiles files, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(CompactionsLimit);
        try
        {
            return Compactions.Read(agent, request.Session!, () => (request.Sources ?? []).Select(source => AgentRequests.SourceOf(agent, source, files)).OfType<string>().FirstOrDefault(), limit.Token)
                is { Supported: true } reading ? reading.Count : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
    }

    private static string? Known(string? provider) => provider is not null && Providers.Contains(provider) ? provider : null;

    /// <summary>What the session's log says (<see cref="CodexContext.ReadSession"/>), of the sources those that lie where Codex keeps its logs.</summary>
    private static ContextReading? CodexReading(AgentDefinition agent, string session, IReadOnlyList<string>? sources, HostFiles files, DateTimeOffset now, CancellationToken cancellationToken) =>
        CodexContext.ReadSession(session, agent.HistoryDirectory, (sources ?? []).Select(source => AgentRequests.SourceOf(agent, source, files)).OfType<string>(), now, MostRolloutsADay, cancellationToken);

    /// <summary>The latest windows in the logs named and the newest there are, with whose they are. No log having any is an answer too.</summary>
    private static UsageAnswer CodexPlan(AgentDefinition agent, UsageRequest request, HostFiles files, CancellationToken cancellationToken)
    {
        var account = CodexAccount.ReadKey(agent.HistoryDirectory);
        var ahead = new List<DateTimeOffset>();
        var reading = UsageLimits.FromCodexRollouts((request.Sources ?? []).Select(source => AgentRequests.SourceOf(agent, source, files)).OfType<string>()
            .Concat(UsageLimits.RecentCodexRollouts(agent.HistoryDirectory, DateTime.Now, mostADay: MostRolloutsADay, cancellationToken: cancellationToken)).Distinct(LocalPaths.Comparer), DateTimeOffset.UtcNow + MostAhead, ahead, cancellationToken);
        // Which of two logins a reading came with cannot be told, so neither is named over it; the next request has the one.
        if (CodexAccount.ReadKey(agent.HistoryDirectory) != account) return Failed("Codex's login changed while its logs were read.");
        return new(DateTimeOffset.UtcNow, Limits: reading is null ? null : UsageLimits.Serialize(reading), Account: account, Ahead: ahead.Count == 0 ? null : ahead);
    }

    private static Dictionary<string, string> GrokVariables(string home)
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal) { ["GROK_HOME"] = home };
        foreach (var (name, value) in GrokLaunch.Always) if (value is not null) variables[name] = value;
        return variables;
    }

    /// <summary>
    /// Asks the agent of its own plan. Its program is held to the rules of a start (<see cref="LinuxAgentProbe.Problem"/>), so nothing of
    /// Windows' is run; what it prints is read here and stays here, and only the windows are sent.
    /// </summary>
    private static async Task<UsageAnswer> AskAsync(UsageRequest request, ILinuxMachine machine, RunUsageCommand run, IReadOnlyDictionary<string, string> variables, IReadOnlyList<string> arguments,
        TimeSpan limit, Func<string, DateTimeOffset, LimitReading?> parse, CancellationToken cancellationToken)
    {
        if (request.Executable is not { } executable || HostPath.NormalizePosix(executable) != executable) return Failed("The agent's program is not a full path.");
        if (LinuxAgentProbe.Problem(machine, executable, request.Drives) is { } unusable) return Failed(unusable);
        var (output, problem) = await run(variables, executable, arguments, limit, cancellationToken).ConfigureAwait(false);
        if (output is null) return Failed(AgentRequests.Cut("The usage command " + problem));
        return parse(output, DateTimeOffset.UtcNow) is { } reading ? new(DateTimeOffset.UtcNow, Limits: UsageLimits.Serialize(reading)) : Failed("The usage command gave no complete reading.");
    }
}

/// <summary>An agent's usage command as it runs in the distribution: through the user's login shell, whose environment the agent itself has.</summary>
internal static class UsageCommand
{
    /// <summary>The most a usage command may print.</summary>
    internal const int MostOutput = 64 * 1024;

    /// <summary>
    /// Runs the program between two marks, since a profile may print what it likes before and after; the second is printed only when the
    /// program ended well. In the user's home, as on Windows. Fixed, as every script of <see cref="LinuxShell"/>.
    /// </summary>
    internal const string Script = """cd || exit 125; mark="$1"; shift; printf '\n%s\n' "$mark"; "$@" && printf '\n%s\n' "$mark" """;

    public static async Task<(string? Output, string? Problem)> RunAsync(IReadOnlyDictionary<string, string> variables, string executable, IReadOnlyList<string> arguments, TimeSpan limit, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux()) return (null, "can only be run on Linux.");
        if (LinuxShell.Choose(LinuxNative.LoginShell(), LinuxNative.CanRun) is not { } shell) return (null, "has no shell to be run with.");
        var mark = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
        // The user's profile has its own time before the command's.
        var (output, problem) = await LinuxShell.RunAsync(shell.Arguments(Script, Words(mark, variables, executable, arguments)), LinuxShell.Limit + limit, cancellationToken).ConfigureAwait(false);
        return output is null ? (null, problem) : Between(output, mark) is { } text ? (text, null) : (null, "failed, or printed too much.");
    }

    /// <summary>What follows the script: the mark, and the program with its variables and arguments, each a word of its own.</summary>
    internal static IReadOnlyList<string> Words(string mark, IReadOnlyDictionary<string, string> variables, string executable, IReadOnlyList<string> arguments) =>
        [mark, "/usr/bin/env", .. variables.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value), executable, .. arguments];

    /// <summary>What was printed between the marks; null when they are not both there, or it is longer than <see cref="MostOutput"/>.</summary>
    internal static string? Between(ReadOnlySpan<byte> output, string mark)
    {
        var line = Encoding.ASCII.GetBytes("\n" + mark + "\n");
        var from = output.IndexOf(line);
        if (from < 0) return null;
        // The newline that ends the first mark can be the one that begins the second.
        output = output[(from + line.Length - 1)..];
        var to = output.IndexOf(line);
        return to < 0 || to > MostOutput ? null : Encoding.UTF8.GetString(output[..to]).Trim();
    }
}
