namespace Sic.Core.Sessions;

/// <summary>
/// How the paths of the machine this runs on compare: without case on Windows, and by their every letter on Linux, where the readers run as
/// <c>sic bridge</c> and /home/me/App and /home/me/app are two folders. Another host's paths are never compared by it (<see cref="Hosts.HostPath"/>).
/// </summary>
internal static class LocalPaths
{
    public static StringComparison Comparison { get; } = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    public static StringComparer Comparer { get; } = StringComparer.FromComparison(Comparison);
}
