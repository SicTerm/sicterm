using System.Text.Json.Nodes;
using Sic.Core.Agents;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

public sealed class AgyPluginTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sic-agy-plugin-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Bundle_StartsSicMcpInPluginMode()
    {
        var folder = AgyPlugin.BundleFolder(_root);
        AgyPlugin.WriteBundle(folder, @"C:\Apps\SicTerm\cli\sic.exe", "0.9.67-trial.1");
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "plugin.json")))!;
        Assert.Equal(("sicterm", "0.9.67"), (manifest["name"]!.GetValue<string>(), manifest["version"]!.GetValue<string>()));
        var server = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "mcp_config.json")))!["mcpServers"]!["sicterm"]!;
        Assert.Equal(@"C:\Apps\SicTerm\cli\sic.exe", server["command"]!.GetValue<string>());
        Assert.Equal(["mcp", "--plugin"], server["args"]!.AsArray().Select(item => item!.GetValue<string>()));
    }

    [Fact]
    public void State_SaysWhetherItStartsThisSic()
    {
        var profile = Path.Combine(_root, "home");
        Assert.Equal(AgyPluginState.Absent, AgyPlugin.State(profile, @"C:\Apps\SicTerm\cli\sic.exe"));
        AgyPlugin.WriteBundle(AgyPlugin.InstalledFolder(profile), @"C:\Apps\SicTerm\cli\sic.exe", "1.0.0");
        Assert.Equal(AgyPluginState.Installed, AgyPlugin.State(profile, @"c:\apps\sicterm\CLI\sic.exe"));
        Assert.Equal(AgyPluginState.Elsewhere, AgyPlugin.State(profile, @"D:\Other\cli\sic.exe"));
        File.WriteAllText(Path.Combine(AgyPlugin.InstalledFolder(profile), "mcp_config.json"), "not json");
        Assert.Equal(AgyPluginState.Elsewhere, AgyPlugin.State(profile, @"C:\Apps\SicTerm\cli\sic.exe"));
    }

    [Fact]
    public void Agy_LeadsThroughThePluginOnly() =>
        Assert.Equal((true, LeadChannel.Plugin), (AgentAdapters.Of("agy").CanLead, AgentAdapters.Of("agy").LeadChannel));
}
