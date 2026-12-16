namespace Sic.Core.Agents;

/// <summary>How SicTerm learns that an agent's turn has ended, in the order trusted for a sub-agent's <c>wait</c>.</summary>
public enum TurnSignal
{
    /// <summary>Nothing SicTerm can trust: the agent cannot be a sub-agent.</summary>
    None,
    /// <summary>A <c>Stop</c> hook SicTerm passes at launch, which brings the reply and the model with it (Claude Code).</summary>
    StopHook,
    /// <summary>An OSC 7501 <c>done</c> or <c>idle</c> after work, confirmed by a new assistant message in the agent's transcript.</summary>
    StatusAndTranscript
}

/// <summary>How an agent that directs sub-agents reaches SicTerm's tools.</summary>
public enum LeadChannel
{
    /// <summary>It cannot direct sub-agents from SicTerm yet.</summary>
    None,
    /// <summary>An MCP server given with <c>--mcp-config</c> (Claude Code).</summary>
    McpConfigFile,
    /// <summary>An MCP server given with <c>-c mcp_servers.…</c> overrides, its variables named in <c>env_vars</c> (Codex).</summary>
    McpOverrides,
    /// <summary>
    /// An MCP server given in a config layer the pane's environment carries, <c>OPENCODE_CONFIG_CONTENT</c> (OpenCode): read for
    /// that launch beside the user's own config, which is never written (probed December 16, 2026).
    /// </summary>
    EnvConfig,
    /// <summary>
    /// SicTerm's plugin, which the user installs from Settings (Antigravity): an MCP server every session loads, at Medium
    /// integrity outside agy's Low-integrity shell, given the pane's variables (probed December 16, 2026). A pane leads only
    /// while it is installed.
    /// </summary>
    Plugin
}

/// <summary>
/// What SicTerm knows about one built-in tool, in one place: whether it takes an assigned session id, how it takes a first
/// prompt at launch, how its turns are known to end, how a lead reaches SicTerm, and whether its sandbox can read SicTerm's data
/// folder. Recorded from the December 15, 2026 probes: Claude Code 2.1.348, Codex 0.173.0 with the elevated Windows sandbox,
/// agy 1.5.31; and December 16, 2026: OpenCode 2.5.1 and Hermes Agent 1.0.5. OpenCode takes its first message with
/// <c>--prompt</c>, reports idle, working and idle again by OSC 7501 (never done), and keeps its replies in opencode.db under the
/// session id SicTerm gives it; it leads through a config layer in its environment. Hermes takes its first message with
/// <c>chat -q</c> on a real terminal, reports idle, working and done (and blocked), and keeps its replies in state.db under a
/// session id of its own, found by the task's nonce; it takes MCP servers only from its config.yaml, so it does not lead. Codex's sandbox runs commands as another account (CodexSandboxOffline), which cannot read the data folder's
/// protected DACL, so its task files go to %TEMP%, which Codex itself opens to that account. agy's sandboxed run_command runs at
/// Low integrity and cannot reach the control pipe, and agy takes no MCP server or hook for one session alone, so it leads only
/// through SicTerm's plugin, which the user installs (AgyPlugin).
/// </summary>
/// <param name="Tool">The tool's id (<see cref="AgentDefinition.ToolId"/>).</param>
/// <param name="AssignsSessionId">A new session can be given its id at launch (<c>--session-id</c>, <c>--session</c>).</param>
/// <param name="FirstPrompt">The options that start an interactive session with a first message, before that message; null when there are none.</param>
/// <param name="TurnSignal">How a turn's end is known.</param>
/// <param name="LeadChannel">How a lead reaches SicTerm's tools.</param>
/// <param name="SandboxReadsDataFolder">Whether the tool's own sandbox can read files in SicTerm's data folder.</param>
public sealed record AgentAdapter(string Tool, bool AssignsSessionId, string[]? FirstPrompt, TurnSignal TurnSignal, LeadChannel LeadChannel, bool SandboxReadsDataFolder)
{
    /// <summary>Whether a sub-agent of this tool can be started and waited on: it takes a first prompt and its turn ends are known.</summary>
    public bool CanBeChild => FirstPrompt is not null && TurnSignal != TurnSignal.None;

    /// <summary>Whether a pane of this tool can direct sub-agents.</summary>
    public bool CanLead => LeadChannel != LeadChannel.None;
}

/// <summary>The adapter table: one entry per built-in tool, and an empty one for anything else.</summary>
public static class AgentAdapters
{
    private static readonly Dictionary<string, AgentAdapter> Table = new(StringComparer.Ordinal)
    {
        ["claude"] = new("claude", AssignsSessionId: true, FirstPrompt: [], TurnSignal.StopHook, LeadChannel.McpConfigFile, SandboxReadsDataFolder: true),
        ["codex"] = new("codex", AssignsSessionId: false, FirstPrompt: [], TurnSignal.StatusAndTranscript, LeadChannel.McpOverrides, SandboxReadsDataFolder: false),
        ["agy"] = new("agy", AssignsSessionId: false, FirstPrompt: ["--prompt-interactive"], TurnSignal.StatusAndTranscript, LeadChannel.Plugin, SandboxReadsDataFolder: true),
        // OpenCode's turn ends on idle after working (it sends no done), which ChildTurns.EndPending takes as an end.
        ["opencode"] = new("opencode", AssignsSessionId: true, FirstPrompt: ["--prompt"], TurnSignal.StatusAndTranscript, LeadChannel.EnvConfig, SandboxReadsDataFolder: true),
        // -q is a chat option: AgentLaunchBuilder puts chat first for a new Hermes session.
        ["hermes"] = new("hermes", AssignsSessionId: false, FirstPrompt: ["-q"], TurnSignal.StatusAndTranscript, LeadChannel.None, SandboxReadsDataFolder: true)
    };

    private static readonly AgentAdapter Unknown = new("", false, null, TurnSignal.None, LeadChannel.None, false);

    /// <summary>The adapter of <paramref name="tool"/>, or one that can do nothing for a tool SicTerm does not know (a shell included).</summary>
    public static AgentAdapter Of(string? tool) => tool is not null && Table.TryGetValue(tool, out var adapter) ? adapter : Unknown;

    /// <summary>The adapter of the tool <paramref name="agent"/> starts.</summary>
    public static AgentAdapter Of(AgentDefinition agent) => Of(agent.ToolId);

    /// <summary>The arguments that give <paramref name="tool"/> its first message, a single line: null when it takes none.</summary>
    public static string[]? FirstPromptArguments(string tool, string line)
    {
        if (line.Contains('\n') || line.Contains('\r')) throw new ArgumentException("A first prompt given at launch is a single line.", nameof(line));
        return Of(tool).FirstPrompt is { } options ? [.. options, line] : null;
    }
}
