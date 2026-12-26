using System.Text;
using Sic.Core.Teams;

namespace Sic.Core.Bridges;

/// <summary>What is in a folder: its name, when it was last written, and whether it is a folder itself, or a link. A link is neither followed nor a folder.</summary>
internal readonly record struct PrivateEntry(string Name, DateTimeOffset Written, bool IsFolder, bool IsLink = false);

/// <summary>
/// An open folder of SicTerm's own, for this user alone. Everything in it is reached from the open folder and never by a path from the root, and
/// no link is followed, so nothing put in a folder's place in between is taken for it.
/// </summary>
internal interface IPrivateFolder : IDisposable
{
    /// <summary>A folder in it, made for this user alone when it is not there and <paramref name="create"/> says so.</summary>
    /// <exception cref="IOException">It is not there, or is a link, another user's or open to others.</exception>
    IPrivateFolder Open(string name, bool create);

    /// <summary>
    /// A folder in it that a sub-agent may have written in, whatever mode that was left with: the user's own and no link, or it is not opened.
    /// Only the names in it can be told; nothing of it is to be trusted.
    /// </summary>
    /// <exception cref="IOException">It is not there, or is a link, a file or another user's.</exception>
    IPrivateFolder Enter(string name, bool create);

    /// <summary>Writes a file that must not be there yet, for this user alone.</summary>
    /// <exception cref="IOException">Something of that name is there, or it could not be written.</exception>
    void Create(string name, ReadOnlySpan<byte> content);

    /// <summary>Has a file of that name hold this, for this user alone: one that does stays as it is, and any other gives way to a whole new one in one step.</summary>
    /// <exception cref="IOException">It could not be written.</exception>
    void Keep(string name, ReadOnlySpan<byte> content);

    /// <summary>
    /// Has a link of that name lead to <paramref name="target"/>: one that does stays, and a file, another link or an empty folder gives way to a new one.
    /// The link is never followed.
    /// </summary>
    /// <exception cref="IOException">A folder with something in it is there, or it could not be made.</exception>
    void Link(string name, string target);

    IReadOnlyList<PrivateEntry> List();

    /// <summary>Removes a file or a link itself.</summary>
    void Remove(string name);

    /// <summary>Removes a folder in it that is empty; one that is not stays.</summary>
    void RemoveFolder(string name);

    /// <summary>Moves what is there, a link itself, into another open folder.</summary>
    /// <exception cref="IOException">It could not be moved.</exception>
    void MoveTo(IPrivateFolder to, string name, string newName);
}

/// <summary>
/// The briefs of sub-agents on a Linux host (<see cref="TaskFiles"/>): <c>~/.local/state/sicterm/briefs/&lt;pane&gt;/in/</c>, one for each
/// sub-agent's pane, with the mark SicTerm knows its own by. They outlive a restart, so a resumed sub-agent finds its task, and go after
/// <see cref="TaskFiles.Keep"/>. The sub-agent reads <c>in</c> and cannot write there. The pane's folder around it is one that Codex's may write in
/// (<see cref="CodexConfinement"/>), so nothing in it but <c>in</c> is ever opened as SicTerm's or read, and all of it goes with the briefs.
/// Codex is given the path of its briefs through a link, <c>~/.local/state/sicterm/tasks/&lt;pane&gt;</c>, for the reason said there. SicTerm makes it and takes it
/// out, and never goes by it itself.
/// </summary>
internal static class LinuxTaskFiles
{
    public const string Marker = TaskFiles.Marker;

    /// <summary>The folder in a pane's own that its briefs are in.</summary>
    public const string Inside = "in";

    /// <summary>The most times a pane's folder is gone through in one clean-up, one for each folder within a folder; what is left then goes in the next.</summary>
    internal const int MostRounds = 4096;

    /// <summary>Whether <paramref name="pane"/> is a pane's id as SicTerm makes one.</summary>
    public static bool IsPane(string? pane) => BridgeProtocol.IsHex(pane, 32);

    /// <summary>The folder of a pane's briefs, below <paramref name="briefs"/>, the folder the panes' are in.</summary>
    public static string FolderOf(string briefs, string pane) => briefs + "/" + pane + "/" + Inside;

    /// <summary>Where a pane's link leads, from the folder the links are in.</summary>
    internal static string TargetOf(string pane) => "../" + FolderOf(HostWork.BriefsFolder, pane);

    /// <summary>The path of a brief as its sub-agent is given it, below SicTerm's state folder: through the pane's link when it is <paramref name="linked"/>.</summary>
    public static string PathOf(string pane, string name, bool linked) => (linked ? HostWork.TasksFolder + "/" + pane : FolderOf(HostWork.BriefsFolder, pane)) + "/" + name;

    /// <summary>The folder the panes' are in, of one that <see cref="FolderOf"/> gives; null when it is no such folder.</summary>
    public static string? RootOf(string folder)
    {
        var parts = folder.Split('/');
        return parts is [.., HostWork.BriefsFolder, var pane, Inside] && IsPane(pane) ? string.Join('/', parts[..^2]) : null;
    }

    private static bool IsName(string name) => name.Length is > 3 and <= 200 && name.EndsWith(".md", StringComparison.Ordinal) && name[..^3].All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');

    /// <summary>Writes a brief in its pane's folder; its path as <see cref="PathOf"/> has it.</summary>
    /// <param name="links">The folder the panes' links are in, for a brief that is <see cref="BriefAsk.Linked"/>.</param>
    public static string Write(IPrivateFolder root, BriefAsk brief, IPrivateFolder? links = null)
    {
        if (!IsPane(brief.Pane) || !IsName(brief.Name)) throw new InvalidDataException("Not a brief of SicTerm's.");
        using var pane = root.Enter(brief.Pane, create: true);
        using var folder = pane.Open(Inside, create: true);
        // Marked first, so that a folder whose brief was never written is known for SicTerm's own, and goes with its age.
        if (!folder.List().Any(entry => entry.Name == Marker)) folder.Create(Marker, []);
        // Once its pane's folder is there, without which a link is a leftover, and before the brief, which without it could not be found.
        links?.Link(brief.Pane, TargetOf(brief.Pane));
        folder.Create(brief.Name, Encoding.UTF8.GetBytes(brief.Text));
        return PathOf(brief.Pane, brief.Name, links is not null);
    }

    /// <summary>Whether a file of that name is among a pane's briefs.</summary>
    public static bool Has(IPrivateFolder root, string pane, string name)
    {
        using var around = root.Enter(pane, create: false);
        using var folder = around.Open(Inside, create: false);
        return folder.List().Any(entry => entry.Name == name);
    }

    /// <summary>Removes the briefs of a pane that never ran, with its link and what else is in its folder. One whose briefs have no mark of SicTerm's, or anything else among them, is left.</summary>
    public static void Drop(IPrivateFolder root, IPrivateFolder? links, string pane)
    {
        if (!IsPane(pane)) return;
        if (IsThere()) Empty(root, pane, _ => true);
        if (links is not null && !IsThere() && links.List().Any(entry => entry.IsLink && entry.Name == pane)) links.Remove(pane);

        bool IsThere() => root.List().Any(entry => entry.IsFolder && entry.Name == pane);
    }

    /// <summary>Removes the briefs older than <see cref="TaskFiles.Keep"/> of every pane but the <paramref name="active"/> ones, the folders left empty, and the links that lead to none.</summary>
    public static void Prune(IPrivateFolder root, IPrivateFolder? links, IReadOnlySet<string> active, DateTimeOffset now)
    {
        foreach (var entry in root.List())
        {
            if (!entry.IsFolder || !IsPane(entry.Name) || active.Contains(entry.Name)) continue;
            try { Empty(root, entry.Name, file => now - file.Written >= TaskFiles.Keep); }
            catch (IOException) { }
        }
        if (links is null) return;
        // The links first: one made meanwhile has its pane's folder already, and that is then seen too.
        var made = links.List().Where(entry => entry.IsLink).ToList();
        var panes = root.List().Where(entry => entry.IsFolder).Select(entry => entry.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var link in made)
        {
            // One whose making was cut short may be another's just being made.
            var leftover = IsPane(link.Name) ? !panes.Contains(link.Name) : IsCutShort(link.Name) && now - link.Written >= TaskFiles.Keep;
            try { if (leftover) links.Remove(link.Name); }
            catch (IOException) { }
        }
    }

    /// <summary>Whether it is the name a pane's link has while it is made: <c>&lt;pane&gt;.&lt;32 hex digits&gt;.tmp</c> (<see cref="IPrivateFolder.Link"/>).</summary>
    private static bool IsCutShort(string name) => name.Split('.') is [var pane, var made, "tmp"] && IsPane(pane) && made.Length == 32 && made.All(char.IsAsciiHexDigitLower);

    private static void Empty(IPrivateFolder root, string pane, Func<PrivateEntry, bool> goes)
    {
        using (var around = root.Enter(pane, create: false))
        {
            if (!around.List().Any(entry => entry.IsFolder && entry.Name == Inside)) return;
            using (var folder = around.Open(Inside, create: false))
            {
                var entries = folder.List();
                if (!entries.Any(entry => entry.Name == Marker)) return;
                foreach (var entry in entries) if (!entry.IsFolder && IsName(entry.Name) && goes(entry)) folder.Remove(entry.Name);
                // A mark that is new is of a folder just made, whose brief is about to be written.
                if (folder.List().Any(entry => entry.Name != Marker || !goes(entry))) return;
                // The mark goes last, so that what could not be cleared now is still known for SicTerm's own the next time.
                if (!Clear(around)) return;
                folder.Remove(Marker);
            }
            around.RemoveFolder(Inside);
        }
        root.RemoveFolder(pane);
    }

    /// <summary>
    /// Removes all that is beside the briefs in a pane's folder: whatever a sub-agent left there, by its name alone. A link goes itself, and is not
    /// followed. A folder's own folders are moved up beside it before it goes, so however deep they are, three are open at most and no path is long.
    /// </summary>
    /// <returns>Whether nothing is left there.</returns>
    private static bool Clear(IPrivateFolder around)
    {
        List<PrivateEntry> Beside() => [.. around.List().Where(entry => entry.Name != Inside)];
        var left = Beside();
        for (var round = 0; left.Count > 0 && round < MostRounds; round++)
        {
            foreach (var entry in left)
            {
                if (!entry.IsFolder) { around.Remove(entry.Name); continue; }
                using (var folder = around.Enter(entry.Name, create: false))
                    foreach (var inner in folder.List())
                    {
                        if (!inner.IsFolder) { folder.Remove(inner.Name); continue; }
                        // Entered first: only a folder its owner can write in can be moved.
                        folder.Enter(inner.Name, create: false).Dispose();
                        folder.MoveTo(around, inner.Name, Guid.NewGuid().ToString("N"));
                    }
                around.RemoveFolder(entry.Name);
            }
            var before = left.Select(entry => entry.Name).ToHashSet(StringComparer.Ordinal);
            left = Beside();
            // One that does not go is not tried for ever.
            if (left.Count > 0 && before.SetEquals(left.Select(entry => entry.Name))) return false;
        }
        return left.Count == 0;
    }
}
