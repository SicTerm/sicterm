using System.Text.Json.Serialization;
using Sic.Core.Agents;
using Sic.Core.Bridges;
using Sic.Core.Terminals;

namespace Sic.Core.Hosts;

/// <summary>
/// A WSL distribution as the settings keep it, from the time its helper was put there until it has been taken out again.
/// <paramref name="RemovalPending"/> is one turned off whose helper is still there; it starts nothing, and is retried only by hand.
/// </summary>
public sealed record SavedWslHost(string Distribution, uint Uid, string Home, string Version, string Digest, bool Enabled = false, string? RuntimeFolder = null, string? Drives = null, bool RemovalPending = false)
{
    public static SavedWslHost Of(WslInstallation installation) => new(installation.Distribution, installation.User.Uid, installation.User.Home, installation.Version, installation.Digest,
        Enabled: true, installation.User.RuntimeFolder, installation.User.Drives);

    [JsonIgnore] public HostTarget Host => HostTarget.Wsl(Distribution);
    [JsonIgnore] public WslInstallation Installation => new(Distribution, new(Uid, Home, RuntimeFolder, Drives), Version, Digest);

    /// <summary>Whether what the file says can be used at all: it becomes the arguments of a command.</summary>
    [JsonIgnore]
    public bool IsUsable => HostTarget.IsValidName(Distribution) && Home is { Length: > 1 } && HostPath.NormalizePosix(Home) == Home && !Home.Any(char.IsControl)
        && WslHelperPackage.IsVersion(Version) && BridgeProtocol.IsHex(Digest, 64);

    /// <summary>The records of <paramref name="saved"/> that can be used, one for each distribution, and never both on and waiting to be removed; null for none.</summary>
    public static List<SavedWslHost>? Normalize(IEnumerable<SavedWslHost?>? saved) =>
        saved?.OfType<SavedWslHost>().Where(host => host.IsUsable).DistinctBy(host => host.Host).Select(host => host.RemovalPending ? host with { Enabled = false } : host).ToList() is { Count: > 0 } kept ? kept : null;

    /// <summary>
    /// The records of <paramref name="saved"/> without those of distributions <paramref name="inventory"/> is certain are no longer
    /// registered: their files, and a removal that waited for them, went with them. Any doubt keeps a record. Null for none.
    /// </summary>
    public static List<SavedWslHost>? Reconcile(IEnumerable<SavedWslHost>? saved, WslInventory inventory) =>
        saved?.Where(host => inventory.PresenceOf(host.Distribution) != WslPresence.Missing).ToList() is { Count: > 0 } kept ? kept : null;

    /// <summary>
    /// The folder <paramref name="text"/> names in the distribution: a full path there, <c>~</c> and what is under it, or a folder on one
    /// of this PC's drives where those are mounted. Null for anything else; whether it is there, only the distribution can say.
    /// </summary>
    public string? FolderOf(string? text)
    {
        var named = text?.Trim() ?? "";
        if (named.Any(char.IsControl)) return null;
        if (named == "~") return Home;
        if (named.StartsWith("~/", StringComparison.Ordinal)) return HostPath.NormalizePosix(Home + named[1..]);
        return named.StartsWith('/') ? HostPath.NormalizePosix(named) : Installation.User.FromWindows(named);
    }
}

/// <summary>
/// WSLENV, by which <c>wsl.exe</c> hands variables on: names set apart by colons, each with flags after a slash. The user's own entries
/// are kept; none of SicTerm's gets into a distribution by them.
/// </summary>
public static class WslEnvironment
{
    public const string Variable = "WSLENV";

    /// <summary>
    /// <paramref name="inherited"/> without the variables no pane inherits (<see cref="LaunchVariables.Bootstrap"/>), and then
    /// <paramref name="passed"/>, each handed to Linux alone and as it is (<c>/u</c>). Null when nothing is left, which unsets it.
    /// </summary>
    public static string? Merge(string? inherited, params IEnumerable<string> passed)
    {
        var own = passed.ToList();
        var kept = (inherited ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries).Where(entry =>
        {
            var name = entry.Split('/')[0].Trim();
            return name.Length > 0 && !LaunchVariables.Bootstrap.Concat(own).Contains(name, StringComparer.OrdinalIgnoreCase);
        });
        return string.Join(':', kept.Concat(own.Select(name => name + "/u"))) is { Length: > 0 } merged ? merged : null;
    }

    /// <summary>Whether <paramref name="inherited"/> names <paramref name="variable"/>, whatever its flags say of the way it goes.</summary>
    public static bool Names(string? inherited, string variable) =>
        (inherited ?? "").Split(':').Any(entry => string.Equals(entry.Split('/')[0].Trim(), variable, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// What a process of <c>wsl.exe</c>'s has set or, where null, unset beside its parent's environment: <paramref name="values"/>, handed on
    /// to Linux, and nothing else of SicTerm's.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> For(string? inherited, IReadOnlyDictionary<string, string> values)
    {
        var changes = LaunchVariables.Bootstrap.ToDictionary(name => name, _ => (string?)null, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in values) changes[name] = value;
        changes[Variable] = Merge(inherited, values.Keys);
        return changes;
    }
}

/// <summary>The processes that run the helper in a distribution, as <c>wsl.exe</c> is given them.</summary>
public static class WslLaunch
{
    /// <summary>The bridge's arguments and environment.</summary>
    public static (IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string?> Environment) Bridge(WslInstallation installation, string? inherited) =>
        ([.. WslHost.Prefix(installation.Distribution), installation.Helper, "bridge"], WslEnvironment.For(inherited, Extract(installation)));

    /// <summary>
    /// A pane's terminal: <c>sic run</c> for one registered launch. Its proof is in the child's environment and nowhere else, and the
    /// folder it starts in is Linux's own, told over the bridge; <paramref name="windowsFolder"/> is only where <c>wsl.exe</c> itself runs.
    /// </summary>
    public static TerminalLaunchRequest Shell(string program, WslInstallation installation, LaunchTicket ticket, string windowsFolder, string? inherited) => new(program,
        [.. WslHost.Prefix(installation.Distribution), installation.Helper, .. ticket.Arguments], windowsFolder,
        Environment: WslEnvironment.For(inherited, new Dictionary<string, string>(Extract(installation)) { [LaunchVariables.Proof] = ticket.Proof }));

    /// <summary>
    /// An agent's pane: <see cref="Shell"/>'s start with the agent named beside it, so the pane takes the agent's keys and the agent's status.
    /// What it runs is in the launch's descriptor alone (<see cref="LaunchDescriptor.Agent"/>), and not in this command.
    /// </summary>
    public static TerminalLaunchRequest Agent(string program, WslInstallation installation, LaunchTicket ticket, LinuxLaunchPlan plan, string windowsFolder, string? inherited) =>
        Shell(program, installation, ticket, windowsFolder, inherited) with { Tool = plan.ToolId, NeedsYolo = plan.NeedsYolo };

    /// <summary>
    /// What the launch of <paramref name="plan"/> is registered with. What tells an agent of a light terminal is in the environment its login shell
    /// begins with, so a profile that sets the same has the last word; OpenCode's is left out where there is one already (<see cref="UnixEnvironment.ForPane"/>).
    /// </summary>
    public static LaunchDescriptor Descriptor(LinuxLaunchPlan plan, LaunchTeam? team = null, string? realFolder = null) => new(plan.WorkingDirectory, Environment: plan.Light == true ? LightLaunch.OwnVariables(plan.ToolId) : null, Team: team, Agent: plan, RealFolder: realFolder);

    private static Dictionary<string, string> Extract(WslInstallation installation) => new() { [LaunchVariables.ExtractFolder] = installation.ExtractFolder };
}
