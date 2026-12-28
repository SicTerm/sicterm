using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Sic.Core.Sessions.Live;

/// <summary>
/// The most that is kept of what an agent sends, whatever it sends. Only a block's own text has no limit here: <see cref="LiveReducer"/> holds that
/// to its budget, and <see cref="LiveSubscription"/> to what may wait. All limits are in characters, of two bytes each.
/// </summary>
internal static class LiveBounds
{
    /// <summary>The longest id, the longest name (of a tool or a model), and the longest summary or reason.</summary>
    internal const int IdLimit = 512, NameLimit = 256, WordsLimit = 4096;

    private const string Mark = "...sha256:";
    private const int HashLength = 64;

    /// <summary>
    /// The id, or for one longer than any agent's, its beginning and its hash: two ids that differ still do, and the same one always gives the same.
    /// </summary>
    [return: NotNullIfNotNull(nameof(id))]
    internal static string? Id(string? id) => id is not { Length: > IdLimit } ? id
        : Cut(id, IdLimit - Mark.Length - HashLength) + Mark + Convert.ToHexStringLower(SHA256.HashData(MemoryMarshal.AsBytes(id.AsSpan())));

    /// <summary>Whether <see cref="Id"/> shortened it, so that nothing can be answered under it.</summary>
    internal static bool WasShortened(string id) => id.Length > Mark.Length + HashLength && id.AsSpan(id.Length - HashLength - Mark.Length).StartsWith(Mark, StringComparison.Ordinal);

    /// <summary>What a text is known by, once it is no longer here: a part of its hash; 0 for none.</summary>
    internal static ulong MarkOf(string? text) =>
        text is not { Length: > 0 } ? 0 : BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(MemoryMarshal.AsBytes(text.AsSpan())));

    /// <summary>The first <paramref name="limit"/> characters, never half a surrogate pair at their end.</summary>
    [return: NotNullIfNotNull(nameof(text))]
    internal static string? Cut(string? text, int limit) =>
        text is null || text.Length <= limit ? text : limit <= 0 ? "" : text[..(char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit)];

    /// <summary>The event with every text of it but a block's own held to its limit; the same one when all are, as they are but for a fault.</summary>
    internal static LiveEvent Fit(LiveEvent live)
    {
        LivePayload payload = live.Payload switch
        {
            TurnStarted started when Over(started.Model, NameLimit) => started with { Model = Cut(started.Model, NameLimit) },
            BlockChanged block when Over(block.BlockId, IdLimit) || Over(block.CallId, IdLimit) || Over(block.ToolName, NameLimit) =>
                block with { BlockId = Id(block.BlockId), CallId = Id(block.CallId), ToolName = Cut(block.ToolName, NameLimit) },
            ApprovalChanged approval when Over(approval.RequestId, IdLimit) || Over(approval.CallId, IdLimit) || Over(approval.Summary, WordsLimit) =>
                approval with
                {
                    RequestId = Id(approval.RequestId), CallId = Id(approval.CallId), Summary = Cut(approval.Summary, WordsLimit),
                    Actionable = approval.Actionable && !Over(approval.RequestId, IdLimit)
                },
            TurnEnded ended when Over(ended.ProviderReason, WordsLimit) => ended with { ProviderReason = Cut(ended.ProviderReason, WordsLimit) },
            SourceReset reset when Over(reset.Reason, WordsLimit) => new SourceReset(Cut(reset.Reason, WordsLimit)),
            SourceUnavailable gone when Over(gone.Reason, WordsLimit) => new SourceUnavailable(Cut(gone.Reason, WordsLimit)),
            _ => live.Payload
        };
        return ReferenceEquals(payload, live.Payload) && !Over(live.TurnId, IdLimit) ? live : live with { TurnId = Id(live.TurnId), Payload = payload };
    }

    /// <summary>What an event takes, in bytes of memory: every text of it, and <see cref="LiveReducer.BlockCost"/> for the rest.</summary>
    internal static long Size(LiveEvent live) => LiveReducer.BlockCost + Bytes(live.TurnId) + live.Payload switch
    {
        TurnStarted started => Bytes(started.Model),
        BlockChanged block => Bytes(block.BlockId) + Bytes(block.Text) + Bytes(block.ToolName) + Bytes(block.CallId),
        ApprovalChanged approval => Bytes(approval.RequestId) + Bytes(approval.CallId) + Bytes(approval.Summary),
        TurnEnded ended => Bytes(ended.ProviderReason),
        SourceReset reset => Bytes(reset.Reason),
        SourceUnavailable gone => Bytes(gone.Reason),
        _ => 0
    };

    internal static long Bytes(string? text) => 2L * (text?.Length ?? 0);

    private static bool Over(string? text, int limit) => text is not null && text.Length > limit;
}
