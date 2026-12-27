using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sic.App.Controls;
using Sic.Core.Agents;
using Sic.Core.Appearance;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.State;

namespace Sic.App;

/// <summary>
/// WSL2: Settings → Agents → WSL2, where a distribution is turned on, repaired and turned off, and the shells and agents SicTerm runs in one
/// that is on (its agents: MainWindow.WslAgents.cs). A distribution that is stopped is started only by what the user does here or in a pane:
/// Enable, Repair, Refresh, Disable, Start terminal, Resume and Reconnect (<see cref="ExplicitWslWakePolicy"/>). The bridges are the window's (<see cref="HostBridgeManager"/>), one for a
/// distribution, held by its panes; one that is lost stays lost until Reconnect, and what runs in the panes goes on without it.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>A pane's part in a distribution: its hold on the bridge, from its first start until it closes, and its launch now.</summary>
    private sealed class WslPane
    {
        public HostBridgeLease? Lease;
        public string? Launch;
    }

    /// <summary>How long a start is waited for: a launch's life and its program's start together (<see cref="LaunchRegistry"/>).</summary>
    private static readonly TimeSpan WslStartLimit = LaunchRegistry.Lifetime + LaunchRegistry.StartLimit + TimeSpan.FromSeconds(5);
    /// <summary>How long a closing pane waits for word that its shell, and all it started, is gone. Its terminal's end asks for the same.</summary>
    private static readonly TimeSpan WslEndBudget = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan BridgesEndBudget = TimeSpan.FromSeconds(10);

    private readonly WslHost _wsl = new(new WslCommands());
    private readonly Dictionary<SessionPane, WslPane> _wslPanes = [];
    /// <summary>The distributions being turned on or off or repaired; nothing is started in one meanwhile.</summary>
    private readonly HashSet<HostTarget> _wslChanging = [];
    private readonly Dictionary<HostTarget, string> _wslErrors = [];
    /// <summary>One change to a distribution's helper at a time.</summary>
    private readonly SemaphoreSlim _wslInstalling = new(1);
    private WslHelperInstaller _wslInstaller = null!;
    private HostBridgeManager _bridges = null!;
    /// <summary>What WSL's list said when it could last be read; before that nothing is known, which is not that there are none.</summary>
    private WslInventory _wslSeen = WslInventory.Unread("Not read yet.");
    private StackPanel? _wslSection, _wslRows;

    private void StartWsl()
    {
        _preferences.WslHosts = SavedWslHost.Normalize(_preferences.WslHosts);
        FollowWslDrives();
        _wslInstaller = new(_wsl);
        var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
        _bridges = new(_options.DataDirectory, sid, TeamVersion, new TeamBridge(this), ConnectWslAsync, _wsl.Policy, WslRunningAsync, log: Diagnostics.Log);
        _hostHistory = new(_bridges);
        _hostUsage = new(_bridges, _bridges.Readings) { CommandInterval = UsageCommandInterval };
        _bridges.StateChanged += (host, state) => DispatcherQueue.TryEnqueue(() =>
        {
            if (_closing) return;
            ShowBridgeState(host); ShowWslRows();
            // A connection made for a pane says what is there now as well; none is made to ask (MainWindow.WslAgents.cs).
            if (state == HostBridgeState.Ready) { _ = WslConnectedAsync(host); TeamHostConnected(host); }
        });
        _bridges.ReadingKept += (host, reading) => DispatcherQueue.TryEnqueue(() => { if (!_closing) TakeHostReading(host, reading); });
    }

    /// <summary>Ends the bridges, after the panes: until then each pane's shell is asked to end, and heard, over them.</summary>
    private async Task CloseBridgesAsync()
    {
        try { await _bridges.DisposeAsync().AsTask().WaitAsync(BridgesEndBudget); }
        catch (TimeoutException) { Diagnostics.Log("quit: a bridge did not end in time"); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { Diagnostics.Log("quit: a bridge did not end: " + exception.Message); }
    }

    // ---- what is known of the distributions ----

    // The list is replaced, never changed, so that a bridge being made reads a whole one off the window's thread.
    private SavedWslHost? WslHostOf(HostTarget? host) => host is null ? null : _preferences.WslHosts?.FirstOrDefault(saved => saved.Host == host);

    /// <summary>A separate copy on a Windows drive is known by the path it has in each distribution too.</summary>
    private void FollowWslDrives() => Sic.Core.Teams.SeparateCopies.UseDrives((_preferences.WslHosts ?? []).Select(saved => (saved.Host, saved.Installation.User)));

    /// <summary>The hosts New session offers: Windows and the distributions that are on; none to choose from while no distribution is.</summary>
    private IReadOnlyList<HostTarget> HostChoices => HostPicker.Choices(_preferences.WslHosts);

    /// <exception cref="WslException">It is off, or being changed.</exception>
    private SavedWslHost RequireWslOn(HostTarget host)
    {
        if (_wslChanging.Contains(host)) throw new WslException(host.Name + " is being changed in Settings → Agents.");
        return WslHostOf(host) is { Enabled: true } on ? on : throw new WslException(host.Name + " is off in Settings → Agents.");
    }

    private void KeepWslHost(HostTarget host, SavedWslHost? saved)
    {
        List<SavedWslHost> kept = [.. (_preferences.WslHosts ?? []).Where(other => other.Host != host)];
        if (saved is not null) kept.Add(saved);
        _preferences.WslHosts = kept.Count > 0 ? kept : null;
        FollowWslDrives();
        SavePreferences();
        FollowRecentWork();
    }

    /// <summary>Whether a distribution runs, from WSL's list, which starts none.</summary>
    private async Task<bool?> WslRunningAsync(HostTarget host, CancellationToken stop) => (await _wsl.ListAsync(stop).ConfigureAwait(false)).PresenceOf(host.Name!) switch
    {
        WslPresence.Running => true,
        WslPresence.Offline or WslPresence.Missing => false,
        _ => null
    };

    /// <summary>The Linux helper beside this SicTerm, its checksum read again each time it is about to be put somewhere.</summary>
    private static Task<WslHelperPackage> WslPackageAsync() => Task.Run(() => WslHelperPackage.Load(Path.Combine(CliFolder, "linux-x64"), TeamVersion));

    private static string? PublishedWslDigest()
    {
        try { return File.ReadAllText(Path.Combine(CliFolder, "linux-x64", WslHelperPackage.DigestName)).Trim(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Starts a bridge's process, on whatever thread asks. The manager has asked the policy; the helper is looked at right before it is run.</summary>
    private async Task<IBridgeTransport> ConnectWslAsync(HostBridgeRequest request, CancellationToken stop)
    {
        var saved = WslHostOf(request.Host) is { Enabled: true } on ? on : throw new WslException(request.Host.Name + " is off in Settings → Agents.");
        if (saved.Uid != request.Uid || !await _wslInstaller.VerifyAsync(saved.Installation, request.Instance, request.Reason, stop).ConfigureAwait(false))
            throw new WslException("The Linux helper in " + saved.Distribution + " is missing or damaged. Repair is required.");
        _wsl.Authorize(saved.Distribution, request.Reason);
        return WslBridgeTransport.Start(saved.Installation);
    }

    /// <summary>After an update of SicTerm the first start in a distribution brings its helper up to date; any other finds it so.</summary>
    private async Task<SavedWslHost> WslHelperCurrentAsync(HostTarget host)
    {
        var published = await Task.Run(PublishedWslDigest);
        // A build of the same version is another helper all the same. One published without a helper goes on with what is there.
        bool Current(SavedWslHost saved) => saved.Version == TeamVersion && (published is null || saved.Digest == published);
        if (RequireWslOn(host) is var known && Current(known)) return known;
        await _wslInstalling.WaitAsync(_lifetime.Token);
        try
        {
            var saved = RequireWslOn(host);
            if (Current(saved)) return saved;
            UpdateStatus("Updating the Linux helper in " + saved.Distribution + "…");
            var installed = await InstallWslAsync(saved.Distribution, WslAccessReason.StartTerminal);
            RequireWslOn(host);
            KeepWslHost(host, installed);
            return installed;
        }
        finally { _wslInstalling.Release(); }
    }

    /// <summary>Puts this SicTerm's helper into a distribution, or finds it there. Nothing is kept of it here.</summary>
    private async Task<SavedWslHost> InstallWslAsync(string distribution, WslAccessReason reason)
    {
        var package = await WslPackageAsync();
        var inventory = await Task.Run(() => _wsl.ListAsync(_lifetime.Token));
        if (!inventory.Known) throw new WslException(inventory.Problem ?? "The WSL distributions could not be listed.");
        var found = inventory.Find(distribution) ?? throw new WslException(distribution + " is not registered with WSL.");
        return SavedWslHost.Of(await Task.Run(() => _wslInstaller.InstallAsync(found, reason, package, _bridges.InstanceOn(found.Host), _lifetime.Token)));
    }

    // ---- a pane's shell, or its agent ----

    /// <summary>
    /// Starts the pane's shell or agent in its distribution, for the user, who asked for it: the bridge first, the folder looked for by it where
    /// it is, then the terminal, whose proof the launch is redeemed with over the bridge. Returns once the program runs. What fails leaves
    /// nothing running, and no other program takes its place.
    /// </summary>
    /// <param name="start">Makes the pane's terminal with the launch.</param>
    /// <param name="plan">For an agent, what it is started with, made once the distribution is connected; null for a shell.</param>
    /// <param name="team">For a sub-agent that reports by hooks, what they name it by.</param>
    /// <param name="realFolder">For a sub-agent, where its folder led when its start was allowed (<see cref="LaunchDescriptor.RealFolder"/>).</param>
    /// <remarks>
    /// One at a time for a pane, from the first check to the program's own word that it runs: a request that comes meanwhile, by Start terminal,
    /// Resume all or a new session's own start, waits for the one under way and has its outcome. A second one would take the first one's place
    /// as the launch the pane ends, and leave its program to nobody.
    /// </remarks>
    private Task StartInWslAsync(SessionPane pane, Func<Sic.Core.Terminals.TerminalLaunchRequest, Task> start, Func<SavedWslHost, LinuxLaunchPlan>? plan = null, LaunchTeam? team = null, string? realFolder = null) =>
        pane.HostStart.RunAsync(async () => { await StartInWslOnceAsync(pane, start, plan, team, realFolder); return true; });

    private async Task StartInWslOnceAsync(SessionPane pane, Func<Sic.Core.Terminals.TerminalLaunchRequest, Task> start, Func<SavedWslHost, LinuxLaunchPlan>? plan, LaunchTeam? team, string? realFolder)
    {
        if (pane.IsRunning) return;
        var host = pane.Descriptor.Host!;
        var what = plan is null ? "a shell" : AgentName(pane.Descriptor.AgentId);
        WslPane? held = null;
        var started = false;
        try
        {
            UpdateStatus("Starting " + what + " in " + host.Name + "…");
            SavedWslHost saved;
            (saved, held) = await ConnectWslPaneAsync(pane);
            // By the launch as it will be, whoever it is of.
            var agent = plan?.Invoke(saved);
            // One WSLENV for the question and for the launch.
            var inherited = Environment.GetEnvironmentVariable(WslEnvironment.Variable);
            if (agent is not null && await LightInWslAsync(host, agent, inherited)) agent = agent with { Light = true };
            if (Leaving(pane) || CloseDecided(pane)) throw new OperationCanceledException("The pane closed before its terminal started.");
            RequireWslOn(host);
            if (held.Launch is { } earlier) _bridges.Forget(earlier);
            var descriptor = agent is not null ? WslLaunch.Descriptor(agent, team, realFolder) : new LaunchDescriptor(HostPath.NormalizePosix(pane.Descriptor.WorkingDirectory)!,
                Environment: _wslCheckFolder is { } scratch ? new Dictionary<string, string> { ["SICTERM_CHECK"] = scratch } : null, NoCgroup: _wslCheckNoCgroup ? true : null);
            var ticket = await _bridges.RegisterAsync(held.Lease!, pane.Descriptor.Id, descriptor, WslAccessReason.StartTerminal, _lifetime.Token);
            held.Launch = ticket.Id;
            _wslCheckLaunches?.Add(ticket);
            pane.EndOnHost = (now, budget) => _bridges.EndAsync(ticket.Id, now, budget);
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            await start((agent is null ? WslLaunch.Shell(WslCommands.Program, saved.Installation, ticket, home, inherited) : WslLaunch.Agent(WslCommands.Program, saved.Installation, ticket, agent, home, inherited))
                with { Light = agent is null ? LightTerminals : agent.Light == true });
            await RunsInWslAsync(pane, host, ticket, plan is null ? "the shell" : what);
            started = true;
            UpdateStatus((plan is null ? "Shell" : what) + " started in " + host.Name);
        }
        finally
        {
            if (!started && !pane.IsRunning)
            {
                ReleaseWslPane(pane);
                // Closed while its launch was being made: the pane was let go before it had this.
                held?.Lease?.Dispose();
            }
        }
    }

    /// <summary>
    /// The pane's hold on its distribution's bridge, made or made again for the user's own start, with the pane's folder found there by it. It
    /// stays the pane's until the pane closes or its start comes to nothing (<see cref="ReleaseWslPane"/>).
    /// </summary>
    private async Task<(SavedWslHost Host, WslPane Held)> ConnectWslPaneAsync(SessionPane pane)
    {
        var host = pane.Descriptor.Host!;
        var folder = HostPath.NormalizePosix(pane.Descriptor.WorkingDirectory) ?? throw new DirectoryNotFoundException(FolderTrouble(pane.Descriptor));
        if (!_wslPanes.TryGetValue(pane, out var held))
        {
            _wslPanes[pane] = held = new();
            pane.Disposed += ReleaseWslPane;
        }
        var saved = await WslHelperCurrentAsync(host);
        // The bridge is a user's: a distribution whose default user was changed, and repaired, has another.
        if (held.Lease is { } former && former.Uid != saved.Uid) { held.Lease = null; former.Dispose(); }
        held.Lease ??= await _bridges.AcquireAsync(host, saved.Uid, WslAccessReason.StartTerminal, _lifetime.Token);
        try
        {
            // Closed while the bridge was being made: the pane was let go before it had this.
            if (_wslPanes.GetValueOrDefault(pane) != held) throw new OperationCanceledException("The pane closed before its terminal started.");
            await _bridges.EnsureAsync(held.Lease, WslAccessReason.StartTerminal, _lifetime.Token);
            if (await _bridges.LookAsync(held.Lease, folder, _lifetime.Token) is BridgeStat.Missing or BridgeStat.File) throw new DirectoryNotFoundException("The folder does not exist in " + host.Name + ": " + folder + ".");
            return (saved, held);
        }
        catch when (_wslPanes.GetValueOrDefault(pane) != held) { held.Lease?.Dispose(); throw; }
    }

    /// <summary>Waits until the program runs, or will not: then its terminal is ended, and the reason thrown.</summary>
    /// <param name="what">What was started, as it stands inside a sentence.</param>
    private async Task RunsInWslAsync(SessionPane pane, HostTarget host, LaunchTicket ticket, string what)
    {
        if (pane.Terminal is not { } terminal) throw new OperationCanceledException("The pane closed before " + what + " started.");
        var ended = terminal.WaitForExitAsync(WslStartLimit);
        await Task.WhenAny(ticket.Outcome, ended);
        // What the launcher there said last may come over the bridge after its terminal's end.
        if (!ticket.Outcome.IsCompleted) await Task.WhenAny(ticket.Outcome, Task.Delay(TimeSpan.FromSeconds(1)));
        var outcome = ticket.Outcome.IsCompleted ? await ticket.Outcome : null;
        // Lost: the bridge went as the program started. It may well run, so it is left alone; the pane says that it is disconnected.
        if (outcome is { State: LaunchState.Started or LaunchState.Lost }) return;
        if (Leaving(pane) || CloseDecided(pane)) throw new OperationCanceledException("The pane closed before " + what + " started.");
        _bridges.Launches.Cancel(ticket.Id);
        await terminal.StopAsync();
        pane.ReturnToPlaceholder();
        var subject = char.ToUpperInvariant(what[0]) + what[1..];
        throw new WslException(outcome switch
        {
            { Message: { Length: > 0 } said } => host.Name + ": " + said,
            { State: LaunchState.Expired } => host.Name + " did not start " + what + " in time.",
            { Exit: { } code } => subject + " in " + host.Name + " did not start (exit code " + code + ").",
            _ => pane.ExitCode is { } code ? "wsl.exe ended before " + what + " started in " + host.Name + " (exit code " + code + ")." : subject + " in " + host.Name + " did not start."
        });
    }

    /// <summary>The pane closed, or never started: its hold on the bridge goes, and the last one's going lets the bridge rest.</summary>
    private void ReleaseWslPane(SessionPane pane)
    {
        if (!_wslPanes.Remove(pane, out var held)) return;
        pane.Disposed -= ReleaseWslPane;
        pane.EndOnHost = null;
        if (held.Launch is { } launch) _bridges.Forget(launch);
        held.Lease?.Dispose();
    }

    /// <summary>Says in a distribution's running panes that its bridge is lost, with Reconnect; takes that away once it is back.</summary>
    private void ShowBridgeState(HostTarget host)
    {
        var said = _bridges.StateOf(host) switch
        {
            HostBridgeState.Disconnected => host.Name + " is disconnected from SicTerm. This session may still be running.",
            HostBridgeState.Offline => host.Name + " has stopped.",
            HostBridgeState.Reconnecting => "Reconnecting to " + host.Name + "…",
            _ => null
        };
        var waiting = _bridges.StateOf(host) == HostBridgeState.Reconnecting;
        foreach (var (pane, held) in _wslPanes)
            if (held.Lease?.Host == host && pane.IsRunning) pane.ShowHostNotice(said, waiting ? null : () => ReconnectWslAsync(host));
    }

    private async Task ReconnectWslAsync(HostTarget host)
    {
        try
        {
            RequireWslOn(host);
            await _bridges.ReconnectAsync(host, _lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException) { ShowError(host.Name + " was not reconnected: " + exception.Message); }
    }

    // ---- Settings → Agents → WSL2 ----

    /// <summary>The section, which shows only on a PC with a distribution registered.</summary>
    private void BuildWslSection(StackPanel page)
    {
        _wslRows = new StackPanel { Spacing = 8 };
        _wslSection = new StackPanel { Spacing = 12, Visibility = Visibility.Collapsed };
        // What Enable installs stays in view, since the click does it with no question first; the rest is behind the (i).
        var heading = new StackPanel { Spacing = 4 };
        heading.Children.Add(InfoSection("WSL2", "WSL2", () =>
            "Once SicTerm's Linux helper is installed, New session offers the distribution's shell and its agents.\n\nA stopped distribution starts only on request."));
        heading.Children.Add(Wrapped(_theme.Caption("Enable installs SicTerm's Linux helper in the distribution's home folder.")));
        _wslSection.Children.Add(heading);
        _wslSection.Children.Add(_wslRows);
        page.Children.Add(_wslSection);
        ShowWslRows();
    }

    /// <summary>Reads WSL's list again, which starts no distribution, and forgets the distributions that are certainly not registered any more.</summary>
    private async Task RefreshWslAsync()
    {
        // The verification is the same on every PC, whatever WSL it has; the WSL check is what is for one that has it.
        if (_options is { SmokeTest: true, WslCheck: null }) return;
        WslInventory read;
        try { read = await Task.Run(() => _wsl.ListAsync(_lifetime.Token)); }
        catch (OperationCanceledException) { return; }
        if (_closing) return;
        if (!read.Known) Diagnostics.Log("wsl: " + read.Problem);
        // A list that could not be read is no news: what the last one said stands, and so does every record.
        else if (_wslChanging.Count == 0)
        {
            _wslSeen = read;
            var kept = SavedWslHost.Reconcile(_preferences.WslHosts, read);
            if (kept?.Count != _preferences.WslHosts?.Count) { _preferences.WslHosts = kept; FollowWslDrives(); SavePreferences(); FollowRecentWork(); }
        }
        ShowWslRows();
        ShowGuideWsl();
    }

    private void ShowWslRows()
    {
        if (_wslSection is not { } section || _wslRows is not { } rows) return;
        rows.Children.Clear();
        _wslSwitches.Clear();
        foreach (var distribution in _wslSeen.Distributions) rows.Children.Add(BuildWslRow(distribution.Name, distribution));
        // One that is on, or whose helper is to be removed, keeps its row while the list cannot be read, or does not say enough of it.
        foreach (var saved in _preferences.WslHosts ?? []) if (_wslSeen.Find(saved.Distribution) is null) rows.Children.Add(BuildWslRow(saved.Distribution, null));
        section.Visibility = !_wslSeen.HasNone && rows.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        // Search leads to it only where it shows.
        if (rows.Children.Count > 0 && !_settingsEntries.Any(entry => ReferenceEquals(entry.Target, section)))
        {
            _outlinedMarks.Add(section);
            RegisterSetting(SettingsTabs.Agents, "WSL2", section, "Shells and agents in WSL2 distributions", "wsl linux ubuntu debian distribution distro agents helper enable");
        }
    }

    private Border BuildWslRow(string name, WslDistribution? distribution)
    {
        var host = HostTarget.Wsl(name);
        var saved = WslHostOf(host);
        var changing = _wslChanging.Contains(host);
        var usable = distribution is null or { Generation: 2 };
        var looking = _wslLooking.Contains(host);
        var status = changing ? "Working…"
            : looking ? "On · Looking for agents…"
            : saved is { RemovalPending: true } ? "Off · Removal pending"
            : !usable ? "WSL 1 · SicTerm requires WSL 2"
            : saved is not { Enabled: true } ? "Off"
            : distribution is null ? "On"
            : _bridges.StateOf(host) switch
            {
                HostBridgeState.Ready or HostBridgeState.Draining => "On · Connected",
                HostBridgeState.Starting or HostBridgeState.Reconnecting => "On · Connecting",
                HostBridgeState.Disconnected => "On · Disconnected",
                HostBridgeState.Offline => "On · Stopped",
                _ => distribution.Running ? "On · Running" : distribution.StateKnown ? "On · Stopped" : "On"
            };
        var head = new Grid { ColumnSpacing = 10 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var tile = _theme.AgentTile("shell", 24); tile.VerticalAlignment = VerticalAlignment.Center;
        head.Children.Add(tile);
        var labels = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(Wrapped(_theme.BodyText(name, 13, 600)));
        labels.Children.Add(Wrapped(_theme.Caption(status)));
        Grid.SetColumn(labels, 1); head.Children.Add(labels);
        // Under the name and the status, which keep the card's whole width however narrow the drawer is.
        var buttons = new TileWrapPanel { Spacing = 6 };
        void Add(string text, bool primary, Func<Task> act)
        {
            var button = primary ? _theme.PrimaryButton(text) : CompactButton(text);
            if (primary) Compact(button);
            button.IsEnabled = !changing && !looking;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, text + " " + name);
            button.Click += async (_, _) => await act();
            buttons.Children.Add(button);
        }
        if (saved is { Enabled: true })
        {
            if (distribution is not null)
            {
                Add("Refresh", false, () => RefreshWslAgentsAsync(host));
                Add("Repair", false, () => InstallFromSettingsAsync(host, WslAccessReason.Repair));
            }
            Add("Disable", false, () => DisableWslAsync(host));
        }
        else
        {
            if (saved is { RemovalPending: true }) Add("Retry removal", false, () => DisableWslAsync(host));
            if (usable && distribution is not null) Add("Enable", saved is null, () => InstallFromSettingsAsync(host, WslAccessReason.Enable));
        }
        var body = new StackPanel { Spacing = 6 };
        body.Children.Add(head);
        if (buttons.Children.Count > 0) body.Children.Add(buttons);
        if (saved is { Enabled: true }) AddWslAgents(body, host);
        if (_wslErrors.GetValueOrDefault(host) is { } trouble)
            body.Children.Add(new TextBlock { Text = trouble, Foreground = _theme.DangerInk, TextWrapping = TextWrapping.Wrap, FontFamily = Theme.Body, IsTextSelectionEnabled = true }.Sized(12));
        return new Border
        {
            Child = body, Background = _theme.Layer, BorderBrush = _theme.Stroke, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 8, 10, 8)
        };
    }

    /// <summary>Holds a distribution while <paramref name="change"/> works on it; what goes wrong stays on its row.</summary>
    private async Task ChangeWslAsync(HostTarget host, Func<Task> change)
    {
        if (_closing || !_wslChanging.Add(host)) return;
        _wslErrors.Remove(host);
        ShowWslRows();
        try { await change(); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Diagnostics.Log("wsl " + host + ": " + exception.Message);
            _wslErrors[host] = exception.Message;
        }
        finally
        {
            _wslChanging.Remove(host);
            if (!_closing) { ShowWslRows(); _ = RefreshWslAsync(); }
        }
    }

    /// <summary>Enable and Repair: the helper is put there, or found whole. The distribution is on only once it is.</summary>
    private Task InstallFromSettingsAsync(HostTarget host, WslAccessReason reason) => ChangeWslAsync(host, async () =>
    {
        await _wslInstalling.WaitAsync(_lifetime.Token);
        try { KeepWslHost(host, await InstallWslAsync(host.Name!, reason)); }
        finally { _wslInstalling.Release(); }
        UpdateStatus(host.Name + (reason == WslAccessReason.Repair ? " repaired" : " enabled"));
        ShowWslRows();
        // The check looks for them by itself, when it is asked to.
        if (_options.WslCheck is null) await LookThroughWslAsync(host, reason);
    });

    /// <summary>
    /// Disable, and Retry removal: nothing starts in the distribution from the click on. Its running ones are closed as any pane's are, with
    /// the same question; their panes stay, as placeholders. Then the bridge ends and the helper is taken out. What could not be is said on
    /// the row, and tried again only by hand.
    /// </summary>
    private Task DisableWslAsync(HostTarget host) => ChangeWslAsync(host, async () =>
    {
        if (WslHostOf(host) is not { } saved) return;
        var live = AllPanes.Where(pane => pane.Descriptor.Host == host && pane.IsRunning).ToArray();
        if (live.Length > 0)
        {
            var choice = await ChooseCloseAsync("Disable " + host.Name + "?", (live.Length == 1 ? "One session is" : live.Length + " sessions are") + " still running in it. Exit cleanly asks each one to end first; Force stops it at once. The panes stay as inactive placeholders.");
            if (choice == CloseChoice.Cancel) return;
            // One that ended meanwhile is no matter; one cannot have started.
            if (choice == CloseChoice.Graceful) await ExitPanesAsync(live);
        }
        KeepWslHost(host, saved with { Enabled = false, RemovalPending = true });
        // Every one there is by now: a start that was past its check at the click has its launch taken back below.
        await Task.WhenAll(AllPanes.Where(pane => pane.Descriptor.Host == host && pane.IsRunning).ToArray().Select(StopWslPaneAsync));
        foreach (var pane in _wslPanes.Keys.Where(pane => pane.Descriptor.Host == host).ToArray()) ReleaseWslPane(pane);
        await _bridges.CloseAsync(host);
        await _wslInstalling.WaitAsync(_lifetime.Token);
        try
        {
            // One no longer registered took its files with it.
            var inventory = await Task.Run(() => _wsl.ListAsync(_lifetime.Token));
            if (inventory.PresenceOf(saved.Distribution) != WslPresence.Missing)
                await Task.Run(() => _wslInstaller.RemoveAsync(saved.Distribution, saved.Installation.User, _bridges.InstanceOn(host), WslAccessReason.Remove, _lifetime.Token));
        }
        finally { _wslInstalling.Release(); }
        KeepWslHost(host, null);
        _wslReports.Remove(host);
        UpdateStatus(host.Name + " disabled");
    });

    private static async Task StopWslPaneAsync(SessionPane pane)
    {
        if (pane.Terminal is not { } terminal) return;
        if (pane.IsRunning && pane.EndOnHost is { } end) await end(true, WslEndBudget);
        await terminal.StopAsync();
        pane.ReturnToPlaceholder();
    }
}
