using Sic.RigDriver;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>The rules of the test rig's --wsl-teams run that need no distribution (tests\Sic.RigDriver\WslTeamRules.cs).</summary>
public sealed class WslTeamRulesTests
{
    [Fact]
    public void ThePartsRunInTheirOrder_WithTheSubAgentTheBridgeIsCutUnder()
    {
        Assert.Equal(["refusals", "claude", "bridge", "codex"], WslTeamRules.ReadParts(null));
        Assert.Equal(["refusals", "codex"], WslTeamRules.ReadParts("codex, refusals"));
        Assert.Equal(["claude", "bridge"], WslTeamRules.ReadParts("bridge"));
        Assert.Equal(["clean"], WslTeamRules.ReadParts("clean"));
        foreach (var wrong in new[] { "", ",", "clean,claude", "Claude", "all" }) Assert.Throws<ArgumentException>(() => WslTeamRules.ReadParts(wrong));
    }

    [Fact]
    public void ADistributionIsNeverAnOption_AndAParentIsNamedInFull()
    {
        Assert.True(WslTeamRules.IsDistribution("Ubuntu-24.04"));
        foreach (var wrong in new[] { "", "--shutdown", "-d", "a;b", "a/b", "a\nb" }) Assert.False(WslTeamRules.IsDistribution(wrong), wrong);
        Assert.True(WslTeamRules.IsParent("/home/user/checks of mine"));
        foreach (var wrong in new[] { "", "/", "checks", "~/checks", "/home/../etc", "/home/./x", "/home//x", "/home/x/", "/home/a\nb" }) Assert.False(WslTeamRules.IsParent(wrong), wrong);
    }

    [Theory]
    [InlineData("Do you trust the files in this folder?", true)]
    [InlineData("Is this a project you created or one you trust?\n  1. Yes, I trust this folder", true)]
    [InlineData("Do you trust the contents of this directory?", true)]
    [InlineData("Yes, I trust this\n  folder", true)]
    [InlineData("Allow this command to run? A trusted tool asks.", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void AQuestionOfTrustIsKnown(string? screen, bool asks) => Assert.Equal(asks, WslTeamRules.AsksForTrust(screen));

    [Fact]
    public void AWordIsNeverWholeInItsTask_AndIsFoundWhereItsLineWasBroken()
    {
        var (first, second, whole) = WslTeamRules.NewWord();
        Assert.Equal(first + second, whole);
        Assert.NotEqual(whole, WslTeamRules.NewWord().Whole);
        // The task is on the sub-agent's screen as well: it must never pass for the reply.
        foreach (var task in new[] { WslTeamRules.Join(first, second), WslTeamRules.Long(first, second), WslTeamRules.Write(first, second, "made-" + first + ".txt") })
        {
            Assert.Contains(first, task);
            Assert.False(WslTeamRules.Shows(task, whole), task);
            Assert.True(WslTeamRules.Shows(task + "\n" + whole, whole));
        }
        Assert.True(WslTeamRules.Shows(whole[..7] + "\n  " + whole[7..], whole));
        Assert.False(WslTeamRules.Shows(null, whole));
    }

    [Fact]
    public void TheScriptsKnowTheRunsFolderByTheNameAndNoteItWasGiven()
    {
        foreach (var script in new[] { WslTeamRules.MakeFolder, WslTeamRules.FindFolders, WslTeamRules.Sweep })
        {
            Assert.Contains(WslTeamRules.FolderPrefix, script);
            Assert.Contains("/" + WslTeamRules.Note, script);
        }
        // Everything is taken out by a name of the run's: no removal takes a folder with all in it but the run's own, and what its sub-agents left beside their briefs.
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Count(WslTeamRules.Sweep, "rm -rf"));
        Assert.Contains("rm -rf --one-file-system -- \"$d\"", WslTeamRules.Sweep);
        Assert.Contains("find \"$b\" -mindepth 1 -maxdepth 1 ! -name in -exec rm -rf --one-file-system -- {} +", WslTeamRules.Sweep);
        Assert.Contains("[ ! -L \"$s/tasks/$q\" ] || rm -f -- \"$s/tasks/$q\"", WslTeamRules.Sweep);
    }
}
