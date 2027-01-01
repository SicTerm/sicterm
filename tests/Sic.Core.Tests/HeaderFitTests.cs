using Sic.Core.Appearance;
using Xunit;

namespace Sic.Core.Tests;

public sealed class HeaderFitTests
{
    private const double Fixed = 70, Gap = 4;
    private static readonly HeaderParts Plain = new() { Fixed = Fixed, Gap = Gap, Title = 140, Tools = 94, Menu = 22, Model = 60, Context = 62 };
    private static readonly HeaderParts Child = Plain with
    {
        Mode = 70, Role = 60, TeamState = 150, Waiting = 130, Control = 62, ControlShort = 22, Host = 48, Model = 80
    };
    private static readonly HeaderParts Lead = Plain with { State = 58, StateUrgent = true, Chip = 90, ChipShort = 56, Direct = 62, DirectShort = 24, Link = 36 };

    /// <summary>What the parts shown take, the title and every gap counted.</summary>
    private static double Taken(HeaderParts parts, HeaderShown shown)
    {
        double Part(bool there, double size) => there && size > 0 ? size + parts.Gap : 0;
        return parts.Fixed + shown.Title + Part(shown.Tools, parts.Tools) + Part(!shown.Tools, parts.Menu) + Part(shown.Model, parts.Model) + Part(shown.Mode, parts.Mode)
            + Part(shown.Context, parts.Context) + Part(shown.Compactions, parts.Compactions) + Part(shown.Host, parts.Host) + Part(shown.Role, parts.Role) + Part(shown.Link, parts.Link)
            + Part(true, shown.State) + Part(true, shown.TeamState) + Part(true, shown.Waiting) + Part(true, shown.ControlWhole ? parts.Control : parts.ControlShort)
            + Part(shown.Chip, shown.ChipWhole ? parts.Chip : parts.ChipShort) + Part(shown.Direct, shown.DirectWhole ? parts.Direct : parts.DirectShort) + Part(shown.Alert, parts.Alert);
    }

    public static TheoryData<int> Widths => [160, 180, 200, 240, 280, 320, 400, 480, 640, 900, 1400];

    [Theory]
    [MemberData(nameof(Widths))]
    public void WhateverThePane_TheTitleCloseAndTheMenuFit(int width)
    {
        foreach (var parts in new[] { Plain, Child, Lead, Child with { TeamState = 0 }, Child with { Waiting = 0 }, Child with { Waiting = 0, TeamState = 0 },
            Error, Orphan, Child with { Compactions = 34 }, Lead with { Compactions = 34 } })
        {
            var shown = HeaderFit.Fit(width, parts);
            Assert.True(Taken(parts, shown) <= width, $"{Taken(parts, shown)} in {width}");
            Assert.True(shown.Title >= HeaderFit.TitleLeast, $"a title of {shown.Title} in {width}");
        }
    }

    [Theory]
    [MemberData(nameof(Widths))]
    public void AnUrgentStateIsSaidInWordsWhileThereIsRoom(int width)
    {
        if (width < 240) return;
        Assert.True(HeaderFit.Fit(width, Lead).State >= HeaderFit.WordsLeast);
        Assert.True(HeaderFit.Fit(width, Child with { TeamState = 0 }).Waiting >= HeaderFit.WordsLeast);
        // Such as "Not joined to its lead".
        Assert.True(HeaderFit.Fit(width, Child with { Waiting = 0 }).TeamState >= HeaderFit.WordsLeast);
    }

    [Fact]
    public void PartsGoInOrder_AndComeBackInIt()
    {
        var parts = Child with { TeamState = 0, Waiting = 0 };
        var last = 0;
        for (var width = 160; width <= 1000; width++)
        {
            var shown = HeaderFit.Fit(width, parts);
            bool[] order = [shown.ControlWhole, shown.Host, shown.Role, shown.Context, shown.Mode, shown.Model, shown.Tools, shown.Path];
            var count = order.TakeWhile(there => there).Count();
            Assert.Equal(count, order.Count(there => there));
            Assert.True(count >= last, $"fewer parts at {width}");
            last = count;
        }
        Assert.Equal(8, last);
    }

    [Fact]
    public void TheCompactionsGoAfterTheContextAndBeforeTheRole()
    {
        var parts = Child with { TeamState = 0, Waiting = 0, Compactions = 34 };
        var alone = 0;
        for (var width = 160; width <= 1000; width++)
        {
            var shown = HeaderFit.Fit(width, parts);
            bool[] order = [shown.ControlWhole, shown.Host, shown.Role, shown.Compactions, shown.Context, shown.Mode, shown.Model, shown.Tools, shown.Path];
            Assert.Equal(order.TakeWhile(there => there).Count(), order.Count(there => there));
            if (shown is { Compactions: true, Context: false }) alone++;
        }
        Assert.True(alone > 0);
        Assert.True(HeaderFit.Fit(1200, parts).Compactions);
    }

    [Theory]
    [MemberData(nameof(Widths))]
    public void WithoutCompactionsNoRoomIsTakenForThem(int width)
    {
        // As wide as the count and its gap, a header with one shows the rest as one without does.
        var parts = Child with { TeamState = 0, Waiting = 0 };
        var with = HeaderFit.Fit(width + 34 + Gap, parts with { Compactions = 34 });
        if (with.Compactions) Assert.Equal(HeaderFit.Fit(width, parts), with);
    }

    [Fact]
    public void InANarrowHeaderAStateIsWholeOrLeftToItsMark()
    {
        // A pane that waits, "Needs you" being 54 wide.
        var waits = Plain with { State = 54, StateUrgent = true };
        for (var width = 160; width <= 400; width++)
        {
            var shown = HeaderFit.Fit(width, waits);
            Assert.True(shown.State is 0 or 54, $"{shown.State} at {width}");
            if (shown.State > 0) Assert.True(shown.Title >= HeaderFit.TitleBesideWords, $"a title of {shown.Title} at {width}");
        }
        Assert.Equal(0, HeaderFit.Fit(160, waits).State);
        Assert.Equal(54, HeaderFit.Fit(220, waits).State);
        // Larger text needs the room sooner.
        Assert.Equal(0, HeaderFit.Fit(220, waits with { State = 70, Title = 182 }, scale: 1.3).State);
    }

    /// <summary>A pane that runs on after "Folder not found: C:\Repos\Gone".</summary>
    private static readonly HeaderParts Error = Plain with { State = 210, StateUrgent = true, Alert = 14 };
    /// <summary>A sub-agent whose lead has closed, or was never joined: it has a state in its team and no Take over.</summary>
    private static readonly HeaderParts Orphan = Child with { Waiting = 0, Control = 0, ControlShort = 0, Alert = 14 };

    [Theory]
    [MemberData(nameof(Widths))]
    public void UrgentWordsThatAreCutOrLeftOutHaveAMark(int width)
    {
        foreach (var parts in new[] { Error, Orphan })
        {
            var shown = HeaderFit.Fit(width, parts);
            Assert.Equal(shown.State < parts.State || shown.TeamState < parts.TeamState, shown.Alert);
        }
        // What waits has its state's mark, and needs no other.
        Assert.False(HeaderFit.Fit(width, Plain with { State = 54, StateUrgent = true }).Alert);
    }

    [Fact]
    public void TheMarkIsThereWhereTheWordsAreNot_AndGoesWhereTheyAreWhole()
    {
        Assert.True(HeaderFit.Fit(160, Error) is { State: 0, Alert: true });
        Assert.True(HeaderFit.Fit(900, Error) is { State: 210, Alert: false });
    }

    [Theory]
    [InlineData("Error: access denied", true)]
    [InlineData("Folder not found: C:\\Repos\\Gone", true)]
    [InlineData("Error", false)]
    [InlineData("Needs you", false)]
    [InlineData("Running", false)]
    [InlineData(null, false)]
    public void AnErrorIsToldFromAState(string? words, bool error) => Assert.Equal(error, HeaderFit.IsError(words));

    [Fact]
    public void AWideHeaderShowsEverythingWhole()
    {
        var shown = HeaderFit.Fit(1200, Child);
        Assert.True(shown is { Path: true, Tools: true, Model: true, Mode: true, Context: true, Role: true, Host: true, ControlWhole: true });
        Assert.Equal((Child.Title, Child.Waiting, Child.TeamState), (shown.Title, shown.Waiting, shown.TeamState));
    }

    [Fact]
    public void AStateThatWantsNobodyGivesWay_AndALongErrorIsCutAndNotTheTitle()
    {
        Assert.Equal(0, HeaderFit.Fit(200, Plain with { State = 58 }).State);
        foreach (var (width, words) in new[] { (400, HeaderFit.WordsLeast), (600, 150) })
        {
            var error = HeaderFit.Fit(width, Plain with { State = 900, StateUrgent = true });
            Assert.InRange(error.State, words, width / 2);
            Assert.True(error.Title >= HeaderFit.TitleRoom);
        }
    }
}
