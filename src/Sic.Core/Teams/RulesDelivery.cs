using System.Security.Cryptography;
using System.Text;
using Sic.Core.Limits;

namespace Sic.Core.Teams;

/// <summary>Which rules a pane's agent was last given, by their version, and in which conversation; saved with the pane (<see cref="State.SavedPane.Rules"/>).</summary>
public sealed record SavedRules(string Version, string? Session = null);

/// <summary>Why an agent may no longer have the rules as they are now.</summary>
public enum RulesDue
{
    /// <summary>It has them, as far as SicTerm can tell.</summary>
    None,
    /// <summary>It was given none in this conversation, or SicTerm does not know of it.</summary>
    NotGiven,
    /// <summary>They changed in Settings since.</summary>
    Changed,
    /// <summary>Its conversation was compacted since, so they may be gone from it.</summary>
    Compacted
}

/// <summary>
/// Whether an agent still has the rules it was given: a lead's, which only <c>ls</c> gives whole, and the user's instructions in a
/// sub-agent's brief. SicTerm is told of no compaction by most agents, so it goes by the context readings it has for the pane's
/// header, alike for all: the tokens in use fall by a third or more only when a conversation is compacted. Without readings
/// (usage limits not shown, an agent that reports none) a compaction is not seen. Not thread-safe: the window's thread alone uses it.
/// </summary>
public sealed class RulesDelivery(SavedRules? saved = null)
{
    /// <summary>What is left of the most tokens in use, at most, after a compaction. An agent that only drops old tool output stays above it, as a rule.</summary>
    public const double LeftAfterCompaction = 2.0 / 3;

    /// <summary>A reading: tokens, or the share of the window from an agent that reports only that. The two are never compared.</summary>
    private sealed record Level(string? Session, bool Tokens, double Used)
    {
        public bool IsLike(Level other) => Tokens == other.Tokens && string.Equals(Session, other.Session, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The most in use since the rules were given, and the newest reading.</summary>
    private Level? _most, _last;
    private bool _compacted;

    /// <summary>What to save with the pane; null while nothing was given.</summary>
    public SavedRules? Saved { get; private set; } = saved;

    /// <summary>A text's version: the same for the same words, and no part of them.</summary>
    public static string VersionOf(string? text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text ?? "")))[..12].ToLowerInvariant();

    /// <summary>The agent was given the rules of <paramref name="version"/> in the conversation <paramref name="session"/> (null while it is not known).</summary>
    public void Given(string version, string? session)
    {
        Saved = new(version, session);
        // What is in use now, so a compaction before the next reading shows in that one.
        _most = _last;
        _compacted = false;
    }

    /// <summary>A reading of the pane's context window came in.</summary>
    public void Read(ContextReading? reading)
    {
        if ((reading?.UsedTokens is { } tokens ? tokens : reading?.UsedPercent) is not { } used || used <= 0) return;
        _last = new(reading!.SessionId, reading.UsedTokens is not null, used);
        if (_most is not { } most || !most.IsLike(_last)) { _most = _last; return; }
        if (used <= most.Used * LeftAfterCompaction)
        {
            _compacted = Saved is not null;
            _most = _last;
        }
        else if (used > most.Used) _most = _last;
    }

    /// <summary>Whether the agent, in <paramref name="session"/> now, is to be given the rules of <paramref name="version"/>, and why.</summary>
    public RulesDue Due(string version, string? session)
    {
        if (Saved is not { } saved) return RulesDue.NotGiven;
        if (session is not null)
        {
            // Some agents name a conversation only after its first message.
            if (saved.Session is null) Saved = saved with { Session = session };
            else if (!string.Equals(saved.Session, session, StringComparison.OrdinalIgnoreCase)) return RulesDue.NotGiven;
        }
        return saved.Version != version ? RulesDue.Changed : _compacted ? RulesDue.Compacted : RulesDue.None;
    }

    /// <summary>The line a lead gets with an answer (<c>rules_note</c>) until it calls <c>ls</c>; null when it has the rules.</summary>
    public static string? LeadNote(RulesDue due) => due switch
    {
        RulesDue.NotGiven => "ls has not given its rules in this conversation yet. Call ls and follow them.",
        RulesDue.Changed => "The team rules changed in Settings since the last ls. Call ls and follow them as they are now.",
        RulesDue.Compacted => "This conversation was compacted since the last ls, so the team rules may be gone from it. Call ls and follow them.",
        _ => null
    };

    /// <summary>
    /// What goes after a message to a sub-agent (<see cref="TaskFiles.Write"/>): the user's teammate instructions, when they changed since it
    /// was given them, its conversation was compacted since, or SicTerm has no record of giving them there; null when nothing does.
    /// </summary>
    /// <param name="custom">The instructions as they are now (<see cref="TeamVoice.CustomTeammateInstructions"/>).</param>
    public static string? AfterMessage(string? custom, RulesDue due)
    {
        var why = due switch
        {
            RulesDue.Changed => "changed since they were last given here", RulesDue.Compacted => "given again after a compaction",
            RulesDue.NotGiven => "not recorded as given in this conversation", _ => null
        };
        if (why is null) return null;
        return TeamSkill.Custom(custom) is { } text ? TeamSkill.TeammateHeading + " These were " + why + ":\n" + text
            : due == RulesDue.Changed ? "The user removed the custom instructions from Settings → SicTeams; those given here earlier no longer apply." : null;
    }
}
