using Sic.Core.Alerts;
using Sic.Core.State;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>The two sounds of Settings → Alerts: what each list shows, what a choice in it changes, and what comes back from the file.</summary>
[Collection("Sound catalog")]
public sealed class AlertSoundsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sic-alert-sounds-" + Guid.NewGuid().ToString("N"));
    public AlertSoundsTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static (string Ready, string Attention) Lists(AppPreferences settings) => (AlertSounds.Ready(settings), AlertSounds.Attention(settings));

    private JsonStateStore<AppPreferences> Store => new(Path.Combine(_root, "settings.json"));
    private AppPreferences Restart(AppPreferences settings) { Store.Save(settings); return Launch(); }
    private AppPreferences Launch() => Store.Load(() => throw new InvalidOperationException("The file was not read."));

    [Fact]
    public void ANewInstall_HasTheChimeForReady_AndTheTwoNoteForNeedsInput()
    {
        Assert.Equal(("chime", "two-note"), Lists(new()));
        Assert.Equal(("chime", "two-note"), Lists(Restart(new())));
        Assert.Equal("Two-note", SoundCatalog.DefaultAttention.Name);
    }

    /// <summary>Each None turns off its own sound alone, by what the lists show and by what rings, and a sound chosen after it is on again. All of it comes back.</summary>
    [Fact]
    public void EachNone_IsItsOwn_AndASoundChosenAfterItIsOnAgain()
    {
        var settings = new AppPreferences();
        void Is(string ready, string attention)
        {
            settings = Restart(settings);
            Assert.Equal((ready, attention), Lists(settings));
            var gate = new AlertGate(new ManualTime());
            Assert.Equal(ready != AlertSounds.None, gate.Ready(settings.ReadyChime));
            Assert.Equal(attention != AlertSounds.None, gate.Attention(settings.AttentionChime));
            settings = Restart(settings);
            Assert.Equal((ready, attention), Lists(settings));
        }
        AlertSounds.ChooseReady(settings, AlertSounds.None);
        Is(AlertSounds.None, "two-note");
        AlertSounds.ChooseAttention(settings, AlertSounds.None);
        Is(AlertSounds.None, AlertSounds.None);
        AlertSounds.ChooseReady(settings, "tada");
        Is("tada", AlertSounds.None);
        AlertSounds.ChooseAttention(settings, "glass");
        Is("tada", "glass");
        AlertSounds.ChooseReady(settings, AlertSounds.None);
        Is(AlertSounds.None, "glass");
    }

    [Fact]
    public void BothMayBeTheSameSound()
    {
        var settings = new AppPreferences();
        AlertSounds.ChooseReady(settings, "ding");
        AlertSounds.ChooseAttention(settings, "ding");
        settings = Restart(settings);
        Assert.Equal(("ding", "ding"), Lists(settings));
        Assert.Same(AlertSounds.ForReady(settings, [], null), AlertSounds.ForAttention(settings));
    }

    /// <summary>The switch that the needs-input list took the place of: off is None and stays off, on is the Two-note.</summary>
    [Theory]
    [InlineData("{\"ReadyChime\":true,\"AttentionChime\":false}", "chime", "")]
    [InlineData("{\"ReadyChime\":false,\"AttentionChime\":false,\"OnDefaultsTaken\":true}", "", "")]
    [InlineData("{\"ReadyChime\":false,\"AttentionChime\":true,\"OnDefaultsTaken\":true}", "", "two-note")]
    [InlineData("{\"Sound\":\"ding\",\"AttentionChime\":true}", "ding", "two-note")]
    [InlineData("{}", "chime", "two-note")]
    public void AFileFromBeforeTheList_ReadsByItsSwitch(string json, string ready, string attention)
    {
        File.WriteAllText(Store.FilePath, json);
        var settings = Launch();
        for (var launch = 0; launch < 3; launch++)
        {
            Assert.Equal((ready, attention), Lists(settings));
            settings = Restart(settings);
        }
        // Off is no longer for good: a sound chosen in the list is on.
        AlertSounds.ChooseAttention(settings, "two-note");
        Assert.Equal((ready, "two-note"), Lists(Restart(settings)));
    }

    /// <summary>A file that is gone is each list's own default, and stays chosen for its return.</summary>
    [Fact]
    public void ASoundThatIsGone_FallsBackToTheListsOwnDefault()
    {
        var settings = Restart(new() { Sound = "gone.wav", AttentionSound = "gone.wav" });
        Assert.Equal(("chime", "two-note"), Lists(settings));
        Assert.Equal(("gone.wav", "gone.wav"), (settings.Sound, settings.AttentionSound));
        Assert.Equal(("chime", "two-note"), (AlertSounds.ForReady(settings, [], null).Id, AlertSounds.ForAttention(settings).Id));
        foreach (var nothing in new[] { null, "", "  " }) Assert.Equal("two-note", SoundCatalog.NormalizeAttention(nothing));
        Assert.Equal("glass", SoundCatalog.NormalizeAttention(" glass "));
    }

    [Fact]
    public void AFoldersOwnSound_IsForReadyAlone()
    {
        var settings = new AppPreferences { Sound = "bell", AttentionSound = "glass", FolderSound = FolderSounds.With(null, @"C:\work", "tada") };
        Assert.Equal("tada", AlertSounds.ForReady(settings, [@"C:\work"], @"C:\work\app").Id);
        Assert.Equal("bell", AlertSounds.ForReady(settings, [@"C:\work"], @"C:\other").Id);
        Assert.Equal("glass", AlertSounds.ForAttention(settings).Id);
        // Nor is what needs the user moved away from a folder's sound that is the same.
        settings.AttentionSound = "tada";
        Assert.Equal("tada", AlertSounds.ForAttention(settings).Id);
    }
}
