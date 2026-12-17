using Sic.Core.Agents;
using Sic.Core.Terminals;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace Sic.App;

/// <summary>
/// Settings → Agents → Hermes's own rows, first in its card's details (shown by the card's Details button), under a Hermes heading
/// and above a rule and a Command & history heading for the fields every card has: the interface its panes start
/// (<see cref="HermesInterface"/>), Pet images with a help flyout, Open classic CLI for /pet, and lines on where the pet is drawn
/// and what a new pane will show of it. Pet images was under Terminal until December 16, 2026; the setting behind it
/// is the same (<see cref="Sic.Core.State.AppPreferences.PetImages"/>).
/// </summary>
internal sealed partial class MainWindow
{
    private TextBlock? _hermesPetLine;
    private Button? _hermesClassicButton;

    private StackPanel BuildHermesOptions()
    {
        // Inside the details, headed as Hermes's own and set apart by a rule from the command and history fields under it, which
        // every agent's card has; the controls stretch to those fields' width, and the two lines about the pet sit together.
        var options = new StackPanel { Spacing = 10 };
        options.Children.Add(_theme.Eyebrow("Hermes"));

        var choice = new ComboBox { Header = "Interface", MinWidth = 200, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var id in HermesInterface.Choices) choice.Items.Add(new ComboBoxItem { Content = HermesInterface.Label(id), Tag = id });
        choice.SelectedItem = choice.Items.OfType<ComboBoxItem>().First(item => (string)item.Tag == _preferences.HermesInterface);
        Explain(choice, "For new and resumed sessions, sub-agents included; open panes keep theirs. Hermes's setting is display.interface in its config.yaml.");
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

        // One Hermes tab in the classic CLI, where /pet runs, without changing Interface; hidden when Interface is already that.
        var classic = _hermesClassicButton = Theme.TextButton("Open classic CLI for /pet", "A new Hermes tab in the classic CLI, in the workspace's folder; Interface stays as it is");
        classic.HorizontalAlignment = HorizontalAlignment.Left;
        classic.Click += async (_, _) => await OpenHermesClassicAsync();
        options.Children.Add(classic);

        var lines = new StackPanel { Spacing = 3 };
        var caption = _theme.Caption(HermesInterface.PetCaption);
        caption.TextWrapping = TextWrapping.Wrap; caption.TextTrimming = TextTrimming.None;
        lines.Children.Add(caption);
        _hermesPetLine = _theme.Caption("");
        _hermesPetLine.TextWrapping = TextWrapping.Wrap; _hermesPetLine.TextTrimming = TextTrimming.None;
        lines.Children.Add(_hermesPetLine);
        options.Children.Add(lines);
        RefreshHermesPetLine();

        options.Children.Add(new Border { Height = 1, Background = _theme.Stroke, Margin = new Thickness(0, 4, 0, 2) });
        options.Children.Add(_theme.Eyebrow("Command & history"));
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
        Paragraph("/pet (hatch, list, scale, toggle, off) runs in the classic CLI: Open classic CLI for /pet opens one. hermes pets and hermes config set change the pet from PowerShell too.");
        Paragraph("render_mode kitty applies to Hermes in every terminal, and most others cannot show it.");
        return stack;
    }

    /// <summary>
    /// Open classic CLI for /pet: a new Hermes tab started with <c>--cli</c> in the workspace's folder (the focused pane's for a
    /// workspace without one, else the user's profile), the Interface setting left as it is.
    /// </summary>
    private async Task OpenHermesClassicAsync()
    {
        var folder = _workspace?.Home is { } home && Directory.Exists(home) ? home
            : SelectedHost is { } host && FocusedPane(host)?.Descriptor.WorkingDirectory is { Length: > 0 } focused && Directory.Exists(focused) ? focused
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        try { await StartNewAsync("hermes", folder, hermesInterface: HermesInterface.Classic); }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException) { ShowError(exception.Message); }
    }

    /// <summary>
    /// The Hermes card's pet line, from config.yaml as it is now, the interface, Pet images and the console host; and Open classic
    /// CLI for /pet, shown unless Interface is already the classic CLI.
    /// </summary>
    private void RefreshHermesPetLine()
    {
        if (_hermesClassicButton is { } classic) classic.Visibility = _preferences.HermesInterface == HermesInterface.Classic ? Visibility.Collapsed : Visibility.Visible;
        if (_hermesPetLine is null || _preferences.Agents.FirstOrDefault(agent => agent.Id == "hermes") is not { } hermes) return;
        var setup = HermesInterface.ReadPetSetup(hermes.HistoryDirectory, _preferences.HermesInterface);
        _hermesPetLine.Text = HermesInterface.PetLine(setup, _preferences.PetImages, ConsoleHost.Current == ConsoleHost.Packaged);
    }
}
