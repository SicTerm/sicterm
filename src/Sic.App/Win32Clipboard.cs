using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Sic.Core.Shell;

namespace Sic.App;

/// <summary>
/// The clipboard read with the Win32 calls, for a paste (docs/decisions/clipboard.md, "Reading the clipboard"). Until October 21,
/// 2026 the WinRT view (Clipboard.GetContent) read it, and in a Remote Desktop session text copied on the local PC pasted nothing
/// until some other program had fetched it first: that view answers a clipboard it cannot open with no formats and no error, where
/// these calls fail and can be retried, and Notepad, PowerShell and conhost paste the same clipboard through them. Windows Terminal
/// made the same change for the same reports (its PR #15360). Opened with a retry, since another program may hold the clipboard
/// for a moment (rdpclip.exe fetching from the client, a clipboard viewer reading), and read off the UI thread, since text owned
/// by rdpclip is rendered by a round trip to the client. What SicTerm copied itself is read on the UI thread, which is the one that
/// renders it: on any other, Windows can free the text while it is read (<see cref="ClipboardReading"/>).
/// </summary>
internal static class Win32Clipboard
{
    /// <summary>What a paste takes from the clipboard: the files copied in Explorer, as their paths, or else the text.</summary>
    internal sealed record Content(string? Text, IReadOnlyList<string> Files);

    private const uint UnicodeText = 13, FileDrop = 15, FileCount = 0xFFFFFFFF;

    /// <summary>
    /// The clipboard's files or text. To be called on the UI thread; read there or on a worker thread, as <see cref="ClipboardReading"/>
    /// says. Throws when another program held the clipboard for about five seconds or another thread of SicTerm for about 0.6, when the clipboard changed after that thread was found to own it, and at once on any thread but the UI thread: the wait for a busy clipboard
    /// would not come back to it, and what SicTerm copied would be read on a worker thread.
    /// </summary>
    internal static async Task<Content> ReadAsync()
    {
        if (DispatcherQueue.GetForCurrentThread() is null || SynchronizationContext.Current is null)
        {
            Diagnostics.Log("Paste: the clipboard was asked for off the UI thread, and was not read.");
            throw new InvalidOperationException("The clipboard is to be read from the UI thread.");
        }
        // Before anything is waited for: the clipboard the paste was asked for, and whose it was. Neither needs it open.
        var ask = new ClipboardAsk(ClipboardWrite.Sequence, Owner, ((uint)Environment.ProcessId, GetCurrentThreadId()));
        if (await ClipboardReading.RunAsync(static () => OwnedHere, ours => Read(ours, ask), ask: ask) is { } content) return content;
        Diagnostics.Log(ask.Last switch
        {
            ClipboardTry.Changed => "Paste: not read, since the clipboard changed after another thread of SicTerm owned it.",
            ClipboardTry.Refuse => "Paste: not read, since another thread of SicTerm owns the clipboard.",
            _ => "Paste: the clipboard stayed open in another program for five seconds."
        });
        throw new InvalidOperationException(ClipboardReading.Unread(ask.Last));
    }

    /// <summary>The process and the native thread of the window that put up what is on the clipboard; zeros when there is none.</summary>
    private static (uint Process, uint Thread) Owner =>
        GetClipboardOwner() is not 0 and var owner && GetWindowThreadProcessId(owner, out var process) is not 0 and var thread ? (process, thread) : default;

    /// <summary>Whether what is on the clipboard was put there by this process, by a window of its own.</summary>
    private static bool OwnedHere => Owner.Process == (uint)Environment.ProcessId;

    /// <summary>This thread is within <see cref="Read"/>.</summary>
    [ThreadStatic] private static bool _reading;

    /// <summary>One try; null when another program has the clipboard open, the owner has changed, this thread is reading it already, or the try was refused or came too late (<see cref="ClipboardAsk"/>).</summary>
    private static Content? Read(bool ownedHere, ClipboardAsk ask)
    {
        // A text made good on this thread may run a message loop, and another paste in it. Windows opens the clipboard once more for the thread that has it open,
        // and does not count: the inner read's close would take it from the outer one.
        if (_reading) return null;
        _reading = true;
        try
        {
            if (!OpenClipboard(0)) { ask.NotOpened(ClipboardWrite.Sequence); return null; }
            try
            {
                // Nobody can take it over from here on.
                if (ask.Decide(ownedHere, Owner, ((uint)Environment.ProcessId, GetCurrentThreadId()), ClipboardWrite.Sequence) != ClipboardTry.Read) return null;
                // Both are copied out before the clipboard is closed: a handle from GetClipboardData is the clipboard's own.
                var files = ReadFiles();
                return files.Count > 0 ? new Content(null, files) : new Content(ReadText(), []);
            }
            finally { CloseClipboard(); }
        }
        finally { _reading = false; }
    }

    /// <summary>CF_UNICODETEXT, which Windows also makes from an ANSI or OEM text the owner put up. Null when there is none.</summary>
    private static string? ReadText()
    {
        var handle = GetClipboardData(UnicodeText);
        if (handle == 0) return null;
        var pointer = GlobalLock(handle);
        if (pointer == 0) return null;
        try
        {
            // Read to the handle's size, then to the first null: the owner may have given no terminator, or a shorter text.
            var text = Marshal.PtrToStringUni(pointer, (int)Math.Min(GlobalSize(handle) / 2, (nuint)int.MaxValue));
            var end = text.IndexOf('\0');
            return end < 0 ? text : text[..end];
        }
        finally { GlobalUnlock(handle); }
    }

    /// <summary>CF_HDROP, what Explorer's Copy puts up: each file's path, in order.</summary>
    private static List<string> ReadFiles()
    {
        var files = new List<string>();
        var handle = GetClipboardData(FileDrop);
        if (handle == 0) return files;
        var count = DragQueryFileW(handle, FileCount, null, 0);
        for (var index = 0u; index < count; index++)
        {
            var length = DragQueryFileW(handle, index, null, 0);
            if (length == 0) continue;
            var buffer = new char[length + 1];
            var copied = DragQueryFileW(handle, index, buffer, length + 1);
            if (copied > 0) files.Add(new string(buffer, 0, (int)copied));
        }
        return files;
    }

    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern nint GetClipboardData(uint format);
    [DllImport("user32.dll")] private static extern nint GetClipboardOwner();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint handle);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GlobalUnlock(nint handle);
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(nint handle);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern uint DragQueryFileW(nint drop, uint index, [Out] char[]? name, uint capacity);
}
