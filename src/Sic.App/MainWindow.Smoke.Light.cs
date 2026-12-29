using System.Text;
using Sic.App.Controls;
using Sic.Core.Agents;
using Sic.Core.Appearance;
using Sic.Core.State;

namespace Sic.App;

/// <summary>The smoke test's check of light terminals (Settings → Terminal background): started, beside dark ones, and left alone by a switch.</summary>
internal sealed partial class MainWindow
{
    /// <summary>
    /// A shell started under Dark, then under Light a shell and a stand-in for Grok beside it: each page has its own background, the
    /// program is answered in the same one, and only the agent in a light terminal is told. The switch changes none of the three;
    /// started again, each takes what is set then. Under a clear or frosted chrome the light ones take Terminal opacity as dark ones do.
    /// Closes what it opens and puts the settings back.
    /// </summary>
    private async Task SmokeLightTerminalsAsync(string data)
    {
        var standIn = Path.Combine(data, "stand-in-light.cmd");
        // What it was told, as a word of this check's own: no value is shown.
        const string Told = "if ($env:" + LightLaunch.GrokVariable + " -ceq 'grokday') { 'TOLD-LIGHT' } elseif ($env:" + LightLaunch.GrokVariable + " -or $env:" + LightLaunch.GrokRemoteVariable + ") { 'TOLD-OTHER' } else { 'TOLD-NOTHING' }\r\n";
        File.WriteAllText(Path.ChangeExtension(standIn, ".ps1"), Told + SmokeScript, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        File.WriteAllText(standIn, "@echo off\r\npowershell -NoLogo -NoProfile -ExecutionPolicy Bypass -File \"%~dpn0.ps1\"\r\n");
        var (background, agents, panel, panelOpen, category) = (_preferences.TerminalBackground, _preferences.Agents, _preferences.ActivePanel, _panelOpen, _preferences.SettingsTab);
        _preferences.Agents = _preferences.Agents.Select(agent => agent.Id == "grok" ? agent with { Executable = standIn, HistoryDirectory = Path.Combine(data, "light-grok-home") } : agent).ToList();
        // A theme the user has set for Grok would win, and keep its pane dark; each start reads the registry again and would bring it back.
        EnvironmentRefresh.Apply();
        string[] themes = [LightLaunch.GrokVariable, LightLaunch.GrokRemoteVariable];
        EnvironmentRefresh.Leave(themes);
        var users = themes.Select(Environment.GetEnvironmentVariable).ToArray();
        foreach (var name in themes) Environment.SetEnvironmentVariable(name, null);
        var opened = new List<SessionPane>();
        async Task<SessionPane> StartAsync(string agent)
        {
            var split = opened.LastOrDefault() is { } last ? new SplitTarget(HostOf(last)!, last, PaneSplit.Columns) : null;
            var pane = await StartNewAsync(agent, data, split) ?? throw new InvalidOperationException("A pane for the light terminals did not start: " + agent + ".");
            opened.Add(pane);
            return pane;
        }
        async Task AgainAsync(SessionPane pane)
        {
            await pane.Terminal!.StopAsync();
            await EventuallyAsync(() => pane.Terminal is not { IsRunning: true });
            var failure = "";
            if (!await ResumePaneAsync(pane, SmokeStart, said => failure = said)) throw new InvalidOperationException("A pane of the light terminals did not start again: " + failure);
        }
        // The page as painted, the answers its program gets, and what the agent was told.
        async Task CheckAsync(string when, SessionPane pane, bool light)
        {
            var palette = light ? ThemeCatalog.LightTerminal : ThemeCatalog.Terminal;
            await WaitForAsync(async () => pane.Terminal is { } shown && (await shown.ReadScreenAsync()).Contains("READY"));
            var terminal = pane.Terminal!;
            var answers = new List<string>();
            void Answered(Sic.Core.Terminals.TerminalInput sent) { if (sent.Data.StartsWith("\x1b]1", StringComparison.Ordinal)) answers.Add(sent.Data); }
            terminal.Input += Answered;
            try
            {
                // The line before ends what earlier answers left typed.
                await terminal.WriteAsync("\r");
                await terminal.WriteAsync("COLORS\r");
                await EventuallyAsync(() => answers.Count == 2);
            }
            finally { terminal.Input -= Answered; }
            static string Answer(string code, string color) => "\x1b]" + code + ";rgb:" + string.Join('/', color.ToLowerInvariant().Chunk(2).Select(part => new string(part) + new string(part)));
            var answeredRight = answers.Count == 2 && answers[0].StartsWith(Answer("10", palette.Foreground), StringComparison.Ordinal) && answers[1].StartsWith(Answer("11", palette.Background), StringComparison.Ordinal);
            var page = (await terminal.ReadAppearanceAsync()).Background;
            var told = pane.Descriptor.AgentId != "grok" || (await terminal.ReadScreenAsync()).Contains(light ? "TOLD-LIGHT" : "TOLD-NOTHING", StringComparison.Ordinal);
            if (terminal.Light != light || !string.Equals(page, "#" + palette.Background, StringComparison.OrdinalIgnoreCase) || !answeredRight || !told)
                throw new InvalidOperationException($"Light terminals, {when}: the {pane.Descriptor.AgentId} pane was to be {(light ? "light" : "dark")}: light={terminal.Light} page={page} answers={answers.Count} right={answeredRight} told={told}.");
        }
        // Settings → Appearance: the pictures of the themes, and the line that says what stays dark, read only while it shows.
        async Task CheckFactsAsync()
        {
            var home = Path.Combine(data, "light-claude-home");
            Directory.CreateDirectory(Path.Combine(home, "themes"));
            File.WriteAllText(Path.Combine(home, "settings.json"), """{"theme":"custom:night"}""");
            File.WriteAllText(Path.Combine(home, "themes", "night.json"), """{"base":"dark"}""");
            void Claude(params string[] arguments) => _preferences.Agents = _preferences.Agents.Select(agent => agent.Id == "claude" ? agent with { Enabled = true, HistoryDirectory = home, Arguments = arguments } : agent).ToList();
            Task<bool> SaysAsync(string text) => EventuallyAsync(() => _terminalBackgroundFacts!.Text.Contains(text, StringComparison.Ordinal));
            Claude();
            ShowSettingsTab(SettingsTabs.Layout, persist: false);
            OpenPanel("workspaces", persist: false, animate: false);
            var before = _darkReading;
            SetTerminalBackground(TerminalBackground.Light);
            var unread = before == _darkReading;
            OpenSettings(SettingsTabs.Appearance, persist: false, animate: false);
            var custom = await SaysAsync("stays dark: its custom theme has a dark base");
            Claude("--settings", "mine.json");
            RefreshTerminalBackground();
            var argument = await SaysAsync("stays dark: its arguments give --settings");
            var lightPictures = _themes.PictureTerminals;
            SetTerminalBackground(TerminalBackground.Dark);
            var quiet = _terminalBackgroundFacts!.Text == "Applies to new and resumed sessions";
            var darkPictures = _themes.PictureTerminals;
            if (!unread || !custom || !argument || !quiet || !lightPictures.SequenceEqual([ThemeCatalog.LightTerminal]) || !darkPictures.SequenceEqual([ThemeCatalog.Terminal]))
                throw new InvalidOperationException($"Light terminals, Settings: unread while shut={unread} custom theme={custom} argument={argument} nothing in dark={quiet} pictures light={lightPictures.Count} dark={darkPictures.Count}; {_terminalBackgroundFacts.Text}");
            SetTerminalBackground(TerminalBackground.Light);
        }
        // Terminal opacity on light terminals: the browser's backing clear and the page's white at the share, in one layer, under a clear or
        // frosted chrome, for those running and one started then; a card, and all of them under the solid chrome, solid. Runs with
        // Settings → Appearance built (CheckFactsAsync).
        async Task CheckOpacityAsync(SessionPane shell, SessionPane agent, SessionPane again)
        {
            var (chrome, opacity) = (_preferences.Chrome, _preferences.TerminalOpacity);
            SessionPane[] panes = [shell, agent, again];
            var checks = new Dictionary<string, bool>();
            async Task<bool> AtAsync(double alpha, params SessionPane[] light)
            {
                foreach (var pane in light)
                {
                    if (pane.Terminal is not { Light: true } terminal) return false;
                    if (!await WaitUntilAsync(async () =>
                    {
                        var (wanted, page, color, layers) = await terminal.ReadBackgroundAlphasAsync();
                        return terminal.BackingIsOurs && terminal.BackingAlpha == (alpha < 1 ? 0 : 255) && color == "255,255,255"
                            && Math.Abs(wanted - alpha) < 0.01 && Math.Abs(page - alpha) < 0.01 && Math.Abs(layers - (alpha < 1 ? 0 : 1)) < 0.01;
                    })) return false;
                }
                return true;
            }
            // Inverse text is drawn in the background's color, which stays solid when the background does not (terminal.css).
            Task<bool> InverseReadsAsync() => WaitUntilAsync(async () => await shell.Terminal!.EvaluateForCheckAsync(
                "[...document.querySelectorAll('.xterm-rows .xterm-bg-257')].some(cell => cell.textContent.includes('INVERSE') && getComputedStyle(cell).webkitTextFillColor === 'rgb(255, 255, 255)')") == "true");
            try
            {
                SetChrome(ChromeStyle.Solid);
                SetTerminalOpacity(70);
                checks["solid chrome"] = await AtAsync(1, panes);
                await shell.Terminal!.RenderAsync("\r\n\u001b[7mINVERSE\u001b[0m\r\n");
                checks["inverse text, solid"] = await InverseReadsAsync();
                SetChrome(ChromeStyle.Clear);
                checks["clear chrome"] = await AtAsync(0.7, panes);
                checks["inverse text, see-through"] = await InverseReadsAsync();
                checks["no line that light ones are solid"] = _terminalBackgroundFacts is { } facts && facts.Text.StartsWith("Applies to new and resumed sessions", StringComparison.Ordinal)
                    && !facts.Text.Contains("Light terminals are solid", StringComparison.Ordinal);
                checks["wheel"] = await shell.Terminal.WheelAsync(-100, shift: true) && await EventuallyAsync(() => _preferences.TerminalOpacity == 75) && await AtAsync(0.75, panes)
                    && await shell.Terminal.WheelAsync(100, shift: true) && await EventuallyAsync(() => _preferences.TerminalOpacity == 70) && await AtAsync(0.7, panes);
                await AgainAsync(again);
                await CheckAsync("started again see-through", again, light: true);
                checks["started see-through"] = await AtAsync(0.7, again);
                var tab = HostOf(shell)!;
                SetZoomOn(true, tab, shell);
                checks["card"] = await AtAsync(1, shell) && await AtAsync(0.7, agent, again);
                SetZoomOn(false, tab, shell);
                checks["off the card"] = await AtAsync(0.7, panes);
                SetChrome(ChromeStyle.Frosted);
                SetTerminalOpacity(40);
                checks["frosted chrome"] = await AtAsync(0.4, panes);
                SetTerminalOpacity(TerminalOpacity.Max);
                checks["100%"] = await AtAsync(1, panes);
                SetTerminalOpacity(40);
                SetChrome(ChromeStyle.Solid);
                checks["solid chrome again"] = await AtAsync(1, panes) && _preferences.TerminalOpacity == 40;
            }
            finally
            {
                if (_zoomOn && HostOf(shell) is { } zoomed) SetZoomOn(false, zoomed, shell);
                SetChrome(chrome);
                SetTerminalOpacity(opacity);
            }
            if (checks.Where(check => !check.Value).Select(check => check.Key).ToArray() is { Length: > 0 } wrong)
                throw new InvalidOperationException("Terminal opacity on light terminals was wrong at: " + string.Join(", ", wrong) + ".");
        }
        try
        {
            SetTerminalBackground(TerminalBackground.Dark);
            var first = await StartAsync("shell");
            await CheckAsync("before the switch", first, light: false);
            SetTerminalBackground(TerminalBackground.Light);
            var shell = await StartAsync("shell");
            var agent = await StartAsync("grok");
            await CheckAsync("started in light", shell, light: true);
            await CheckAsync("started in light", agent, light: true);
            await CheckAsync("running through the switch to light", first, light: false);
            try { await CaptureAsync(_root, Path.Combine(data, "light-terminals-native.png")); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { Diagnostics.Log("smoke light terminals capture: " + exception.Message); }
            await AgainAsync(first);
            await CheckAsync("started again in light", first, light: true);
            // A program's own background: what the page puts right for the light one is left to xterm meanwhile.
            foreach (var (osc, own) in new[] { ("11;#101010", "true"), ("111", "false") })
            {
                await shell.Terminal!.EvaluateForCheckAsync("window.sic.render('\\x1b]" + osc + "\\x07')");
                await WaitForAsync(async () => await shell.Terminal!.EvaluateForCheckAsync("document.body.classList.contains('own-colors')") == own);
            }
            await CheckFactsAsync();
            await CheckOpacityAsync(shell, agent, first);
            SetTerminalBackground(TerminalBackground.Dark);
            await CheckAsync("running through the switch to dark", shell, light: true);
            await CheckAsync("running through the switch to dark", agent, light: true);
            await AgainAsync(agent);
            await CheckAsync("started again in dark", agent, light: false);
        }
        finally
        {
            foreach (var pane in opened.Where(pane => pane.IsRunning)) await pane.Terminal!.StopAsync();
            if (opened.Count > 0 && HostOf(opened[0]) is { } host) await CloseTabAsync(host.Item);
            foreach (var (name, value) in themes.Zip(users)) Environment.SetEnvironmentVariable(name, value);
            EnvironmentRefresh.Leave();
            _preferences.Agents = agents;
            ShowSettingsTab(category, persist: false);
            OpenPanel(panel, persist: false, animate: false);
            if (!panelOpen) await SetPanelOpen(false, persist: false, animate: false);
            SetTerminalBackground(background);
        }
    }
}
