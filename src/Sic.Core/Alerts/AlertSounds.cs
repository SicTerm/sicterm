using Sic.Core.State;

namespace Sic.Core.Alerts;

/// <summary>
/// The two sounds of Settings → Alerts, as its two lists have them: one for an agent that is ready, one for an agent that needs the user. Each is a
/// sound of the <see cref="SoundCatalog"/> or none, whatever the other is, and both may be the same. None keeps the sound chosen before it in the file.
/// </summary>
public static class AlertSounds
{
    /// <summary>The lists' first entry, None; no sound has an empty id.</summary>
    public const string None = "";

    /// <summary>What the ready list shows: None, the sound chosen, or the chime where that one is gone.</summary>
    public static string Ready(AppPreferences settings) => settings.ReadyChime ? SoundCatalog.Find(settings.Sound).Id : None;

    /// <summary>What the needs-input list shows: None, the sound chosen, or <see cref="SoundCatalog.DefaultAttention"/> where that one is gone.</summary>
    public static string Attention(AppPreferences settings) => settings.AttentionChime ? ForAttention(settings).Id : None;

    public static void ChooseReady(AppPreferences settings, string id)
    {
        settings.ReadyChime = id != None;
        if (settings.ReadyChime) settings.Sound = SoundCatalog.Normalize(id);
    }

    public static void ChooseAttention(AppPreferences settings, string id)
    {
        settings.AttentionChime = id != None;
        if (settings.AttentionChime) settings.AttentionSound = SoundCatalog.NormalizeAttention(id);
    }

    /// <summary>The sound of a turn that ended in <paramref name="folder"/>: that of the nearest of <paramref name="listed"/> with one of its own, else the one chosen.</summary>
    public static Sound ForReady(AppPreferences settings, IEnumerable<string> listed, string? folder) =>
        SoundCatalog.Find(FolderSounds.For(listed, settings.FolderSound, folder) ?? settings.Sound);

    /// <summary>The sound of an agent that needs the user: the same in every folder.</summary>
    public static Sound ForAttention(AppPreferences settings) => SoundCatalog.FindAttention(settings.AttentionSound);
}
