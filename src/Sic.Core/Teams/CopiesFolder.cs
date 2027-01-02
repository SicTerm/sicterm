using Sic.Core.Hosts;
using Sic.Core.Sessions;
using Sic.Core.State;

namespace Sic.Core.Teams;

/// <summary>
/// The folders this PC's worktrees may be in besides the default one (<see cref="TeamWorktrees.DurableRoot(string)"/>): every folder the user ever chose for
/// them, and the one under %TEMP% of earlier versions, which is all that a folder's path alone stands for. That a folder is among them lets nothing in it
/// be removed: that takes SicTerm's record of the worktree and its mark as well (<see cref="TeamWorktrees.TryRemoveIfClean(TeamWorktree, WorktreeFolders, string)"/>).
/// </summary>
/// <param name="tempDirectory">The user's folder for temporary files.</param>
/// <param name="chosen">The folders as the settings have them, which anyone may have written: what is no full path of a folder on a drive of this PC's is left out.</param>
public sealed class WorktreeFolders(string tempDirectory, IEnumerable<string?>? chosen = null)
{
    public string TempDirectory { get; } = tempDirectory;
    public IReadOnlyList<string> Chosen { get; } = [.. (chosen ?? []).Select(CopiesFolder.FullOf).OfType<string>().Distinct(LocalPaths.Comparer)];

    public static implicit operator WorktreeFolders(string tempDirectory) => new(tempDirectory);
}

/// <summary>The folders a user picks one after the other, each looked at before it is taken: the last choice counts, and an answer about an earlier one does not. For one thread, the window's.</summary>
/// <param name="look">Looks at a folder (<see cref="CopiesFolder.Look"/>), off that thread.</param>
public sealed class CopiesFolderChoice(Func<string, (string Folder, string? Problem)> look)
{
    private int _choices;

    /// <summary>The user chose the default, which needs no look: no folder picked before is taken any more.</summary>
    public void Reset() => _choices++;

    /// <summary>What the look at a picked folder found; null when the user has chosen again meanwhile.</summary>
    public async Task<(string Folder, string? Problem)?> PickAsync(string picked)
    {
        var mine = ++_choices;
        var found = await Task.Run(() => look(picked));
        return mine == _choices ? found : null;
    }
}

/// <summary>
/// Settings → SicTeams → Folder for agents' copies: where SicTerm makes the worktrees of this PC's agents, chosen by the user or the default. Only new ones
/// go to a folder chosen; those made before stay where they are, so every folder that was ever chosen is remembered
/// (<see cref="AppPreferences.WorktreeFoldersUsed"/>). A folder that cannot be used refuses a start, and the default never takes its place unasked.
/// </summary>
public static class CopiesFolder
{
    public const string Heading = "Folder for agents' copies";
    public const string Caption = "When agents work side by side, each can get its own copy of your project. SicTerm keeps those copies here.";
    public const string Details = "Git calls these copies worktrees.\n\n"
        + "A change counts for new copies. Earlier ones stay where they are and keep working.\n\n"
        + "Only copies SicTerm made are ever removed. Other files in the folder are left alone.\n\n"
        + "While the folder is missing, no agent that needs a copy starts.\n\n"
        + "Codex runs commands under a Windows account of its own. Where the folder is closed to that account, each new copy is opened to it for reading.\n\n"
        + "Copies for agents in WSL stay in their distribution.";
    public const string Keywords = "worktree worktrees git branch branches location path drive directory disk move separate copy";
    public const string View = "View copies";

    internal const string NotFull = "It is not the full path of a folder.", Gone = "The folder is not there.", Network = "The folder is on a network drive.", Removable = "The folder is on a removable drive.",
        NotFixed = "The folder is not on a hard drive of this PC.", WholeDrive = "That is a whole drive, not a folder on it.", Link = "The folder is a link to another place, or is inside one.",
        InProject = "The folder is inside a project kept in Git.", Own = "The folder is one of SicTerm's own.", NotWritable = "SicTerm cannot write to the folder.";
    internal static string TooLong(int length) => "The folder's path is too long: " + length + " characters, and at most " + TeamWorktrees.MostRoot + " leave room for a project's files.";

    /// <summary>A folder as it is kept: its full path, without a separator at its end; null for a text that is none, a network's or a device's path, and a whole drive.</summary>
    internal static string? FullOf(string? folder)
    {
        try
        {
            return string.IsNullOrWhiteSpace(folder) || folder is ['\\' or '/', '\\' or '/', ..] || !Path.IsPathFullyQualified(folder) || WorktreeRecord.Full(folder) is not { } full || Path.GetDirectoryName(full) is null ? null : full;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException) { return null; }
    }

    /// <summary>Where new worktrees are made, by the settings. What is chosen there is taken as it stands, however it got there: one that cannot be used refuses the start.</summary>
    public static TeamWorktrees.Place PlaceOf(AppPreferences preferences, string dataDirectory) =>
        string.IsNullOrWhiteSpace(preferences.WorktreeFolder) ? TeamWorktrees.Place.Durable(dataDirectory) : TeamWorktrees.Place.In(preferences.WorktreeFolder, dataDirectory);

    /// <summary>Every folder worktrees may be in, by the settings.</summary>
    public static WorktreeFolders All(AppPreferences preferences, string tempDirectory) => new(tempDirectory, (preferences.WorktreeFoldersUsed ?? []).Prepend(preferences.WorktreeFolder));

    /// <summary>Takes <paramref name="folder"/> for new worktrees, null for the default, and keeps the one in use until now among those to look in.</summary>
    public static void Use(AppPreferences preferences, string? folder, string dataDirectory)
    {
        KeepUsed(preferences);
        preferences.WorktreeFolder = FullOf(folder) is { } full && !TeamWorktrees.SamePath(full, TeamWorktrees.DurableRoot(dataDirectory)) ? full : null;
        KeepUsed(preferences);
    }

    /// <summary>Puts the folder in use among those remembered, as when it was written into the settings by hand.</summary>
    /// <returns>Whether it was not there yet, and the settings are to be saved.</returns>
    public static bool KeepUsed(AppPreferences preferences)
    {
        if (FullOf(preferences.WorktreeFolder) is not { } full || preferences.WorktreeFoldersUsed?.Any(used => string.Equals(FullOf(used), full, LocalPaths.Comparison)) == true) return false;
        preferences.WorktreeFoldersUsed = [.. preferences.WorktreeFoldersUsed ?? [], full];
        return true;
    }

    /// <summary>
    /// Looks at a folder the user picked: its path as it is to be kept, and why it is not taken, null when it is. It also tries whether SicTerm may write there, with an
    /// empty folder that is gone again at once. Not on the window's thread.
    /// </summary>
    public static (string Folder, string? Problem) Look(string folder, string dataDirectory)
    {
        if (FullOf(folder) is not { } full) return (folder, Unfit(folder));
        // A short name is written out, so that git and SicTerm name the same folder alike; one that leads to another drive is left, and refused.
        if (!WindowsFolders.IsNetwork(full) && !FolderLinks.OnTheWayTo(full) && FolderIdentity.Followed(full) is { } real && string.Equals(Path.GetPathRoot(real), Path.GetPathRoot(full), LocalPaths.Comparison)) full = real;
        // The default one, picked by hand.
        if (TeamWorktrees.SamePath(full, TeamWorktrees.DurableRoot(dataDirectory))) return (full, null);
        return (full, Problem(full, dataDirectory) ?? (CanWrite(full) ? null : NotWritable));
    }

    /// <summary>Why worktrees are not made in a folder that was chosen; null when they may be. Asked as it is chosen and again at every start. Nothing is written.</summary>
    public static string? Problem(string folder, string dataDirectory)
    {
        if (FullOf(folder) is not { } full) return Unfit(folder);
        // Before anything there is looked at: a network may not answer.
        if (WindowsFolders.IsNetwork(full)) return Network;
        try
        {
            if (OperatingSystem.IsWindows())
                switch (WindowsFolders.KindOfDrive(char.ToUpperInvariant(full[0])))
                {
                    case DriveType.Fixed: break;
                    case DriveType.NoRootDirectory: return Gone;
                    case DriveType.Removable: return Removable;
                    default: return NotFixed;
                }
            if (!Directory.Exists(full)) return Gone;
            // A drive letter that stands for a folder is no link by itself, but leads elsewhere too.
            if (FolderLinks.OnTheWayTo(full) || FolderIdentity.Followed(full) is not { } real || !TeamWorktrees.SamePath(real, full)) return Link;
            if (OwnFolders(dataDirectory).Any(own => TeamWorktrees.SamePath(full, own) || TeamWorktrees.IsUnderRoot(full, own))) return Own;
            if (IsInRepository(full)) return InProject;
            return full.Length > TeamWorktrees.MostRoot ? TooLong(full.Length) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return Gone; }
    }

    /// <summary>Whether a start was refused for the folder that was chosen (<see cref="Refusal"/>).</summary>
    public static bool IsRefusal(TeamRefusal refusal) => refusal.Message.StartsWith(NotMade, StringComparison.Ordinal);

    private const string NotMade = "No copy of the project was made, and no agent started. ";

    /// <summary>What a start says that was refused for its folder.</summary>
    internal static string Refusal(string folder, string problem) =>
        NotMade + problem + " Folder: " + folder + ". It is set in Settings → SicTeams → " + Heading + ".";

    /// <summary>Why a text is not kept as a folder (<see cref="FullOf"/>).</summary>
    private static string Unfit(string? folder) => folder is ['\\' or '/', '\\' or '/', not ('?' or '.'), ..] ? Network : folder is [_, ':', '\\' or '/'] ? WholeDrive : NotFull;

    /// <summary>The folders SicTerm is installed in and keeps its data and its worktrees in, those of the installed one too when another build runs; each as it is written and as it leads.</summary>
    private static IEnumerable<string> OwnFolders(string dataDirectory)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] own = [AppContext.BaseDirectory, dataDirectory, TeamWorktrees.DurableRoot(dataDirectory), .. local.Length > 0 ? TeamWorktrees.OwnFolderNames.Select(name => Path.Combine(local, name)) : []];
        return own.SelectMany(folder => FolderIdentity.Followed(folder) is { } real ? new[] { folder, real } : [folder]);
    }

    /// <summary>Whether a folder is the top of a repository or in one, a bare one's own files included: git would take the worktrees for files of it.</summary>
    private static bool IsInRepository(string folder)
    {
        for (var at = folder; at is not null; at = Path.GetDirectoryName(at))
            if (TeamWorktrees.IsThere(Path.Combine(at, ".git")) || File.Exists(Path.Combine(at, "HEAD")) && Directory.Exists(Path.Combine(at, "objects")) && Directory.Exists(Path.Combine(at, "refs"))) return true;
        return false;
    }

    /// <summary>Whether a folder with a file in it can be made in <paramref name="folder"/>, and taken away again. Only what was made here goes, and only while it is empty.</summary>
    private static bool CanWrite(string folder)
    {
        var trial = Path.Combine(folder, "sicterm-check-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(trial);
            try { using var file = new FileStream(Path.Combine(trial, "check"), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose); }
            finally { Directory.Delete(trial); }
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }
}
