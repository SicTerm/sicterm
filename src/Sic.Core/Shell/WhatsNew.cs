using Sic.Core.State;

namespace Sic.Core.Shell;

/// <summary>What's new: the notes of a release, before its update is installed and once after, on an existing install alone.</summary>
public static class WhatsNew
{
    public static string Title(string version) => "What's new in SicTerm " + version;

    /// <summary>
    /// Whether this launch is the first of <paramref name="current"/> on an install that ran only versions before it, which shows the notes once
    /// (<see cref="Shown"/>). Going back to an older version shows none, nor does coming forward again to one that was seen. A fresh install has <paramref name="current"/> for its last seen version from its first launch on, so it never does. An install
    /// from before the version was kept (0.9.82 and earlier) has none, and is an upgrade; so is one whose last seen version cannot be read.
    /// </summary>
    /// <param name="existing">Whether there was a settings file before this launch wrote one.</param>
    public static bool DueAtLaunch(AppPreferences preferences, bool existing, string current)
    {
        if (!existing) preferences.LastSeenVersion = current;
        return IsNewer(current, preferences.LastSeenVersion);
    }

    /// <summary>The notes of <paramref name="current"/> are up: they do not come by themselves again. The highest version seen is the one kept.</summary>
    public static void Shown(AppPreferences preferences, string current)
    {
        if (IsNewer(current, preferences.LastSeenVersion)) preferences.LastSeenVersion = current;
    }

    private static bool IsNewer(string current, string? seen) =>
        current != seen && (ReleaseVersion.Compare(seen, seen) is null || ReleaseVersion.Compare(current, seen) > 0);

    /// <summary>The release's page on GitHub, for notes that are not at hand; the page of all releases for a version that could not be a tag's.</summary>
    public static string ReleasePage(string repository, string? version) =>
        version is { Length: > 0 and <= 64 } && version.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-') ? repository + "/releases/tag/v" + version : repository + "/releases";
}
