using Sic.Core.Hosts;
using Sic.Core.Sessions;
using Sic.Core.State;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>A new session known by its folder and its time alone is a pane's only while no other pane there could have made it.</summary>
public sealed class CreationClaimsTests
{
    private const string Folder = "wsl:Ubuntu:/home/me/repo";
    private static readonly DateTimeOffset Start = new(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);
    private readonly CreationClaims _claims = new();

    [Fact]
    public void ALonePane_HasWhatBeganSinceItsLaunch()
    {
        var claim = _claims.Enter("p1", "wcodex1", Folder, Start);
        Assert.True(_claims.IsAlone(claim));
        Assert.Equal(Start, claim.Since);
    }

    [Fact]
    public void TwoUnlinkedPanes_HaveNothingForCertain_WhicheverAsksFirst()
    {
        var first = _claims.Enter("p1", "wcodex1", Folder, Start);
        var second = _claims.Enter("p2", "wcodex1", Folder, Start.AddMinutes(1));
        Assert.False(_claims.IsAlone(first));
        Assert.False(_claims.IsAlone(second));
    }

    [Fact]
    public void AnotherFolderAgentOrDistribution_IsNoRival()
    {
        var claim = _claims.Enter("p1", "wcodex1", Folder, Start);
        _claims.Enter("p2", "wcodex1", Folder + "/sub", Start);
        _claims.Enter("p3", "wcodex1", "wsl:Ubuntu:/home/me/Repo", Start);
        _claims.Enter("p4", "wagy1", Folder, Start);
        _claims.Enter("p5", "wcodex2", "wsl:Debian:/home/me/repo", Start);
        Assert.True(_claims.IsAlone(claim));
    }

    [Fact]
    public void OnceTheOtherIsLinked_TheRestIsThePanesOwn()
    {
        var first = _claims.Enter("p1", "wcodex1", Folder, Start);
        var second = _claims.Enter("p2", "wcodex1", Folder, Start.AddMinutes(1));
        _claims.Leave(first, "one", Start.AddMinutes(2));
        Assert.True(_claims.IsAlone(second));
        Assert.Equal(Start.AddMinutes(1), second.Since);
    }

    [Fact]
    public void OnceTheOtherEndsUnlinked_WhatBeganUntilThenIsNobodys()
    {
        var first = _claims.Enter("p1", "wcodex1", Folder, Start);
        var second = _claims.Enter("p2", "wcodex1", Folder, Start.AddMinutes(1));
        _claims.Leave(first, null, Start.AddMinutes(2));
        Assert.True(_claims.IsAlone(second));
        Assert.Equal(Start.AddMinutes(2) + CreationClaims.Slack, second.Since);
        // Said twice, it changes nothing.
        _claims.Leave(first, null, Start.AddMinutes(9));
        Assert.Equal(Start.AddMinutes(2) + CreationClaims.Slack, second.Since);
    }

    /// <summary>The first is linked and closed while the second still runs unlinked: its session began after the second's launch, and is still not the second's.</summary>
    [Fact]
    public void ALinkedPanesSession_StaysItsOwn_AfterItCloses()
    {
        var first = _claims.Enter("p1", "wcodex1", Folder, Start);
        var second = _claims.Enter("p2", "wcodex1", Folder, Start.AddMinutes(1));
        Assert.Empty(_claims.TakenOf("wcodex1"));
        _claims.Leave(first, "aaaa-ONE", Start.AddMinutes(2));
        Assert.True(_claims.IsAlone(second));
        Assert.Contains("aaaa-one", _claims.TakenOf("wcodex1"));
        // Nor is it that of one started later, nor lost once the second has its own.
        _claims.Leave(second, "two", Start.AddMinutes(3));
        _claims.Enter("p3", "wcodex1", Folder, Start.AddMinutes(4));
        Assert.Equal(["aaaa-ONE", "two"], _claims.TakenOf("wcodex1").Order(StringComparer.Ordinal));
        // Another distribution's agent may hold a copy of the same home.
        Assert.Empty(_claims.TakenOf("wcodex2"));
    }

    /// <summary>Linked by hand and at once started anew, before its claim was let go: the session it had is still kept from the others.</summary>
    [Fact]
    public void ASessionAPaneWentOnFrom_StaysTaken()
    {
        _claims.Enter("p1", "wcodex1", Folder, Start);
        _claims.Enter("p2", "wcodex1", Folder, Start);
        _claims.Take("wcodex1", "one");
        _claims.Enter("p1", "wcodex1", Folder, Start.AddMinutes(1));
        Assert.Contains("one", _claims.TakenOf("wcodex1"));
    }

    /// <summary>A pane restored with its session has it from the start; one of this PC's, or with none yet, takes nothing.</summary>
    [Fact]
    public void APaneMadeWithItsSession_HasTakenIt()
    {
        var pane = new SavedPane("p1", "wcodex1", "Title", "/home/me/app", "/home/me/.codex", "one") { Host = HostTarget.Wsl("Ubuntu") };
        _claims.Take(pane with { SessionId = null });
        _claims.Take(pane with { Host = null });
        Assert.Empty(_claims.TakenOf("wcodex1"));
        _claims.Take(pane);
        _claims.Enter("p2", "wcodex1", Folder, Start);
        Assert.Equal(["one"], _claims.TakenOf("wcodex1"));
    }

    [Fact]
    public void APaneStartedAgain_IsNoRivalOfItself()
    {
        var before = _claims.Enter("p1", "wcodex1", Folder, Start);
        var other = _claims.Enter("p2", "wcodex1", Folder, Start);
        var after = _claims.Enter("p1", "wcodex1", Folder, Start.AddMinutes(3));
        Assert.False(_claims.Holds(before));
        Assert.False(_claims.IsAlone(before));
        _claims.Leave(other, "one", Start.AddMinutes(4));
        Assert.True(_claims.IsAlone(after));
        Assert.Equal(Start.AddMinutes(3), after.Since);
        Assert.Equal(Start.AddMinutes(3) + CreationClaims.Slack, other.Since);
    }
}
