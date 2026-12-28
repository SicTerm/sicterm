using Sic.Core.Hosts;
using Sic.Core.State;

namespace Sic.App;

internal sealed partial class MainWindow
{
    /// <summary>
    /// What stands in for Claude Code's input box: it draws the line typed at its foot, notes each Enter in a file, and by its mode ends on the
    /// command, brings up a question once the command is typed, or reports that it waits a while after that, or takes no notice of anything. A part of
    /// its work waits all along, which is not for the user.
    /// </summary>
    private const string ExitStandIn = """
        param([string]$Mode, [string]$Keys)
        [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
        [Console]::TreatControlCAsInput = $true
        $line = ''
        $esc = [char]27
        function Show-Line { [Console]::Write("$esc[10;1H$([char]0x276F) $line$esc[K") }
        [Console]::Write("$esc[2J$esc]7501;state=blocked:id=build$([char]7)")
        Show-Line
        while ($true) {
            $key = [Console]::ReadKey($true)
            if ($key.Key -eq 'Enter') {
                [IO.File]::AppendAllText($Keys, "ENTER:$line;")
                if ($Mode -eq 'ends' -and $line -eq '/exit') { exit 0 }
                continue
            }
            if ($key.KeyChar -eq [char]21) { $line = '' } elseif ($key.KeyChar -ge ' ') { $line += $key.KeyChar }
            if ($Mode -ne 'deaf') { Show-Line }
            if ($Mode -eq 'reports' -and $line -eq '/exit') {
                [Threading.Thread]::Sleep(200)
                [Console]::Write("$esc[3;1Hworking")
                [Threading.Thread]::Sleep(150)
                [Console]::Write("$esc]7501;state=blocked:kind=permission$([char]7)")
            }
            if ($Mode -eq 'asks' -and $line -eq '/exit') { [Console]::Write("$esc[8;1H$esc[JDo you want to run this command?$esc[9;1H$([char]0x276F) 1. Yes$esc[10;1H  2. No") }
        }
        """;

    /// <summary>
    /// Agents in tabs that are never shown, whose terminals have no page, asked to exit: one ends by itself, one that brings up a question is given
    /// no Enter, nor one that reports that it waits while this thread is held up, and one on another host that shows no input is ended by its supervisor, which does not count as having ended by itself.
    /// </summary>
    private async Task CheckUnseenExitAsync(string data)
    {
        var script = Path.Combine(data, "stand-in-exit.ps1");
        File.WriteAllText(script, ExitStandIn);
        async Task<string> RunAsync(string mode, bool elsewhere)
        {
            var keys = Path.Combine(data, "stand-in-exit-" + mode + ".txt");
            var host = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), "Exit · " + mode, [new SavedPane(Guid.NewGuid().ToString("N"), "claude", "Exit · " + mode, data, "")]), select: false);
            var pane = host.Panes[0];
            var asSet = pane.Descriptor;
            try
            {
                await pane.StartAsync(CreateShellRequest(["-NoLogo", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script, "-Mode", mode, "-Keys", keys], data), SmokeStart, headless: (100, 30));
                if (!await EventuallyAsync(() => pane.Terminal is { HeadlessHeld: > 0 }, 15000)) return "drew nothing";
                await Task.Delay(500);
                if (elsewhere)
                {
                    pane.UpdateIdentity(asSet with { Host = HostTarget.Wsl("SicTerm-Smoke-None") });
                    pane.EndOnHost = async (_, _) => { await pane.Terminal!.StopAsync(); return true; };
                }
                var asking = pane.TryExitAsync(ExitBudget);
                if (mode == "reports")
                {
                    // From the command until Enter is due and past it: what the stand-in does meanwhile is read, and gets no further.
                    if (!await EventuallyAsync(() => pane.Terminal!.Watch!.Drawn!.Input().Lines > 0, 3000)) return "typed nothing";
                    Thread.Sleep(1200);
                }
                var ended = await asking;
                return $"ended={ended} itself={pane.ExitedOnRequest} host={pane.EndedByHost} unseen={pane.Terminal is { Headless: true }} keys={(File.Exists(keys) ? File.ReadAllText(keys) : "none")}";
            }
            finally
            {
                pane.EndOnHost = null;
                pane.UpdateIdentity(asSet);
                if (pane.IsRunning) await pane.Terminal!.StopAsync();
                await CloseTabAsync(host.Item);
            }
        }
        // By itself, since it holds this thread up, which the others' exits run on too. Those have a pane and a file of keys each, and spend their time waiting, so they go side by side.
        var reported = await RunAsync("reports", elsewhere: false);
        var beside = await Task.WhenAll(RunAsync("ends", elsewhere: false), RunAsync("asks", elsewhere: false), RunAsync("deaf", elsewhere: true));
        var (healthy, asked, deaf) = (beside[0], beside[1], beside[2]);
        var told = $"healthy: {healthy}; asked: {asked}; reported: {reported}; ended by its host: {deaf}";
        Diagnostics.Log("smoke: exits in tabs never shown: " + told);
        if (healthy != "ended=True itself=True host=False unseen=True keys=ENTER:/exit;" || asked != "ended=False itself=False host=False unseen=True keys=none" || reported != asked
            || deaf != "ended=True itself=False host=True unseen=True keys=none")
            throw new InvalidOperationException("An agent in a tab never shown was not asked to exit as it should be: " + told + ".");
    }
}
