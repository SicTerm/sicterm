using Microsoft.UI.Xaml.Controls;
using Sic.Core.Agents;
using Sic.Core.Appearance;
using Sic.Core.Hosts;
using Sic.Core.State;

namespace Sic.App;

/// <summary>
/// Settings → Terminal background: dark, or light, for the terminals started from then on. Each agent is told of a light one in
/// its own way, for that launch alone (<see cref="LightLaunch"/>); one that cannot be told stays in a dark terminal, and a
/// running terminal keeps the background it has.
/// </summary>
internal sealed partial class MainWindow
{
    private TextBlock? _terminalBackgroundFacts;
    /// <summary>What in an agent's settings or variables kept it dark when they were last read, by the agent's id; null for nothing.</summary>
    private readonly Dictionary<string, string?> _dark = new(StringComparer.Ordinal);
    private int _darkReading;

    /// <summary>Whether a terminal started now is light, where its program can be told.</summary>
    private bool LightTerminals => TerminalBackground.IsLight(_preferences.TerminalBackground);

    internal void SetTerminalBackground(string background)
    {
        _preferences.TerminalBackground = TerminalBackground.Normalize(background);
        SavePreferences();
        _terminalPool?.Invalidate();
        RefreshTerminalBackground();
        // Its pictures have a terminal each.
        RefreshThemePicker();
    }

    /// <summary>How an agent of this PC started now is told of a light terminal; null for a dark one, with what keeps it dark where light is chosen.</summary>
    /// <param name="profile">For a sub-agent, its profile's options (<see cref="LightLaunch.For"/>).</param>
    private LightLaunch? LightLaunchOf(AgentDefinition agent, string? directory, out string? reason, IReadOnlyList<string>? profile = null)
    {
        reason = null;
        if (!LightTerminals) return null;
        // The variables the agent will inherit, as its terminal's start reads them.
        EnvironmentRefresh.ApplyIfStale();
        return LightLaunch.For(agent, directory, Environment.GetEnvironmentVariable, out reason, profile: profile);
    }

    /// <summary>The same for a start, with the reason in the log.</summary>
    private LightLaunch? LightLaunchNoted(AgentDefinition agent, string directory, IReadOnlyList<string>? profile = null)
    {
        var light = LightLaunchOf(agent, directory, out var reason, profile);
        if (reason is not null) Diagnostics.Log("terminal background: " + agent.Id + " stays dark: " + reason);
        return light;
    }

    /// <summary>Whether a launch in a distribution, connected by now, can be told of a light terminal; the reason it cannot is in the log.</summary>
    /// <param name="inherited">The WSLENV the launch will have.</param>
    private async Task<bool> LightInWslAsync(HostTarget host, LinuxLaunchPlan plan, string? inherited)
    {
        if (!LightTerminals) return false;
        var (light, dark) = await HostLight.AskAsync(_bridges, host, plan, inherited, _lifetime.Token);
        if (dark is not null) Diagnostics.Log("terminal background: " + plan.AgentId + " stays dark: " + dark);
        return light;
    }

    private void NoteDark(string agentId, string? dark)
    {
        if (_dark.TryGetValue(agentId, out var before) && before == dark) return;
        _dark[agentId] = dark;
        ShowTerminalBackgroundFacts();
    }

    /// <summary>
    /// The line under the setting: at once with what is known, and, while Appearance shows, again once the agents' settings have been read, off the
    /// UI thread. Those of a distribution are asked for where it is connected; none is started for that.
    /// </summary>
    private void RefreshTerminalBackground()
    {
        ShowTerminalBackgroundFacts();
        if (!LightTerminals || _terminalBackgroundFacts is null || !SettingsOpen || _settingsCategory != SettingsTabs.Appearance) return;
        var reading = ++_darkReading;
        foreach (var agent in _preferences.Agents.Where(agent => AgentOn(agent.Id) && LightLaunch.InArguments(agent) is null && (agent.Host is not { } host || _bridges?.StateOf(host) == HostBridgeState.Ready))) _ = ReadAsync(agent);
        async Task ReadAsync(AgentDefinition agent)
        {
            try
            {
                var dark = agent.Host is null ? await Task.Run(() => { LightLaunchOf(agent, null, out var reason); return reason; })
                    : (await HostLight.AskAsync(_bridges, agent, null, Environment.GetEnvironmentVariable(WslEnvironment.Variable), _lifetime.Token)).Dark;
                // Read again since: that one's answer is the newer.
                if (reading == _darkReading && !_closing) NoteDark(agent.Id, dark);
            }
            catch (OperationCanceledException) { }
        }
    }

    /// <summary>When the setting applies, and the agents and profiles that stay dark.</summary>
    private void ShowTerminalBackgroundFacts()
    {
        if (_terminalBackgroundFacts is not { } facts) return;
        List<string> lines = ["Applies to new and resumed sessions"];
        if (LightTerminals)
        {
            foreach (var agent in _preferences.Agents.Where(agent => AgentOn(agent.Id)))
            {
                var name = agent.Host is { } on ? agent.Name + " in " + on.Name : agent.Name;
                if ((LightLaunch.InArguments(agent) ?? _dark.GetValueOrDefault(agent.Id)) is { } reason) lines.Add(name + " stays dark: " + reason);
                else if (_preferences.AllowAgentTeams)
                    foreach (var profile in Profiles.Where(profile => profile.Agent == agent.Id))
                        if (LightLaunch.InArguments(agent with { Arguments = profile.Arguments }) is { } own) lines.Add(name + " stays dark with the profile " + profile.Name + ": " + own);
            }
        }
        facts.Text = string.Join("\n", lines);
    }
}
