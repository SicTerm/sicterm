using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Sic.Core.Sessions;

namespace Sic.Core.Teams;

/// <summary>
/// The wakes SicTerm sent into a conversation on the user's click, by which the words of a click in its transcript are believed (<see cref="AgyTurn.Read(string, Func{string, DateTimeOffset?})"/>). A file for
/// each conversation and not each pane, as the transcript outlasts the pane's launch and SicTerm's own; beside the waiting commands' files (<see cref="StandbyFiles"/>), which an agent's sandbox may read and not write.
/// It holds records of one length: a mark, the wake's id, when the user clicked and a line's end. A record is written as pending, and marked as sent once the wake is (<see cref="WakeIssue"/>). What is pending,
/// cut short or anything else counts for nothing, so whatever ends SicTerm in between leaves no id that was not sent. The waiting command goes by it too, and hands on no click that does not count.
/// </summary>
public static class IssuedWakes
{
    internal const string Extension = ".wakes";
    internal const byte Pending = (byte)'?', Sent = (byte)'+';

    /// <summary>The length of a record, and how many are read, the newest.</summary>
    internal const int Record = 31, MostRead = 4096;

    /// <summary>How long a file is kept after its last wake. Without it a click in that conversation counts no more, and a stop before it stands until the user writes.</summary>
    internal static readonly TimeSpan Keep = TimeSpan.FromDays(90);

    /// <summary>Named by a hash: the conversation's id is the agent's word.</summary>
    internal static string PathOf(string dataDirectory, string conversation) =>
        Path.Combine(StandbyFiles.Folder(dataDirectory), Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(conversation.ToLowerInvariant()))) + Extension);

    /// <summary>
    /// Begins to send <paramref name="wake"/> into <paramref name="conversation"/>. Until it is disposed nobody else writes that conversation's file, or deletes it: panes, and other SicTerms, may be in the same one.
    /// Null when it cannot be noted.
    /// </summary>
    internal static WakeIssue? Begin(string dataDirectory, string conversation, WakeMessage wake, DateTimeOffset? at = null)
    {
        var path = PathOf(dataDirectory, conversation);
        for (var tries = 0; ; tries++)
            try { return Linked(dataDirectory, path) ? null : WakeIssue.Open(path, wake.Id, at ?? DateTimeOffset.UtcNow); }
            catch (IOException) when (tries < 20) { Thread.Sleep(5); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Tells when the user clicked for the wake of an id that was sent into <paramref name="conversation"/>; null for an id of no such wake. The file is read once, when first asked: after the transcript that shows the wake.</summary>
    public static Func<string, DateTimeOffset?> In(string dataDirectory, string conversation)
    {
        Dictionary<string, DateTimeOffset>? sent = null;
        return id => (sent ??= Read(dataDirectory, PathOf(dataDirectory, conversation)) ?? []).TryGetValue(id, out var at) ? at : null;
    }

    /// <summary>Whether the wake <paramref name="id"/> was sent into <paramref name="conversation"/>, as its file is now. Null when that cannot be read, which says neither.</summary>
    internal static bool? IsSent(string dataDirectory, string conversation, string id) => Read(dataDirectory, PathOf(dataDirectory, conversation))?.ContainsKey(id);

    /// <summary>Null when it cannot be read, or not be told to be no link. A file that is not there holds none.</summary>
    private static Dictionary<string, DateTimeOffset>? Read(string dataDirectory, string path)
    {
        var sent = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        try
        {
            if (Linked(dataDirectory, path)) return null;
            using var file = StandbyFiles.Open(path);
            var whole = file.Length / Record;
            var records = new byte[Math.Min(whole, MostRead) * Record];
            file.Seek(whole * Record - records.Length, SeekOrigin.Begin);
            var read = file.ReadAtLeast(records, records.Length, throwOnEndOfStream: false);
            for (var at = 0; at + Record <= read; at += Record)
                if (SentIn(records.AsSpan(at, Record)) is var (id, when)) sent[id] = when;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
        return sent;
    }

    private const int IdLength = 17, TimeLength = 12;

    /// <summary>A record of the wake <paramref name="id"/> as pending: the time in milliseconds, as so many digits of base 16.</summary>
    internal static byte[] Note(string id, DateTimeOffset at) => [Pending, .. Encoding.ASCII.GetBytes(id + at.ToUnixTimeMilliseconds().ToString("x12", CultureInfo.InvariantCulture)), (byte)'\n'];

    /// <summary>The wake in a record of one that was sent, and when the user clicked; null for any other.</summary>
    internal static (string Id, DateTimeOffset At)? SentIn(ReadOnlySpan<byte> record)
    {
        if (record.Length != Record || record[0] != Sent || record[^1] != (byte)'\n') return null;
        var id = Encoding.ASCII.GetString(record.Slice(1, IdLength));
        return WakeMessage.IsId(id) && long.TryParse(record.Slice(1 + IdLength, TimeLength), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var time)
            && SqliteHistory.FromUnixMilliseconds(time) is { } at ? (id, at) : null;
    }

    /// <summary>Deletes the files whose last wake is long ago, and nothing that is not named as one. Each is looked at while nobody else may write it, so none goes with a wake just noted.</summary>
    internal static void Prune(string dataDirectory)
    {
        foreach (var path in Directory.EnumerateFiles(StandbyFiles.Folder(dataDirectory), "*" + Extension).Where(path => IsName(Path.GetFileName(path))))
            try
            {
                if (Linked(dataDirectory, path)) continue;
                using var alone = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete);
                if (File.GetLastWriteTimeUtc(alone.SafeFileHandle) < DateTime.UtcNow - Keep) File.Delete(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static bool IsName(string name) => name.Length == SHA256.HashSizeInBytes * 2 + Extension.Length && name.EndsWith(Extension, StringComparison.Ordinal) && name[..^Extension.Length].All(char.IsAsciiHexDigitLower);

    /// <summary>Whether the folder or the file is a link, which would take what is read, written or deleted here somewhere else.</summary>
    private static bool Linked(string dataDirectory, string path) =>
        FolderLinks.Below(dataDirectory, StandbyFiles.Folder(dataDirectory)) || new FileInfo(path) is var file && (file.LinkTarget is not null || file.Exists && file.Attributes.HasFlag(FileAttributes.ReparsePoint));
}

/// <summary>A wake on its way into a conversation, noted as pending. Disposed without <see cref="Commit"/>, its record goes again; should even that fail, it stays pending and counts for nothing.</summary>
internal sealed class WakeIssue : IDisposable
{
    private readonly FileStream _file;
    private readonly long _at;
    private bool _sent;

    private WakeIssue(FileStream file, string id, DateTimeOffset at)
    {
        _file = file;
        // What was cut short as it was written, and what was never sent, makes room.
        _at = file.Length - file.Length % IssuedWakes.Record;
        if (_at > 0)
        {
            var last = new byte[IssuedWakes.Record];
            file.Seek(_at - last.Length, SeekOrigin.Begin);
            file.ReadExactly(last);
            if (IssuedWakes.SentIn(last) is null) _at -= last.Length;
        }
        file.SetLength(_at);
        file.Seek(_at, SeekOrigin.Begin);
        file.Write(IssuedWakes.Note(id, at));
    }

    /// <exception cref="IOException">Another writes the file now, or it cannot be written.</exception>
    /// <exception cref="UnauthorizedAccessException">It may not be written.</exception>
    internal static WakeIssue Open(string path, string id, DateTimeOffset at)
    {
        // Unbuffered, so that what is written is in the file at once.
        var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, bufferSize: 0);
        try { return new(file, id, at); }
        catch { file.Dispose(); throw; }
    }

    /// <summary>The wake was sent: it counts from now on. False when that could not be noted.</summary>
    public bool Commit()
    {
        try
        {
            _file.Seek(_at, SeekOrigin.Begin);
            _file.WriteByte(IssuedWakes.Sent);
            return _sent = true;
        }
        catch (IOException) { return false; }
    }

    public void Dispose()
    {
        try { if (!_sent) _file.SetLength(_at); }
        catch (IOException) { }
        finally { _file.Dispose(); }
    }
}
