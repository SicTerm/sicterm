using System.Text;
using Sic.Core.Agents;
using Xunit;

namespace Sic.Core.Tests;

public sealed class HermesInterfaceTests
{
    private static string Script(AgentDefinition agent, string folder, string? resumeId, string? choice, IReadOnlyList<string>? extra = null) =>
        Encoding.Unicode.GetString(Convert.FromBase64String(
            AgentLaunchBuilder.Build(@"C:\pwsh.exe", agent, folder, resumeId: resumeId, extraArguments: extra, hermesInterface: choice).Arguments.Last()));

    [Theory]
    [InlineData("tui", "'chat' '--tui' '--in' '.';", "'--tui' '--resume'")]
    [InlineData("classic", "'chat' '--cli' '--in' '.';", "'--cli' '--resume'")]
    [InlineData("config", "'chat' '--in' '.';", "'--resume'")]
    [InlineData("TUI", "'chat' '--tui' '--in' '.';", "'--tui' '--resume'")]
    // A choice SicTerm does not know is the default, the TUI.
    [InlineData("nonsense", "'chat' '--tui' '--in' '.';", "'--tui' '--resume'")]
    public void Build_PassesTheInterfaceFlagToNewAndResumedHermesSessions(string choice, string started, string resumed)
    {
        var agent = new AgentDefinition("hermes", "Hermes", "hermes", [], Path.GetTempPath());
        var folder = Path.GetTempPath();
        var id = "local-" + new string('a', 64);
        Assert.Contains("& 'hermes' " + started, Script(agent, folder, null, choice));
        Assert.Contains("& 'hermes' " + resumed + " '" + id + "' '--in' '.';", Script(agent, folder, id, choice));
        if (HermesInterface.Normalize(choice) == HermesInterface.Config)
        {
            Assert.DoesNotContain("--tui", Script(agent, folder, null, choice));
            Assert.DoesNotContain("--cli", Script(agent, folder, id, choice));
        }
    }

    [Fact]
    public void Build_PutsChatBeforeASubAgentsOptionsAndFirstMessage()
    {
        // chat's options come after it: the interface, the folder, then the profile's options and -q with the first message.
        var agent = new AgentDefinition("hermes", "Hermes", "hermes", ["--provider", "auto"], Path.GetTempPath());
        var script = Script(agent, Path.GetTempPath(), null, HermesInterface.Tui, ["--yolo", .. AgentAdapters.FirstPromptArguments("hermes", "Read the task file. Task n1.")!]);
        Assert.Contains("& 'hermes' '--provider' 'auto' 'chat' '--tui' '--in' '.' '--yolo' '-q' 'Read the task file. Task n1.';", script);
        Assert.Contains("& 'hermes' 'chat' '--cli' '--in' '.' '-q' 'go';", Script(agent with { Arguments = [] }, Path.GetTempPath(), null, HermesInterface.Classic, ["-q", "go"]));
    }

    [Fact]
    public void Build_WithoutAChoiceAddsNoFlag_AndOtherAgentsNeverGetOne()
    {
        var hermes = new AgentDefinition("hermes", "Hermes", "hermes", [], Path.GetTempPath());
        Assert.Contains("& 'hermes' 'chat' '--in' '.';", Script(hermes, Path.GetTempPath(), null, null));
        var codex = new AgentDefinition("codex", "Codex", "codex", [], Path.GetTempPath());
        Assert.DoesNotContain("--tui", Script(codex, Path.GetTempPath(), null, HermesInterface.Tui));
    }

    [Fact]
    public void Choices_PutTheTuiFirstAsTheDefault()
    {
        Assert.Equal([HermesInterface.Tui, HermesInterface.Classic, HermesInterface.Config], HermesInterface.Choices);
        Assert.Equal(["TUI", "Classic CLI", "Hermes's setting"], HermesInterface.Choices.Select(HermesInterface.Label));
        Assert.Equal(HermesInterface.Tui, HermesInterface.Normalize(null));
        Assert.Equal(HermesInterface.Tui, new Sic.Core.State.AppPreferences().HermesInterface);
        Assert.Equal(HermesInterface.Config, HermesInterface.Normalize(" Config "));
        Assert.Equal("--cli", HermesInterface.Flag(HermesInterface.Classic));
        Assert.Null(HermesInterface.Flag(HermesInterface.Config));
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
            Assert.Equal(new PetSetup(false, false, "auto"), HermesInterface.ReadPetSetup(home, HermesInterface.Config));
            File.WriteAllText(Path.Combine(home, "config.yaml"), "display:\n  pet:\n    enabled: false\n  interface: cli\n");
            Assert.Equal(new PetSetup(false, false, "auto"), HermesInterface.ReadPetSetup(home, HermesInterface.Config));
            // No choice saved is the TUI.
            Assert.Equal(new PetSetup(true, false, "auto"), HermesInterface.ReadPetSetup(home, null));
        }
        finally { Directory.Delete(home, recursive: true); }
    }

    [Fact]
    public void PetLine_NamesTheFirstThingInTheWay()
    {
        var picture = new PetSetup(true, true, "kitty");
        Assert.Equal("Hermes draws its pet as a picture.", HermesInterface.PetLine(picture, petImages: true, packagedHost: true));
        Assert.Contains("display.pet.enabled", HermesInterface.PetLine(picture with { PetEnabled = false }, true, true));
        Assert.Contains("classic CLI draws the pet in blocks", HermesInterface.PetLine(picture with { Tui = false }, true, true));
        Assert.Contains("render_mode is sixel", HermesInterface.PetLine(picture with { RenderMode = "sixel" }, true, true));
        Assert.Contains("Pet images is off", HermesInterface.PetLine(picture, false, true));
        Assert.Contains("Windows' own console host", HermesInterface.PetLine(picture, true, false));
    }

    [Fact]
    public void PetCaption_StatesWhereThePetIsDrawnAndWherePetRuns()
    {
        Assert.Contains("TUI draws the pet", HermesInterface.PetCaption);
        Assert.Contains("/pet commands (hatch, list, scale, toggle, off) run in the classic CLI", HermesInterface.PetCaption);
        Assert.DoesNotContain("you", HermesInterface.PetCaption, StringComparison.OrdinalIgnoreCase);
    }
}
