using Microsoft.UI.Xaml.Controls;
using Sic.Core.Agents;
using Sic.Core.Sessions;

namespace Sic.App;

/// <summary>
/// What a history refresh says of what it could not read: in plain words, over the terminals for a moment only, and once (<see cref="SkippedHistory"/>). The reason
/// for each goes to sic.log.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>What was logged and said in this run, so that a refresh repeats neither.</summary>
    private readonly HashSet<string> _historyProblemsLogged = new(StringComparer.Ordinal), _historyHomesTold = new(StringComparer.Ordinal);

    /// <summary>A notice with a button stays up this many times as long as one without, so that there is time to reach it.</summary>
    private const int NoticeWithButtonHolds = 3;

    /// <summary>
    /// Says which conversation files a refresh skipped that were not told of before, or else which agent's history as a whole it could not read; true when a notice went up. With
    /// another notice up, the welcome, a dialog over it, or the window in the tray, nothing is said and nothing counts as told: a later refresh says it.
    /// </summary>
    private bool NoteUnreadHistory(IndexResult result)
    {
        foreach (var warning in result.Warnings) if (_historyProblemsLogged.Count < 1000 && _historyProblemsLogged.Add(warning)) Diagnostics.Log("history: " + warning);
        if (_notice.IsOpen || _welcomeFilm is not null || _dialogsOpen > 0 || _whatsNew is not null || !AppWindow.IsVisible) return false;
        var untold = SkippedHistory.Untold(_preferences.SkippedHistoryTold ?? [], result.Skipped ?? []);
        if (untold.Count > 0)
        {
            Button? open = null;
            if (FolderOf(untold) is { } folder)
            {
                open = Theme.TextButton("Open folder", folder);
                open.Click += (_, _) =>
                {
                    if (_options.SmokeTest) return;
                    try { Paths.OpenInExplorer(folder); }
                    catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException) { ShowError(exception.Message); }
                };
            }
            ShowNotice(InfoBarSeverity.Warning, SkippedHistory.Title(untold.Count), SkippedHistory.Message([.. untold.Select(item => (item.Agent.Name, item.Damaged))]), open, brief: true, holds: NoticeWithButtonHolds);
            _preferences.SkippedHistoryTold = SkippedHistory.Tell(_preferences.SkippedHistoryTold ?? [], [.. untold.Select(item => item.File)]);
            SavePreferences();
            return true;
        }
        var homes = (result.HomesFailed ?? []).Where(item => _historyHomesTold.Add(item.Agent.Id + ":" + item.Reason)).Select(item => item.Agent.Name).Distinct(StringComparer.Ordinal).ToList();
        if (homes.Count == 0) return false;
        ShowNotice(InfoBarSeverity.Warning, Names(homes) + " history was not read", "What was listed before stays listed, and no files were changed. The reason is in sic.log.", null, brief: true, holds: NoticeWithButtonHolds);
        return true;
    }

    /// <summary>The folder Open folder shows: the files' own, or, for files in several, their agent's history; null for one on another host.</summary>
    private static string? FolderOf(IReadOnlyList<(AgentDefinition Agent, HistoryFileStamp File, bool Damaged)> files)
    {
        if (files.Any(item => item.Agent.Host is not null)) return null;
        var folders = files.Select(item => Path.GetDirectoryName(item.File.Path)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return folders.Count == 1 || files.Select(item => item.Agent.HistoryDirectory).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1 ? folders[0] : files[0].Agent.HistoryDirectory;
    }
}
