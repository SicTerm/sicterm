using System.ComponentModel;
using System.Runtime.InteropServices;
using Sic.Core.Shell;

namespace Sic.App;

/// <summary>
/// A copy in several formats at once, with the Win32 calls: HTML for an editor with formatting and Unicode text for any other. Everything is made ready before the
/// clipboard is opened, so it is held only for as long as it takes to hand the formats over, and it is opened and emptied once: a reader never finds one
/// format without the other. Windows owns each block it took; the ones it did not take are freed here.
/// </summary>
internal static partial class ClipboardWrite
{
    private const uint UnicodeText = 13, Moveable = 0x0002;

    /// <summary>With any data in this format, Windows leaves the copy out of the clipboard history and does not send it to other devices.</summary>
    private const string OutOfHistory = "ExcludeClipboardContentFromMonitorProcessing";

    /// <summary>Changes whenever anything is put on the clipboard, by any program.</summary>
    internal static uint Sequence => GetClipboardSequenceNumber();

    /// <summary>
    /// Puts <paramref name="text"/> on the clipboard, with <paramref name="html"/> (a fragment) beside it where there is one; without it when it cannot be given.
    /// Returns false, with the clipboard left as it was, when <paramref name="wanted"/> says so once the clipboard is open. Tried again while another
    /// program holds the clipboard (<see cref="ClipboardRetry"/>); throws when it stayed held or did not take the text.
    /// </summary>
    /// <param name="owner">SicTerm's own window. Without one Windows gives the emptied clipboard no owner, and takes nothing.</param>
    /// <param name="secret">The copy is to stay out of the clipboard history. It then is not made at all unless it can be kept out.</param>
    internal static bool SetFormats(nint owner, string text, string? html, bool secret, Func<bool> wanted)
    {
        ArgumentOutOfRangeException.ThrowIfZero(owner);
        var blocks = new List<Block>();
        try
        {
            if (secret) blocks.Add(Block.Of(Registered(OutOfHistory), [0, 0, 0, 0], needed: true));
            if (html is not null)
            {
                try { blocks.Add(Block.Of(Registered(CfHtml.FormatName), [.. CfHtml.Build(html), 0], needed: false)); }
                catch (Exception exception) when (exception is Win32Exception or OutOfMemoryException) { Diagnostics.Log("clipboard: copied without HTML: " + exception.Message); }
            }
            blocks.Add(Block.Of(UnicodeText, CfHtml.UnicodeText(text), needed: true));
            var written = false;
            var attempt = ClipboardRetry.Run(() => written = Publish(owner, blocks, wanted));
            if (attempt > 1) Diagnostics.Log("clipboard: held by another program; written on try " + attempt);
            return written;
        }
        finally { foreach (var block in blocks) block.Free(); }
    }

    private static bool Publish(nint owner, List<Block> blocks, Func<bool> wanted)
    {
        if (!OpenClipboard(owner)) throw new COMException("The clipboard is in use by another program.", ClipboardRetry.CantOpen);
        try
        {
            // Nobody else can write to it from here on.
            if (!wanted()) return false;
            if (!EmptyClipboard()) throw new Win32Exception(Marshal.GetLastPInvokeError());
            foreach (var block in blocks)
            {
                if (SetClipboardData(block.Format, block.Handle) != 0) { block.Taken(); continue; }
                var failure = new Win32Exception(Marshal.GetLastPInvokeError());
                if (block.Needed) throw failure;
                Diagnostics.Log("clipboard: copied without HTML: " + failure.Message);
            }
            return true;
        }
        finally { CloseClipboard(); }
    }

    private static uint Registered(string name) => RegisterClipboardFormatW(name) is not 0 and var format ? format : throw new Win32Exception(Marshal.GetLastPInvokeError());

    /// <summary>One format's bytes in a block of global memory, SicTerm's own until Windows takes it.</summary>
    private sealed class Block
    {
        private Block(uint format, nint handle, bool needed) => (Format, Handle, Needed) = (format, handle, needed);

        internal uint Format { get; }
        internal nint Handle { get; private set; }
        /// <summary>The copy fails without it.</summary>
        internal bool Needed { get; }

        internal static Block Of(uint format, byte[] bytes, bool needed)
        {
            var handle = GlobalAlloc(Moveable, (nuint)bytes.Length);
            if (handle == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
            var pointer = GlobalLock(handle);
            if (pointer == 0)
            {
                var failure = new Win32Exception(Marshal.GetLastPInvokeError());
                GlobalFree(handle);
                throw failure;
            }
            Marshal.Copy(bytes, 0, pointer, bytes.Length);
            GlobalUnlock(handle);
            return new(format, handle, needed);
        }

        internal void Taken() => Handle = 0;

        internal void Free()
        {
            if (Handle != 0) GlobalFree(Handle);
            Handle = 0;
        }
    }

    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetClipboardData(uint format, nint handle);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)] private static extern uint RegisterClipboardFormatW(string name);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint GlobalLock(nint handle);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GlobalUnlock(nint handle);
    [DllImport("kernel32.dll")] private static extern nint GlobalFree(nint handle);
}
