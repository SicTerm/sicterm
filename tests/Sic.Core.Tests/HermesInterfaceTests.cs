using System.Text;
using Sic.Core.Agents;
using Xunit;

namespace Sic.Core.Tests;

public sealed class HermesInterfaceTests
{
    private static string Script(AgentDefinition agent, string folder, string? resumeId, string? choice) =>
        Encoding.Unicode.GetString(Convert.FromBase64String(
            AgentLaunchBuilder.Build(@"C:\pwsh.exe", agent, folder, resumeId: resumeId, hermesInterface: choice).Arguments.Last()));

    [Theory]
    [InlineData(null, "'chat' '--in'", "'--resume'")]
    [InlineData("config", "'chat' '--in'", "'--resume'")]
    [InlineData("tui", "'chat' '--tui' '--in'", "'--tui' '--resume'")]
    [InlineData("classic", "'chat' '--cli' '--in'", "'--cli' '--resume'")]
    [InlineData("TUI", "'chat' '--tui' '--in'", "'--tui' '--resume'")]
    [InlineData("nonsense", "'chat' '--in'", "'--resume'")]
    public void Build_PassesTheInterfaceFlagToNewAndResumedHermesSessions(string? choice, string started, string resumed)
    {
        var agent = new AgentDefinition("hermes", "Hermes", "hermes", [], Path.GetTempPath());
        var folder = Path.GetTempPath();
        var id = "local-" + new string('a', 64);
        Assert.Contains("& 'hermes' " + started + " '" + folder + "';", Script(agent, folder, null, choice));
        Assert.Contains("& 'hermes' " + resumed + " '" + id + "' '--in' '" + folder + "';", Script(agent, folder, id, choice));
        if (HermesInterface.Normalize(choice) == HermesInterface.Config)
        {
            Assert.DoesNotContain("--tui", Script(agent, folder, null, choice));
            Assert.DoesNotContain("--cli", Script(agent, folder, id, choice));
        }
    }

    [Fact]
    public void Build_LeavesOtherAgentsWithoutAnInterfaceFlag()
    {
        var agent = new AgentDefinition("codex", "Codex", "codex", [], Path.GetTempPath());
        var script = Script(agent, Path.GetTempPath(), null, HermesInterface.Tui);
        Assert.DoesNotContain("--tui", script);
    }

    [Fact]
    public void ReadPetSetup_ReadsTheDisplayBlockOnly()
    {
        var home = Directory.CreateTempSubdirectory("sic-hermes-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(home, "config.yaml"), """
                model:
                  interface: tui
                  render_mode: kitty
                display:
                  # Tool progress
                  tool_progress: all
                  interface: "tui"   # the modern one
                  skin:
                    render_mode: sixel
                  pet:
                    enabled: true
                    slug: stargate-portal
                    render_mode: 'kitty'
                    scale: 1.0
                pet:
                  enabled: false
                """);
            var setup = HermesInterface.ReadPetSetup(home, HermesInterface.Config);
            Assert.Equal(new PetSetup(Tui: true, PetEnabled: true, RenderMode: "kitty"), setup);
            Assert.True(setup.SendsImage);
            // The choice wins over display.interface.
            Assert.False(HermesInterface.ReadPetSetup(home, HermesInterface.Classic).Tui);
        }
        finally { Directory.Delete(home, recursive: true); }
    }

    [Fact]
    public void ReadPetSetup_TakesHermesDefaultsForMissingKeysAndFiles()
    {
        var home = Directory.CreateTempSubdirectory("sic-hermes-").FullName;
        try
        {
            Assert.Equal(new PetSetup(false, false, "auto"), HermesInterface.ReadPetSetup(home, null));
            File.WriteAllText(Path.Combine(home, "config.yaml"), "display:\n  pet:\n    enabled: false\n  interface: cli\n");
            Assert.Equal(new PetSetup(false, false, "auto"), HermesInterface.ReadPetSetup(home, null));
            Assert.Equal(new PetSetup(true, false, "auto"), HermesInterface.ReadPetSetup(home, HermesInterface.Tui));
        }
        finally { Directory.Delete(home, recursive: true); }
    }

    [Fact]
    public void PetLine_NamesTheFirstThingInTheWay()
    {
        var picture = new PetSetup(true, true, "kitty");
        Assert.Equal("Hermes draws its pet as a picture.", HermesInterface.PetLine(picture, petImages: true, packagedHost: true));
        Assert.Contains("display.pet.enabled", HermesInterface.PetLine(picture with { PetEnabled = false }, true, true));
        Assert.Contains("classic chat", HermesInterface.PetLine(picture with { Tui = false }, true, true));
        Assert.Contains("render_mode is sixel", HermesInterface.PetLine(picture with { RenderMode = "sixel" }, true, true));
        Assert.Contains("Pet images is off", HermesInterface.PetLine(picture, false, true));
        Assert.Contains("Windows' own console host", HermesInterface.PetLine(picture, true, false));
    }
}
