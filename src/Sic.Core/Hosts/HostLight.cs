using Sic.Core.Agents;
using Sic.Core.Bridges;
using Sic.Core.Sessions;

namespace Sic.Core.Hosts;

/// <summary>
/// Whether an agent on another host can be told of a light terminal, asked of the host before the terminal is made: its settings and the login
/// shell's variables are there, and the terminal's palette is fixed from its start. Nothing they hold is said, only what keeps the agent dark:
/// the host itself puts the theme with the launch (<see cref="LinuxLaunchPlan.Light"/>). Asked over the bridge there is; no host is woken for it.
/// </summary>
public static class HostLight
{
    /// <summary>
    /// What an agent's start waits for the answer at most, and then its terminal is dark. A login shell, which Grok and OpenCode need for it,
    /// usually takes a fraction of a second; it may take <see cref="LinuxShell.Limit"/>, too long for a pane to open.
    /// </summary>
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(3);

    /// <summary>The same for a launch as it will be, with the arguments and the history home it has: a sub-agent's are not all those of Settings.</summary>
    /// <param name="inherited">The WSLENV the launch goes by.</param>
    public static Task<(bool Light, string? Dark)> AskAsync(IHostStreams hosts, HostTarget host, LinuxLaunchPlan plan, string? inherited = null, CancellationToken cancellationToken = default) =>
        AskAsync(hosts, new(plan.AgentId, plan.ToolId, plan.Executable, [.. plan.Arguments], plan.HistoryDirectory, Tool: plan.ToolId, Host: host), plan.WorkingDirectory, inherited, cancellationToken);

    /// <summary>Whether the agent can be told, or what keeps its terminal dark: a host that does not answer does.</summary>
    /// <param name="folder">The folder there it is to start in; null for what the user's own settings say.</param>
    /// <param name="inherited">The WSLENV a start goes by, or would now.</param>
    public static async Task<(bool Light, string? Dark)> AskAsync(IHostStreams hosts, AgentDefinition agent, string? folder, string? inherited = null, CancellationToken cancellationToken = default)
    {
        if (agent.Host is not { } host) throw new ArgumentException(agent.Name + " runs on this PC.", nameof(agent));
        if (LightLaunch.InArguments(agent) is { } own) return (false, own);
        // Codex goes by the terminal's answer, which it gets there as here.
        if (agent.ToolId == "codex") return (true, null);
        // The host answers for the variables its bridge began with, and WSLENV may hand on others since.
        if (agent.ToolId == "opencode" && WslEnvironment.Names(inherited, LightLaunch.OpenCodeVariable)) return (false, WslEnvironment.Variable + " names the variable " + LightLaunch.OpenCodeVariable);
        const string Unread = "its settings could not be read";
        try
        {
            var answer = await HostExchange.AskAsync<UsageRequest, UsageAnswer>(hosts, host, BridgeKind.UsageRead, new(UsageRequest.Light, HostHistory.Named(agent), Folder: folder), Limit, cancellationToken).ConfigureAwait(false);
            return answer is { Problem: null, Light: true, Dark: null } ? (true, null) : (false, answer.Dark is { } reason ? HostText.Line(reason) : Unread);
        }
        catch (HostUnavailableException) { return (false, Unread); }
    }
}
