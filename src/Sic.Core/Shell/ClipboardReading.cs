namespace Sic.Core.Shell;

/// <summary>What a try does once it has the clipboard open, when the owner can no longer change (<see cref="ClipboardReading.Decide"/>).</summary>
public enum ClipboardTry
{
    /// <summary>It reads.</summary>
    Read,
    /// <summary>The owner is not the one the thread was chosen for: it reads nothing, and the owner is asked for again.</summary>
    AskAgain,
    /// <summary>Another thread of this process owns it, and no thread this is read on may read it: it reads nothing, and it is tried again for a moment.</summary>
    Refuse,
    /// <summary>A try of the paste was refused, and the clipboard is no longer the one the paste was asked for: it reads nothing, and the paste ends (<see cref="ClipboardAsk"/>).</summary>
    Changed,
}

/// <summary>
/// One paste's tries. Once one was refused (<see cref="ClipboardTry.Refuse"/>), a later one reads only the clipboard the paste was asked for, never what was copied
/// since. A wait for another program's clipboard does not go by this: there the number changes for good reasons, as when rdpclip.exe hands a text over.
/// </summary>
/// <param name="sequence">
/// Windows' clipboard sequence number as the paste was asked for. Documented to go up whenever the clipboard is emptied, as every copy does first, or its contents change,
/// a promised text made good included. It goes up as well when the owner's window goes, though the text may stay (measured, not documented): nothing is pasted then either,
/// since that cannot be told from a copy.
/// </param>
public sealed class ClipboardAsk(uint sequence)
{
    private bool _refused;

    /// <summary>What the last try did; null when it did not get as far as the clipboard, as while another program has it open.</summary>
    public ClipboardTry? Last { get; private set; }

    /// <summary>A try begins.</summary>
    internal void Begin() => Last = null;

    /// <summary>What this try does (<see cref="ClipboardReading.Decide"/>). To be asked with the clipboard open, so that it cannot change before it is read.</summary>
    /// <param name="now">The clipboard sequence number now.</param>
    public ClipboardTry Decide(bool ownedHere, (uint Process, uint Thread) owner, (uint Process, uint Thread) reader, uint now)
    {
        var decided = ClipboardReading.Decide(ownedHere, owner, reader);
        _refused |= decided == ClipboardTry.Refuse;
        if (_refused && now != sequence) decided = ClipboardTry.Changed;
        Last = decided;
        return decided;
    }
}

/// <summary>
/// Which thread reads the clipboard for a paste, and how long a busy one is tried (docs/decisions/clipboard.md, "Reading the clipboard"). Windows keeps
/// one list per process of the blocks GetClipboardData gave it. A text this process copied itself may be put up as a promise, which its window makes good
/// when somebody reads it, and making it good once more frees the block a reader on another thread was just given: GetClipboardData itself then ran into
/// freed memory, and Windows ended the program (0xC0000374, December 31, 2026). So a clipboard this process owns is read on the window's own thread, where
/// nothing can be made good between the block and its copy. Any other is read on a worker thread, since its owner may take seconds to give it, as
/// rdpclip.exe does in a Remote Desktop session; no promise of this process is out then.
/// </summary>
public static class ClipboardReading
{
    /// <summary>The first wait for a clipboard that could not be read, and the last; each is twice the one before. About five seconds in all.</summary>
    internal static readonly TimeSpan FirstWait = TimeSpan.FromMilliseconds(10), LastWait = TimeSpan.FromMilliseconds(2560);

    /// <summary>
    /// The last wait for a clipboard another thread of this process owns (<see cref="ClipboardTry.Refuse"/>): about 0.6 seconds in all. That one is held until something
    /// else is copied or its window closes, so a longer wait would mostly make the paste late, after what was typed meanwhile.
    /// </summary>
    internal static readonly TimeSpan LastRefusedWait = TimeSpan.FromMilliseconds(320);

    /// <summary>What is said of a clipboard that could not be read.</summary>
    /// <param name="last">What the last try did (<see cref="ClipboardAsk.Last"/>).</param>
    public static string Unread(ClipboardTry? last) => last switch
    {
        ClipboardTry.Changed => "The clipboard changed before it could be read. Nothing was pasted.",
        ClipboardTry.Refuse => "The clipboard is in use by another part of SicTerm.",
        _ => "The clipboard is in use by another program."
    };

    /// <summary>
    /// What a try does with the clipboard it has open. What this process owns is read only on the very thread whose window owns it, since that is the one
    /// that makes its promises good: read on any other, the block could be freed while it is read.
    /// </summary>
    /// <param name="ownedHere">Whether the try was told that this process owns it, and so runs on the window's thread.</param>
    /// <param name="owner">The process and the native thread of the window that owns it; zeros when none does.</param>
    /// <param name="reader">The process and the native thread of the try.</param>
    public static ClipboardTry Decide(bool ownedHere, (uint Process, uint Thread) owner, (uint Process, uint Thread) reader) =>
        (owner.Process == reader.Process) != ownedHere ? ClipboardTry.AskAgain
        : ownedHere && owner.Thread != reader.Thread ? ClipboardTry.Refuse
        : ClipboardTry.Read;

    /// <summary>
    /// Reads the clipboard; null when it could not be for about five seconds, is still refused after about 0.6, or changed after it was refused. To be called on the window's thread, which is never held up by the waits:
    /// the program that has the clipboard open may be waiting for that very thread to give it a text. Throws on a thread with no synchronization context,
    /// which could not be come back to: what this process owns would then be read on a worker thread.
    /// </summary>
    /// <param name="ownedHere">Whether this process owns the clipboard now.</param>
    /// <param name="read">
    /// Opens the clipboard once and reads it, told whether this process is to own it. Null when another program has it open, or when with it open, so that it
    /// can no longer change hands, the owner is not the one it was told of. Null as well while a read on the same thread is not done.
    /// </param>
    /// <param name="wait">Task.Delay by default.</param>
    /// <param name="ask">The paste's own, which <paramref name="read"/> has decide. Without one no try counts as refused.</param>
    public static async Task<T?> RunAsync<T>(Func<bool> ownedHere, Func<bool, T?> read, Func<TimeSpan, Task>? wait = null, ClipboardAsk? ask = null) where T : class
    {
        ArgumentNullException.ThrowIfNull(ownedHere);
        ArgumentNullException.ThrowIfNull(read);
        if (SynchronizationContext.Current is null) throw new InvalidOperationException("The clipboard is to be read from the window's thread.");
        // Not within the key press that asked for it: a text made good on this thread may run a message loop of its own.
        await Task.Yield();
        for (var next = FirstWait; ; next *= 2)
        {
            ask?.Begin();
            var content = ownedHere() ? read(true) : await Task.Run(() => read(false));
            if (content is not null || ask?.Last == ClipboardTry.Changed || next > (ask?.Last == ClipboardTry.Refuse ? LastRefusedWait : LastWait)) return content;
            await (wait ?? Task.Delay)(next);
        }
    }
}
