using System.Runtime.InteropServices;

namespace Sic.Core.Bridges;

/// <summary>The calls a <see cref="LaunchGroup"/> makes, each on a folder that is open, never on a path taken twice.</summary>
internal interface IGroupFiles
{
    /// <summary>Opens a folder, its own link not followed; null when it cannot.</summary>
    SafeHandle? OpenFolder(string path);

    /// <summary>As <see cref="OpenFolder(string)"/>, by a name in an open one.</summary>
    SafeHandle? OpenFolder(SafeHandle parent, string name);

    /// <summary>Makes a folder for this user alone (0700); false when it cannot, one of that name being there among the reasons.</summary>
    bool MakeFolder(SafeHandle parent, string name);

    /// <summary>What a name in an open folder is, or the folder itself without one, and its inode.</summary>
    (UnixEntry Entry, ulong Inode) Look(SafeHandle folder, string? name = null);

    bool Write(SafeHandle folder, string file, string text);

    /// <summary>A file's text; null when it, or the group it was of, is gone, and empty when it cannot be read.</summary>
    string? Read(SafeHandle folder, string file);

    /// <summary>Removes an empty folder; the kernel keeps one that is not.</summary>
    void RemoveFolder(SafeHandle parent, string name);
}

/// <summary>
/// A control group of one launch's own, below the one the supervisor is in, where the user may make one (a cgroup v2 hierarchy delegated to
/// them). What is in it stays in it, however it leaves its parent or session, and goes at one word, which is why it must be this launch's
/// and nobody else's: it is made here or there is none. A group that is there already is never taken, and the one that was made is held
/// open and used through that alone. Nothing is asked of the system that it does not allow already; without a group, the process tree is
/// what is ended.
/// </summary>
internal sealed class LaunchGroup : IDisposable
{
    private readonly IGroupFiles _files;
    private readonly SafeHandle _parent, _folder;
    private readonly string _name;

    private LaunchGroup(IGroupFiles files, SafeHandle parent, SafeHandle folder, string name) => (_files, _parent, _folder, _name) = (files, parent, folder, name);

    public static string NameOf(string launch) => "sicterm-" + launch;

    /// <param name="parent">The supervisor's own group.</param>
    public static LaunchGroup? TryCreate(IGroupFiles files, string parent, string launch, uint user)
    {
        if (files.OpenFolder(parent) is not { } above) return null;
        var name = NameOf(launch);
        if (!files.MakeFolder(above, name)) { above.Dispose(); return null; }
        if (files.OpenFolder(above, name) is not { } folder) { above.Dispose(); return null; }
        var group = new LaunchGroup(files, above, folder, name);
        var entry = files.Look(folder).Entry;
        if (entry.Kind == UnixEntryKind.Folder && entry.Uid == user && (entry.Mode & 0x3F) == 0)
        {
            if (files.Look(folder, "cgroup.kill").Entry.Kind == UnixEntryKind.File && files.Read(folder, "cgroup.events") is { Length: > 0 } events && events.Split('\n').Contains("populated 0")) return group;
            // Made here, and of no use: a kernel before 5.14 has no cgroup.kill.
            group.Remove();
        }
        group.Dispose();
        return null;
    }

    /// <summary>Moves a process in, before it has started any other; false where that is not allowed.</summary>
    public bool TryAdd(int pid) => _files.Write(_folder, "cgroup.procs", pid.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public void Kill() => _files.Write(_folder, "cgroup.kill", "1");

    /// <summary>Whether nothing is left in it. One that is gone was empty, or it could not have been removed.</summary>
    public bool IsEmpty => _files.Read(_folder, "cgroup.events") is not { } events || events.Split('\n').Contains("populated 0");

    /// <summary>Removes the group, if its name is still its own.</summary>
    public void Remove()
    {
        if (_files.Look(_folder).Inode is var own && own != 0 && _files.Look(_parent, _name) is { Entry.Kind: UnixEntryKind.Folder } named && named.Inode == own) _files.RemoveFolder(_parent, _name);
    }

    public void Dispose() { _folder.Dispose(); _parent.Dispose(); }
}
