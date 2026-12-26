using System.Net.Sockets;
using System.Text.Json.Nodes;
using Sic.Core.Bridges;
using Sic.Core.Hosts;

namespace Sic.Core.Teams;

/// <summary>What a <c>sic</c> on a Linux host asks of SicTerm's files on Windows: <c>search</c>, <c>show</c> or <c>limits</c>. It says nothing of who asks: only the connection does.</summary>
public sealed record CatalogRequest(string Command, JsonObject Arguments);

/// <summary>The answer: a result, or why there is none (<see cref="TeamRefusal"/>).</summary>
public sealed record CatalogAnswer(JsonNode? Result = null, string? Refused = null, string? Message = null);

/// <summary>
/// The read-only tools for a <c>sic</c> on another host, both ends. SicTerm answers here, from its own files, as to the host the bridge is to
/// (<see cref="TeamHostScope"/>): that host's conversations and plans, and nothing of Windows' or of any other's.
/// </summary>
internal static class HostCatalog
{
    private static readonly TimeSpan AskLimit = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(20);

    /// <summary>Answers one stream from <paramref name="caller"/>, as the bridge was authenticated.</summary>
    public static async Task ServeAsync(Stream stream, HostTarget caller, string dataDirectory, CancellationToken cancellationToken)
    {
        if (caller.IsLocal) throw new ArgumentException("This PC's sic reads the files itself.", nameof(caller));
        using var reader = new TeamLineReader(stream);
        using var late = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        late.CancelAfter(AskLimit);
        CatalogAnswer answer;
        try
        {
            if (await BridgeLines.ReadAsync<CatalogRequest>(reader, late.Token).ConfigureAwait(false) is not { } request) return;
            answer = request.Command is SicCommands.Search or SicCommands.Show or SicCommands.Limits
                ? new(Result: SicCommands.Local(request.Command, request.Arguments, dataDirectory, caller)) : new(Refused: TeamRefusal.BadRequest, Message: "No such command.");
        }
        catch (TeamRefusal refusal) { answer = new(Refused: refusal.Reason, Message: refusal.Message); }
        catch (Exception exception) when (exception is InvalidDataException or BridgeProtocolException or ArgumentException or InvalidOperationException or FormatException)
        {
            answer = new(Refused: TeamRefusal.BadRequest, Message: exception is ArgumentException ? exception.Message : "The request could not be read.");
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException and not BridgeStreamException) { answer = new(Refused: TeamRefusal.Unavailable, Message: "SicTerm could not read its files."); }
        await BridgeLines.WriteAsync(stream, answer, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Asks SicTerm over the bridge's socket.</summary>
    /// <exception cref="TeamRefusal">SicTerm refused, or is not there.</exception>
    public static async Task<JsonNode> CallAsync(Func<CancellationToken, Task<Stream>> connect, string command, JsonObject arguments, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(AnswerLimit);
        try
        {
            var stream = await connect(limit.Token).ConfigureAwait(false);
            await using var closing = stream.ConfigureAwait(false);
            await BridgeRelay.WriteKindAsync(stream, BridgeKind.Catalog, limit.Token).ConfigureAwait(false);
            await BridgeLines.WriteAsync(stream, new CatalogRequest(command, arguments), limit.Token).ConfigureAwait(false);
            using var reader = new TeamLineReader(stream);
            return await BridgeLines.ReadAsync<CatalogAnswer>(reader, limit.Token).ConfigureAwait(false) switch
            {
                { Refused: { } reason } refused => throw new TeamRefusal(reason, refused.Message ?? "SicTerm refused."),
                { Result: { } result } => result.DeepClone(),
                _ => throw new TeamRefusal(TeamRefusal.Unavailable, "SicTerm closed the connection.")
            };
        }
        catch (BridgeRefusedException refused) { throw new TeamRefusal(TeamRefusal.Unavailable, "SicTerm's socket is not used: " + refused.Message); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new TeamRefusal(TeamRefusal.Unavailable, "SicTerm did not answer in time."); }
        catch (Exception exception) when (exception is IOException or SocketException or InvalidDataException) { throw new TeamRefusal(TeamRefusal.Unavailable, "SicTerm is not connected to this host."); }
    }
}
