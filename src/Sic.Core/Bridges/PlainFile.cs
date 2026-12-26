using System.Text;

namespace Sic.Core.Bridges;

/// <summary>What <see cref="PlainFile"/> asks of its system; <see cref="LinuxNative.PlainFiles"/> is the real one.</summary>
internal interface IPlainFiles
{
    /// <summary>What a path leads to, links followed.</summary>
    UnixEntryKind Look(string path);

    /// <summary>Opens what a path leads to for reading, waiting for nobody at its other end, and says what was opened; null when it could not be.</summary>
    (Stream Content, UnixEntryKind Kind)? Open(string path);
}

/// <summary>
/// The start of a file SicTerm did not write, to be read for what it is. Only a regular file is: a pipe has a reader wait for a writer who may
/// never come, a device answers without end, and either may act on being opened. What is there can change between the look and the open, so what
/// was opened is looked at too; and no more is read than was asked for, however long the file is or becomes.
/// </summary>
internal static class PlainFile
{
    /// <summary>The first <paramref name="most"/> bytes, or all there are; null for anything that is not a regular file, or cannot be read.</summary>
    public static byte[]? Start(IPlainFiles files, string path, int most)
    {
        try
        {
            using var content = Open(files, path);
            if (content is null) return null;
            var start = new byte[most];
            var read = content.ReadAtLeast(start, most, throwOnEndOfStream: false);
            return read == most ? start : start[..read];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The file, opened, for one read in more than one place; null as for <see cref="Start"/>.</summary>
    /// <exception cref="IOException">It could not be opened.</exception>
    public static Stream? Open(IPlainFiles files, string path)
    {
        if (files.Look(path) != UnixEntryKind.File || files.Open(path) is not { } opened) return null;
        if (opened.Kind == UnixEntryKind.File) return opened.Content;
        opened.Content.Dispose();
        return null;
    }

    /// <summary>The whole text of a file of at most <paramref name="most"/> bytes; null for a longer one too.</summary>
    public static string? Text(IPlainFiles files, string path, int most)
    {
        if (Start(files, path, most + 1) is not { } bytes || bytes.Length > most) return null;
        var text = bytes.AsSpan();
        return Encoding.UTF8.GetString(text.StartsWith(Encoding.UTF8.Preamble) ? text[Encoding.UTF8.Preamble.Length..] : text);
    }

    /// <summary>Whether a file begins as a Windows program does, whatever it is named: WSL would run it, on Windows.</summary>
    public static bool IsWindowsProgram(IPlainFiles files, string path) => Start(files, path, 2) is [(byte)'M', (byte)'Z'];
}
