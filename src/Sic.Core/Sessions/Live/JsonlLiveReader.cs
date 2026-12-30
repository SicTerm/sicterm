using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using Sic.Core.Sessions.Runtime;

namespace Sic.Core.Sessions.Live;

/// <summary>How a <see cref="JsonlLiveReader"/> reads: how often it looks, how much of a transcript's end it begins with, how much it takes at a time, the longest record it takes, and how many looks have to fail before that is told.</summary>
public sealed record JsonlLiveOptions
{
    public TimeSpan Interval { get; init; } = TimeSpan.FromMilliseconds(250);
    public int SnapshotBytes { get; init; } = 2 * 1024 * 1024;
    public int PassBytes { get; init; } = 2 * 1024 * 1024;
    public int LineBytes { get; init; } = 4 * 1024 * 1024;
    public int FailuresTold { get; init; } = 8;
}

/// <summary>
/// Follows a JSONL transcript while its agent writes it. Only whole lines are read: what stands after the last line end is kept, as bytes, until
/// the rest of it comes, so neither a record nor a character written in two parts is ever read in half. A line that is no JSON, or is
/// filled with nulls as a crash may leave it, is passed over, and one longer than <see cref="JsonlLiveOptions.LineBytes"/> is passed over with a notice.
/// <para>Each look opens the file anew, letting the agent write, replace and delete it meanwhile, and checks that it still is the one read: that it is no shorter than
/// what was read, was created at the same time, and holds the same bytes at its start and just before where the reading stands. If not, or once a record
/// names another conversation, a <see cref="SourceReset"/> is given and the transcript is read anew.</para>
/// <para>One made for a conversation that is known (<paramref name="expectedSessionId"/>) gives that one alone: what the transcript holds of another is passed over, along
/// with what names none after it, and a <see cref="SourceUnavailable"/> says so. What was given before stands. Begun in the middle of a long transcript, it gives nothing
/// before a record that names the conversation: whose the unnamed ones before that are, nothing there tells. With <paramref name="namedFirst"/> that holds from a transcript's
/// very start too, each time it is read anew: for an agent that names the conversation once, and not in each record. What follows such a record is the conversation's by it
/// alone, so each look first makes sure that the first and the last of them still stand as they were read, and reads the transcript anew if not.</para>
/// <para><paramref name="check"/> is given each file as it was opened, before anything is read of it, and throws an <see cref="IOException"/> for one that is not to be read:
/// for a transcript that is known by its place alone, where a link put there since would lead elsewhere.</para>
/// <para>What a look found is held until it is given, so a reading that is stopped in the middle of it is taken up there by the next one.</para>
/// </summary>
public sealed class JsonlLiveReader(string path, SessionStamp session, ILiveRecordDecoder decoder, JsonlLiveOptions? options = null, TimeProvider? time = null,
    string? expectedSessionId = null, bool namedFirst = false, Action<FileStream>? check = null) : ILiveEventSource
{
    /// <summary>How many bytes at the file's start, and before where the reading stands, are kept to know the file by.</summary>
    internal const int MarkBytes = 512;

    private readonly JsonlLiveOptions _options = Checked(options ?? new());
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly LiveNumbering _numbers = new(session);
    private readonly TaskCompletionSource _finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _disposed = new();
    private readonly byte[] _buffer = new byte[64 * 1024];
    private int _reading;
    /// <summary>What was read and not given yet, of one look at most: the file is not looked at again before all of it is.</summary>
    private readonly Queue<LiveEvent> _waiting = new();
    /// <summary>How long the transcript was at the first look after the agent exited. Nothing after that is read.</summary>
    private long? _until;

    /// <summary>Whether a file is being followed, when it was created, and the bytes it is known by.</summary>
    private bool _known;
    private long _created;
    private byte[] _head = [], _tail = [];
    /// <summary>What was read of the line that has no end yet.</summary>
    private readonly MemoryStream _partial = new();
    /// <summary>The rest of the line is passed over: it is too long, or began before what is read. <see cref="_tooLong"/>: how long it is, for the first.</summary>
    private bool _skipping;
    private long _tooLong;
    private string? _conversation;
    /// <summary>The last record that named a conversation named another than the one expected.</summary>
    private bool _foreign;
    /// <summary>No record has named the conversation expected yet, and the reading began in the middle of the transcript, or takes nothing before one does.</summary>
    private bool _unverified;
    private bool Withheld => _foreign || _unverified;
    /// <summary>For a transcript whose unnamed records are taken by those that name the conversation: the first and the last of these, by their place and their hash.</summary>
    private (long At, long Length, byte[] Hash)? _firstName, _lastName;
    private int _failures;
    private bool _told;

    private static JsonlLiveOptions Checked(JsonlLiveOptions options)
    {
        // With nothing taken at a time, a look would never come to the file's end.
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.PassBytes, nameof(options.PassBytes));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.LineBytes, nameof(options.LineBytes));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.SnapshotBytes, nameof(options.SnapshotBytes));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.FailuresTold, nameof(options.FailuresTold));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.Interval, TimeSpan.Zero, nameof(options.Interval));
        return options;
    }

    /// <summary>The transcript is longer than what the reading began with, since its last reset. On any thread.</summary>
    internal bool StartsLate => _startsLate;
    private volatile bool _startsLate;

    /// <summary>Where the file stands after what was read of it, and after the last whole line of that.</summary>
    public long ReadOffset { get; private set; }
    public long CommittedOffset { get; private set; }

    /// <summary>The lines passed over since the reading began: those that could not be read, and those too long.</summary>
    public int MalformedLines { get; private set; }
    public int OversizeLines { get; private set; }
    /// <summary>The records passed over since then as another conversation's, or as of none that is known.</summary>
    public int ForeignRecords { get; private set; }

    /// <summary>The agent has exited: the transcript is read once more, up to its length then, and the events end.</summary>
    public void Finish() => _finish.TrySetResult();

    public async IAsyncEnumerable<LiveEvent> ReadAsync([EnumeratorCancellation] CancellationToken stop)
    {
        ObjectDisposedException.ThrowIf(_disposed.IsCancellationRequested, this);
        if (Interlocked.Exchange(ref _reading, 1) != 0) throw new InvalidOperationException("The transcript is being read already.");
        try
        {
            using var either = CancellationTokenSource.CreateLinkedTokenSource(stop, _disposed.Token);
            var (finishing, over, wait) = (false, false, false);
            while (!either.IsCancellationRequested)
            {
                // Taken off just as it is given: the rest stays for the next reading if this one is stopped.
                if (_waiting.Count > 0) { yield return _waiting.Dequeue(); continue; }
                if (over) yield break;
                if (wait)
                {
                    wait = false;
                    // Neither a cancelled wait nor the finish throws here: the loop sees both.
                    var next = Task.Delay(_options.Interval, _time, either.Token);
                    await (finishing ? Task.WhenAny(next) : Task.WhenAny(next, _finish.Task)).ConfigureAwait(false);
                    continue;
                }
                // Asked before the look, so that what the agent wrote last is in it.
                finishing = _finish.Task.IsCompleted;
                var last = finishing;
                // Off the caller's thread, which may be the window's.
                var (events, length) = await Task.Run(() => Look(last), CancellationToken.None).ConfigureAwait(false);
                foreach (var live in events) _waiting.Enqueue(live);
                // One held just then is tried again a few times.
                over = finishing && (_failures == 0 ? ReadOffset >= length : _failures >= _options.FailuresTold);
                wait = ReadOffset >= length;
            }
        }
        finally { Volatile.Write(ref _reading, 0); }
    }

    /// <summary>One look at the file: what is new in it, up to <see cref="JsonlLiveOptions.PassBytes"/>.</summary>
    internal IReadOnlyList<LiveEvent> Poll() => Look(finishing: false).Events;

    /// <summary>
    /// A look's events, and how far there is to read: the file's length then, or, when <paramref name="finishing"/>, no further than it was at the first
    /// such look, whatever is written after. When it could not be read, where the reading stands, so there is no more to read now.
    /// </summary>
    private (IReadOnlyList<LiveEvent> Events, long Length) Look(bool finishing)
    {
        var changes = new List<LiveChange>();
        long? length = null;
        try
        {
            using var stream = new FileStream(path, new FileStreamOptions { Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.ReadWrite | FileShare.Delete, BufferSize = 0 });
            check?.Invoke(stream);
            var there = stream.Length;
            // Elsewhere the time may be that of the last change, and the bytes alone tell the file.
            var created = OperatingSystem.IsWindows() ? File.GetCreationTimeUtc(stream.SafeFileHandle).Ticks : 0;
            var reset = _told ? "The transcript can be read again." : _known ? Replaced(stream, there, created) : null;
            if (reset is not null)
            {
                Forget();
                changes.Add(new(null, null, new SourceReset(reset)));
            }
            // Shorter only when the file was cut since.
            var end = finishing ? Math.Min(there, _until ??= there) : there;
            if (!_known) Open(stream, end, created);
            Read(stream, end, changes);
            (_failures, _told) = (0, false);
            length = end;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // It may be held or not made yet: what was shown stands, and only a failure that lasts is told.
            if (++_failures == _options.FailuresTold)
            {
                _told = true;
                changes.Add(new(null, null, new SourceUnavailable(exception is FileNotFoundException or DirectoryNotFoundException ? "The transcript is not there." : "The transcript cannot be read: " + exception.Message)));
            }
        }
        // With nothing read of what the length says is there, the file was cut short meanwhile: the next look finds that.
        return (_numbers.Take(changes), length ?? ReadOffset);
    }

    private void Forget()
    {
        _startsLate = false;
        (_known, _skipping, _tooLong, _conversation, _foreign, _unverified) = (false, false, 0, null, false, false);
        (ReadOffset, CommittedOffset) = (0, 0);
        (_head, _tail) = ([], []);
        (_firstName, _lastName) = (null, null);
        _partial.SetLength(0);
        decoder.Reset();
    }

    /// <summary>Why the file is not the one that was read; null when it is.</summary>
    private string? Replaced(FileStream stream, long length, long created)
    {
        if (length < ReadOffset) return "The transcript was cut short.";
        if (created != _created || !Holds(stream, 0, _head) || !Holds(stream, ReadOffset - _tail.Length, _tail)) return "The transcript was replaced.";
        // Written over in place, it may be another conversation's by now though all of that is as it was.
        if (!Stands(stream, _firstName) || _lastName?.At != _firstName?.At && !Stands(stream, _lastName)) return "The transcript was rewritten.";
        // So may the beginning of a line whose rest is still to come: the two would make a record that never stood there.
        if (!IsHeld(stream)) return "The transcript was rewritten.";
        return null;
    }

    /// <summary>Whether what was read of the line that has no end yet still stands in the file, all of it.</summary>
    private bool IsHeld(FileStream stream)
    {
        var held = _partial.GetBuffer().AsSpan(0, (int)_partial.Length);
        if (held.Length > 0) stream.Seek(CommittedOffset, SeekOrigin.Begin);
        while (held.Length > 0)
        {
            var read = stream.Read(_buffer, 0, Math.Min(held.Length, _buffer.Length));
            if (read == 0 || !held[..read].SequenceEqual(_buffer.AsSpan(0, read))) return false;
            held = held[read..];
        }
        return true;
    }

    /// <summary>Whether a record that named the conversation is there still, byte for byte.</summary>
    private bool Stands(FileStream stream, (long At, long Length, byte[] Hash)? name)
    {
        if (name is not { } known) return true;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        stream.Seek(known.At, SeekOrigin.Begin);
        for (var left = known.Length; left > 0;)
        {
            var read = stream.Read(_buffer, 0, (int)Math.Min(left, _buffer.Length));
            if (read == 0) return false;
            hash.AppendData(_buffer, 0, read);
            left -= read;
        }
        return hash.GetHashAndReset().AsSpan().SequenceEqual(known.Hash);
    }

    private static bool Holds(FileStream stream, long at, byte[] expected) => Bytes(stream, at, expected.Length).AsSpan().SequenceEqual(expected);

    private static byte[] Bytes(FileStream stream, long at, int count)
    {
        var bytes = new byte[count];
        stream.Seek(at, SeekOrigin.Begin);
        var read = stream.ReadAtLeast(bytes, count, throwOnEndOfStream: false);
        return read == count ? bytes : bytes[..read];
    }

    /// <summary>Begins with a file: at its start, or for a long one at the first whole line of its last <see cref="JsonlLiveOptions.SnapshotBytes"/>.</summary>
    private void Open(FileStream stream, long length, long created)
    {
        (_known, _created) = (true, created);
        _unverified = expectedSessionId is not null && (namedFirst || length > _options.SnapshotBytes);
        if (length <= _options.SnapshotBytes) return;
        _startsLate = true;
        // From the byte before, so that a line which begins just there is not taken for the rest of one.
        ReadOffset = CommittedOffset = length - _options.SnapshotBytes - 1;
        _head = Bytes(stream, 0, (int)Math.Min(MarkBytes, ReadOffset));
        _tail = Bytes(stream, ReadOffset - _head.Length, _head.Length);
        _skipping = true;
    }

    private void Read(FileStream stream, long length, List<LiveChange> changes)
    {
        stream.Seek(ReadOffset, SeekOrigin.Begin);
        for (var left = Math.Min(length - ReadOffset, _options.PassBytes); left > 0;)
        {
            var read = stream.Read(_buffer, 0, (int)Math.Min(left, _buffer.Length));
            if (read == 0) return;
            left -= read;
            Take(_buffer.AsSpan(0, read), changes);
        }
    }

    /// <summary>Takes the bytes that follow what was read: each line they end, and what is left of the next.</summary>
    private void Take(ReadOnlySpan<byte> bytes, List<LiveChange> changes)
    {
        // The marks are of the bytes read, not of what the file holds a moment later.
        if (_head.Length < MarkBytes && ReadOffset == _head.Length) _head = [.. _head, .. bytes[..Math.Min(bytes.Length, MarkBytes - _head.Length)]];
        _tail = bytes.Length >= MarkBytes ? bytes[^MarkBytes..].ToArray() : [.. _tail.AsSpan(Math.Max(0, _tail.Length + bytes.Length - MarkBytes)), .. bytes];
        while (bytes.Length > 0)
        {
            var end = bytes.IndexOf((byte)'\n');
            var piece = end < 0 ? bytes : bytes[..end];
            if (_skipping) { if (_tooLong > 0) _tooLong += piece.Length; }
            else if (_partial.Length + piece.Length > _options.LineBytes)
            {
                (_skipping, _tooLong) = (true, _partial.Length + piece.Length);
                Emptied();
            }
            else _partial.Write(piece);
            ReadOffset += piece.Length;
            if (end < 0) return;
            ReadOffset++;
            Line(changes);
            CommittedOffset = ReadOffset;
            bytes = bytes[(end + 1)..];
        }
    }

    /// <summary>Empties the line's buffer, and lets go of one that a long line made large.</summary>
    private void Emptied()
    {
        _partial.SetLength(0);
        if (_partial.Capacity > 1024 * 1024) _partial.Capacity = 0;
    }

    /// <summary>A line has ended: it begins at <see cref="CommittedOffset"/>.</summary>
    private void Line(List<LiveChange> changes)
    {
        if (_skipping)
        {
            if (_tooLong > 0)
            {
                OversizeLines++;
                var id = "oversize:" + CommittedOffset;
                if (!Withheld) changes.Add(new(null, null, new BlockChanged(id, BlockKind.Notice, BlockChange.Finish, $"A record of {_tooLong / 1048576.0:N1} MiB is not shown.")));
            }
            (_skipping, _tooLong) = (false, 0);
            return;
        }
        ReadOnlySpan<byte> line = _partial.GetBuffer().AsSpan(0, (int)_partial.Length);
        if (CommittedOffset == 0 && line.StartsWith(Encoding.UTF8.Preamble)) line = line[Encoding.UTF8.Preamble.Length..];
        // Nulls stand where a crash lost what was written, before a later record or in place of one.
        line = line.Trim(" \t\r\0"u8);
        if (line.Length > 0) Record(line, changes);
        Emptied();
    }

    private void Record(ReadOnlySpan<byte> line, List<LiveChange> changes)
    {
        try
        {
            // Bytes that are no UTF-8 are read as U+FFFD, rather than losing the record.
            var json = Utf8.IsValid(line) ? line.ToArray() : Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(line));
            using var document = JsonDocument.Parse(json);
            var record = document.RootElement;
            var named = decoder.SessionIdOf(record);
            if (IsForeign(named, changes)) return;
            if (named is { } conversation)
            {
                if (_conversation is not null && !string.Equals(_conversation, conversation, StringComparison.OrdinalIgnoreCase))
                {
                    // What came before is another conversation's, and void: this one begins here.
                    changes.Clear();
                    changes.Add(new(null, null, new SourceReset("The transcript goes on with another conversation.")));
                    decoder.Reset();
                }
                _conversation = conversation;
                if (namedFirst)
                {
                    // The whole line as it was read, which is still held.
                    _lastName = (CommittedOffset, _partial.Length, SHA256.HashData(_partial.GetBuffer().AsSpan(0, (int)_partial.Length)));
                    _firstName ??= _lastName;
                }
            }
            decoder.Decode(record, CommittedOffset, changes);
        }
        catch (JsonException) { MalformedLines++; }
    }

    /// <summary>Whether a record is another conversation's than the one expected, which is told at the first of them, or may be.</summary>
    private bool IsForeign(string? named, List<LiveChange> changes)
    {
        if (expectedSessionId is null) return false;
        if (named is not null)
        {
            var before = _foreign;
            _foreign = !string.Equals(named, expectedSessionId, StringComparison.OrdinalIgnoreCase);
            if (!_foreign) _unverified = false;
            else if (!before) changes.Add(new(null, null, new SourceUnavailable("The transcript goes on with another conversation.")));
        }
        if (Withheld) ForeignRecords++;
        return Withheld;
    }

    public ValueTask DisposeAsync()
    {
        // Not disposed itself: a read under way still looks at it.
        _disposed.Cancel();
        return ValueTask.CompletedTask;
    }
}
