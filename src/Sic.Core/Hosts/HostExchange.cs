using Sic.Core.Bridges;
using Sic.Core.Sessions;
using Sic.Core.Teams;

namespace Sic.Core.Hosts;

/// <summary>One question to a host over the bridge there is. Asking makes no bridge and starts no host.</summary>
internal static class HostExchange
{
    /// <summary>A stream to the host.</summary>
    /// <exception cref="HostUnavailableException">There is no bridge to it.</exception>
    public static HostStream Open(IHostStreams hosts, HostTarget host, string kind)
    {
        try { return hosts.TryOpen(host, kind) ?? throw new HostUnavailableException(host + " is not connected.", offline: true); }
        catch (Exception exception) when (exception is InvalidOperationException or IOException and not HostUnavailableException) { throw new HostUnavailableException(host + " is not connected.", offline: true); }
    }

    /// <summary>One line asked and one answered.</summary>
    public static async Task<TAnswer> AskAsync<TAsk, TAnswer>(IHostStreams hosts, HostTarget host, string kind, TAsk ask, TimeSpan limit, CancellationToken cancellationToken) where TAnswer : class
    {
        using var late = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        late.CancelAfter(limit);
        var opened = Open(hosts, host, kind);
        await using var closing = opened.ConfigureAwait(false);
        try
        {
            await BridgeLines.WriteAsync(opened.Stream, ask, late.Token).ConfigureAwait(false);
            opened.CompleteWrites();
            using var reader = new TeamLineReader(opened.Stream);
            var answer = await BridgeLines.ReadAsync<TAnswer>(reader, late.Token).ConfigureAwait(false);
            if (!opened.IsCurrent) throw new HostUnavailableException(host + " was disconnected.", offline: true);
            return answer ?? throw new HostUnavailableException(host + " did not answer.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new HostUnavailableException(host + " did not answer in time."); }
        catch (Exception exception) when (exception is IOException and not HostUnavailableException or InvalidDataException or ObjectDisposedException or InvalidOperationException or ArgumentException)
        {
            throw opened.IsCurrent ? new HostUnavailableException(host + " did not answer: " + HostText.Line(exception.Message, HostText.LogLength)) : new HostUnavailableException(host + " was disconnected.", offline: true);
        }
    }
}
