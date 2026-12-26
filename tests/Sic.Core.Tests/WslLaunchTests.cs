using System.Text.Json;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.State;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>What wsl.exe is started with, and what the settings keep of a distribution.</summary>
public sealed class WslLaunchTests
{
    private const uint Me = 1000;
    private static readonly string Digest = new('a', 64);
    private static readonly WslInstallation Installed = new("My Distro", new(Me, "/home/me", "/run/user/1000", "/mnt"), "0.9.80", Digest);

    [Theory]
    [InlineData(null, "SICTERM_LAUNCH_PROOF/u")]
    [InlineData("", "SICTERM_LAUNCH_PROOF/u")]
    [InlineData("USERPROFILE/p:GOPATH/l:DEBUG", "USERPROFILE/p:GOPATH/l:DEBUG:SICTERM_LAUNCH_PROOF/u")]
    // SicTerm's own, however they got in, do not get through; nor is one named twice.
    [InlineData("SICTERM_DATA/p:DEBUG:sicterm_token/u:SICTERM_PIPE", "DEBUG:SICTERM_LAUNCH_PROOF/u")]
    [InlineData("SICTERM_LAUNCH_PROOF:DEBUG/w", "DEBUG/w:SICTERM_LAUNCH_PROOF/u")]
    [InlineData("::/u:", "SICTERM_LAUNCH_PROOF/u")]
    public void Wslenv_KeepsTheUsersEntries_AndDropsSicTerms(string? inherited, string merged) => Assert.Equal(merged, WslEnvironment.Merge(inherited, LaunchVariables.Proof));

    [Fact]
    public void Wslenv_WithNothingInIt_IsUnset() => Assert.Null(WslEnvironment.Merge("SICTERM_DATA/p"));

    [Fact]
    public void AShell_HasItsProofInItsEnvironmentAlone()
    {
        var ticket = new LaunchRegistry(new ManualTime()).Register(new(HostTarget.Wsl("My Distro"), Bridges.Instance, "p1", BridgeProtocol.NewGeneration(), 1), Me, new("/home/me/a b"));
        var request = WslLaunch.Shell(@"C:\Windows\System32\wsl.exe", Installed, ticket, @"C:\Users\me", "DEBUG");
        Assert.Equal(["-d", "My Distro", "--exec", "/home/me/.local/share/sicterm/0.9.80/sic", "run", "--instance", Bridges.Instance, "--launch", ticket.Id], request.Arguments);
        var line = WindowsCommandLine.Build(request.Executable, request.Arguments);
        Assert.StartsWith("\"C:\\Windows\\System32\\wsl.exe\" -d \"My Distro\" --exec /home/me/", line);
        Assert.DoesNotContain(ticket.Proof, line);
        // The Linux folder is the bridge's to tell, never this process's to start in.
        Assert.DoesNotContain("/home/me/a b", line);
        Assert.Equal(@"C:\Users\me", request.WorkingDirectory);
        Assert.Null(request.PathPrepend);
        Assert.Null(request.Tool);
        Assert.Equal(ticket.Proof, request.Environment![LaunchVariables.Proof]);
        Assert.Equal("/home/me/.local/share/sicterm/0.9.80/extract", request.Environment[LaunchVariables.ExtractFolder]);
        Assert.Equal("DEBUG:DOTNET_BUNDLE_EXTRACT_BASE_DIR/u:SICTERM_LAUNCH_PROOF/u", request.Environment["WSLENV"]);
        foreach (var name in new[] { "SICTERM_DATA", "SICTERM_PIPE", "SICTERM_TOKEN" }) if (LaunchVariables.Bootstrap.Contains(name)) Assert.Null(request.Environment[name]);
        Assert.DoesNotContain(ticket.Proof, request.ToString());
    }

    [Fact]
    public void ABridge_HasNoSecretAtAll()
    {
        var (arguments, environment) = WslLaunch.Bridge(Installed, "SICTERM_TOKEN/u");
        Assert.Equal(["-d", "My Distro", "--exec", "/home/me/.local/share/sicterm/0.9.80/sic", "bridge"], arguments);
        Assert.Equal("DOTNET_BUNDLE_EXTRACT_BASE_DIR/u", environment["WSLENV"]);
        Assert.Null(environment[LaunchVariables.Proof]);
    }

    [Theory]
    [InlineData("/home/me/a b/", "/home/me/a b")]
    [InlineData(" /srv ", "/srv")]
    [InlineData("~", "/home/me")]
    [InlineData("~/src", "/home/me/src")]
    [InlineData(@"C:\Users\Me", "/mnt/c/Users/Me")]
    [InlineData("src", null)]
    [InlineData("~other", null)]
    [InlineData(@"\\wsl$\Ubuntu\home", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("/home/me\n/x", null)]
    public void AFolder_IsReadAsTheDistributionHasIt(string? text, string? folder) => Assert.Equal(folder, SavedWslHost.Of(Installed).FolderOf(text));

    [Fact]
    public void Settings_KeepADistribution_AndNothingWhereThereIsNone()
    {
        Assert.DoesNotContain("wslHosts", JsonSerializer.Serialize(new AppPreferences(), JsonSerializerOptions.Web));
        var saved = SavedWslHost.Of(Installed);
        Assert.True(saved.Enabled);
        var read = JsonSerializer.Deserialize<AppPreferences>(JsonSerializer.Serialize(new AppPreferences { WslHosts = [saved] }, JsonSerializerOptions.Web), JsonSerializerOptions.Web)!;
        Assert.Equal([saved], read.WslHosts!);
        Assert.Equal(Installed, read.WslHosts![0].Installation);
    }

    [Fact]
    public void ARecord_GoesOnlyWhenItsDistributionIsCertainlyGone()
    {
        var (on, pending) = (SavedWslHost.Of(Installed), SavedWslHost.Of(Installed) with { Distribution = "Debian", Enabled = false, RemovalPending = true });
        Assert.Equal([on, pending], SavedWslHost.Reconcile([on, pending], WslInventory.Unread("Access is denied."))!);
        Assert.Equal([on, pending], SavedWslHost.Reconcile([on, pending], new(true, [new("my distro", 2, false)]) { Unclear = ["Debian"] })!);
        Assert.Equal([on], SavedWslHost.Reconcile([on, pending], new(true, [new("my distro", 2, false)]))!);
        Assert.Null(SavedWslHost.Reconcile([on, pending], WslInventory.Empty));
        Assert.Null(SavedWslHost.Reconcile(null, WslInventory.Empty));
    }

    [Fact]
    public void Settings_ThatNameNoUsableHelper_AreLeftOut()
    {
        var saved = SavedWslHost.Of(Installed);
        Assert.Null(SavedWslHost.Normalize(null));
        Assert.Null(SavedWslHost.Normalize([null, saved with { Distribution = "--shutdown" }, saved with { Home = "me" }, saved with { Home = null! }, saved with { Version = "../x" }, saved with { Digest = "?" }]));
        Assert.Equal([saved], SavedWslHost.Normalize([saved, saved with { Distribution = "MY DISTRO", Enabled = false }])!);
        Assert.False(SavedWslHost.Normalize([saved with { RemovalPending = true }])![0].Enabled);
    }
}
