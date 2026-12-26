using System.Buffers;
using System.Text;

namespace Sic.Core.Teams;

/// <summary>
/// Reads a connection's lines, eight KiB at a time. It belongs to the connection, for as long as that lasts: what comes after a line's end
/// waits here for the next read, so a second reader on the same stream would miss it. One read at a time.
/// </summary>
public sealed class TeamLineReader(Stream stream) : IDisposable
{
    private const int BufferSize = 8 * 1024;

    private byte[]? _buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
    /// <summary>The start of a line longer than the buffer; null for the lines that fit, nearly all of them.</summary>
    private ArrayBufferWriter<byte>? _long;
    private int _start, _end, _reading, _disposed;

    /// <summary>
    /// A read was stopped, or failed, partway through a line: nobody can tell the rest of that line from a new one, so the stream is
    /// out of step and every later read is refused.
    /// </summary>
    public bool Broken { get; private set; }

    /// <summary>
    /// The next line, of at most <see cref="TeamProtocol.MaxLine"/> bytes, without its end; null at the end of the stream, including one
    /// that ends partway through a line: every message ends with a newline, so a cut-off line is a writer that went away.
    /// </summary>
    /// <exception cref="InvalidDataException">A longer line.</exception>
    /// <exception cref="IOException">The connection failed, or is <see cref="Broken"/>.</exception>
    public async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _reading, 1) != 0) throw new InvalidOperationException("The connection is already being read.");
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (Broken) throw new IOException("A read of this connection was stopped partway through a line.");
            var buffer = _buffer!;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var end = buffer.AsSpan(_start, _end - _start).IndexOf((byte)'\n');
                var part = buffer.AsSpan(_start, end < 0 ? _end - _start : end);
                if (part.Length + (_long?.WrittenCount ?? 0) > TeamProtocol.MaxLine) throw new InvalidDataException("A line longer than " + TeamProtocol.MaxLine + " bytes.");
                if (end >= 0)
                {
                    _start += end + 1;
                    if (_long is null) return Text(part);
                    _long.Write(part);
                    var line = Text(_long.WrittenSpan);
                    _long = null;
                    return line;
                }
                if (_start == 0 && _end == buffer.Length)
                {
                    (_long ??= new()).Write(part);
                    _end = 0;
                }
                else if (_start > 0)
                {
                    part.CopyTo(buffer);
                    (_start, _end) = (0, part.Length);
                }
                var read = await stream.ReadAsync(buffer.AsMemory(_end), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    (_start, _end, _long) = (0, 0, null);
                    return null;
                }
                _end += read;
            }
        }
        catch
        {
            Broken |= _long is not null || _end > _start && _buffer is { } held && !held.AsSpan(_start, _end - _start).Contains((byte)'\n');
            throw;
        }
        finally
        {
            Volatile.Write(ref _reading, 0);
            if (Volatile.Read(ref _disposed) != 0) Return();
        }
    }

    /// <summary>
    /// Waits for what follows the last line read: true when it is the end of the stream, and false for a single byte more, a line of its own or
    /// not, which <see cref="ReadLineAsync"/> would pass over at the end.
    /// </summary>
    /// <exception cref="IOException">The connection failed, which is not its end, or is <see cref="Broken"/>.</exception>
    public async Task<bool> IsAtEndAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _reading, 1) != 0) throw new InvalidOperationException("The connection is already being read.");
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (Broken) throw new IOException("A read of this connection was stopped partway through a line.");
            if (_end > _start) return false;
            (_start, _end) = (0, 0);
            _end = await stream.ReadAsync(_buffer.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
            return _end == 0;
        }
        finally
        {
            Volatile.Write(ref _reading, 0);
            if (Volatile.Read(ref _disposed) != 0) Return();
        }
    }

    private static string Text(ReadOnlySpan<byte> line) => Encoding.UTF8.GetString(line).TrimEnd('\r');

    /// <summary>Gives the buffer back; one a read is still filling goes back when that read ends. The stream is the caller's.</summary>
    public void Dispose()
    {
        Volatile.Write(ref _disposed, 1);
        if (Volatile.Read(ref _reading) == 0) Return();
    }

    private void Return()
    {
        if (Interlocked.Exchange(ref _buffer, null) is { } buffer) ArrayPool<byte>.Shared.Return(buffer);
    }
}
