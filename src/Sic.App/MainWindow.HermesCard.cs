using Sic.Core.Agents;
using Sic.Core.Terminals;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace Sic.App;

/// <summary>
/// Settings → Agents → Hermes's own rows, under its card's head: the interface its panes start (<see cref="HermesInterface"/>)
/// and Pet images, with a help flyout and a line on what a new pane will show of the pet. Pet images was under Terminal until
/// November 29, 2026; the setting behind it is the same (<see cref="Sic.Core.State.AppPreferences.PetImages"/>).
/// </summary>
internal sealed partial class MainWindow
{
    private TextBlock? _hermesPetLine;

    private StackPanel BuildHermesOptions()
    {
        var options = new StackPanel { Spacing = 8, Margin = new Thickness(34, 10, 4, 2) };

        var choice = new ComboBox { Header = "Interface", MinWidth = 200 };
        foreach (var id in HermesInterface.Choices) choice.Items.Add(new ComboBoxItem { Content = HermesInterface.Label(id), Tag = id });
        choice.SelectedItem = choice.Items.OfType<ComboBoxItem>().First(item => (string)item.Tag == _preferences.HermesInterface);
        Explain(choice, "For new and resumed sessions; open panes keep theirs. Hermes's setting is display.interface in its config.yaml.");
        choice.SelectionChanged += (_, _) =>
        {
            if (choice.SelectedItem is not ComboBoxItem { Tag: string id } || id == _preferences.HermesInterface) return;
            _preferences.HermesInterface = id;
            SavePreferences();
            RefreshHermesPetLine();
        };
        options.Children.Add(choice);

        var petRow = new Grid { ColumnSpacing = 4 };
        petRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        petRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var petImages = new ToggleSwitch { Header = "Pet images", IsOn = _preferences.PetImages };
        petImages.Toggled += async (_, _) =>
        {
            await ApplyTerminalOptionsAsync(preferences => preferences.PetImages = petImages.IsOn);
            RefreshHermesPetLine();
        };
        Explain(petImages, "Hermes's pet as a picture, in its TUI with render_mode kitty");
        petRow.Children.Add(petImages);
        var help = _theme.IconButton(((char)0xE897).ToString(), "About pet images", 28, 14);
        help.VerticalAlignment = VerticalAlignment.Bottom;
        help.Margin = new Thickness(0, 0, 0, 4);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(help, "About pet images");
        help.Flyout = new Flyout { Placement = FlyoutPlacementMode.Bottom, Content = PetImagesHelp() };
        Grid.SetColumn(help, 1); petRow.Children.Add(help);
        options.Children.Add(petRow);

        _hermesPetLine = _theme.Caption("");
        _hermesPetLine.TextWrapping = TextWrapping.Wrap; _hermesPetLine.TextTrimming = TextTrimming.None;
        options.Children.Add(_hermesPetLine);
        RefreshHermesPetLine();
        return options;
    }

    /// <summary>Pet images' help: what draws the pet as a picture, and where each piece is set.</summary>
    private StackPanel PetImagesHelp()
    {
        var stack = new StackPanel { Spacing = 8, MaxWidth = 380 };
        stack.Children.Add(_theme.Eyebrow("Pet images"));
        void Paragraph(string text)
        {
            var block = _theme.BodyText(text, 13);
            block.TextWrapping = TextWrapping.Wrap; block.TextTrimming = TextTrimming.None;
            stack.Children.Add(block);
        }
        void Setting(string text)
        {
            var block = _theme.MonoText(text);
            block.TextWrapping = TextWrapping.Wrap; block.TextTrimming = TextTrimming.None;
            block.Margin = new Thickness(12, 0, 0, 0);
            stack.Children.Add(block);
        }
        Paragraph("Hermes is the only agent that draws its pet as a picture; the other agents are not affected. The picture needs all four of these:");
        Paragraph("1. The TUI: Interface set to TUI, or Hermes's setting with");
        Setting("hermes config set display.interface tui");
        Paragraph("2. Hermes's pet on, in kitty mode, at about the block pet's size:");
        Setting("hermes config set display.pet.enabled true");
        Setting("hermes config set display.pet.render_mode kitty");
        Setting("hermes config set display.pet.scale 1.0");
        Paragraph("3. Pet images on.");
        Paragraph("4. OpenConsole as SicTerm's console host (Settings → About). Under Windows' own host the pet's space stays blank.");
        Paragraph("The TUI has no /pet command; hermes pets and hermes config set change the pet from PowerShell.");
        Paragraph("render_mode kitty applies to Hermes in every terminal, and most others cannot show it.");
        return stack;
    }

    /// <summary>The Hermes card's pet line, from config.yaml as it is now, the interface, Pet images and the console host.</summary>
    private void RefreshHermesPetLine()
    {
        if (_hermesPetLine is null || _preferences.Agents.FirstOrDefault(agent => agent.Id == "hermes") is not { } hermes) return;
        var setup = HermesInterface.ReadPetSetup(hermes.HistoryDirectory, _preferences.HermesInterface);
        _hermesPetLine.Text = HermesInterface.PetLine(setup, _preferences.PetImages, ConsoleHost.Current == ConsoleHost.Packaged);
    }
}
