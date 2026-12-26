using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>Whose a lead's call is, and whether a sub-agent is of another conversation than the call (<see cref="LeadCall"/>).</summary>
public class LeadCallTests
{
    /// <summary>
    /// The looks at the lead before a call take a while. "one" is what was known as it arrived, "two" where they found the pane: it went there after the call, or was there already and
    /// nobody had looked.
    /// </summary>
    [Theory]
    // Nothing was entered in the pane since: it was there already, and the call is that one's.
    [InlineData("one", "two", false, "two", false)]
    [InlineData(null, "two", false, "two", false)]
    [InlineData("one", null, false, null, false)]
    // The user entered something: what was known holds, and a pane found elsewhere went on.
    [InlineData("one", "two", true, "one", true)]
    [InlineData("one", "ONE", true, "one", false)]
    [InlineData("one", null, true, "one", false)]
    [InlineData(null, "two", true, "two", false)]
    public void ACall_IsOfTheConversationItCameFrom_HoweverLongTheLooksTake(string? known, string? found, bool entered, string? caller, bool left)
    {
        var call = new LeadCall("lead", known);
        call.Settle(found, entered);
        Assert.Equal((caller, left), (call.Caller(null), call.Left.IsCancellationRequested));
        if (left) Assert.Equal(TeamRefusal.OtherConversation, Assert.Throws<TeamRefusal>(call.ThrowIfLeft).Reason);
        else call.ThrowIfLeft();
        // From then on it is over once the pane is known to be in another.
        call.See("three");
        Assert.Equal(caller is not null, call.Left.IsCancellationRequested);
    }

    /// <summary>The agent's own word comes first: neither what was known, nor what a look finds, nor where the pane goes makes the call another's or ends it, as its turn runs on out of view.</summary>
    [Theory]
    [InlineData("two", "two", true)]
    [InlineData("two", "two", false)]
    [InlineData(null, "two", false)]
    [InlineData("one", null, true)]
    public void ACallItsAgentNames_IsThatConversations_WhereverThePaneIs(string? known, string? found, bool entered)
    {
        var call = new LeadCall("lead", known, "one");
        Assert.Equal("one", call.Caller("two"));
        call.Settle(found, entered);
        call.See("three");
        Assert.Equal("one", call.Caller("three"));
        call.ThrowIfLeft();
        Assert.False(call.IsElsewhere("one", "three"));
        Assert.True(call.IsElsewhere("three", "three"));
    }

    /// <summary>After /new nothing tells for a while where the pane is. A call of the conversation before is that one's still, so another's sub-agent is no more its own than a moment ago.</summary>
    [Fact]
    public void ACallSettled_KeepsAnothersSubAgentsOut_OnceNobodyKnowsWhereThePaneIs()
    {
        var call = new LeadCall("lead", "two");
        call.Settle("two", mayHaveMoved: false);
        Assert.True(call.IsElsewhere("one", "two"));
        Assert.True(call.IsElsewhere("one", null));
        Assert.False(call.IsElsewhere("two", null));
    }

    /// <summary>A pane that went on during a call without a name is another conversation's: neither's sub-agents are the caller's any more, and none of the pane's own tasks and approvals.</summary>
    [Fact]
    public void ACallThePaneWentOnFrom_HasNobody()
    {
        var call = new LeadCall("lead", "one");
        call.Settle("one", mayHaveMoved: false);
        Assert.False(call.LeftBehind("one"));
        Assert.True(call.IsElsewhere("one", "two"));
        Assert.True(call.IsElsewhere("two", "two"));
        Assert.True(call.LeftBehind("two"));
        Assert.False(call.LeftBehind(null));
        Assert.True(new LeadCall("lead", "two", "one").LeftBehind("two"));
    }

    /// <summary>
    /// Codex began A, then B, where the user approved a start, and A was picked up again: its newest session is B still, so B is what the pane is confirmed in, by a call of A's. What was
    /// approved for B is not A's. "named" is the agent's own word, "now" the carrier's.
    /// </summary>
    [Theory]
    [InlineData("A", "A", "B", null)]
    [InlineData("A", null, "B", null)]
    [InlineData(null, "A", "B", null)]
    // A turn of A's from the queue, with the pane in B.
    [InlineData("A", "B", "B", null)]
    // The ordinary lead: one conversation, however it is known, or not at all.
    [InlineData("A", "A", "a", "a")]
    [InlineData(null, "A", "A", "A")]
    [InlineData(null, null, "A", "A")]
    [InlineData("A", null, "A", "A")]
    [InlineData("A", "A", null, null)]
    [InlineData(null, null, null, null)]
    public void AnApproval_IsOnlyForTheConversationThatCalls(string? named, string? now, string? confirmed, string? counts)
    {
        var call = new LeadCall("lead", now, named);
        Assert.Equal(counts, call.Confirmed(confirmed, now));
        call.Settle(now, mayHaveMoved: false);
        Assert.Equal(counts, call.Confirmed(confirmed, now));
    }

    /// <summary>The caller settled as a start was called stays its owner though nothing tells of the pane any more, as after /new while its worktree is made.</summary>
    [Fact]
    public void ACallSettled_StaysItsConversations_OnceNobodyKnowsWhereThePaneIs()
    {
        var call = new LeadCall("lead", "one");
        call.Settle("one", mayHaveMoved: true);
        Assert.Null(call.Named);
        Assert.Equal("one", call.Caller(null));
    }

    /// <summary>A wake reaches the conversation the pane is in: ls promises none to a call of another.</summary>
    [Fact]
    public void AWake_IsPromisedOnlyToTheConversationThePaneIsIn()
    {
        var status = new WakeStatus(true, null, 12);
        var queued = new LeadCall("lead", "two", "one");
        Assert.Equal(WakeReason.Words(WakeReason.OtherConversation), status.For(queued, "two").WhyNot);
        Assert.Same(status, status.For(queued, "one"));
        Assert.Same(status, status.For(queued, null));
        var own = new LeadCall("lead", "two");
        own.Settle("two", mayHaveMoved: false);
        Assert.Same(status, status.For(own, "two"));
        Assert.Same(status, status.For(new LeadCall("lead", null), null));
    }

    /// <summary>For want of knowledge no lead is kept from a sub-agent, whichever side is not known.</summary>
    [Fact]
    public void WhatIsNotKnown_KeepsNobodyOut()
    {
        foreach (var call in new[] { new LeadCall("lead", null), new LeadCall("lead", "one"), new LeadCall("lead", null, "one") })
        {
            call.Settle("one", mayHaveMoved: false);
            Assert.False(call.IsElsewhere(null, "one"));
            Assert.False(call.IsElsewhere(null, "two"));
        }
        var unknown = new LeadCall("lead", null);
        unknown.Settle(null, mayHaveMoved: true);
        Assert.False(unknown.IsElsewhere("one", null));
        Assert.False(unknown.LeftBehind("one"));
        unknown.See("one");
        unknown.See("two");
        unknown.ThrowIfLeft();
        // By where the pane is, before anything is settled.
        Assert.True(new LeadCall("lead", null).IsElsewhere("one", "two"));
    }
}
