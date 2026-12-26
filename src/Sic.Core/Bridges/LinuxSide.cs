using System.Runtime.Versioning;
using Sic.Core.Agents;
using Sic.Core.Hosts;

namespace Sic.Core.Bridges;

/// <summary>The machine <c>sic</c> runs on, as the work for SicTerm's sub-agents needs it (<see cref="HostWork"/>).</summary>
[SupportedOSPlatform("linux")]
internal sealed class LinuxSide(LinuxMachine machine) : IHostSide
{
    private readonly Lazy<string?> _home = new(() => HostPath.NormalizePosix(machine.Home) is { } home && LinuxNative.StatPath(home) is { Found: BridgeStat.Folder, Resolved: { } resolved } ? resolved : null);

    public string? Home => _home.Value;

    public BridgeStat Look(string path) => LinuxNative.StatPath(path);

    public string? StorageProblem(string path, bool destination)
    {
        if (LinuxAgentProbe.IsWindowsPath(path, machine.WindowsMounts, null)) return path + " is on a Windows drive. A worktree needs a repository in the distribution's own files.";
        string? system = null;
        try { system = LinuxNative.MountOf(path) is { } mount ? LinuxAgentProbe.FileSystemOf(File.ReadAllText("/proc/self/mountinfo"), mount) : null; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return StorageProblem(path, system, destination);
    }

    /// <summary>Why git's files are not to be kept on <paramref name="system"/>; null when they may.</summary>
    internal static string? StorageProblem(string path, string? system, bool destination) => system switch
    {
        null => "The file system " + path + " is on could not be told.",
        "9p" or "drvfs" or "virtiofs" => path + " is on a Windows drive. A worktree needs a repository in the distribution's own files.",
        "tmpfs" or "ramfs" when destination => path + " is kept in memory, and a worktree has to outlive a restart.",
        _ => null
    };

    public IPrivateFolder OpenState(string name, bool create) => LinuxNative.OpenState(Home ?? throw new IOException("The user has no home folder."), name, create);

    public string? Git => (machine.Environment.GetValueOrDefault("PATH") ?? "").Split(':').Select(HostPath.NormalizePosix).OfType<string>()
        .Append("/usr/bin").Where(folder => !LinuxAgentProbe.IsWindowsPath(folder, machine.WindowsMounts, null))
        .Select(folder => (folder == "/" ? "" : folder) + "/git").FirstOrDefault(path => LinuxAgentProbe.Problem(machine, path) is null);

    public string? ReadText(string path) => machine.ReadText(path);

    public IReadOnlyList<string> Files(string folder)
    {
        try { return Directory.Exists(folder) ? [.. Directory.EnumerateFiles(folder).Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal).Take(256)] : []; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return []; }
    }

    public async Task<(byte[]? Output, string? Problem)> RunAgentAsync(string folder, IReadOnlyDictionary<string, string?> variables, string executable, IReadOnlyList<string> arguments, TimeSpan limit, CancellationToken cancellationToken)
    {
        if (LinuxShell.Choose(LinuxNative.LoginShell(), LinuxNative.CanRun) is not { } shell) return (null, "has no shell to be run with.");
        var start = LinuxShell.Start(shell, folder, [Path.GetDirectoryName(Environment.ProcessPath)!], variables, executable, arguments, real: folder);
        return await LinuxShell.RunAsync(start.Words, limit, cancellationToken, start.Given).ConfigureAwait(false);
    }

    public string? ProgramProblem(string executable, string? drives) => LinuxAgentProbe.Problem(machine, executable, drives);
}
