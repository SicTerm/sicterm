using System.Security.Cryptography;
using System.Text;
using Sic.Core.Teams;

namespace Sic.Core.Consult;

/// <summary>An answer of a consulted agent, and which one it is.</summary>
public sealed record ConsultAnswer(int Number, string Text)
{
    /// <summary>
    /// The answer as it goes into the asking agent's prompt, or onto the clipboard. Whoever puts it there never sends it: what is made of it is the user's.
    /// </summary>
    public string For(string agent) => "Second opinion from " + TeamText.OneLine(agent, 80) + " — let me know what you agree or disagree with:\n\n" + TeamText.Clean(Text).Trim();

    /// <summary>What an answer is known by after a restart, which says nothing of its words.</summary>
    public string Mark => MarkOf(Text);

    public static string MarkOf(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
}

/// <summary>
/// Which of a consulted agent's replies is its answer: the reply to the request that carries the question's nonce, and after that the last reply of every
/// later turn, so that a follow-up asked in its pane moves the answer on. Words are an answer only once the turn is over: by the agent's own record of
/// that, or with the agent at rest and the same words read twice. All of it is of one conversation, the one that holds that first request: nothing read of
/// another is an answer.
/// </summary>
/// <param name="nonce">What the first request carries; null when it is not known, and no reply counts then.</param>
/// <param name="session">The conversation, where it is known beforehand; else it is the first one shown to hold that request.</param>
/// <param name="offered">The mark of the answer offered before a restart, which is not offered again.</param>
public sealed class ConsultWatch(string? nonce, string? session = null, string? offered = null)
{
    private string? _pending;
    /// <summary>The first request's turn is over, whatever came of it.</summary>
    private bool _later = offered is not null;
    /// <summary>That turn came to nothing, and nothing was asked since: what it said until then is no answer.</summary>
    private bool _unanswered;

    /// <summary>The consultation's own conversation; null while it is not known.</summary>
    public string? Session { get; private set; } = session;

    /// <summary>The newest answer; null before there is one.</summary>
    public ConsultAnswer? Latest { get; private set; }

    /// <summary>Whether what was read last needs another look to count.</summary>
    public bool Pending => _pending is not null;

    /// <summary>Whether there is a first answer, and the question's file is needed no more. A turn that came to nothing may be asked to go on, which takes the file again.</summary>
    public bool FirstOver => Latest is not null || offered is not null;

    /// <summary>Whether a look needs the first request's turn.</summary>
    public bool NeedsMark => !_later || Session is null;

    /// <summary>One look at the transcript; an answer when it shows one that was not offered yet.</summary>
    /// <param name="read">The conversation that was read.</param>
    /// <param name="marked">The first request's turn (<see cref="TranscriptTail.ConsultReply"/>); null while there is no such request. Not needed once <see cref="NeedsMark"/> is over.</param>
    /// <param name="messages">The newest messages, oldest first.</param>
    /// <param name="atRest">Whether the agent is neither at work nor waiting for the user.</param>
    public ConsultAnswer? Look(string? read, MarkedTurn? marked, IReadOnlyList<TranscriptMessage> messages, bool atRest)
    {
        if (nonce is null || read is null || Session is null && marked is null) return Nothing();
        Session ??= read;
        if (!PaneProof.Same(Session, read)) return Nothing();
        string? reply = null;
        var closed = false;
        if (!_later)
        {
            if (marked is null) return Nothing();
            if (marked is { Aborted: false, Failure: null, Reply: { } own } && own.Trim().Length > 0) (reply, closed) = (own, marked.Closed);
            // Cut off, failed, or gone on from by another request: what the user got out of it afterwards is the answer.
            else if (marked.Closed) (_later, _unanswered) = (true, !marked.AskedSince);
        }
        if (_later)
        {
            if (messages.LastOrDefault(message => message.Role == "user" && ConsultPacket.Counts(message)) is { } asked && !TranscriptTail.Requests(asked.Text, nonce)) _unanswered = false;
            reply = _unanswered ? null : NewestOf(messages);
        }
        if (reply is null || !closed && !atRest) return Nothing();
        if (!closed && _pending != reply) { _pending = reply; return null; }
        (_pending, _later) = (null, true);
        // The two ways it is read may differ by a line's end.
        if (Latest?.Text.Trim() == reply.Trim()) return null;
        var answer = new ConsultAnswer((Latest?.Number ?? 0) + 1, reply);
        var known = Latest is null && offered == answer.Mark;
        Latest = answer;
        return known ? null : answer;
    }

    private ConsultAnswer? Nothing() { _pending = null; return null; }

    /// <summary>The reply the conversation ends on; null while it ends on a request, on words before a tool's call, on other work, or on a turn that was cut off or failed.</summary>
    internal static string? NewestOf(IReadOnlyList<TranscriptMessage> messages)
    {
        for (var index = messages.Count - 1; index >= 0; index--)
        {
            var message = messages[index];
            if (message.Unmarked || message.Aborts || message.UsesTool || message.StartsTurn || message.Failure is not null) return null;
            if (ConsultPacket.Counts(message)) return message.Role == "assistant" ? message.Text : null;
        }
        return null;
    }

    /// <summary>The first request's turn among <paramref name="messages"/>, for a transcript that is read on another host as its messages alone.</summary>
    /// <remarks>Messages have no record of a turn's end, so a failure is said of its last words, which it follows.</remarks>
    public static MarkedTurn? Marked(IReadOnlyList<TranscriptMessage> messages, string nonce) => messages.Any(message => message.Unmarked) ? null
        : TranscriptTail.Answer([.. messages.SelectMany(message => message is { Failure: { } failure, EndsTurn: false }
            ? [message with { Failure = null }, new TranscriptMessage("turn", "", message.At, null) { EndsTurn = true, Failure = failure }] : new[] { message })], nonce);
}
