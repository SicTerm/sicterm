using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Sic.Core.Agents;

namespace Sic.Core.Bridges;

/// <summary>
/// The user's login shell as SicTerm goes through it: to learn the environment it gives a program, and to give an agent that environment.
/// Every script here is fixed. What varies is an argument of its own, or in a variable of its own, which the shell passes on and never reads as
/// code. Every user of the host can read a command line, and only this one a process's environment: an agent's folder and variables go there.
/// </summary>
internal static class LinuxShell
{
    /// <summary>How long the user's profile may take before the environment is read without it.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    /// <summary>The most an environment may be.</summary>
    private const int MostOutput = 4 * 1024 * 1024;

    /// <summary>Prints the environment between two marks, since a profile may print what it likes before and after.</summary>
    public const string EnvironmentScript = """printf '\n%s\n' "$1"; /usr/bin/env -0; printf '\n%s\n' "$1" """;

    /// <summary>
    /// Starts an agent in the shell's place, in its own process: the folder again, since a profile may have left it, its variables set and taken
    /// away after a profile that may have had them otherwise, the helper's folder first on PATH, the terminal cleared of what the profile
    /// printed, and then the program with its arguments as they were given. The folder and the variables come in <see cref="LaunchVariables.Start"/>,
    /// each closed by the mark that is the first argument: the folder, the folder it has to turn out to be (nothing where any will do), then
    /// <c>NAME=value</c> for one set and <c>NAME</c> for one taken away. It starts nothing when they did not come whole, when one cannot be set, or
    /// when the folder the shell is in by then is another: a link on the way may have been changed since, and a profile can have a <c>cd</c> of its own.
    /// </summary>
    public const string StartScript = """sic_rest=$SICTERM_AGENT_START; unset -v SICTERM_AGENT_START; case $sic_rest in /*$1) ;; *) echo 'sic run: The login shell did not pass on what the agent is started with.' >&2; exit 125;; esac; """
        + """sic_one=${sic_rest%%$1*}; sic_rest=${sic_rest#*$1}; cd -- "$sic_one" || exit 125; """
        // The dot keeps a line end that is the name's own.
        + """sic_one=${sic_rest%%$1*}; sic_rest=${sic_rest#*$1}; if [ -n "$sic_one" ] && [ "$(/bin/pwd -P; echo .)" != "$sic_one$(printf '\n.')" ]; then echo 'sic run: The folder is no longer the one the start was allowed.' >&2; exit 125; fi; """
        + """while [ -n "$sic_rest" ]; do sic_one=${sic_rest%%$1*}; sic_rest=${sic_rest#*$1}; case $sic_one in *=*) export "$sic_one" || exit 125;; *) unset -v "$sic_one" || exit 125;; esac; done; unset -v sic_one sic_rest; """
        + """PATH="$2${PATH:+:$PATH}"; export PATH; shift 2; printf '\033[H\033[2J\033[3J'; exec "$@" """;

    /// <summary>Runs a program with the login environment and nothing else of the shell's.</summary>
    public const string RunScript = """exec "$@" """;

    /// <summary>A shell to go through, and the options that make it the user's login, interactive one.</summary>
    public sealed record Choice(string Path, IReadOnlyList<string> Options, string? Diagnostic = null)
    {
        /// <summary>The shell's whole argument list for <paramref name="script"/>, its own name first.</summary>
        public IReadOnlyList<string> Arguments(string script, params IEnumerable<string> arguments) => [Path, .. Options, "-c", script, "sic", .. arguments];
    }

    /// <summary>
    /// The user's login shell when it is Bash or Zsh. Any other reads its options its own way, so Bash is used in its place, and sh where
    /// there is no Bash. Null when none of them can be run.
    /// </summary>
    public static Choice? Choose(string? login, Func<string, bool> canRun)
    {
        string[] interactive = ["-l", "-i"];
        if (login?.StartsWith('/') == true && login[(login.LastIndexOf('/') + 1)..] is "bash" or "zsh" && canRun(login)) return new(login, interactive);
        var instead = string.IsNullOrEmpty(login) ? "The account has no login shell" : "The login shell " + login + " is not supported";
        if (canRun("/bin/bash")) return new("/bin/bash", interactive, instead + "; Bash was used.");
        return canRun("/bin/sh") ? new("/bin/sh", ["-l"], instead + "; sh was used.") : null;
    }

    /// <summary>An agent's start through the login shell.</summary>
    /// <param name="Words">The shell's whole argument list, its own name first. Every user of the host can read it.</param>
    /// <param name="Given">The value of <see cref="LaunchVariables.Start"/> in the shell's environment.</param>
    public sealed record AgentStart(IReadOnlyList<string> Words, string Given)
    {
        // The variables are nobody's to log.
        public override string ToString() => nameof(AgentStart);
    }

    /// <summary>
    /// How <see cref="StartScript"/> is given a pane's agent: on its command line a mark, the PATH folders, the agent and its own arguments, and
    /// in its environment the folder and the variables.
    /// </summary>
    /// <param name="real">The folder the start was allowed, no link on the way to it, for one that may start nowhere else; null where <paramref name="folder"/> may lead anywhere.</param>
    public static AgentStart Start(Choice shell, string folder, IReadOnlyList<string> pathPrepend, IReadOnlyDictionary<string, string?> variables, string executable, IReadOnlyList<string> arguments, string? real = null)
    {
        foreach (var path in new[] { folder, real })
            if (path is not null && (!path.StartsWith('/') || path.Contains('\0'))) throw new ArgumentException("Not a full path: " + path + ".", nameof(folder));
        // New each time, so that nothing it closes holds it.
        var mark = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var given = new StringBuilder(folder).Append(mark).Append(real).Append(mark);
        foreach (var (name, value) in variables.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (!IsVariable(name) || value?.Contains('\0') == true) throw new ArgumentException("Not a variable: " + name + ".", nameof(variables));
            given.Append(name).Append(value is null ? "" : "=" + value).Append(mark);
        }
        return new(shell.Arguments(StartScript, [mark, string.Join(':', pathPrepend), executable, .. arguments]), given.ToString());
    }

    /// <summary>Whether a name can be a variable's, which a shell sets by that name and reads as nothing else.</summary>
    public static bool IsVariable(string name) => name.Length is > 0 and <= 128 && !char.IsAsciiDigit(name[0]) && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    /// <summary>The environment between the two marks of <see cref="EnvironmentScript"/>'s output; null when they are not both there.</summary>
    public static IReadOnlyDictionary<string, string>? ParseEnvironment(ReadOnlySpan<byte> output, string mark)
    {
        var line = Encoding.ASCII.GetBytes("\n" + mark + "\n");
        var from = output.IndexOf(line);
        if (from < 0) return null;
        output = output[(from + line.Length)..];
        var to = output.LastIndexOf(line);
        if (to < 0) return null;
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in Encoding.UTF8.GetString(output[..to]).Split('\0'))
            if (entry.IndexOf('=') is > 0 and var equals) environment[entry[..equals]] = entry[(equals + 1)..];
        return environment.Count > 0 ? environment : null;
    }

    /// <summary>The environment the login shell gives a program; null, with why, when it could not be read in time.</summary>
    [SupportedOSPlatform("linux")]
    public static async Task<(IReadOnlyDictionary<string, string>? Environment, string? Diagnostic)> EnvironmentAsync(CancellationToken cancellationToken)
    {
        if (Choose(LinuxNative.LoginShell(), LinuxNative.CanRun) is not { } shell) return (null, "There is no shell to read the login environment with.");
        var mark = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var (output, problem) = await RunAsync(shell.Arguments(EnvironmentScript, mark), Limit, cancellationToken).ConfigureAwait(false);
        if (output is null) return (null, "The login shell " + problem);
        return ParseEnvironment(output, mark) is { } environment ? (environment, shell.Diagnostic) : (null, "The login shell's environment could not be read.");
    }

    /// <summary>
    /// Runs a command in a session of its own, so that no shell in it takes the terminal, with nothing to read, and returns what it wrote;
    /// null, with why, when it could not be run or did not end in time, and then everything it started is ended.
    /// </summary>
    /// <param name="given">For an agent's start, <see cref="AgentStart.Given"/>.</param>
    [SupportedOSPlatform("linux")]
    public static async Task<(byte[]? Output, string? Problem)> RunAsync(IReadOnlyList<string> command, TimeSpan limit, CancellationToken cancellationToken, string? given = null)
    {
        var start = new ProcessStartInfo("/usr/bin/setsid") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add("--wait");
        foreach (var word in command) start.ArgumentList.Add(word);
        // SicTerm's own for this process; nothing under it is given them.
        foreach (var name in LaunchVariables.Bootstrap) start.Environment.Remove(name);
        if (given is not null) start.Environment[LaunchVariables.Start] = given;
        Process? process = null;
        using var late = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        late.CancelAfter(limit);
        try
        {
            process = Process.Start(start);
            if (process is null) return (null, "could not be started.");
            process.StandardInput.Close();
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, late.Token);
            var output = new MemoryStream();
            var buffer = new byte[32 * 1024];
            while (await process.StandardOutput.BaseStream.ReadAsync(buffer, late.Token).ConfigureAwait(false) is > 0 and var read)
            {
                if (output.Length + read > MostOutput) { End(process); return (null, "wrote too much."); }
                output.Write(buffer, 0, read);
            }
            await process.WaitForExitAsync(late.Token).ConfigureAwait(false);
            _ = errors.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            // What the start script ends with when it starts nothing; its own words went where a profile's do, and are not kept.
            if (given is not null && process.ExitCode == LinuxRun.BootstrapFailed) return (null, "was not started: the login shell was not in its folder, or did not pass on what it is started with.");
            return (output.ToArray(), null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { End(process); return (null, "did not answer in " + limit.TotalSeconds + " seconds."); }
        catch (OperationCanceledException) { End(process); throw; }
        catch (Exception exception) when (exception is Win32Exception or IOException or InvalidOperationException) { End(process); return (null, "could not be run: " + exception.Message); }
        finally { process?.Dispose(); }

        static void End(Process? process)
        {
            if (process is not null) Limits.ClaudeStatusLine.TryKillTree(() => process.Kill(entireProcessTree: true));
        }
    }
}

/// <summary>The machine <c>sic</c> runs on, as <see cref="LinuxAgentProbe"/> asks of it.</summary>
[SupportedOSPlatform("linux")]
internal sealed class LinuxMachine : ILinuxMachine
{
    private const int MostText = 256 * 1024;

    public string? Home => System.Environment.GetEnvironmentVariable("HOME");

    public IReadOnlyDictionary<string, string> Environment { get; } = System.Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
        .Where(entry => entry.Value is string).ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, StringComparer.Ordinal);

    public IReadOnlyList<string> WindowsMounts { get; } = Mounts();

    private static IReadOnlyList<string> Mounts()
    {
        try { return LinuxAgentProbe.WindowsMountsOf(File.ReadAllText("/proc/self/mountinfo")); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return []; }
    }

    public LinuxFile? Look(string path)
    {
        if (LinuxNative.StatPath(path) is not { Found: BridgeStat.Folder or BridgeStat.File, Resolved: { } resolved } found) return null;
        return new(resolved, found.Found == BridgeStat.File && LinuxNative.CanRun(path), PlainFile.IsWindowsProgram(LinuxNative.PlainFiles.Instance, resolved));
    }

    public string? ReadText(string path) => PlainFile.Text(LinuxNative.PlainFiles.Instance, path, MostText);

    public Task<(IReadOnlyDictionary<string, string>? Environment, string? Diagnostic)> LoginEnvironmentAsync(CancellationToken cancellationToken) => LinuxShell.EnvironmentAsync(cancellationToken);

    public string? StateProblem(string name) => HostWork.StateProblem(new LinuxSide(this), name);
}
