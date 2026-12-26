namespace Sic.Core.Sessions;

/// <summary>What is known of the folder a new session is to start in.</summary>
public enum LaunchFolder
{
    /// <summary>It is there.</summary>
    Stands,
    /// <summary>It has the form of a folder on another host, which only that host can say is there.</summary>
    Unseen,
    /// <summary>It leads into a WSL distribution, which a look would start, so it is not looked for until Start.</summary>
    Unchecked,
    /// <summary>It is being looked for, which takes a while on a network or a sleeping drive.</summary>
    Looking,
    /// <summary>It does not exist.</summary>
    Missing,
    /// <summary>The text is no full path.</summary>
    NoPath
}

/// <summary>What Start would do now, as New session has it.</summary>
/// <param name="Name">The agent, or the shell, by name.</param>
/// <param name="Folder">The folder as its host writes it.</param>
/// <param name="Host">Where it runs, while there is a choice of hosts; null when there is none.</param>
/// <param name="Detected">Whether its program was found by the last look. Start tries it all the same.</param>
/// <param name="Asks">Whether Start asks first about a folder that is not in Folders.</param>
/// <param name="Beside">The pane a split starts beside or below; null for a tab of its own.</param>
/// <param name="Limit">The most sessions that may run at once, when that many do; null while there is room.</param>
public sealed record LaunchPlan(string Name, string Folder, LaunchFolder State, string? Host = null, bool Detected = true, bool Asks = false, string? Beside = null, bool Below = false, int? Limit = null);

/// <summary>
/// New session's one line over Start: what Start will do as the choices stand, or why it will do nothing. It says only what SicTerm knows:
/// whether an agent is signed in, the agent alone knows and says in its own terminal, so the line does not promise a conversation.
/// </summary>
public static class LaunchSummary
{
    public static string Of(LaunchPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Limit is { } limit) return $"Nothing starts: {limit} sessions are running, which is the limit";
        switch (plan.State)
        {
            case LaunchFolder.NoPath: return "Nothing starts without a full folder path";
            case LaunchFolder.Missing: return "Nothing starts: the folder does not exist";
            case LaunchFolder.Looking: return "Looking for the folder…";
        }
        var where = " in " + FolderName(plan.Folder) + (plan.Host is null ? "" : " on " + plan.Host);
        var line = (plan.Detected ? "Start " : "Try ") + plan.Name + where + (plan.Beside is null ? "" : (plan.Below ? ", below “" : ", to the right of “") + plan.Beside + "”");
        if (plan.State == LaunchFolder.Unseen) line += ", if that folder exists there";
        if (plan.State == LaunchFolder.Unchecked) line += ", if that folder exists";
        if (plan.Asks) line += ", after a question about adding the folder";
        return plan.Detected ? line : line + " · not detected so far";
    }

    /// <summary>A folder by its own name, a drive's or a system's root as it is written: "sicterm", "C:\", "/", "~".</summary>
    public static string FolderName(string folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        var path = folder.Trim();
        var cut = path.TrimEnd('\\', '/');
        var name = cut[(cut.LastIndexOfAny(['\\', '/']) + 1)..];
        return name.Length == 0 || name.EndsWith(':') ? path : name;
    }
}
