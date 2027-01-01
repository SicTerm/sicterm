using System.Text.Json;
using Sic.Core.Sessions;
using Sic.Core.State;

namespace Sic.Core.Teams;

/// <summary>What became of reading a lead's file of Team Comms (<see cref="TeamCommsStore.Load"/>).</summary>
public enum CommsFile
{
    /// <summary>There is none.</summary>
    None,
    /// <summary>It was read.</summary>
    Read,
    /// <summary>It was damaged, and is put aside; a new one may be written.</summary>
    Damaged,
    /// <summary>It cannot be read now. It is as it was, and is not to be written over.</summary>
    Locked,
    /// <summary>It is a newer SicTerm's, or a link leads to it, or it has a second name. It is as it was, and is not to be written over.</summary>
    NotOurs
}

/// <param name="Saved">What it holds; null unless it was read.</param>
public sealed record CommsLoad(CommsFile File, SavedComms? Saved = null);

/// <summary>
/// Team Comms on disk: a file for each lead in the data folder's <c>team-comms</c>, by the id of the lead's pane. It is written whole or not at all, and never through a link.
/// <see cref="TeamCommsJournal"/> alone writes them while SicTerm runs.
/// </summary>
public sealed class TeamCommsStore(string dataDirectory)
{
    public const string FolderName = "team-comms";

    /// <summary>The largest file that is read; SicTerm writes none near it (<see cref="SavedComms.MaxBytes"/>).</summary>
    public const int MostRead = 4 * 1024 * 1024;

    /// <summary>How long the file of a lead that has no pane any more is kept, as one that was put aside and one left half written.</summary>
    public static readonly TimeSpan Keep = TaskFiles.Keep;

    private const string Extension = ".json", Aside = ".damaged", Temporary = ".tmp";
    private readonly string _data = Path.GetFullPath(dataDirectory);

    public string Folder => Path.Combine(_data, FolderName);

    /// <summary>Whether a pane's id may name a file: one as SicTerm makes them, and nothing that leads elsewhere.</summary>
    public static bool IsLead(string? leadPaneId) => Guid.TryParseExact(leadPaneId, "N", out var id) && id.ToString("N") == leadPaneId;

    private string PathOf(string leadPaneId) => Path.Combine(Folder, leadPaneId + Extension);

    /// <summary>Reads a lead's file. Whatever is wrong with it is told, never thrown.</summary>
    public CommsLoad Load(string leadPaneId)
    {
        if (!IsLead(leadPaneId)) return new(CommsFile.None);
        var path = PathOf(leadPaneId);
        try
        {
            if (Linked(path)) return new(CommsFile.NotOurs);
            if (!File.Exists(path)) return new(CommsFile.None);
            byte[]? json = null;
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                if (FolderIdentity.HasOtherNames(file.SafeFileHandle)) return new(CommsFile.NotOurs);
                if (file.Length <= MostRead) file.ReadExactly(json = new byte[file.Length]);
            }
            try { if (json is not null) return SavedComms.Read(json, leadPaneId) is { } saved ? new(CommsFile.Read, saved) : new(CommsFile.NotOurs); }
            catch (JsonException) { }
            // It will not get better.
            if (IsAnothers(path) || IsAnothers(path + Aside)) return new(CommsFile.NotOurs);
            File.Move(path, path + Aside, overwrite: true);
            // Its time is up a week from now, however old it is. It is out of the way all the same where that cannot be noted, as while a virus scanner has it.
            try { if (!IsAnothers(path + Aside)) File.SetLastWriteTimeUtc(path + Aside, DateTime.UtcNow); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            return new(CommsFile.Damaged);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { return new(CommsFile.None); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return new(CommsFile.Locked); }
    }

    /// <summary>Writes a lead's file.</summary>
    /// <param name="keepTime">It is as old as it was: for a file that only lost lines.</param>
    /// <returns>What it holds now: the oldest lines are left out of one that has too many.</returns>
    /// <exception cref="IOException">It could not be written, a link leads there, or the file there has a second name. A file that was there is as it was.</exception>
    public SavedComms Write(SavedComms comms, bool keepTime = false)
    {
        if (!IsLead(comms.LeadPaneId)) throw new ArgumentException("This is no pane's id.", nameof(comms));
        var path = PathOf(comms.LeadPaneId);
        RequireOurs();
        var (kept, json) = comms.Fitted();
        Directory.CreateDirectory(Folder);
        // Something else may have been put there as it was made.
        RequireOurs();
        DateTime? written = keepTime && File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null;
        new JsonStateStore<SavedComms>(path).Write(json);
        if (written is { } time) File.SetLastWriteTimeUtc(path, time);
        return kept;

        void RequireOurs() { if (IsAnothers(path)) throw new IOException("A link leads to where Team Comms are kept, or the file there has a second name."); }
    }

    /// <summary>Deletes a lead's file, with one that was put aside or left half written. Nothing is deleted through a link: one that stands in a file's place goes itself, and what it leads to stays.</summary>
    /// <exception cref="IOException">One of them is held. The others are deleted.</exception>
    public void Delete(string leadPaneId)
    {
        if (!IsLead(leadPaneId)) return;
        DeleteAll(Files().Where(file => file.Lead == leadPaneId));
    }

    /// <summary>The leads that have a file.</summary>
    public IReadOnlyList<string> Leads() => [.. Files().Where(file => file.Tail == Extension).Select(file => file.Lead)];

    /// <summary>
    /// The same, to look for once in place of a file for each pane; null where that cannot be told and each is to be looked for (<see cref="Load"/>): a link leads to the folder, or it cannot be read.
    /// </summary>
    public IReadOnlySet<string>? LeadsAtOnce()
    {
        try { return FolderLinks.Below(_data, Folder) ? null : Leads().ToHashSet(StringComparer.Ordinal); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Deletes the files that were put aside and those left half written. Nothing reads them again, so what is in them cannot be told, nor that a deleted conversation is not. Not while one is written.
    /// </summary>
    /// <exception cref="IOException">One of them is held. The others are deleted.</exception>
    public void DropAside() => DeleteAll(Files().Where(file => file.Tail != Extension));

    private static void DeleteAll(IEnumerable<(string Path, string Lead, string Tail)> files)
    {
        Exception? held = null;
        foreach (var file in files)
        {
            try { File.Delete(file.Path); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { held ??= exception; }
        }
        if (held is not null) throw new IOException("A file could not be deleted: " + held.Message, held);
    }

    /// <summary>Deletes what is older than <see cref="Keep"/>: the files of leads that are not among <paramref name="leads"/>, and those put aside or left half written. How many there were.</summary>
    /// <param name="leads">The leads that have a pane, or a sub-agent with one.</param>
    public int Prune(IReadOnlySet<string> leads, DateTimeOffset now)
    {
        var removed = 0;
        foreach (var (path, lead, rest) in Files())
        {
            try
            {
                if (rest == Extension && leads.Contains(lead) || now - File.GetLastWriteTimeUtc(path) < Keep) continue;
                File.Delete(path);
                removed++;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        return removed;
    }

    /// <summary>Whether the folder or the file at <paramref name="path"/> is a link, which would take what is read or written here somewhere else.</summary>
    private bool Linked(string path) => FolderLinks.Below(_data, Folder) || IsLink(path);

    /// <summary>Whether what is read, written or changed at <paramref name="path"/> would be another's: by a link, or by a second name the file there has.</summary>
    private bool IsAnothers(string path) => Linked(path) || FolderIdentity.HasOtherNames(path);

    /// <summary>Whether a link stands at <paramref name="path"/> itself, also one that leads nowhere.</summary>
    internal static bool IsLink(string path) => new FileInfo(path) is var file && (file.LinkTarget is not null || file.Exists && file.Attributes.HasFlag(FileAttributes.ReparsePoint));

    /// <summary>The files SicTerm made here, each with its lead and what follows that in its name; none where a link leads there.</summary>
    private List<(string Path, string Lead, string Tail)> Files()
    {
        if (FolderLinks.Below(_data, Folder) || !Directory.Exists(Folder)) return [];
        const int id = 32;
        return [.. Directory.EnumerateFiles(Folder).Select(path => (Path: path, Name: Path.GetFileName(path))).Where(file => file.Name.Length > id && IsLead(file.Name[..id]))
            .Select(file => (file.Path, Lead: file.Name[..id], Tail: file.Name[id..]))
            .Where(file => file.Tail is Extension or Extension + Aside || file.Tail.StartsWith(Extension + ".", StringComparison.Ordinal) && file.Tail.EndsWith(Temporary, StringComparison.Ordinal))];
    }
}
