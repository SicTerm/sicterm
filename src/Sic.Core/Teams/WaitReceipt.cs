using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sic.Core.Teams;

/// <summary>
/// How a result comes to count as given to the lead only once it was written out: a <c>wait</c> that asks for it (<c>receipt: true</c>) gets its
/// ended turn's answer with a receipt beside it, and the turn stays pending until that receipt comes back (<see cref="TeamProtocol.WaitAck"/>).
/// <c>sic mcp</c> and <c>sic wait</c> take the receipt out, write the answer, then send it. A call cancelled or cut off in between sends none, and
/// the result is there to be asked for again. A <c>sic</c> that asks for no receipt has its answer count as given at once, and a SicTerm that knows of
/// none gives none, so an older one of either works as before. SicTerm's own side is <see cref="WaitReceipts"/>. The rules, profiles and models in an
/// answer of <c>ls</c> count as given in the same way, by a receipt of their own (<see cref="RulesDelivery.Tell"/>).
/// </summary>
public static class WaitReceipt
{
    /// <summary>The field that asks for a receipt in the parameters of a wait or ls, and holds it in the answer.</summary>
    public const string Field = "receipt";

    /// <summary>Whether the caller sends the answer's receipt back.</summary>
    public static bool Asked(JsonObject parameters) => parameters[Field]?.GetValueKind() == JsonValueKind.True;

    /// <summary>Takes the receipt out of an answer, which the agent never sees; null without one.</summary>
    public static JsonObject? Take(JsonNode? answer) => answer is JsonObject json && json.Remove(Field, out var receipt) ? receipt as JsonObject : null;
}

/// <summary>
/// The receipts given out and not yet back (<see cref="WaitReceipt"/>): a random one for each answer, that counts one turn of one launch of one lead's
/// sub-agent, once, and only when that lead sends it. Until it is back the result is held from a wake as by the wait itself, for <see cref="Hold"/> at
/// most: a lead that never got its answer is then woken for it as for any other. No other wait gives the result meanwhile either, unless it asks for that
/// very turn (<see cref="ChildTurns.Reserve"/>). Thread-safe.
/// </summary>
/// <param name="released">Told the lead whose result is held no more with no receipt back, on any thread: whether it is to be woken is to be looked at again.</param>
/// <param name="hold">For the tests, in place of <see cref="Hold"/>.</param>
public sealed class WaitReceipts(WakeWaits waits, Action<string>? released = null, TimeSpan? hold = null)
{
    /// <summary>How long a result is held from a wake for its receipt: longer than <c>sic</c> takes to write an answer and send one.</summary>
    public static readonly TimeSpan Hold = TimeSpan.FromSeconds(10);

    /// <summary>How long a receipt is good for. One that comes later counts nothing, and the result is only told once more.</summary>
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    /// <summary>What a receipt stands for.</summary>
    /// <param name="Turns">The turns of the launch it is of; a later one in the same pane has its own.</param>
    /// <param name="Attention">The prompt the answer told of in an open turn (<see cref="ChildTurns.Attention"/>), which then counts in place of the turn; null for a result.</param>
    public sealed record Given(string Lead, string Pane, ChildTurns Turns, string Turn, string? Attention = null);

    private readonly ConcurrentDictionary<string, (Given Given, IDisposable Hold, IDisposable Reserved)> _given = new(StringComparer.Ordinal);

    /// <summary>
    /// <paramref name="answer"/> to <paramref name="lead"/>, of one of <paramref name="turns"/>, with a new receipt when it tells how its turn ended and that is
    /// still to count as given; as it is otherwise. By what the answer says, never by the turn alone: one told as blocked may have ended since, which the lead
    /// did not hear.
    /// </summary>
    /// <param name="launch">The sub-agent's launch, as a wake names it (<see cref="WakeKey"/>).</param>
    /// <param name="tells">The key of the prompt in the open turn that the answer tells the lead of (<see cref="ChildTurns.TellsPrompt"/>), null for none: while that is the prompt there is, it has a receipt for that, and until it is back no other answer and no wake tells of it.</param>
    public JsonObject Give(JsonObject answer, string lead, string pane, long launch, ChildTurns turns, string? tells = null)
    {
        if ((string?)answer["status"] is not { } status || (string?)answer["turn"] is not { } turn) return answer;
        string? attention = null;
        IDisposable reserved;
        if (tells is not null)
        {
            if (turns.ReserveAttention(turn, alone: false, key: tells) is not { } kept) return answer;
            (attention, reserved) = (kept.Key, kept);
        }
        else if (WaitAny.Ended(status) && turns.AwaitsCollection(turn)) reserved = turns.Reserve(turn)!;
        else return answer;
        var id = TeamIds.NewToken();
        _given[id] = (new(lead, pane, turns, turn, attention), waits.Hold(new WakeKey(pane, launch, turn), lead), reserved);
        _ = ExpireAsync(id);
        answer[WaitReceipt.Field] = new JsonObject { ["id"] = id };
        return answer;
    }

    /// <summary>A receipt came back from <paramref name="lead"/>: its result counts as given. What it stood for; null, and nothing changes, for one never given to that lead, used already or too late, and for a result that counted already.</summary>
    public Given? Accept(string lead, JsonObject receipt)
    {
        if (receipt["id"] is not JsonValue value || !value.TryGetValue<string>(out var id)) return null;
        if (!_given.TryGetValue(id, out var known) || known.Given.Lead != lead || !_given.TryRemove(id, out _)) return null;
        // Counted before the hold ends, so no wake falls in between.
        var counted = known.Given.Attention is { } prompt ? known.Given.Turns.TellAttention(known.Given.Turn, prompt) : known.Given.Turns.Collect(known.Given.Turn);
        known.Hold.Dispose();
        known.Reserved.Dispose();
        return counted ? known.Given : null;
    }

    private async Task ExpireAsync(string id)
    {
        await Task.Delay(hold ?? Hold).ConfigureAwait(false);
        if (!_given.TryGetValue(id, out var known)) return;
        known.Hold.Dispose();
        known.Reserved.Dispose();
        released?.Invoke(known.Given.Lead);
        await Task.Delay(Lifetime).ConfigureAwait(false);
        _given.TryRemove(id, out _);
    }
}
