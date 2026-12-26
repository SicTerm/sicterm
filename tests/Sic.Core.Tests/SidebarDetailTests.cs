using Sic.Core.Appearance;
using Xunit;

namespace Sic.Core.Tests;

public sealed class SidebarDetailTests
{
    private static string Line(string detail, bool urgent = false, string? state = "Working…", string? host = "Ubuntu", string? folder = "web-client", string? model = "Opus 5.6", bool agents = false) =>
        SidebarRows.Line([.. SidebarDetail.Items(detail, new SidebarDetail.Facts(state, urgent, host, folder, model, "Codex"), agents)]);

    [Theory]
    [InlineData("Needs you (permission)", "Needs you")]
    [InlineData("Waiting on prompt", "Waiting on prompt")]
    [InlineData("", "")]
    [InlineData(null, null)]
    public void OnOneLineAStateIsBrief(string? state, string? brief) => Assert.Equal(brief, SidebarDetail.Brief(state));

    [Fact]
    public void Smart_SaysTheTwoMostImportantThings()
    {
        Assert.Equal("Needs you · Ubuntu", Line("smart", urgent: true, state: "Needs you"));
        // That it works is its mark's to say.
        Assert.Equal("Ubuntu · web-client", Line("smart"));
        Assert.Equal("web-client · Opus 5.6", Line("smart", host: null));
        Assert.Equal("Opus 5.6", Line("smart", host: null, folder: null));
        Assert.Equal("", Line("smart", host: null, folder: null, model: null));
    }

    [Fact]
    public void Detailed_SaysAll_AndMinimalOnlyWhatIsUrgent()
    {
        Assert.Equal("Working… · Ubuntu · web-client · Opus 5.6", Line("detailed"));
        Assert.Equal("", Line("minimal"));
        Assert.Equal("Failed", Line("minimal", urgent: true, state: "Failed"));
    }

    [Fact]
    public void ASubAgentApartFromItsLead_SaysSo_BeforeWhereItIs()
    {
        string Apart(string detail, bool urgent = false) => SidebarRows.Line([.. SidebarDetail.Items(detail, new SidebarDetail.Facts("Needs you", urgent, "Ubuntu", "web-client", "Opus 5.6", "Codex", Sic.Core.Teams.TeamRejoin.NotJoined), agentNames: false)]);
        Assert.Equal("Not joined to its lead · Ubuntu", Apart("smart"));
        Assert.Equal("Needs you · Not joined to its lead", Apart("smart", urgent: true));
        Assert.Equal("Needs you · Not joined to its lead · Ubuntu · web-client · Opus 5.6", Apart("detailed"));
        // Minimal says only what waits or failed.
        Assert.Equal("", Apart("minimal"));
    }

    [Theory]
    [InlineData("smart", "Ubuntu · web-client · Codex")]
    [InlineData("detailed", "Working… · Ubuntu · web-client · Opus 5.6 · Codex")]
    [InlineData("minimal", "Codex")]
    public void AgentNames_AreAdded(string detail, string expected) => Assert.Equal(expected, Line(detail, agents: true));

    [Fact]
    public void Shared_NamesTheFolderMostAreInOnce_AndEveryException()
    {
        var (common, rows) = SidebarDetail.Shared(["api", "API", "tests", null], "Harbor");
        Assert.Null(common);
        Assert.Equal(["api", "API", "tests", null], rows);
        (common, rows) = SidebarDetail.Shared(["api", "api", "api", "tests", null], "Harbor");
        Assert.Equal("api", common);
        Assert.Equal([null, null, null, "tests", "Harbor"], rows);
        (common, rows) = SidebarDetail.Shared(["api"], "Harbor");
        Assert.Null(common);
        Assert.Equal(["api"], rows);
    }

    [Fact]
    public void OutsideASplitOrTeam_ARowNamesItsOwnSubfolder_AndNeverTheWorkspace()
    {
        // Sessions of one subfolder under each other all name it, though most are in it, and the one after them, in the workspace's own folder, names nothing.
        var named = SidebarDetail.Named([(false, ["firmware"]), (false, ["firmware"]), (false, ["firmware"]), (false, [null]), (false, ["tests"])], "Weather Station", shared: true);
        Assert.Equal(["firmware", "firmware", "firmware", null, "tests"], named.Select(top => top.Rows.Single()));
        Assert.All(named, top => Assert.Null(top.Line));
    }

    [Fact]
    public void InsideASplitOrTeam_TheHeaderNamesWhatItsRowsShare()
    {
        var tops = new (bool, IReadOnlyList<string?>)[] { (false, ["api"]), (true, ["api", "api", null]), (false, [null]) };
        var named = SidebarDetail.Named(tops, "Harbor", shared: true);
        Assert.Equal("api", named[1].Line);
        Assert.Equal([null, null, "Harbor"], named[1].Rows);
        Assert.Equal(["api"], named[0].Rows);
        Assert.Equal([null], named[2].Rows);
        // With every detail shown, each row says its own.
        named = SidebarDetail.Named(tops, "Harbor", shared: false);
        Assert.Null(named[1].Line);
        Assert.Equal(["api", "api", null], named[1].Rows);
    }

    [Fact]
    public void SharedHost_IsNamedOnlyWhenEverySessionIsOnIt()
    {
        Assert.Equal("Ubuntu", SidebarDetail.SharedHost(["Ubuntu", "Ubuntu"]));
        Assert.Null(SidebarDetail.SharedHost(["Ubuntu", null]));
        Assert.Null(SidebarDetail.SharedHost(["Ubuntu", "Debian"]));
        Assert.Null(SidebarDetail.SharedHost([null, null]));
        Assert.Null(SidebarDetail.SharedHost([]));
    }
}
