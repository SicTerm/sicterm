using System.Text;
using System.Text.RegularExpressions;

namespace Sic.Core.Bridges;

/// <summary>
/// The physical connection a bridge runs over: the standard input and output of a <c>sic bridge</c> somewhere, whatever started it.
/// Only the implementation knows how: <c>wsl.exe</c> for a WSL distribution, <c>ssh -T</c> for another machine. The host it leads to is
/// known to whoever made it, and never taken from anything that comes over it.
/// </summary>
public interface IBridgeTransport : IAsyncDisposable
{
    /// <summary>What the far end writes: its standard output, protocol bytes alone.</summary>
    Stream Input { get; }

    /// <summary>What the far end reads: its standard input. Closing it ends the bridge.</summary>
    Stream Output { get; }

    /// <summary>The end of what the far end wrote to standard error (<see cref="BridgeDiagnostics"/>).</summary>
    string Diagnostics { get; }

    /// <summary>Done when the process that carries the connection has gone, with its exit code when there is one.</summary>
    Task<int?> Completion { get; }
}

/// <summary>
/// The last 64 KiB a bridge wrote to standard error, for a person to read. Every run of 32 or more hexadecimal digits is taken out, which
/// is how each of SicTerm's secrets is written (a pane's token, a launch's proof, a supervisor's key), even one that arrived in pieces.
/// </summary>
public sealed partial class BridgeDiagnostics
{
    public const int Limit = 64 * 1024;

    private readonly Lock _lock = new();
    private readonly byte[] _ring = new byte[Limit];
    private int _next, _count;

    public void Append(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > Limit) bytes = bytes[^Limit..];
        lock (_lock)
        {
            var first = Math.Min(bytes.Length, Limit - _next);
            bytes[..first].CopyTo(_ring.AsSpan(_next));
            bytes[first..].CopyTo(_ring);
            _next = (_next + bytes.Length) % Limit;
            _count = Math.Min(Limit, _count + bytes.Length);
        }
    }

    /// <summary>Reads <paramref name="stream"/> to its end, so that the far end never waits on a full pipe.</summary>
    public async Task DrainAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        var buffer = new byte[4096];
        try
        {
            while (await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false) is > 0 and var read) Append(buffer.AsSpan(0, read));
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException) { }
    }

    public override string ToString()
    {
        byte[] kept;
        bool cut;
        lock (_lock)
        {
            kept = new byte[_count];
            var from = (_next - _count + Limit) % Limit;
            var first = Math.Min(_count, Limit - from);
            _ring.AsSpan(from, first).CopyTo(kept);
            _ring.AsSpan(0, _count - first).CopyTo(kept.AsSpan(first));
            cut = _count == Limit;
        }
        var text = Encoding.UTF8.GetString(kept);
        // What the ring's edge cut may be the end of a secret too short to be known for one, so what is left of that word goes with it.
        if (cut) text = text.AsSpan().IndexOfAnyExcept("0123456789abcdefABCDEF") is >= 0 and var start ? text[start..] : "";
        return Secret().Replace(text, "[removed]");
    }

    [GeneratedRegex("[0-9a-fA-F]{32,}")]
    private static partial Regex Secret();
}
