using Sic.Core.Agents;
using Sic.Core.Appearance;
using Sic.Core.Limits;
using Sic.Core.Sessions;
using Sic.Core.Sessions.Runtime;

namespace Sic.App;

/// <summary>
/// How often each running pane's session was compacted, in its header (<see cref="SessionPane.ShowCompactions"/>): counted from the agent's own records
/// (<see cref="CompactionTracker"/>), whether or not the usage limits are shown. A distribution's Codex and OpenCode are counted there, and the
/// count comes with their context window (<see cref="HostContext"/>); nothing is known of the other agents there.
/// </summary>
internal sealed partial class MainWindow
{
    private readonly CompactionTracker _compactions = new();
    /// <summary>The panes being read for, and those of them something was written for meanwhile: a pane is read for once at a time.</summary>
    private readonly HashSet<string> _compactionsReading = new(StringComparer.Ordinal), _compactionsDue = new(StringComparer.Ordinal);
    /// <summary>The run and conversation each pane was last seen in; null while it did not run.</summary>
    private readonly Dictionary<string, SessionStamp?> _compactionsFollowed = new(StringComparer.Ordinal);

    /// <summary>Called with every status update: a pane that started, went on to another conversation or exited is read for at once. The rest is left alone.</summary>
    private void FollowCompactions()
    {
        if (_closing) return;
        var panes = AllPanes.ToArray();
        foreach (var pane in panes)
        {
            SessionStamp? now = pane.IsRunning ? pane.CurrentStamp : null;
            if (_compactionsFollowed.TryGetValue(pane.Descriptor.Id, out var before) && before == now) continue;
            _compactionsFollowed[pane.Descriptor.Id] = now;
            _ = RefreshPaneCompactionsAsync(pane);
        }
        if (_compactionsFollowed.Count == panes.Length) return;
        foreach (var gone in _compactionsFollowed.Keys.Except(panes.Select(pane => pane.Descriptor.Id), StringComparer.Ordinal).ToArray()) _compactionsFollowed.Remove(gone);
    }

    /// <summary>Counts a pane's compactions off the UI thread and shows them, while it runs the session they were counted for.</summary>
    private async Task RefreshPaneCompactionsAsync(SessionPane pane)
    {
        if (_closing) return;
        var saved = pane.Descriptor;
        var tool = ToolOfAgent(saved.AgentId);
        if (!pane.IsRunning || saved.SessionId is not { } session || !LimitAgents.Contains(tool)) { pane.ShowCompactions(null); return; }
        // Asked for with the context window while that is shown (RefreshHostContextAsync), and never of an agent whose answer would hold no count.
        if (saved.Host is not null && (_preferences.ShowUsageLimits || !HostUsage.CountsCompactions(tool))) return;
        if (!_compactionsReading.Add(saved.Id)) { _compactionsDue.Add(saved.Id); return; }
        var stamp = pane.CurrentStamp;
        var number = pane.CompactionReads.Begin();
        try
        {
            if (saved.Host is not null)
            {
                if (HostAgentInPane(saved) is { } there)
                    TakeHostCompactions(pane, stamp, number, await Task.Run(async () => await _hostUsage.ContextAsync(there, session, HostSource(there.Id, session), _lifetime.Token)));
            }
            else if (AgentInPane(saved) is { } agent)
            {
                // A session the catalog has from another home has its transcript there, which is not this one's.
                string? Known() => _catalog.GetHeader(TabLabels.Key(saved.AgentId, session)) is { } found && LocalAgents.ShareHome(agent, agent with { HistoryDirectory = found.HistoryDirectory }) ? found.SourcePath : null;
                TakeCompactions(pane, stamp, number, await Task.Run(() => _compactions.Read(agent, session, Known, _lifetime.Token)));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { Diagnostics.Log("compactions: " + saved.AgentId + " " + session + ": " + exception.GetType().Name + ": " + exception.Message); }
        finally { _compactionsReading.Remove(saved.Id); }
        if (_compactionsDue.Remove(saved.Id)) await RefreshPaneCompactionsAsync(pane);
    }

    /// <summary>The count a distribution's answer has; one that has none, from a helper that does not count, says nothing.</summary>
    private void TakeHostCompactions(SessionPane pane, SessionStamp stamp, long number, HostContext? answer) =>
        TakeCompactions(pane, stamp, number, answer?.Compactions is { } count ? new(count, Supported: true) : null);

    /// <summary>Shows a count, unless the pane has exited, been started again or gone on to another conversation while it was made. One that could not be made leaves what is shown.</summary>
    private void TakeCompactions(SessionPane pane, SessionStamp stamp, long number, CompactionReading? reading)
    {
        if (!_closing && reading is not null && pane.IsRunning && pane.IsCurrentStamp(stamp)) pane.ShowCompactionsRead(reading, number);
    }
}
