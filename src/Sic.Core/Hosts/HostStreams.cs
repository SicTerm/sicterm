using Sic.Core.Bridges;

namespace Sic.Core.Hosts;

/// <summary>
/// The way to ask a host something over the bridge it has now. It never makes a bridge, so nothing asked through it wakes a host that is not
/// running: there is an answer only while a pane there, or an act of the user's, holds one.
/// </summary>
public interface IHostStreams
{
    /// <summary>A stream of <paramref name="kind"/> to <paramref name="host"/>; null when there is no bridge to it.</summary>
    HostStream? TryOpen(HostTarget host, string kind);
}

/// <summary>
/// One request's stream, with the hold on the bridge it needs until it is done. Disposing it before its answer has come to its end tells the
/// host so (<paramref name="abort"/>): one that went on writing to nobody would wait for room that never comes, and keep its turn.
/// </summary>
/// <param name="abort">Ends both directions at once; of no effect on a stream that has ended whole.</param>
public sealed class HostStream(Stream stream, Action completeWrites, Action abort, Func<bool> isCurrent, IDisposable? hold = null) : IAsyncDisposable
{
    public Stream Stream => stream;

    /// <summary>Whether the connection it goes over is still the host's: what came over one that has been replaced is not acted on.</summary>
    public bool IsCurrent => isCurrent();

    /// <summary>Ends this side: the request is whole.</summary>
    public void CompleteWrites() => completeWrites();

    public async ValueTask DisposeAsync()
    {
        try
        {
            abort();
            await stream.DisposeAsync().ConfigureAwait(false);
        }
        finally { hold?.Dispose(); }
    }
}
