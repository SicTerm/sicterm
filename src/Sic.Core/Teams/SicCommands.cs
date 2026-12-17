using System.Text.Json;
using System.Text.Json.Nodes;
using Sic.Core.Limits;
using Sic.Core.Sessions;

namespace Sic.Core.Teams;

/// <summary>Where <c>sic</c> runs: its data folder, the pane it was started in (from the pane's variables), and its streams.</summary>
public sealed record SicContext(string DataDirectory, string? Pipe, string? Pane, string? Token, TextReader Input, TextWriter Output, TextWriter Error)
{
    /// <summary>The context from the process's own environment: SICTERM_DATA, else %LOCALAPPDATA%\SuperIntelligentChat.</summary>
    public static SicContext FromEnvironment(TextReader input, TextWriter output, TextWriter error)
    {
        var data = Environment.GetEnvironmentVariable(TeamVariables.Data) is { Length: > 0 } named && Path.IsPathFullyQualified(named) ? named
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SuperIntelligentChat");
        return new SicContext(data, Environment.GetEnvironmentVariable(TeamVariables.Pipe), Environment.GetEnvironmentVariable(TeamVariables.Pane),
            Environment.GetEnvironmentVariable(TeamVariables.Token), input, output, error);
    }
}

/// <summary>
/// The <c>sic</c> command. <c>search</c>, <c>show</c>, <c>limits</c> and <c>--skill</c> read SicTerm's own files and work with
/// SicTerm closed; <c>ls</c>, <c>spawn</c>, <c>wait</c>, <c>read</c>, <c>send</c> and <c>close</c> ask SicTerm over its control
/// pipe, as the pane they were started in; <c>mcp</c> serves all of them to an agent; <c>hook stop</c> is a Claude Code
/// sub-agent's Stop hook. Team calls print JSON, for agents; the rest print text unless given <c>--json</c>.
/// </summary>
public static class SicCommands
{
    public const string Search = "search";
    public const string Show = "show";
    public const string Limits = "limits";

    public const string Usage = """
        sic: SicTerm's tools for people and agents.

          sic search <words> [--agent <id>] [--folder <path>] [--limit <n>] [--json]
          sic show <agent:session> [--tail <characters>] [--json]
          sic limits [--json]
          sic --skill                     the rules for agents that direct sub-agents

        In a pane SicTerm started, with directing allowed:
          sic ls
          sic spawn --profile <id> --role <role> (--task <text> | --task-file <path>) [--folder <path>]
          sic wait <pane> <turn> [--timeout <seconds>]
          sic read <pane> [--turns <n>]
          sic send <pane> <message> [--wait]
          sic close <pane>
          sic mcp                         the same tools as an MCP server on standard input and output
          sic mcp --plugin                the same, from Antigravity's plugin: no tools outside such a pane
        """;

    public static async Task<int> RunAsync(string[] arguments, SicContext context, string version, CancellationToken cancellationToken = default)
    {
        if (arguments.Length == 0 || arguments[0] is "-h" or "--help" or "help") { await context.Output.WriteLineAsync(Usage); return arguments.Length == 0 ? 2 : 0; }
        if (arguments[0] is "--version" or "version") { await context.Output.WriteLineAsync("sic " + version); return 0; }
        if (arguments[0] is "--skill" or "skill")
        {
            await using var rulesClient = new LazyClient(context);
            await context.Output.WriteLineAsync(await RulesAsync(rulesClient, context, cancellationToken));
            return 0;
        }
        var verb = arguments[0];
        var options = Options.Parse(arguments.Skip(1).ToArray());
        try
        {
            switch (verb)
            {
                case Search or Show or Limits:
                    var parameters = verb switch
                    {
                        Search => new JsonObject { ["query"] = string.Join(' ', options.Positional), ["agent"] = options.Get("agent"), ["folder"] = options.Get("folder"), ["limit"] = options.Int("limit") },
                        Show => new JsonObject { ["key"] = options.Positional.FirstOrDefault(), ["tail"] = options.Int("tail") },
                        _ => new JsonObject()
                    };
                    var local = Local(verb, parameters, context.DataDirectory);
                    await context.Output.WriteLineAsync(options.Flag("json") ? Pretty(local) : Text(verb, local));
                    return 0;
                case "mcp":
                    await using (var client = new LazyClient(context))
                    {
                        // From Antigravity's plugin, loaded by every agy session: tools only in a pane SicTerm equipped.
                        var offered = !options.Flag("plugin") || context is { Pipe.Length: > 0, Pane.Length: > 0, Token.Length: > 0 };
                        var server = new TeamMcpServer((name, args, token) => CallAsync(client, context, name, args, token), version, offered, token => RulesAsync(client, context, token));
                        await server.RunAsync(context.Input, context.Output, cancellationToken);
                    }
                    return 0;
                case "hook":
                    return await HookAsync(options.Positional.FirstOrDefault(), context, cancellationToken);
                case TeamProtocol.List or TeamProtocol.Spawn or TeamProtocol.Wait or TeamProtocol.Read or TeamProtocol.Send or TeamProtocol.Close:
                    await using (var client = new LazyClient(context))
                    {
                        var result = await CallAsync(client, context, verb, TeamParameters(verb, options), cancellationToken);
                        // From the command line a wait holds until the turn leaves work, as a person expects; an agent's tool call
                        // goes through mcp, where each wait answers within the agent's time limit.
                        if ((verb == TeamProtocol.Wait || (verb == TeamProtocol.Send && options.Flag("wait"))) && result is JsonObject answer)
                            result = await WaitOutAsync(client, context, answer, options, cancellationToken);
                        await context.Output.WriteLineAsync(Pretty(result));
                    }
                    return 0;
                default:
                    await context.Error.WriteLineAsync("sic: no command " + verb + ".\n\n" + Usage);
                    return 2;
            }
        }
        catch (Exception failure) when (failure is TeamCallException or TeamRefusal)
        {
            var reason = failure is TeamCallException call ? call.Reason : ((TeamRefusal)failure).Reason;
            await context.Output.WriteLineAsync(Pretty(new JsonObject { ["refused"] = reason, ["message"] = failure.Message }));
            return 1;
        }
        catch (ArgumentException usage)
        {
            await context.Error.WriteLineAsync("sic: " + usage.Message);
            return 2;
        }
    }

    /// <summary>One tool call: the local ones read SicTerm's files, the team ones go to SicTerm; send with wait also waits once.</summary>
    public static async Task<JsonNode?> CallAsync(LazyClient client, SicContext context, string name, JsonObject arguments, CancellationToken cancellationToken)
    {
        if (name is Search or Show or Limits) return Local(name, arguments, context.DataDirectory);
        if (!TeamProtocol.LeadMethods.Contains(name)) throw new TeamRefusal(TeamRefusal.BadRequest, "No tool " + name + ".");
        var wait = name == TeamProtocol.Send && arguments["wait"]?.GetValueKind() == JsonValueKind.True;
        arguments.Remove("wait");
        var result = await client.CallAsync(name, arguments, cancellationToken);
        if (wait && result is JsonObject sent && sent["turn"] is { } turn)
            result = await client.CallAsync(TeamProtocol.Wait, new JsonObject { ["pane"] = arguments["pane"]?.DeepClone(), ["turn"] = turn.DeepClone() }, cancellationToken);
        return result;
    }

    /// <summary>How long <see cref="RulesAsync"/> waits for SicTerm before giving the default rules.</summary>
    public static readonly TimeSpan RulesTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// A lead's rules: SicTerm's, as Settings → SicTeams shapes them now, in a pane SicTerm started; <see cref="TeamSkill.Text"/>
    /// outside one, or when SicTerm does not answer within <see cref="RulesTimeout"/> (closed, or a build without the call).
    /// </summary>
    public static async Task<string> RulesAsync(LazyClient client, SicContext context, CancellationToken cancellationToken)
    {
        if (context is not { Pipe.Length: > 0, Pane.Length: > 0, Token.Length: > 0 }) return TeamSkill.Text;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(RulesTimeout);
        try
        {
            if (await client.CallAsync(TeamProtocol.Rules, null, limit.Token) is JsonObject { } answer && answer["text"] is JsonValue value
                && value.TryGetValue<string>(out var text) && text.Trim().Length > 0) return text;
        }
        catch (Exception exception) when (exception is TeamCallException or IOException or TimeoutException or UnauthorizedAccessException or OperationCanceledException or InvalidOperationException) { }
        return TeamSkill.Text;
    }

    /// <summary>The read-only tools, from SicTerm's files: the catalog for search and show, the limits folder for limits.</summary>
    public static JsonNode Local(string name, JsonObject arguments, string dataDirectory)
    {
        switch (name)
        {
            case Search:
            {
                var query = arguments["query"]?.GetValue<string>() ?? "";
                var limit = Math.Clamp(arguments["limit"] is JsonValue value && value.TryGetValue<int>(out var n) ? n : 10, 1, 50);
                var catalog = OpenCatalog(dataDirectory);
                var found = catalog.Search(query, arguments["agent"]?.GetValue<string>(), limit, folderScope: arguments["folder"]?.GetValue<string>());
                return new JsonArray([.. found.Select(item => (JsonNode)new JsonObject
                {
                    ["key"] = item.Key, ["agent"] = item.AgentId, ["title"] = item.Title, ["folder"] = item.WorkingDirectory, ["updated"] = item.UpdatedAt.ToString("o")
                })]);
            }
            case Show:
            {
                var key = arguments["key"]?.GetValue<string>() ?? throw new ArgumentException("show needs a conversation key, agent:session.");
                var tail = Math.Clamp(arguments["tail"] is JsonValue value && value.TryGetValue<int>(out var n) ? n : 4000, 200, 20000);
                var catalog = OpenCatalog(dataDirectory);
                var item = catalog.Get(key) ?? throw new TeamRefusal(TeamRefusal.UnknownPane, "No saved conversation " + key + ".");
                return new JsonObject
                {
                    ["key"] = item.Key, ["agent"] = item.AgentId, ["title"] = item.Title, ["folder"] = item.WorkingDirectory, ["started"] = item.StartedAt.ToString("o"),
                    ["updated"] = item.UpdatedAt.ToString("o"), ["text_indexed"] = item.TextIndexed,
                    ["end"] = item.Body.Length <= tail ? item.Body : "…" + item.Body[^tail..]
                };
            }
            case Limits:
            {
                var result = new JsonObject();
                foreach (var (plan, file) in new[] { ("claude", ClaudeStatusLine.ReadingFile), ("chatgpt", ChatGptPlan.ReadingFile), ("antigravity", AgyStatusLine.ReadingFile) })
                {
                    var path = Path.Combine(ClaudeStatusLine.LimitsFolder(dataDirectory), file);
                    LimitReading? reading = null;
                    try { if (File.Exists(path)) reading = UsageLimits.Deserialize(File.ReadAllText(path)); }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
                    if (reading is not null) result[plan] = JsonNode.Parse(UsageLimits.Serialize(reading));
                }
                return result;
            }
            default: throw new TeamRefusal(TeamRefusal.BadRequest, "No tool " + name + ".");
        }
    }

    /// <summary>A Claude Code sub-agent's Stop hook: the turn's end, its reply and model, reported to SicTerm. Never fails the hook.</summary>
    private static async Task<int> HookAsync(string? kind, SicContext context, CancellationToken cancellationToken)
    {
        if (kind != "stop") return 0;
        try
        {
            var input = JsonNode.Parse(await context.Input.ReadToEndAsync(cancellationToken)) as JsonObject;
            if (input is null || context.Pipe is not { Length: > 0 } || context.Pane is not { Length: > 0 } || context.Token is not { Length: > 0 }) return 0;
            var reply = input["last_assistant_message"]?.GetValueKind() == JsonValueKind.String ? input["last_assistant_message"]!.GetValue<string>() : null;
            await using var client = await TeamClient.ConnectAsync(context.Pipe, TeamIds.Pane(context.Pane), context.Token, TimeSpan.FromSeconds(3), cancellationToken);
            await client.CallAsync(TeamProtocol.HookStop, new JsonObject
            {
                ["session_id"] = input["session_id"]?.DeepClone(), ["transcript_path"] = input["transcript_path"]?.DeepClone(),
                ["model"] = input["model"]?.DeepClone(), ["reply"] = reply is null ? null : TeamText.Clean(reply)
            }, cancellationToken);
        }
        catch (Exception exception) when (exception is JsonException or TeamCallException or IOException or TimeoutException or UnauthorizedAccessException or OperationCanceledException) { }
        return 0;
    }

    private static async Task<JsonNode?> WaitOutAsync(LazyClient client, SicContext context, JsonObject answer, Options options, CancellationToken cancellationToken)
    {
        JsonNode? result = answer;
        var pane = options.Positional.FirstOrDefault() is { } named ? named : null;
        var turn = answer["turn"]?.GetValue<string>();
        while (result is JsonObject current && current["status"]?.GetValue<string>() is null or WaitAnswer.StillWorking && turn is not null && pane is not null)
            result = await client.CallAsync(TeamProtocol.Wait, new JsonObject { ["pane"] = pane, ["turn"] = turn, ["timeout_sec"] = TeamLaunch.MaxWaitSeconds }, cancellationToken);
        return result;
    }

    private static JsonObject TeamParameters(string verb, Options options)
    {
        string Need(string what) => options.Positional.ElementAtOrDefault(0) is { Length: > 0 } value ? value : throw new ArgumentException(verb + " needs " + what + ".");
        return verb switch
        {
            TeamProtocol.List => new JsonObject(),
            TeamProtocol.Spawn => new JsonObject
            {
                ["profile"] = options.Get("profile") ?? throw new ArgumentException("spawn needs --profile."),
                ["role"] = options.Get("role") ?? throw new ArgumentException("spawn needs --role."),
                ["task"] = options.Get("task") ?? (options.Get("task-file") is { } file ? File.ReadAllText(file) : throw new ArgumentException("spawn needs --task or --task-file.")),
                ["folder"] = options.Get("folder") is { } folder ? Path.GetFullPath(folder) : null
            },
            TeamProtocol.Wait => new JsonObject
            {
                ["pane"] = Need("a pane"), ["turn"] = options.Positional.ElementAtOrDefault(1) ?? options.Get("turn") ?? throw new ArgumentException("wait needs a turn."),
                ["timeout_sec"] = options.Int("timeout")
            },
            TeamProtocol.Read => new JsonObject { ["pane"] = Need("a pane"), ["turns"] = options.Int("turns") },
            TeamProtocol.Send => new JsonObject { ["pane"] = Need("a pane"), ["message"] = string.Join(' ', options.Positional.Skip(1)) is { Length: > 0 } message ? message : throw new ArgumentException("send needs a message.") },
            TeamProtocol.Close => new JsonObject { ["pane"] = Need("a pane") },
            _ => new JsonObject()
        };
    }

    private static ConversationCatalog OpenCatalog(string dataDirectory)
    {
        var path = Path.Combine(dataDirectory, "catalog.db");
        if (!File.Exists(path)) throw new TeamRefusal(TeamRefusal.Unavailable, "SicTerm has no conversation catalog in " + dataDirectory + " yet.");
        return new ConversationCatalog(path);
    }

    private static string Pretty(JsonNode? node) => node?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) ?? "{}";

    private static string Text(string verb, JsonNode result)
    {
        var lines = new List<string>();
        switch (verb)
        {
            case Search:
                foreach (var item in result.AsArray().OfType<JsonObject>())
                    lines.Add($"{item["key"]}  {item["title"]}  ({item["folder"]}, {item["updated"]?.GetValue<string>()[..10]})");
                if (lines.Count == 0) lines.Add("Nothing found.");
                break;
            case Show:
                var shown = result.AsObject();
                lines.Add($"{shown["title"]}\n{shown["key"]} · {shown["folder"]} · updated {shown["updated"]}\n\n{shown["end"]}");
                break;
            default:
                foreach (var (plan, reading) in result.AsObject())
                {
                    var read = UsageLimits.Deserialize(reading!.ToJsonString());
                    if (read is null) continue;
                    string Window(LimitWindow? window) => window is null ? "–" : $"{window.UsedPercent:0}% used, resets {window.ResetsAt.ToLocalTime():ddd HH:mm}";
                    lines.Add($"{plan}: 5 h {Window(read.Short)} · 7 d {Window(read.Long)} (read {read.ReadAt.ToLocalTime():HH:mm})");
                    foreach (var pool in read.Pools ?? []) lines.Add($"  {pool.DisplayName}: {Window(pool.Short)} · {Window(pool.Long)}");
                }
                if (lines.Count == 0) lines.Add("SicTerm has read no plan's limits yet.");
                break;
        }
        return string.Join('\n', lines);
    }

    /// <summary>
    /// Connections to SicTerm made on use, as the pane the command was started in. A call takes an idle connection or opens
    /// another, so a long wait never holds up another call (the server answers each connection's calls in order); a call that
    /// did not finish (cancelled, or the pipe failed) closes its connection rather than leave it out of step.
    /// </summary>
    public sealed class LazyClient(SicContext context) : IAsyncDisposable
    {
        private readonly Stack<TeamClient> _idle = new();
        private readonly Lock _lock = new();
        private bool _disposed;

        /// <summary>Calls <paramref name="method"/> on a connection of its own for the call's length.</summary>
        public async Task<JsonNode?> CallAsync(string method, JsonObject? parameters, CancellationToken cancellationToken)
        {
            var client = Take() ?? await ConnectAsync(cancellationToken);
            try { return await client.CallAsync(method, parameters, cancellationToken); }
            finally { await ReturnAsync(client); }
        }

        /// <summary>The connections open and idle now.</summary>
        public int Idle { get { lock (_lock) return _idle.Count; } }

        private TeamClient? Take() { lock (_lock) return _idle.Count > 0 ? _idle.Pop() : null; }

        private async Task<TeamClient> ConnectAsync(CancellationToken cancellationToken)
        {
            if (context.Pipe is not { Length: > 0 } pipe || context.Pane is not { Length: > 0 } pane || context.Token is not { Length: > 0 } token)
                throw new TeamCallException(TeamRefusal.Unavailable, "This is not a pane SicTerm started with directing allowed, so there is no SicTerm to ask.");
            return await TeamClient.ConnectAsync(pipe, TeamIds.Pane(pane), token, TimeSpan.FromSeconds(5), cancellationToken);
        }

        private async ValueTask ReturnAsync(TeamClient client)
        {
            lock (_lock)
            {
                if (!client.Broken && !_disposed) { _idle.Push(client); return; }
            }
            await client.DisposeAsync();
        }

        public async ValueTask DisposeAsync()
        {
            TeamClient[] idle;
            lock (_lock) { _disposed = true; idle = [.. _idle]; _idle.Clear(); }
            foreach (var client in idle) await client.DisposeAsync();
        }
    }

    /// <summary>Command-line options: --name value pairs, --flags, and the words left over.</summary>
    private sealed class Options
    {
        private readonly Dictionary<string, string?> _named = new(StringComparer.Ordinal);
        public List<string> Positional { get; } = [];
        private static readonly HashSet<string> Flags = ["json", "wait", "plugin"];

        public static Options Parse(string[] arguments)
        {
            var options = new Options();
            for (var i = 0; i < arguments.Length; i++)
            {
                var argument = arguments[i];
                if (argument.StartsWith("--", StringComparison.Ordinal) && argument.Length > 2)
                {
                    var name = argument[2..];
                    var equals = name.IndexOf('=');
                    if (equals > 0) options._named[name[..equals]] = name[(equals + 1)..];
                    else if (Flags.Contains(name)) options._named[name] = null;
                    else options._named[name] = i + 1 < arguments.Length ? arguments[++i] : throw new ArgumentException("--" + name + " needs a value.");
                }
                else options.Positional.Add(argument);
            }
            return options;
        }

        public string? Get(string name) => _named.TryGetValue(name, out var value) ? value : null;
        public bool Flag(string name) => _named.ContainsKey(name);
        public int? Int(string name) => Get(name) is { } text ? (int.TryParse(text, out var value) ? value : throw new ArgumentException("--" + name + " takes a number.")) : null;
    }
}
