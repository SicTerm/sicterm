using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Sic.Core.Bridges;

/// <summary>The system's calls <see cref="UnixFolders"/> is made of. Each names a folder by an open one and its name there, and follows no link.</summary>
internal interface IFolderCalls
{
    /// <summary>The folder opened, or null with the errno. Without <paramref name="parent"/>, <paramref name="name"/> is a full path.</summary>
    (SafeFileHandle? Folder, int Error) Open(SafeFileHandle? parent, string name);

    /// <summary>Makes a folder for this user alone (0700, of which the process's mask can only take away); 0, or the errno.</summary>
    int Make(SafeFileHandle parent, string name);

    /// <summary>What the open folder is.</summary>
    UnixEntry Look(SafeFileHandle folder);

    /// <summary>Closes the open folder to everyone but this user (0700); false when that could not be done.</summary>
    bool Close(SafeFileHandle folder);

    /// <summary>As <see cref="Open"/>, but only taking hold of the folder, for which its mode need not let it be read: enough to look at it, and to open it as <c>.</c> of itself.</summary>
    (SafeFileHandle? Folder, int Error) Hold(SafeFileHandle parent, string name);

    /// <summary>Lets this user alone into the folder held (0700), and changes no other; false when that could not be done.</summary>
    bool Unlock(SafeFileHandle held);
}

/// <summary>
/// The one way to a folder of SicTerm's own on a Linux host: step by step from the folder it is under, no link followed, and each step checked as it
/// is opened, so nothing put in a folder's place in between is taken for it. What is missing is made for the user alone, whatever the process's mask
/// and whichever of SicTerm's folders is asked for first.
/// </summary>
internal static class UnixFolders
{
    private const int Exists = 17, NoFolder = 20, Loop = 40;

    /// <param name="create">Makes what is missing below the base.</param>
    /// <exception cref="BridgeRefusedException">A step is not there, or not private to the user.</exception>
    public static SafeFileHandle Open(IFolderCalls calls, UnixSocketFolder place, bool create, uint user, Lazy<uint?>? privateGroup)
    {
        var path = place.Base;
        var current = Step(calls, null, path, path, place.RuntimeFolder, user, privateGroup);
        try
        {
            foreach (var (name, own) in place.Below)
            {
                path += (path == "/" ? "" : "/") + name;
                if (create) Make(calls, current, name, path);
                var state = place.IsState(name);
                var next = Step(calls, current, name, path, own, user, privateGroup, closes: state);
                current.Dispose();
                current = next;
                if (state) CloseLeftOpen(calls, current, path, user);
            }
            return current;
        }
        catch { current.Dispose(); throw; }
    }

    /// <summary>Makes a folder in an open one; one that is there stays as it is.</summary>
    public static void Make(IFolderCalls calls, SafeFileHandle parent, string name, string path)
    {
        if (calls.Make(parent, name) is not (0 or Exists) and var error) throw Failed("make " + path, error);
    }

    /// <summary>Opens one folder and checks it.</summary>
    /// <param name="own">It is SicTerm's own, and closed to everyone else.</param>
    /// <param name="closes">One that others could only read is closed to them first (<see cref="UnixSocketPaths.CanClose"/>).</param>
    public static SafeFileHandle Step(IFolderCalls calls, SafeFileHandle? parent, string name, string path, bool own, uint user, Lazy<uint?>? privateGroup = null, bool closes = false)
    {
        var (opened, error) = calls.Open(parent, name);
        if (opened is null) throw NotOpened(path, error);
        var entry = calls.Look(opened);
        if (closes && UnixSocketPaths.CanClose(entry, user) && calls.Close(opened)) entry = calls.Look(opened);
        if (UnixSocketPaths.Unsafe(path, entry, user, own, required: true, privateGroup) is not { } wrong) return opened;
        opened.Dispose();
        throw new BridgeRefusedException(BridgeReason.UnsafeSocket, wrong);
    }

    /// <summary>
    /// Opens a folder that a sub-agent may have written in and changed the mode of. That its owner may not enter it is put right, on the very folder
    /// that was looked at. Others are kept out by the folder it is in.
    /// </summary>
    /// <exception cref="BridgeRefusedException">It is not there, no folder of this user's, or a link.</exception>
    public static SafeFileHandle Enter(IFolderCalls calls, SafeFileHandle parent, string name, string path, uint user)
    {
        const int Owner = 0x1C0 /* 0700 */;
        var (found, error) = calls.Hold(parent, name);
        using var held = found ?? throw NotOpened(path, error);
        var entry = calls.Look(held);
        if (entry.Kind != UnixEntryKind.Folder) throw NotOpened(path, NoFolder);
        if (entry.Uid != user) throw new BridgeRefusedException(BridgeReason.UnsafeSocket, path + " belongs to user " + entry.Uid + ".");
        if ((entry.Mode & Owner) != Owner && !calls.Unlock(held)) throw new BridgeRefusedException(BridgeReason.UnsafeSocket, path + " is closed to its own user.");
        var (opened, again) = calls.Open(held, ".");
        return opened ?? throw NotOpened(path, again);
    }

    private static BridgeRefusedException NotOpened(string path, int error) =>
        error is Loop or NoFolder ? new(BridgeReason.UnsafeSocket, path + " is a link, or not a folder.") : Failed("open " + path, error);

    /// <summary>Closes those of the state folder's own that were made without a mode. One that is not there, or cannot be trusted, is for whoever asks for it to be told of.</summary>
    private static void CloseLeftOpen(IFolderCalls calls, SafeFileHandle state, string path, uint user)
    {
        foreach (var name in UnixSocketPaths.OnceLeftOpen)
            try { Step(calls, state, name, path + "/" + name, own: true, user, closes: true).Dispose(); }
            catch (BridgeRefusedException) { }
    }

    public static BridgeRefusedException Failed(string what, int error) => new(BridgeReason.UnsafeSocket, "Could not " + what + ": " + Marshal.GetPInvokeErrorMessage(error) + ".");
}
