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
    public void Bundle_CarriesRulesGatedOnSictermsTools()
    {
        var folder = AgyPlugin.BundleFolder(_root);
        AgyPlugin.WriteBundle(folder, @"C:\Apps\SicTerm\cli\sic.exe", "0.9.67");
        var rules = File.ReadAllText(Path.Combine(folder, "rules", "AGENTS.md"));
        Assert.Equal(AgyPlugin.Rules, rules);
        // Every agy session loads the plugin, so the rules say first where they apply.
        Assert.Contains("Only when the sicterm MCP server offers an ls tool in this session; otherwise ignore this file.", rules.Split('\n')[2]);
        Assert.Contains("before starting any task that will change files", rules);
        Assert.Contains("Direct can change at any time", rules);
        Assert.Contains("follow its posture", rules);
        // The team rules come from ls, live, not from the server's instructions, which agy never reads in.
        Assert.Contains("ls also returns rules", rules);
        Assert.Contains("follow the latest ls's rules", rules);
        Assert.DoesNotContain("instructions", rules);
        // Short: a handful of lines.
        Assert.InRange(rules.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length, 3, 7);
    }

    [Fact]
    public void State_IsOutdatedWhenTheRulesFileIsMissingOrDiffers()
    {
        var profile = Path.Combine(_root, "home");
        const string sic = @"C:\Apps\SicTerm\cli\sic.exe";
        var installed = AgyPlugin.InstalledFolder(profile);
        AgyPlugin.WriteBundle(installed, sic, "0.9.67");
        // Line endings aside, the same rules are up to date.
        File.WriteAllText(AgyPlugin.RulesPath(installed), AgyPlugin.Rules.ReplaceLineEndings("\r\n"));
        Assert.Equal(AgyPluginState.Installed, AgyPlugin.State(profile, sic));
        File.WriteAllText(AgyPlugin.RulesPath(installed), "# older rules\n");
        Assert.Equal(AgyPluginState.Outdated, AgyPlugin.State(profile, sic));
        // The rules before ls carried the team rules sent a lead to the server's instructions: such a plugin is Outdated.
        var lsLine = AgyPlugin.Rules.Split('\n').Single(line => line.Contains("ls also returns rules", StringComparison.Ordinal));
        File.WriteAllText(AgyPlugin.RulesPath(installed), AgyPlugin.Rules.Replace(lsLine, "- Before your first spawn, read the sicterm server's instructions (SicTerm's team rules) once."));
        Assert.Equal(AgyPluginState.Outdated, AgyPlugin.State(profile, sic));
        // A plugin from before the rules: no rules folder at all.
        Directory.Delete(Path.Combine(installed, "rules"), recursive: true);
        Assert.Equal(AgyPluginState.Outdated, AgyPlugin.State(profile, sic));
        // Another copy's plugin is Elsewhere, whatever its rules.
        Assert.Equal(AgyPluginState.Elsewhere, AgyPlugin.State(profile, @"D:\Other\cli\sic.exe"));
        // Installing again brings it up to date.
        AgyPlugin.WriteBundle(installed, sic, "0.9.67");
        Assert.Equal(AgyPluginState.Installed, AgyPlugin.State(profile, sic));
    }

    [Fact]
    public void State_IsDisabledWhenAgysConfigTurnsItOff()
    {
        var profile = Path.Combine(_root, "home");
        const string sic = @"C:\Apps\SicTerm\cli\sic.exe";
        var installed = AgyPlugin.InstalledFolder(profile);
        AgyPlugin.WriteBundle(installed, sic, "0.9.67");
        var agyConfig = Path.Combine(profile, ".gemini", "config", "config.json");
        File.WriteAllText(agyConfig, """{"plugins":{"sicterm":{"enabled":false},"other":{"enabled":true}}}""");
        Assert.Equal(AgyPluginState.Disabled, AgyPlugin.State(profile, sic));
        // Disabled outranks Outdated: a plugin agy loads none of does not lead, rules or not.
        File.WriteAllText(AgyPlugin.RulesPath(installed), "# older rules\n");
        Assert.Equal(AgyPluginState.Disabled, AgyPlugin.State(profile, sic));
        AgyPlugin.WriteBundle(installed, sic, "0.9.67");
        // Another copy's plugin stays Elsewhere: installing for this copy comes first.
        Assert.Equal(AgyPluginState.Elsewhere, AgyPlugin.State(profile, @"D:\Other\cli\sic.exe"));
        // Turned back on, or another plugin's switch alone: Installed.
        File.WriteAllText(agyConfig, """{"plugins":{"sicterm":{"enabled":true}}}""");
        Assert.Equal(AgyPluginState.Installed, AgyPlugin.State(profile, sic));
        File.WriteAllText(agyConfig, """{"plugins":{"other":{"enabled":false}}}""");
        Assert.Equal(AgyPluginState.Installed, AgyPlugin.State(profile, sic));
        // An enabled that is not a boolean decides nothing.
        File.WriteAllText(agyConfig, """{"plugins":{"sicterm":{"enabled":"false"}}}""");
        Assert.Equal(AgyPluginState.Installed, AgyPlugin.State(profile, sic));
    }

    [Fact]
    public void State_IsDisabledByThePluginsOwnManifest_UnlessAgysConfigSaysOtherwise()
    {
        var profile = Path.Combine(_root, "home");
        const string sic = @"C:\Apps\SicTerm\cli\sic.exe";
        var installed = AgyPlugin.InstalledFolder(profile);
        AgyPlugin.WriteBundle(installed, sic, "0.9.67");
        var manifest = Path.Combine(installed, "plugin.json");
        var disabled = JsonNode.Parse(File.ReadAllText(manifest))!.AsObject();
        disabled["disabled"] = true;
        File.WriteAllText(manifest, disabled.ToJsonString());
        Assert.Equal(AgyPluginState.Disabled, AgyPlugin.State(profile, sic));
        // agy's config, when it sets a boolean, decides over the manifest.
        var agyConfig = Path.Combine(profile, ".gemini", "config", "config.json");
        File.WriteAllText(agyConfig, """{"plugins":{"sicterm":{"enabled":true}}}""");
        Assert.Equal(AgyPluginState.Installed, AgyPlugin.State(profile, sic));
        // A config that is not JSON, or has no plugins, falls back to the manifest.
        File.WriteAllText(agyConfig, "{ not json");
        Assert.Equal(AgyPluginState.Disabled, AgyPlugin.State(profile, sic));
        File.WriteAllText(agyConfig, "[]");
        Assert.Equal(AgyPluginState.Disabled, AgyPlugin.State(profile, sic));
        // "disabled": false, or not a boolean, is on.
        disabled["disabled"] = false;
        File.WriteAllText(manifest, disabled.ToJsonString());
        Assert.Equal(AgyPluginState.Installed, AgyPlugin.State(profile, sic));
        disabled["disabled"] = "yes";
        File.WriteAllText(manifest, disabled.ToJsonString());
        Assert.Equal(AgyPluginState.Installed, AgyPlugin.State(profile, sic));
        // A malformed config with a malformed manifest leaves Installed and Outdated as they were.
        File.WriteAllText(manifest, "{ broken");
        Assert.Equal(AgyPluginState.Installed, AgyPlugin.State(profile, sic));
        File.WriteAllText(AgyPlugin.RulesPath(installed), "# older rules\n");
        Assert.Equal(AgyPluginState.Outdated, AgyPlugin.State(profile, sic));
    }

    /// <summary>A file that is not there says nothing; one that cannot be read, or not understood, may turn the plugin off.</summary>
    [Fact]
    public void Enablement_IsUnknownWhereWhatDecidesItCannotBeRead()
    {
        var profile = Path.Combine(_root, "home");
        const string sic = @"C:\Apps\SicTerm\cli\sic.exe";
        var installed = AgyPlugin.InstalledFolder(profile);
        AgyPlugin.WriteBundle(installed, sic, "0.9.67");
        var agyConfig = Path.Combine(profile, ".gemini", "config", "config.json");
        var manifest = Path.Combine(installed, "plugin.json");
        Assert.Equal(AgyPluginEnablement.On, AgyPlugin.Enablement(profile));
        foreach (var silent in new[] { "{}", """{"plugins":{}}""", """{"plugins":{"other":{"enabled":false}}}""", """{"plugins":{"sicterm":{}}}""" })
        {
            File.WriteAllText(agyConfig, silent);
            Assert.Equal(AgyPluginEnablement.On, AgyPlugin.Enablement(profile));
        }
        foreach (var unclear in new[] { "", "{ not json", "[]", """{"plugins":[]}""", """{"plugins":{"sicterm":false}}""", """{"plugins":{"sicterm":{"enabled":"false"}}}""" })
        {
            File.WriteAllText(agyConfig, unclear);
            Assert.Equal(AgyPluginEnablement.Unknown, AgyPlugin.Enablement(profile));
        }
        File.WriteAllText(agyConfig, """{"plugins":{"sicterm":{"enabled":false}}}""");
        Assert.Equal(AgyPluginEnablement.Off, AgyPlugin.Enablement(profile));
        // Held by another program, what it says is not known, and the outdated plugin is not updated by itself.
        File.WriteAllText(AgyPlugin.RulesPath(installed), "# older rules\n");
        using (new FileStream(agyConfig, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal((AgyPluginState.Outdated, AgyPluginEnablement.Unknown), (AgyPlugin.State(profile, sic), AgyPlugin.Enablement(profile)));
            var facts = new Sic.Core.Shell.UpgradeFacts(false, false, true, true, AgyPlugin.State(profile, sic), AgyPlugin.Enablement(profile));
            Assert.Equal(Sic.Core.Shell.UpgradeActionState.NeedsClick, Assert.Single(Sic.Core.Shell.UpgradeGate.Detect(facts)).State);
        }
        // agy's config, where it decides, does so whatever the manifest; where it says nothing, a manifest that cannot be read leaves it open.
        File.WriteAllText(manifest, "{ broken");
        File.WriteAllText(agyConfig, """{"plugins":{"sicterm":{"enabled":true}}}""");
        Assert.Equal(AgyPluginEnablement.On, AgyPlugin.Enablement(profile));
        File.Delete(agyConfig);
        Assert.Equal(AgyPluginEnablement.Unknown, AgyPlugin.Enablement(profile));
        // Turned off by the manifest, no config that cannot be read makes it less so.
        File.WriteAllText(manifest, """{"name":"sicterm","disabled":true}""");
        File.WriteAllText(agyConfig, "{ not json");
        Assert.Equal(AgyPluginEnablement.Off, AgyPlugin.Enablement(profile));
    }

    // agy 1.5.31's words when an open session held the plugin (sic.log, December 16, 2026), colors and all.
    private const string HeldOpen = "\u001b[31;1mError: failed to copy plugin: moving the installed plugin C:\\Users\\Alex\\.gemini\\config\\plugins\\sicterm aside: rename C:\\Users\\Alex\\.gemini\\config\\plugins\\sicterm C:\\Users\\Alex\\.gemini\\config\\plugins\\.install-2307835776\\previous: The process cannot access the file because it is being used by another process.\u001b[0m";

    [Fact]
    public void FailedInUse_ReadsAgysRenameLock()
    {
        Assert.True(AgyPlugin.FailedInUse(HeldOpen));
        // Uninstall's words were not recorded; Windows' sharing violation decides there.
        Assert.True(AgyPlugin.FailedInUse("Error: removing C:\\Users\\Alex\\.gemini\\config\\plugins\\sicterm: The process cannot access the file because it is being used by another process."));
        // Localized Windows words: agy's own still say it.
        Assert.True(AgyPlugin.FailedInUse("Error: failed to copy plugin: moving the installed plugin C:\\x\\sicterm aside: rename C:\\x\\sicterm C:\\x\\previous: Der Prozess kann nicht auf die Datei zugreifen."));
    }

    [Fact]
    public void FailedInUse_LeavesOtherFailuresAlone()
    {
        Assert.False(AgyPlugin.FailedInUse(""));
        Assert.False(AgyPlugin.FailedInUse("[ok]    sicterm           ✔ mcpServers  : 1 installed (sicterm)"));
        Assert.False(AgyPlugin.FailedInUse("\u001b[31;1mError: plugin.json: invalid character 'x' looking for beginning of value\u001b[0m"));
        Assert.False(AgyPlugin.FailedInUse("Error: plugin \"sicterm\" is not installed"));
    }

    [Fact]
    public void InUseMessage_NamesTheButtonAndTheSessions()
    {
        Assert.StartsWith("Antigravity plugin not installed", AgyPlugin.InUseMessage(installing: true));
        Assert.Contains("Install works once every Antigravity pane", AgyPlugin.InUseMessage(installing: true));
        Assert.StartsWith("Antigravity plugin not removed", AgyPlugin.InUseMessage(installing: false));
        Assert.Contains("Remove works once every Antigravity pane", AgyPlugin.InUseMessage(installing: false));
        Assert.All([AgyPlugin.InUseMessage(true), AgyPlugin.InUseMessage(false)], text => Assert.Contains("any other agy session", text));
        // Notices state facts: no "you", and the raw CLI words stay in the log.
        Assert.All([AgyPlugin.InUseMessage(true), AgyPlugin.InUseMessage(false)], text => Assert.DoesNotContain("you", text, StringComparison.OrdinalIgnoreCase));
        Assert.All([AgyPlugin.InUseMessage(true), AgyPlugin.InUseMessage(false)], text => Assert.DoesNotContain("rename", text));
    }

    [Fact]
    public void Agy_LeadsThroughThePluginOnly() =>
        Assert.Equal((true, LeadChannel.Plugin), (AgentAdapters.Of("agy").CanLead, AgentAdapters.Of("agy").LeadChannel));
}
