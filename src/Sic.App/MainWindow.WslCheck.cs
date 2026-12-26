using System.Diagnostics;
using System.Globalization;
using System.Text;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.Sessions;

namespace Sic.App;

/// <summary>
/// The WSL2 check, on a real distribution: Enable, shells, a bridge killed under them, what closing a pane leaves behind, and Disable, each
/// done as Settings and New session do it and then looked at from inside the distribution. Run by scripts\Test-WslBridge.ps1
/// (<c>--wsl-check &lt;distribution&gt;</c>) with a data folder of its own, and never otherwise. It writes into two places there: SicTerm's
/// helper folder, and <c>~/sicterm-check-…</c>, which it takes out again. No failure it reports holds a launch's secret.
/// </summary>
internal sealed partial class MainWindow
{
    private static readonly TimeSpan WslCheckStep = TimeSpan.FromSeconds(20);
    /// <summary>For all of the check, and then for taking out what it put there: together less than the 300 seconds after which the script ends the app without a report.</summary>
    private static readonly TimeSpan WslCheckLimit = TimeSpan.FromSeconds(200), WslCheckCleanup = TimeSpan.FromSeconds(30);

    /// <summary>The proofs of the check's launches, looked for afterwards wherever they must not be. Null outside the check, when nothing keeps one.</summary>
    private List<LaunchTicket>? _wslCheckLaunches;
    /// <summary>The check's next shell goes without a control group, as in a distribution that gives none.</summary>
    private bool _wslCheckNoCgroup;
    /// <summary>The check's own folder in the distribution, which its shells have in <c>SICTERM_CHECK</c>. Null outside the check.</summary>
    private string? _wslCheckFolder;
    /// <summary>
    /// How a check's shell answers: a script in the check's folder, which writes its input to a file beside itself, whole or not at all.
    /// It finds that folder by where it is itself, whatever folder the shell has gone to, and does nothing unless that is the one this run made.
    /// </summary>
    private const string WslCheckAnswer = """
        d=${0%/*}
        case $1 in ''|*[!0-9a-z-]*) exit 1 ;; esac
        [ "$d" = "$SICTERM_CHECK" ] && [ "${d##*/}" = sicterm-check-KEY ] && [ ! -L "$d" ] && [ -d "$d" ] && [ -O "$d" ] || exit 1
        umask 077
        set -C
        cat >"$d/$1.new" && mv -- "$d/$1.new" "$d/$1"
        """;

    private async Task RunWslCheckAsync(WslCheck check)
    {
        var host = HostTarget.Wsl(check.Distribution);
        var passed = new List<string>();
        var facts = new Dictionary<string, object?>();
        var clock = Stopwatch.StartNew();
        string? error = null, root = null;
        // Only what this run turned on does it ever turn off.
        var enabledByThisRun = false;
        // Its time is up: whatever it was waiting for, it goes no further.
        var over = false;
        _wslCheckLaunches = [];

        void Require(bool holds, string name)
        {
            if (over) throw new OperationCanceledException("The check is over.");
            _options.Trace((holds ? "passed " : "FAILED ") + name);
            if (!holds) throw new InvalidOperationException("Check failed: " + name + ".");
            passed.Add(name);
        }
        async Task<bool> SoonAsync(Func<Task<bool>> condition, TimeSpan? within = null)
        {
            for (var waited = Stopwatch.StartNew(); waited.Elapsed < (within ?? WslCheckStep); await Task.Delay(200)) if (await condition()) return true;
            return await condition();
        }
        async Task<string> LinuxAsync(string script, string[]? arguments = null, string? input = null)
        {
            var result = await Task.Run(() => _wsl.ExecuteAsync(check.Distribution, WslAccessReason.StartTerminal, "/bin/sh", ["-c", script.ReplaceLineEndings("\n"), "sh", .. arguments ?? []], WslCheckStep,
                input: input is null ? null : async (stream, stop) => await stream.WriteAsync(Encoding.UTF8.GetBytes(input), stop)));
            return Encoding.UTF8.GetString(result.Output).Trim();
        }
        // How a pane stands, for a failure to say. Its screen only when it has a page to be read from, and holds no secret, its lines broken or not.
        async Task<string> StateOfAsync(SessionPane pane)
        {
            var terminal = pane.Terminal;
            var screen = "none, its page has not loaded";
            if (terminal is { Ready.IsCompletedSuccessfully: true })
                try { screen = (await terminal.ReadScreenAsync().WaitAsync(TimeSpan.FromSeconds(3))).Trim(); }
                catch (Exception exception) when (exception is not OutOfMemoryException) { screen = "not read: " + exception.Message; }
            var flat = string.Concat(screen.Where(letter => !char.IsWhiteSpace(letter)));
            if (_wslCheckLaunches?.Any(ticket => flat.Contains(ticket.Proof, StringComparison.OrdinalIgnoreCase)) == true) screen = "(holds a secret)";
            return $"pane {pane.Status}, running {pane.IsRunning}, exit code {pane.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "none"}, tab shown {ReferenceEquals(SelectedHost, HostOf(pane))}, "
                + $"started without a page {terminal?.Headless}, bridge {_bridges.StateOf(host)}, screen: {(screen.Length > 1500 ? screen[^1500..] : screen)}";
        }
        // What a pane's shell wrote, once it has.
        async Task<string> WrittenAsync(SessionPane pane, string name)
        {
            var text = "";
            if (await SoonAsync(async () => (text = await LinuxAsync("cat \"$1\" 2>/dev/null", [root + "/" + name])).Length > 0)) return text;
            throw new TimeoutException("The shell wrote nothing for “" + name + "” within " + WslCheckStep.TotalSeconds + " seconds (" + await StateOfAsync(pane) + ").");
        }
        // Typed by the terminal's page, which a pane has once its tab has been shown and which is otherwise waited for without an end (TerminalView.WaitForPageAsync).
        async Task TypeAsync(SessionPane pane, string text)
        {
            if (over) throw new OperationCanceledException("The check is over.");
            try { await (pane.Terminal ?? throw new InvalidOperationException("A check's shell has ended.")).SendFromRendererAsync(text).WaitAsync(WslCheckStep); }
            catch (TimeoutException exception) { throw new TimeoutException("Nothing could be typed within " + WslCheckStep.TotalSeconds + " seconds (" + await StateOfAsync(pane) + ").", exception); }
        }
        // What a shell is typed to have its answer kept (WslCheckAnswer). Where it is, is in a variable: a user's profile may have taken the shell to any
        // folder, and a path of the distribution's, which may hold anything, is never typed. Without that script nothing is written.
        static string To(string name) => " | sh \"$SICTERM_CHECK/answer\" " + name;
        async Task<string> AskAsync(SessionPane pane, string name, string command)
        {
            await TypeAsync(pane, command + To(name) + "\r");
            return await WrittenAsync(pane, name);
        }
        async Task<(SessionPane Pane, string Shell, string Supervisor)> OpenAsync(string name, string folder, bool noCgroup = false)
        {
            _wslCheckNoCgroup = noCgroup;
            try
            {
                var pane = await StartNewAsync("shell", folder, elsewhere: host) ?? throw new InvalidOperationException("The shell " + name + " did not start.");
                // The shell's own process is its child's parent, whatever shell it is.
                var shell = await AskAsync(pane, name, "sh -c 'echo $PPID'");
                return (pane, shell, await LinuxAsync("awk '{print $4}' \"/proc/$1/stat\"", [shell]));
            }
            finally { _wslCheckNoCgroup = false; }
        }
        // A process's number and start time together name it: the number alone may be another's by the time it is looked at.
        Task<string> IdentifyAsync(params string[] processes) => LinuxAsync("""
            for p; do s=$(cat "/proc/$p/stat" 2>/dev/null) || continue; s=${s##*) }; set -- $s; shift 19; printf '%s:%s ' "$p" "$1"; done
            """, processes);
        async Task<bool> GoneAsync(string identities) => !(await IdentifyAsync([.. identities.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(item => item.Split(':')[0])]))
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).Intersect(identities.Split(' ')).Any();
        // The bridge is what holds this SicTerm's lock in the distribution; another SicTerm's bridge there is left alone.
        Task<string> BridgeAsync() => LinuxAsync("""
            for l in $(find /proc/[0-9]*/fd -lname "*/sicterm/$1/lock" 2>/dev/null); do p=${l#/proc/}; p=${p%%/*}; [ "$(tr '\0' '\n' <"/proc/$p/cmdline" 2>/dev/null | sed -n 2p)" = bridge ] && echo "$p"; done | sort -u | head -n 1
            """, [_bridges.InstanceOn(host)]);

        async Task ChecksAsync()
        {
            await TerminalView.EnvironmentAsync(Path.Combine(_options.DataDirectory, "WebView2"));
            // Its state as it was before anything here could start it, from a list read now. Stopping it ends whatever is in it, so it must be certain that nothing was.
            var inventory = await Task.Run(() => _wsl.ListAsync(_lifetime.Token));
            Require(inventory.Find(check.Distribution) is { Generation: 2 }, "the distribution is registered as WSL 2");
            var mayStop = check.AllowShutdown && inventory.IsStopped(check.Distribution);
            Require(mayStop || !check.AllowShutdown, "the distribution is certain to be stopped at first, as --wsl-allow-shutdown requires");
            await RefreshWslAsync();

            // ---- installation ----
            Require(WslHostOf(host) is null, "the distribution is off at first");
            await InstallFromSettingsAsync(host, WslAccessReason.Enable);
            if (_wslErrors.GetValueOrDefault(host) is { } trouble) throw new InvalidOperationException("Enable failed: " + trouble);
            var saved = WslHostOf(host);
            Require(saved is { Enabled: true }, "Enable turns it on");
            enabledByThisRun = true;
            var installation = saved!.Installation;
            Require(await LinuxAsync("sha256sum -- \"$1\" | cut -d ' ' -f 1", [installation.Helper]) == installation.Digest, "the installed helper is the published one");
            Require(await LinuxAsync("stat -c %a -- \"$1\"", [installation.Helper]) == "755", "the helper's mode is 755");
            Require(await LinuxAsync("stat -c %a -- \"$1\" \"${1%/*}\" | sort -u", [installation.Folder]) == "700", "the helper's folders are 700");
            Require(await LinuxAsync("\"$1\" --version", [installation.Helper]) == "sic " + installation.Version, "the helper says its version");
            using (var doctor = System.Text.Json.JsonDocument.Parse(await LinuxAsync("DOTNET_BUNDLE_EXTRACT_BASE_DIR=$2 \"$1\" doctor --json", [installation.Helper, installation.ExtractFolder])))
                Require(!doctor.RootElement.TryGetProperty("failed", out var failed) || failed.ValueKind != System.Text.Json.JsonValueKind.Array || failed.GetArrayLength() == 0, "doctor finds nothing wrong");
            facts["dotnetInDistribution"] = await LinuxAsync("command -v dotnet >/dev/null 2>&1 && echo yes || echo no") == "yes";

            // ---- shell and terminal ----
            var key32 = Guid.NewGuid().ToString("N");
            root = await LinuxAsync("umask 077; d=$HOME/sicterm-check-$1; mkdir -- \"$d\" \"$d/a folder é 日本\" && printf '%s\\n' \"$2\" >\"$d/answer\" && printf %s \"$d\"",
                [key32, WslCheckAnswer.ReplaceLineEndings("\n").Replace("KEY", key32)]);
            Require(root.StartsWith('/') && root.EndsWith("/sicterm-check-" + key32, StringComparison.Ordinal), "the check has a folder of its own");
            _wslCheckFolder = root;
            var folder = root + "/a folder é 日本";
            var first = await OpenAsync("first", folder);
            var second = await OpenAsync("second", root);
            Require(await AskAsync(first.Pane, "pwd", "pwd") == folder, "the shell starts in a folder with spaces and Unicode");
            Require((await AskAsync(first.Pane, "tty", "tty")).StartsWith("/dev/pts/", StringComparison.Ordinal), "the shell has a terminal");
            Require(await AskAsync(first.Pane, "which", "command -v sic") == installation.Helper, "sic is SicTerm's own in the shell");
            Require(await AskAsync(first.Pane, "version", "sic --version") == "sic " + installation.Version, "sic runs in the shell");
            Require(await LinuxAsync("find \"${XDG_RUNTIME_DIR:-/nonexistent}/sicterm/$1\" \"$HOME/.local/state/sicterm/$1\" -type s -exec stat -c %a {} + 2>/dev/null | sort -u", [_bridges.InstanceOn(host)]) == "600", "the sockets' mode is 600");

            // ---- agents: found by their files and read over the bridge; none is started ----
            if (check.Agents)
            {
                // SicTerm's folder in the user's state folder: none, closed (it and each folder in it are 700), or what is not.
                Task<string> StateFolderAsync() => LinuxAsync("""
                    d=$HOME/.local/state/sicterm
                    [ -e "$d" ] || [ -L "$d" ] || { echo none; exit; }
                    [ -d "$d" ] && [ ! -L "$d" ] || { echo "not a folder"; exit; }
                    open=$(find "$d" -maxdepth 1 -type d ! -perm 700 ! -perm 2700 -exec stat -c '%a %n' {} + 2>&1) && [ -z "$open" ] && echo closed || printf '%s\n' "open: $open"
                    """);
                var stateBefore = await StateFolderAsync();
                Require(await ProbeWslAsync(host), "the distribution says which agents it has");
                var report = _wslReports[host];
                Require(report.Tools.Select(tool => tool.ToolId).Order(StringComparer.Ordinal).SequenceEqual(Sic.Core.Agents.WslAgentCatalog.Tools.Order(StringComparer.Ordinal)), "it says so of each of the six once");
                // Windows' by the rule the agents were looked for with, whose drives may be mounted at the root itself.
                var mounts = Sic.Core.Agents.LinuxAgentProbe.WindowsMountsOf(await LinuxAsync("cat /proc/self/mountinfo"));
                bool OnWindows(string path) => Sic.Core.Agents.LinuxAgentProbe.IsWindowsPath(path, mounts, saved.Drives);
                var found = report.Tools.Where(tool => tool.IsFound).ToArray();
                Require(found.All(tool => new[] { tool.Executable, tool.Resolved }.All(path => HostPath.NormalizePosix(path) is { } full && !OnWindows(full))), "an agent found is a full path of the distribution's own, never on a Windows drive");
                foreach (var tool in found) Require(await LinuxAsync("[ -f \"$1\" ] && [ -x \"$1\" ] && [ \"$(head -c 2 -- \"$1\" | tr -d '\\0')\" != MZ ] && echo yes", [tool.Resolved!]) == "yes", tool.ToolId + " is a Linux program that can be run");
                // The other way about: what the user's login shell would run, when that is the distribution's own, has been found.
                var known = await LinuxAsync("""
                    "${SHELL:-/bin/sh}" -lc 'command -v agy; command -v claude; command -v codex; command -v grok; command -v opencode' 2>/dev/null </dev/null | while IFS= read -r p; do
                      case $p in /*) ;; *) continue ;; esac
                      r=$(readlink -f -- "$p") && [ -f "$r" ] && [ -x "$r" ] || continue
                      [ "$(head -c 2 -- "$r" | tr -d '\0')" = MZ ] && continue
                      printf '%s\t%s\n' "$p" "$r"
                    done
                    """);
                var shell = known.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split('\t')).Where(paths => paths.Length == 2)
                    .Select(paths => (Tool: paths[0][(paths[0].LastIndexOf('/') + 1)..], Windows: paths.Any(OnWindows))).ToArray();
                Require(shell.Where(item => !item.Windows).All(item => found.Any(tool => tool.ToolId == item.Tool)), "each Linux agent the login shell knows is found");
                facts["agents"] = report.Tools.ToDictionary(tool => tool.ToolId, tool => tool.Status);
                facts["windowsAgentsOnPath"] = shell.Where(item => item.Windows).Select(item => item.Tool).ToArray();
                var kept = _preferences.Agents.Where(agent => agent.RunsOn == host).ToArray();
                Require(kept.Length == report.Tools.Count && found.All(tool => kept.Any(agent => agent.ToolId == tool.ToolId && agent.IsOn)), "the settings have them, those found turned on");
                // Its own agents alone, so nothing of this PC's is read. The check starts no other refresh, but one from its start may be under way.
                if (_refresh.Current is { } underway) await underway;
                var toRead = HistoryIndexer.AgentsToRead(kept);
                var read = Stopwatch.StartNew();
                var history = await Task.Run(() => _indexer.Refresh(toRead, _lifetime.Token));
                Require(history.Incomplete is not { Count: > 0 }, "their history is read to its end");
                facts["historyMs"] = read.ElapsedMilliseconds;
                facts["conversations"] = history.Imported;
                // What the reads made there is the user's alone from the first; what an earlier build left open is not theirs to answer for.
                var made = await StateFolderAsync();
                facts["stateFolder"] = new[] { stateBefore, made };
                if (stateBefore is "none" or "closed") Require(made is "none" or "closed", "what the reads made in SicTerm's state folder is 700");
                // Opened now as a sub-agent's start opens it, for a pane that has no briefs, so that nothing is made or taken out: all of it is closed after that. Without the folder there is nothing to show.
                await TeamHostOf(host).DropBriefsAsync(key32);
                if (made != "none") Require(await StateFolderAsync() == "closed", "SicTerm's state folder and each folder in it are 700 once it is opened");
            }
            else facts["agents"] = "not checked";

            var name = first.Pane.Descriptor.Title;
            // What the program reported, kept as each report comes: the pane's tab is out of view, where attention for the quiet since something was
            // last typed hides a status of working, and a look now and then could miss one.
            var reported = new List<Sic.Core.Agents.ProgramState?>();
            void Keep(SessionPane pane, Sic.Core.Agents.ProgramStatus _) => reported.Add(pane.Presence.Reported);
            first.Pane.ProgramReported += Keep;
            await TypeAsync(first.Pane, "printf '\\033]2;Ubuntu terminal\\007'; printf '\\033]7501;state=working\\007'; sleep 3; printf '\\033]7501;state=idle\\007'\r");
            Require(await SoonAsync(() => Task.FromResult(reported.Contains(Sic.Core.Agents.ProgramState.Working))), "a status of working reaches the pane");
            Require(await SoonAsync(() => Task.FromResult(first.Pane.Presence.Reported == Sic.Core.Agents.ProgramState.Idle)), "a status of idle ends it");
            first.Pane.ProgramReported -= Keep;
            Require(first.Pane.Descriptor.Title == name, "the pane keeps its name");

            var size = AppWindow.Size;
            var before = second.Pane.Terminal!.Grid;
            AppWindow.Resize(new(size.Width - 240, size.Height - 160));
            Require(await SoonAsync(() => Task.FromResult(second.Pane.Terminal!.Grid != before)), "the terminal follows the window");
            // Asked until the two agree: the window may take its size in more than one step, and the terminal's is on its way to the shell after each.
            var asked = 0;
            Require(await SoonAsync(async () =>
            {
                var told = await AskAsync(second.Pane, "size-" + (++asked).ToString(CultureInfo.InvariantCulture), "stty size");
                var grid = second.Pane.Terminal!.Grid;
                return told == grid.Rows.ToString(CultureInfo.InvariantCulture) + " " + grid.Columns.ToString(CultureInfo.InvariantCulture);
            }), "the shell follows the terminal's size");
            AppWindow.Resize(size);

            await TypeAsync(first.Pane, "sh -c 'echo $$" + To("sleeper") + "; exec sleep 300'\r");
            var sleeper = await WrittenAsync(first.Pane, "sleeper");
            Task<string> StateAsync() => LinuxAsync("sed -n 's/^State:[[:space:]]*\\(.\\).*/\\1/p' \"/proc/$1/status\" 2>/dev/null", [sleeper]);
            await TypeAsync(first.Pane, "\u001a");
            Require(await SoonAsync(async () => await StateAsync() == "T"), "Ctrl+Z suspends");
            await TypeAsync(first.Pane, "fg\r");
            Require(await SoonAsync(async () => await StateAsync() == "S"), "fg resumes");
            await TypeAsync(first.Pane, "\u0003");
            Require(await SoonAsync(async () => await StateAsync() == ""), "Ctrl+C interrupts");
            Require(await AskAsync(first.Pane, "after", "echo alive") == "alive", "the shell goes on after Ctrl+C");

            var third = await OpenAsync("third", root);
            await TypeAsync(third.Pane, "exit 37\r");
            Require(await SoonAsync(() => Task.FromResult(third.Pane.ExitCode == 37)), "the pane has the shell's exit code");
            // Asked for twice at once, the pane has one shell, whose end is still the pane's to ask for.
            var starts = _wslCheckLaunches.Count;
            await Task.WhenAll(StartPaneAsync(third.Pane, new("the WSL check", DateTimeOffset.UtcNow)), StartPaneAsync(third.Pane, new("the WSL check, again", DateTimeOffset.UtcNow)));
            Require(third.Pane.IsRunning && _wslCheckLaunches.Count == starts + 1, "two requests make one start");
            var again = await IdentifyAsync(await AskAsync(third.Pane, "third-again", "sh -c 'echo $PPID'"));
            await ClosePaneAsync(HostOf(third.Pane)!, third.Pane);
            Require(again.Length > 0 && await SoonAsync(() => GoneAsync(again)), "and the pane's close ends it");

            // ---- a bridge killed under two shells ----
            var shells = await IdentifyAsync(first.Shell, first.Supervisor, second.Shell, second.Supervisor);
            var bridge = await BridgeAsync();
            Require(bridge.Length > 0, "the bridge is found");
            // Held still first, so that the calls are under way when it dies.
            await LinuxAsync("kill -STOP \"$1\"", [bridge]);
            var lease = _wslPanes[first.Pane].Lease!;
            var calls = Enumerable.Range(0, 8).Select(_ => _bridges.LookAsync(lease, root, _lifetime.Token)).ToArray();
            await Task.Delay(500);
            Require(calls.All(call => !call.IsCompleted), "calls are under way");
            var died = Stopwatch.StartNew();
            await LinuxAsync("kill -KILL \"$1\"", [bridge]);
            await Task.WhenAny(Task.WhenAll(calls), Task.Delay(TimeSpan.FromSeconds(5)));
            Require(calls.All(call => call.IsCompleted && !(call.IsCompletedSuccessfully && call.Result is BridgeStat.Folder)), "calls under way fail at once");
            foreach (var call in calls) _ = call.Exception;
            facts["callsFailedMs"] = died.ElapsedMilliseconds;
            Require(await SoonAsync(() => Task.FromResult(_bridges.StateOf(host) == HostBridgeState.Disconnected)), "the loss is shown");
            Require(await IdentifyAsync(first.Shell, first.Supervisor, second.Shell, second.Supervisor) == shells, "both shells and their supervisors live on");
            Require(await AskAsync(first.Pane, "without1", "echo alive") == "alive" && await AskAsync(second.Pane, "without2", "echo alive") == "alive", "both shells answer without a bridge");
            Require(_bridges.StateOf(host) == HostBridgeState.Disconnected && await BridgeAsync() == "", "no bridge comes back by itself");
            await ReconnectWslAsync(host);
            Require(_bridges.StateOf(host) == HostBridgeState.Ready, "Reconnect makes a bridge");
            Require(await BridgeAsync() is { Length: > 0 } next && next != bridge, "it is another bridge");
            Require(await IdentifyAsync(first.Shell, first.Supervisor, second.Shell, second.Supervisor) == shells, "the shells are the same ones after it");
            Require(await SoonAsync(() => Task.FromResult(new[] { first.Pane, second.Pane }.All(pane => _bridges.Supervisors.Find(_wslPanes[pane].Launch!)?.IsAttached == true))), "their supervisors are heard again");
            Require(await _bridges.LookAsync(lease, root, _lifetime.Token) == BridgeStat.Folder, "calls are answered again");

            // ---- what closing a pane leaves behind: with a control group and without, for each way a pane ends ----
            var bystander = await AskAsync(second.Pane, "bystander", "sleep 900 & echo $!");
            var others = await IdentifyAsync(second.Shell, second.Supervisor, bystander);
            var grouped = false;
            foreach (var way in new[] { "a clean exit", "a forced close", "the shell's own exit", "a close without a bridge" })
            {
                var panes = new List<(SessionPane Pane, string Identities)>();
                foreach (var without in new[] { false, true })
                {
                    var key = Guid.NewGuid().ToString("N")[..8];
                    var opened = await OpenAsync(key, root, without);
                    await TypeAsync(opened.Pane, "sleep 600 & echo $!" + To(key + "-job") + "\r");
                    await TypeAsync(opened.Pane, "setsid sh -c 'echo $$" + To(key + "-detached") + "; trap \"\" HUP TERM; exec sleep 600' </dev/null >/dev/null 2>&1 &\r");
                    var identities = await IdentifyAsync(opened.Shell, opened.Supervisor, await WrittenAsync(opened.Pane, key + "-job"), await WrittenAsync(opened.Pane, key + "-detached"));
                    Require(identities.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length == 4, "what is to go before " + way + (without ? ", without a control group" : "") + " is known");
                    if (!without) grouped |= await LinuxAsync("[ \"$(cat \"/proc/$1/cgroup\")\" != \"$(cat \"/proc/$2/cgroup\")\" ] && echo yes", [opened.Shell, opened.Supervisor]) == "yes";
                    panes.Add((opened.Pane, identities));
                }
                if (way == "a close without a bridge")
                {
                    await LinuxAsync("kill -KILL \"$1\"", [await BridgeAsync()]);
                    Require(await SoonAsync(() => Task.FromResult(_bridges.StateOf(host) == HostBridgeState.Disconnected)), "the bridge is gone before " + way);
                }
                await Task.WhenAll(panes.Select(async item =>
                {
                    if (way == "the shell's own exit")
                    {
                        // Twice: a shell with jobs may only warn of them the first time.
                        await TypeAsync(item.Pane, "exit\r"); await Task.Delay(500);
                        if (item.Pane.IsRunning) await TypeAsync(item.Pane, "exit\r");
                        // Without this, the close below would end one that had not, and pass for the shell's own exit.
                        Require(await SoonAsync(() => Task.FromResult(!item.Pane.IsRunning)), "the shell ends by its own exit");
                    }
                    await ClosePaneAsync(HostOf(item.Pane)!, item.Pane, decided: way == "a clean exit");
                }));
                for (var at = 0; at < panes.Count; at++)
                    Require(await SoonAsync(() => GoneAsync(panes[at].Identities), TimeSpan.FromSeconds(10)), way + " leaves no process" + (at == 1 ? ", without a control group" : ""));
                Require(await IdentifyAsync(second.Shell, second.Supervisor, bystander) == others, "another pane is untouched by " + way);
            }
            facts["controlGroups"] = grouped;
            await ReconnectWslAsync(host);
            Require(_bridges.StateOf(host) == HostBridgeState.Ready, "the bridge is back after the closes");

            // ---- secrets ----
            // Read from standard input there, so that looking for them puts them in no command line, and as "-": the pipe wsl.exe gives is not the user's to open again
            // as /dev/stdin. Each search is for the proofs and for something public that is there, together, and says which it found: one that did not work finds neither.
            var proofs = _wslCheckLaunches.Select(ticket => ticket.Proof).ToArray();
            async Task<string[]> FoundAsync(string files, string[] known, params string[] processes) =>
                (await LinuxAsync("LC_ALL=C grep -h -o -a -s -F -f - " + files + " | sort -u", processes, string.Join('\n', [.. known, .. proofs]) + "\n")).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            string[] launches = [_wslPanes[first.Pane].Launch!, _wslPanes[second.Pane].Launch!];
            var inLines = await FoundAsync("/proc/[0-9]*/cmdline", launches);
            Require(launches.All(inLines.Contains), "a launch's id is found in Linux command lines");
            Require(!proofs.Any(inLines.Contains), "no proof is in a Linux command line");
            // A shell has the check's folder in its environment, and its supervisor the folder the helper is unpacked in.
            var ofCheck = root[(root.LastIndexOf('/') + 1)..];
            foreach (var (process, known, what) in new[] { (first.Shell, ofCheck, "shell"), (second.Shell, ofCheck, "shell"), (first.Supervisor, installation.ExtractFolder, "supervisor"), (second.Supervisor, installation.ExtractFolder, "supervisor") })
            {
                var inOne = await FoundAsync("\"/proc/$1/environ\"", [known], process);
                Require(inOne.Contains(known), "a " + what + "'s environment is read");
                Require(!proofs.Any(inOne.Contains), "no proof is in a " + what + "'s environment");
            }
            var inAll = await FoundAsync("/proc/[0-9]*/environ", [ofCheck, installation.ExtractFolder]);
            Require(inAll.Contains(ofCheck) && inAll.Contains(installation.ExtractFolder), "the environments of Linux processes are read");
            Require(!proofs.Any(inAll.Contains), "no proof is in any Linux environment that can be read");
            var lines = await WindowsCommandLinesAsync();
            Require(lines.Contains(_wslPanes[first.Pane].Launch!, StringComparison.Ordinal), "a launch's id is found in Windows command lines");
            Require(!proofs.Any(proof => lines.Contains(proof, StringComparison.OrdinalIgnoreCase)), "no proof is in a Windows command line");
            var screens = await first.Pane.Terminal!.ReadScreenAsync().WaitAsync(WslCheckStep) + await second.Pane.Terminal!.ReadScreenAsync().WaitAsync(WslCheckStep);
            Require(!proofs.Any(proof => screens.Contains(proof, StringComparison.OrdinalIgnoreCase)), "no proof is on a screen");
            SaveLayout();
            SavePreferences();
            // Both are written a little later otherwise.
            FlushState();
            Require(!proofs.Any(FileHolds), "no proof is in a saved file or the log");

            // ---- the distribution stopped from outside ----
            if (mayStop)
            {
                await Task.Run(() => new WslCommands().RunAsync(new(["--terminate", check.Distribution], WslCheckStep), _lifetime.Token));
                Require(await SoonAsync(() => Task.FromResult(!first.Pane.IsRunning && !second.Pane.IsRunning)), "the shells end with the distribution");
                await RefreshWslAsync(); await DetectToolsAsync(); await RefreshHistoryAsync();
                _preferences.ResumeAllOnLaunch = true;
                ResumeRestoredSessions();
                await Task.Delay(TimeSpan.FromSeconds(5));
                Require(!first.Pane.IsRunning && !second.Pane.IsRunning, "no shell is started again by itself");
                Require(await WslRunningAsync(host, _lifetime.Token) == false, "nothing starts the distribution again");
                Require(_bridges.StateOf(host) is HostBridgeState.Offline or HostBridgeState.Disconnected or HostBridgeState.Dormant, "the bridge is not made again");
                Require(await StartPaneAsync(first.Pane, new("the WSL check", DateTimeOffset.UtcNow)) && first.Pane.IsRunning, "Start terminal starts it again");
                // Its tab has not been the shown one since the panes opened after it, so its shell has started without a page, as Resume all starts one. The page comes with the tab.
                ShowHost(HostOf(first.Pane)!);
                Require(await SoonAsync(() => Task.FromResult(first.Pane.Terminal is { Ready.IsCompletedSuccessfully: true, Headless: false })), "its page takes it over once its tab is shown");
                Require(await AskAsync(first.Pane, "fresh", "sh -c 'echo $PPID'") is { Length: > 0 }, "the fresh shell answers");
            }
            else facts["shutdown"] = "not checked";

            // ---- removal, with a shell still running ----
            var instance = _bridges.InstanceOn(host);
            var last = await IdentifyAsync(await AskAsync(first.Pane, "last", "sh -c 'echo $PPID'"));
            await DisableWslAsync(host);
            if (_wslErrors.GetValueOrDefault(host) is { } left) throw new InvalidOperationException("Disable failed: " + left);
            Require(WslHostOf(host) is null, "Disable turns it off");
            Require(!first.Pane.IsRunning && AllPanes.Contains(first.Pane) && await GoneAsync(last), "its shell ends and the pane stays");
            Require(await LinuxAsync("find \"$HOME/.local/share/sicterm/owners\" \"${XDG_RUNTIME_DIR:-/nonexistent}/sicterm\" \"$HOME/.local/state/sicterm\" -name \"*$1*\" 2>/dev/null", [instance]) == "", "no record or socket of it is left");
            // Another SicTerm's version is that one's to remove.
            Require(await LinuxAsync("[ -n \"$(find \"${1%/*}/owners\" -type f 2>/dev/null)\" ] || [ ! -e \"$1\" ] && echo yes", [installation.Folder]) == "yes", "the helper is taken out");
        }

        var checks = ChecksAsync();
        try
        {
            // One of its steps may wait for something that never comes, and the script would end the app with nothing said and all of it left in the distribution.
            if (await Task.WhenAny(checks, Task.Delay(WslCheckLimit)) != checks) throw new TimeoutException("The check took more than " + WslCheckLimit.TotalSeconds + " seconds; the last to pass: " + (passed.LastOrDefault() ?? "nothing") + ".");
            await checks;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            over = true;
            _ = checks.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            error = exception.ToString();
            foreach (var ticket in _wslCheckLaunches) error = error.Replace(ticket.Proof, "(secret)", StringComparison.OrdinalIgnoreCase);
            _options.Trace("FAILED " + error);
            Environment.ExitCode = 1;
        }
        // A check that failed leaves nothing on either, and one part that cannot be taken out does not keep the other.
        var remains = new List<string>();
        try { if (enabledByThisRun && WslHostOf(host) is not null) await DisableWslAsync(host).WaitAsync(WslCheckCleanup); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { remains.Add("Disable: " + exception.Message); }
        if (_wslErrors.GetValueOrDefault(host) is { } trouble) remains.Add(trouble);
        // Only the folder it made, by the name it made for it.
        _wslCheckFolder = null;
        try { if (root is not null) await LinuxAsync("case $1 in */sicterm-check-????????????????????????????????) rm -rf -- \"$1\";; esac", [root]); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { remains.Add(root + ": " + exception.Message); }
        if (remains.Count > 0) facts["cleanup"] = string.Join(" ", remains);
        _wslCheckLaunches = null;
        _options.WriteReport(new { success = error is null, error, distribution = check.Distribution, seconds = Math.Round(clock.Elapsed.TotalSeconds), passed, facts });
        await CloseAsync(force: true);
    }

    /// <summary>Whether a file SicTerm saves, or its log, holds <paramref name="secret"/>. The browser's own folder is left out: the screens are looked at.</summary>
    private bool FileHolds(string secret)
    {
        var wanted = Encoding.ASCII.GetBytes(secret);
        foreach (var path in Directory.EnumerateFiles(_options.DataDirectory, "*", SearchOption.AllDirectories))
        {
            if (path.StartsWith(Path.Combine(_options.DataDirectory, "WebView2") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var content = new MemoryStream();
            stream.CopyTo(content);
            if (content.GetBuffer().AsSpan(0, (int)content.Length).IndexOf(wanted) >= 0) return true;
        }
        return false;
    }

    /// <summary>The command lines of this user's processes, read by Windows PowerShell, which is told nothing of what they are searched for.</summary>
    private static async Task<string> WindowsCommandLinesAsync()
    {
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            ArgumentList = { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", "(Get-CimInstance Win32_Process).CommandLine" }
        }) ?? throw new IOException("Windows PowerShell did not start.");
        var text = await process.StandardOutput.ReadToEndAsync().WaitAsync(WslCheckStep);
        await process.WaitForExitAsync();
        return text;
    }
}
