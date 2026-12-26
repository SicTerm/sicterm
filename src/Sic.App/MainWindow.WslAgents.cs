using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Sic.Core.Agents;
using Sic.Core.Hosts;
using Sic.Core.Sessions;

namespace Sic.App;

/// <summary>
/// The agents of WSL distributions: found by the distribution's own helper, over a connection there is, and their history read the same way.
/// SicTerm looks when the user turns a distribution on, repairs it or presses Refresh, which may start it, and whenever a pane's own start or
/// Reconnect has connected it, which starts nothing. A distribution that is stopped keeps the agents and the conversations saved of it.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>How long the look for agents stands when a distribution is connected again; its history is read each time.</summary>
    private static readonly TimeSpan WslLookRest = TimeSpan.FromMinutes(10);

    /// <summary>What is asked of the agents on other hosts, and their history, over the bridges there are; it makes none.</summary>
    private HostHistory _hostHistory = null!;
    /// <summary>What the last look at a distribution this run found.</summary>
    private readonly Dictionary<HostTarget, AgentProbeReport> _wslReports = [];
    private readonly Dictionary<HostTarget, DateTimeOffset> _wslLookedAt = [];
    /// <summary>The distributions Refresh is looking through.</summary>
    private readonly HashSet<HostTarget> _wslLooking = [];
    private readonly Dictionary<HostTarget, SingleFlight<bool>> _wslProbes = [];
    /// <summary>The switches of the distributions' agents, by the agents' ids.</summary>
    private readonly Dictionary<string, ToggleSwitch> _wslSwitches = new(StringComparer.Ordinal);

    /// <summary>
    /// Looks for a connected distribution's agents and keeps what it finds: a tool not known before is added, one that is off stays off
    /// (<see cref="WslAgentCatalog.Merge"/>). False when the distribution did not answer, which changes nothing.
    /// </summary>
    private Task<bool> ProbeWslAsync(HostTarget host)
    {
        if (!_wslProbes.TryGetValue(host, out var probe)) _wslProbes[host] = probe = new();
        return probe.RunAsync(async () =>
        {
            if (WslHostOf(host) is not { Enabled: true } saved) return false;
            var report = await _hostHistory.ProbeAsync(saved, _preferences.Agents, _lifetime.Token);
            // Turned off, or put there for another user, while it looked: what it found is of no use.
            if (report is null || _closing || WslHostOf(host) is not { Enabled: true } now || now.Uid != saved.Uid) return false;
            _wslReports[host] = report;
            _wslLookedAt[host] = DateTimeOffset.UtcNow;
            Diagnostics.Log("agents in " + host + ": " + HostText.Line(string.Join("; ", report.Tools.Select(tool => tool.ToolId + " " + tool.Status)) + (report.Diagnostic is { } said ? " (" + said + ")" : ""), HostText.LogLength));
            var merged = false;
            lock (_removalGate)
            {
                if (WslAgentCatalog.Merge(_preferences.Agents, host, report) is { } agents)
                {
                    _preferences.Agents = agents;
                    NoteRemovalState();
                    merged = true;
                }
            }
            if (merged)
            {
                SavePreferences();
                await ApplyAgentSwitchesAsync(refreshHistory: false);
            }
            if (!_closing) ShowWslRows();
            return true;
        });
    }

    /// <summary>
    /// Connects the distribution for the user, who asked for it, looks for its agents, and then reads their history. The connection is held
    /// until that has been read, which the caller does not wait for.
    /// </summary>
    /// <exception cref="WslException">It did not answer.</exception>
    private async Task LookThroughWslAsync(HostTarget host, WslAccessReason reason)
    {
        if (WslHostOf(host) is not { Enabled: true } saved) return;
        var lease = await _bridges.AcquireAsync(host, saved.Uid, reason, _lifetime.Token);
        var reading = false;
        try
        {
            await _bridges.EnsureAsync(lease, reason, _lifetime.Token);
            if (!await ProbeWslAsync(host)) throw new WslException(host.Name + " did not say which agents it has. Refresh looks again.");
            reading = true;
            _ = ReadAsync();
        }
        finally { if (!reading) lease.Dispose(); }

        async Task ReadAsync()
        {
            try { await RefreshHistoryAfterCurrentAsync(); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { Diagnostics.Log("history of " + host + ": " + exception.Message); }
            finally { lease.Dispose(); }
        }
    }

    /// <summary>Settings → Agents, a distribution's Refresh: starts it if need be, and looks again. What goes wrong stays on its row.</summary>
    private async Task RefreshWslAgentsAsync(HostTarget host)
    {
        if (_closing || _wslChanging.Contains(host) || !_wslLooking.Add(host)) return;
        _wslErrors.Remove(host);
        ShowWslRows();
        try
        {
            await WslHelperCurrentAsync(host);
            await LookThroughWslAsync(host, WslAccessReason.Reconnect);
            UpdateStatus("Agents in " + host.Name + " refreshed");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Diagnostics.Log("wsl " + host + ": " + exception.Message);
            _wslErrors[host] = exception.Message;
        }
        finally
        {
            _wslLooking.Remove(host);
            if (!_closing) { ShowWslRows(); _ = RefreshWslAsync(); }
        }
    }

    /// <summary>
    /// A bridge has come up, for a pane or by Reconnect: the agents are looked for again, unless they were a moment ago, and their history
    /// read, over it alone. Nothing is held for it, so a bridge let go meanwhile is let go, and what was not read stays as it was.
    /// </summary>
    private async Task WslConnectedAsync(HostTarget host)
    {
        // The check counts on the bridge being idle, and asks for itself; a look the user asked for reads all this.
        if (_options.WslCheck is not null || _wslLooking.Contains(host) || _wslChanging.Contains(host)) return;
        try
        {
            if (DateTimeOffset.UtcNow - _wslLookedAt.GetValueOrDefault(host) > WslLookRest) await ProbeWslAsync(host);
            await RefreshHistoryAfterCurrentAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is not OutOfMemoryException) { Diagnostics.Log("agents in " + host + ": " + exception.Message); }
    }

    /// <summary>A distribution's row in Settings: what was found of its agents, and a switch for each it has.</summary>
    private void AddWslAgents(StackPanel body, HostTarget host)
    {
        var report = _wslReports.GetValueOrDefault(host);
        var summary = WslAgentSummary.Of(host, _preferences.Agents, report);
        TextBlock Line(string text)
        {
            var line = _theme.Caption(text);
            line.TextWrapping = TextWrapping.Wrap; line.TextTrimming = TextTrimming.None;
            return line;
        }
        var shown = _preferences.Agents.Where(agent => agent.RunsOn == host && (agent.IsOn || WslAgentSummary.IsDetected(agent, report))).ToList();
        // The rows below name the agents found; the line repeats them only where a row is of one that is on but was not found.
        if (shown.Count == 0 || !shown.All(agent => WslAgentSummary.IsDetected(agent, report))) body.Children.Add(Line(summary.Text));
        if (summary.Note is { } note) body.Children.Add(Line(note));
        foreach (var agent in shown)
        {
            var id = agent.Id;
            var row = new Grid { ColumnSpacing = 10, MinHeight = 32 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var tile = _theme.AgentTile(id, 16); tile.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(tile);
            var name = _theme.BodyText(agent.Name, 12); name.VerticalAlignment = VerticalAlignment.Center;
            ToolTipService.SetToolTip(name, agent.Executable);
            Grid.SetColumn(name, 1); row.Children.Add(name);
            var toggle = new ToggleSwitch { OnContent = null, OffContent = null, MinWidth = 0, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, -6, 0), IsOn = agent.IsOn };
            _theme.Accentuate(toggle.Resources);
            AutomationProperties.SetName(toggle, HostLabels.Named(agent.Name, host));
            toggle.Toggled += (_, _) => { if (!_syncingAgentSwitches) SetAgentEnabled(id, toggle.IsOn); };
            Grid.SetColumn(toggle, 2); row.Children.Add(toggle);
            _wslSwitches[id] = toggle;
            body.Children.Add(row);
        }
    }

    /// <summary>Puts the distributions' switches in step with the settings, after a placeholder's Turn on.</summary>
    private void SyncWslSwitches()
    {
        var before = _syncingAgentSwitches;
        _syncingAgentSwitches = true;
        try { foreach (var agent in _preferences.Agents) if (_wslSwitches.TryGetValue(agent.Id, out var toggle) && toggle.IsOn != agent.IsOn) toggle.IsOn = agent.IsOn; }
        finally { _syncingAgentSwitches = before; }
    }

    /// <summary>The distribution an agent is of; null for this PC's, and for an id that is no agent's.</summary>
    private HostTarget? HostOfAgent(string? id) => id is null ? null : _preferences.Agents.FirstOrDefault(agent => agent.Id == id)?.Host;

    /// <summary>
    /// A distribution's name as a small label beside what is on it: words of its own, never drawn over an agent's icon. Null on Windows,
    /// which has none.
    /// </summary>
    private Border? HostBadge(string? name, Brush? ink = null, Brush? edge = null)
    {
        if (name is null) return null;
        var badge = new Border
        {
            Child = new TextBlock { Text = name, FontFamily = Theme.Body, Foreground = ink ?? _theme.TextSecondary, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 110 }.Sized(10),
            BorderBrush = edge ?? _theme.Stroke, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3), Padding = new Thickness(4, 0, 4, 1), VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(badge, HostLabels.Spoken(name));
        AutomationProperties.SetName(badge, HostLabels.Spoken(name));
        return badge;
    }
}
