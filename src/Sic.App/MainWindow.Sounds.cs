using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Sic.Core.Alerts;
using Sic.Core.Appearance;
using Sic.Core.State;

namespace Sic.App;

/// <summary>
/// The sounds (docs/decisions/completion-sounds.md): the built-in recipes and the user's own WAV files from the sounds folder, chosen
/// under Settings → Alerts for an agent that is ready and for one that needs the user (<see cref="AlertSounds"/>), and one per workspace home folder from Sound… on the workspace's menu (on the folder
/// card until November 8, 2026), which rings for a turn that ends in a pane working in that folder.
/// </summary>
internal sealed partial class MainWindow
{
    private const string PlayGlyph = "", SpeakerGlyph = "";
    /// <summary>The two drop lists with their items by id, and each one's Play. The sound files that could not be used are under the buttons for both, in the first one's line.</summary>
    private CatalogPicker _readySounds = null!, _attentionSounds = null!;
    private Button _playReady = null!, _playAttention = null!;
    private TextBlock _soundProblems => _readySounds.Problems;
    /// <summary>The folder sound flyout, built once, and the folder it is open for.</summary>
    private Flyout? _folderSoundFlyout;
    private ComboBox _folderSoundPicker = null!;
    private TextBlock _folderSoundTitle = null!;
    private string? _soundFolder;
    private bool _syncingFolderSound;

    /// <summary>The folder the user's sound files are read from: sounds, under SIC's data folder.</summary>
    internal string SoundsFolder => Path.Combine(_options.DataDirectory, "sounds");

    /// <summary>The sound for a turn that ended in a working folder: the nearest workspace home's own, or the one chosen in Settings → Alerts.</summary>
    internal Sound SoundFor(string? workingDirectory) =>
        AlertSounds.ForReady(_preferences, Folders, workingDirectory);

    /// <summary>A folder's own sound, or the one chosen in Settings → Alerts: what the flyout's Play plays.</summary>
    private Sound SoundOf(string folder) => SoundCatalog.Find(_preferences.FolderSound.GetValueOrDefault(PinnedFolders.Normalize(folder)) ?? _preferences.Sound);

    private const string ReadySoundSetting = "Sound when an agent is ready", AttentionSoundSetting = "Sound when an agent needs input";

    /// <summary>
    /// Settings → Alerts, its sounds: the drop list for an agent that is ready and the one for an agent that needs the user, each with None
    /// first and a Play of its own; then, for both, the Sounds folder and Reload buttons and the problems line.
    /// </summary>
    private void BuildSoundSettings(StackPanel stack)
    {
        (_readySounds, _playReady) = SoundList(ReadySoundSetting, "Plays when an agent finishes its turn. None turns off this sound only.\n\nDrop custom WAV files in Sounds, then Reload. Both lists show them.",
            "Plays when an agent finishes its turn", "chime ready done finished ding wav audio ring play none mute", ChooseReadySound, () => SoundCatalog.Find(_preferences.Sound));
        (_attentionSounds, _playAttention) = SoundList(AttentionSoundSetting, "Plays for a prompt, a usage limit or a failure, even while SicTerm is active.\n\nThe pane you are using waits 10 seconds for your answer first.\n\nNone turns off this sound only: a turn that stops for one of these out of view then plays the ready sound.",
            "Plays for a prompt, a usage limit or a failure; the pane in use waits for your answer first", "chime ding two-note blocked permission question waits attention needs you sub-agent wav audio ring play none mute",
            ChooseAttentionSound, () => AlertSounds.ForAttention(_preferences));
        FillSoundPickers();
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var folder = Theme.IconTextButton("", "Sounds");
        folder.Click += (_, _) => OpenSoundsFolder();
        var reload = Theme.IconTextButton("", "Reload");
        reload.Click += (_, _) => ReloadSounds(notify: true);
        tools.Children.Add(folder); tools.Children.Add(reload);
        stack.Children.Add(tools);
        stack.Children.Add(_soundProblems);
        RefreshSoundProblems();

        (CatalogPicker, Button) SoundList(string name, string details, string says, string words, Action<string> choose, Func<Sound> chosen)
        {
            var list = new CatalogPicker(_theme, name, StringComparer.OrdinalIgnoreCase);
            list.Box.SelectionChanged += (_, _) => { if (!list.Syncing && list.SelectedId is { } id) choose(id); };
            var row = WithInfo(list.Box, name, details);
            // Play goes with its list: under it, in the same row of the page.
            var play = Theme.IconTextButton(PlayGlyph, "Play");
            AutomationProperties.SetName(play, "Play: " + name);
            play.Margin = new Thickness(0, 8, 0, 0);
            play.Click += (_, _) => PlaySound(chosen());
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(play, row.RowDefinitions.Count - 1); Grid.SetColumnSpan(play, 2);
            row.Children.Add(play);
            RegisterSetting(SettingsTabs.Alerts, name, row, says, words);
            stack.Children.Add(row);
            return (list, play);
        }
    }

    private void PlaySound(Sound sound)
    {
        if (!ChimeSound.Play(sound)) ShowError("The sound did not play: no audio device is available.");
    }

    /// <summary>What the lists call a sound: its name, and for a file cut to the longest length, that it is.</summary>
    private static string SoundLabel(Sound sound) => sound.Cut ? sound.Name + "  (cut to " + SoundCatalog.MaxSeconds + " s)" : sound.Name;

    /// <summary>Fills both drop lists from the catalog as it is now: None, the built-in sounds, then the user's files in file-name order.</summary>
    private void FillSoundPickers()
    {
        foreach (var list in new[] { _readySounds, _attentionSounds })
            list.Fill(SoundCatalog.All.Select(sound => (sound.Id, SoundLabel(sound), sound.BuiltIn ? null : "From your Sounds folder")).Prepend((AlertSounds.None, "None", (string?)null)));
        RefreshSoundPickers();
    }

    /// <summary>Puts each drop list on its own choice: None, the saved sound, or the list's default when that sound is gone; its Play is off with None.</summary>
    private void RefreshSoundPickers()
    {
        if (_attentionSounds is null) return;
        _readySounds.Select(AlertSounds.Ready(_preferences));
        _attentionSounds.Select(AlertSounds.Attention(_preferences));
        (_playReady.IsEnabled, _playAttention.IsEnabled) = (_preferences.ReadyChime, _preferences.AttentionChime);
    }

    /// <summary>The sound files that could not be used, each with its error, under the Sound buttons; nothing while every file reads.</summary>
    private void RefreshSoundProblems() => _readySounds?.ShowProblems(SoundCatalog.Problems.Select(problem => (problem.File, problem.Error)).ToList());

    /// <summary>Settings → Alerts → Sound when an agent is ready: a sound, or None. Saved at once; the next turn that ends reads it.</summary>
    internal void ChooseReadySound(string id)
    {
        AlertSounds.ChooseReady(_preferences, id);
        SavePreferences();
        RefreshSoundPickers();
    }

    /// <summary>Settings → Alerts → Sound when an agent needs input: a sound, or None. Saved at once; the next agent that needs the user reads it.</summary>
    internal void ChooseAttentionSound(string id)
    {
        AlertSounds.ChooseAttention(_preferences, id);
        HearAlertSettings();
        SavePreferences();
        RefreshSoundPickers();
    }

    /// <summary>Settings → Reload: reads the sounds folder again and lists what it holds, in both lists in Settings and in the folder sound flyout.</summary>
    internal IReadOnlyList<SoundProblem> ReloadSounds(bool notify)
    {
        var problems = SoundCatalog.Reload(SoundsFolder);
        foreach (var problem in problems) Diagnostics.Log("sound file " + problem.File + ": " + problem.Error);
        FillSoundPickers();
        FillFolderSoundPicker();
        RefreshSoundProblems();
        if (!notify) return problems;
        var own = SoundCatalog.All.Count - SoundCatalog.BuiltIn.Count;
        var listed = own == 1 ? "1 custom sound loaded" : own + " custom sounds loaded";
        if (problems.Count == 0) NotifyBriefly("Sounds", listed + ".");
        else Notify(InfoBarSeverity.Warning, "Sounds", listed + ". Not loaded: " + string.Join(", ", problems.Select(problem => problem.File)) + ". Details are in Settings → Alerts.");
        return problems;
    }

    /// <summary>Settings → Sounds: opens the sounds folder in File Explorer, making it first. The smoke opens nothing.</summary>
    private void OpenSoundsFolder()
    {
        try
        {
            Directory.CreateDirectory(SoundsFolder);
            if (!_options.SmokeTest) Paths.OpenInExplorer(SoundsFolder);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ShowError("The sounds folder could not be opened: " + exception.Message);
        }
    }

    /// <summary>A flyout at <paramref name="anchor"/> for the folder's sound: Default, then every sound, and Play; one flyout, shown for whichever workspace's home asked.</summary>
    private void ShowFolderSoundFlyout(FrameworkElement anchor, string folder)
    {
        _soundFolder = folder;
        if (_folderSoundFlyout is null)
        {
            var flyout = _folderSoundFlyout = new Flyout { Placement = FlyoutPlacementMode.Bottom };
            var panel = new StackPanel { Spacing = 8 };
            _folderSoundTitle = _theme.BodyText("", 13, 600);
            panel.Children.Add(_folderSoundTitle);
            _folderSoundPicker = new ComboBox { Width = 220 };
            AutomationProperties.SetName(_folderSoundPicker, "Folder sound");
            FillFolderSoundPicker();
            _folderSoundPicker.SelectionChanged += (_, _) =>
            {
                if (_syncingFolderSound || _soundFolder is not { } chosen || _folderSoundPicker.SelectedItem is not ComboBoxItem item) return;
                SetFolderSound(chosen, item.Tag as string);
            };
            panel.Children.Add(_folderSoundPicker);
            var hint = _theme.Tertiary("Plays when an agent in this folder is ready. Default is the ready sound in Settings.");
            hint.TextWrapping = TextWrapping.Wrap; hint.TextTrimming = TextTrimming.None; hint.MaxWidth = 220;
            panel.Children.Add(hint);
            var play = Theme.TextButton("Play", "Hear this folder's sound");
            play.Click += (_, _) => { if (_soundFolder is { } chosen) PlaySound(SoundOf(chosen)); };
            panel.Children.Add(play);
            flyout.Content = panel;
            flyout.Opening += (_, _) => RefreshFolderSoundPicker();
        }
        _folderSoundTitle.Text = "Sound for " + Paths.Leaf(folder);
        _folderSoundFlyout.ShowAt(anchor);
    }

    /// <summary>Fills the flyout's list from the catalog as it is now: Default, then the built-in sounds, then the user's files.</summary>
    private void FillFolderSoundPicker()
    {
        if (_folderSoundPicker is null) return;
        _syncingFolderSound = true;
        try
        {
            _folderSoundPicker.Items.Clear();
            _folderSoundPicker.Items.Add(new ComboBoxItem { Content = "Default", Tag = null });
            foreach (var sound in SoundCatalog.All) _folderSoundPicker.Items.Add(new ComboBoxItem { Content = SoundLabel(sound), Tag = sound.Id });
        }
        finally { _syncingFolderSound = false; }
        RefreshFolderSoundPicker();
    }

    /// <summary>Puts the flyout's list on its folder's sound, or Default, which a sound since gone also shows as.</summary>
    private void RefreshFolderSoundPicker()
    {
        if (_folderSoundPicker is null) return;
        var id = _soundFolder is { } folder ? _preferences.FolderSound.GetValueOrDefault(PinnedFolders.Normalize(folder)) : null;
        _syncingFolderSound = true;
        try
        {
            _folderSoundPicker.SelectedItem = _folderSoundPicker.Items.OfType<ComboBoxItem>().FirstOrDefault(item => id is null ? item.Tag is null : Sound.SameId(item.Tag as string, id))
                ?? _folderSoundPicker.Items[0];
        }
        finally { _syncingFolderSound = false; }
    }

    /// <summary>A folder's sound: saved. Null clears it, back to the default.</summary>
    internal void SetFolderSound(string folder, string? id)
    {
        _preferences.FolderSound = FolderSounds.With(_preferences.FolderSound, folder, id);
        SavePreferences();
    }
}
