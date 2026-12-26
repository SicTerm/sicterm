using Sic.Core.Sessions;

namespace Sic.Core.Hosts;

/// <summary>What a look at a folder found: it is there, there is nothing of that name, or the look itself failed or found something else.</summary>
public enum HostFolder { Found, Missing, Unavailable }

/// <summary>
/// What SicTerm asks of the host a pane or an agent is on: its folders, as the host itself writes and resolves them, and its
/// user's home and temporary folders. Paths are the host's own, never keys. <see cref="LocalHostRuntime"/> is this PC's Windows.
/// </summary>
public interface IHostRuntime
{
    HostTarget Host { get; }

    /// <summary>The full path without a trailing separator; null for one that is not a full path here.</summary>
    string? FullPath(string? path);

    HostFolder Look(string path);

    /// <summary>The folder's final path, every link along it followed; null for one that cannot be opened.</summary>
    string? Resolve(string path);

    /// <summary>The user's home folder.</summary>
    string UserHome { get; }

    /// <summary>The folder for temporary files.</summary>
    string TempFolder { get; }
}

/// <summary>This PC's Windows, through the calls SicTerm has always made.</summary>
public sealed class LocalHostRuntime : IHostRuntime
{
    public static LocalHostRuntime Instance { get; } = new();

    private LocalHostRuntime() { }

    public HostTarget Host => HostTarget.Local;

    public string? FullPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    public HostFolder Look(string path)
    {
        try { return File.GetAttributes(path).HasFlag(FileAttributes.Directory) ? HostFolder.Found : HostFolder.Unavailable; }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return HostFolder.Missing; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return HostFolder.Unavailable; }
    }

    public string? Resolve(string path) => FolderIdentity.Resolved(path);

    public string UserHome => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public string TempFolder => Path.GetTempPath();
}
