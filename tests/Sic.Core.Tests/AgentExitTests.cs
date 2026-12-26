using System.Text;
using Sic.Core.Agents;
using Sic.Core.Hosts;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

public sealed class AgentExitTests
{
    private static string PowerShell => TestShells.PowerShell;

    [Theory]
    [InlineData("claude", "\x05\x15", "/exit")]
    [InlineData("codex", "\x05\x15", "/quit")]
    [InlineData("opencode", "\x05\x15", "/exit")]
    [InlineData("shell", "\x1b", "exit")]
    public void KnownAgentsClearTheLineThenTypeTheirOwnExitCommand(string agent, string clear, string command)
    {
        Assert.Equal(new AgentExit(clear, command, Seen: agent is "claude" or "codex"), AgentExit.For(agent));
    }

    [Fact]
    public void AShellIsTypedItsExitOnThisPcAlone()
    {
        Assert.Equal(AgentExit.For("shell"), AgentExit.For("shell", HostTarget.Local));
        Assert.Null(AgentExit.For("shell", HostTarget.Wsl("Ubuntu")));
        Assert.Null(AgentExit.For("shell", HostTarget.Ssh("build")));
        // An agent takes its own exit command wherever it runs.
        Assert.Equal(AgentExit.For("claude"), AgentExit.For("claude", HostTarget.Wsl("Ubuntu")));
    }

    [Fact]
    public void UnknownAgentsHaveNoExitCommand()
    {
        Assert.Null(AgentExit.For("unknown"));
    }

    [Fact]
    public async Task SendAsync_PressesEnterAsItsOwnKeystrokeAfterTheCommand()
    {
        var terminal = new FakeTerminal(exitAfterEnters: 1);
        Assert.True(await AgentExit.For("codex")!.SendAsync(terminal.WriteAsync, terminal.PressAsync, terminal.WaitForExitAsync, TimeSpan.FromSeconds(8), terminal.Drawn));
        Assert.Equal(["\x05\x15", "/quit", "\r"], terminal.Writes);
        Assert.Equal([AgentExit.ClearPause, AgentExit.EnterPause, AgentExit.EnterRetry], terminal.Waits);
    }

    [Fact]
    public async Task SendAsync_TypesTheCommandAnew_WhenTheFirstEnterDidNotEndTheAgent()
    {
        var terminal = new FakeTerminal(exitAfterEnters: 2);
        Assert.True(await AgentExit.For("opencode")!.SendAsync(terminal.WriteAsync, terminal.PressAsync, terminal.WaitForExitAsync, TimeSpan.FromSeconds(8), terminal.Drawn));
        Assert.Equal(["\x05\x15", "/exit", "\r", "\x05\x15", "\x05\x15", "/exit", "\r"], terminal.Writes);
    }

    [Fact]
    public async Task SendAsync_StopsTypingOnceTheAgentHasEnded()
    {
        var terminal = new FakeTerminal(exitAfterEnters: 0);
        Assert.True(await AgentExit.For("claude")!.SendAsync(terminal.WriteAsync, terminal.PressAsync, terminal.WaitForExitAsync, TimeSpan.FromSeconds(8), terminal.Drawn));
        Assert.Equal(["\x05\x15"], terminal.Writes);
    }

    [Fact]
    public async Task SendAsync_ReportsAnAgentThatNeverEnds()
    {
        var terminal = new FakeTerminal(exitAfterEnters: int.MaxValue);
        Assert.False(await AgentExit.For("claude")!.SendAsync(terminal.WriteAsync, terminal.PressAsync, terminal.WaitForExitAsync, TimeSpan.FromSeconds(8), terminal.Drawn));
        Assert.Equal(2, terminal.Writes.Count(text => text == "\r"));
    }

    private const string Question = "\x1b[18;1H\x1b[JDo you want to run this command?\x1b[19;1H❯ 1. Yes\x1b[20;1H  2. No";

    /// <summary>The command stood in the input, and a question took its place: in the pause before Enter, and as Enter was about to be written.</summary>
    [Theory]
    [InlineData("claude", false)]
    [InlineData("claude", true)]
    [InlineData("codex", false)]
    [InlineData("codex", true)]
    public async Task SendAsync_PressesNoEnter_WhereAQuestionComesUpAfterTheCommandWasDrawn(string tool, bool asEnterIsWritten)
    {
        var terminal = new FakeTerminal(exitAfterEnters: 1, (shown, text) => { if (text[0] == '/' && !shown.Asked) shown.Draw("\x1b[20;1H❯ " + text + "\x1b[K"); });
        void Ask() { terminal.Asked = true; terminal.Draw(Question); }
        if (asEnterIsWritten) terminal.Pressing = Ask; else terminal.Waited = () => { if (terminal.Waits.Count == 2) Ask(); };
        Assert.False(await AgentExit.For(tool)!.SendAsync(terminal.WriteAsync, terminal.PressAsync, terminal.WaitForExitAsync, TimeSpan.FromSeconds(8), terminal.Drawn));
        Assert.DoesNotContain("\r", terminal.Writes);
    }

    [Theory]
    // The input still stands where it was, with the question under it or over it.
    [InlineData("\x1b[20;1H❯ /exit\x1b[22;1HDo you want to run this command?\x1b[23;1H❯ 1. Yes")]
    [InlineData("\x1b[20;1H❯ /exit\x1b[17;1HDo you want to run this command?\x1b[18;1H❯ 1. Yes")]
    [InlineData("\x1b[20;1H› /exit\x1b[22;1HPress enter to continue")]
    [InlineData("\x1b[20;1H❯ /exit\x1b[22;1HOverwrite the file? (y/N)")]
    // The mark alone is drawn again, the box around it, or the whole line where it was, in place or once it was cleared: the command is no newer by that.
    [InlineData("\x1b[20;1H❯ /exit\x1b[22;1HDo you want to run this command?\x1b[23;1H❯ 1. Yes\x1b[20;1H❯")]
    [InlineData("\x1b[20;1H│ ❯ /exit │\x1b[17;1HTrust this folder\x1b[18;1H❯ Yes, I do\x1b[20;1H│ ❯\x1b[20;11H│")]
    [InlineData("\x1b[20;1H❯ /exit\x1b[17;1HDo you want to run this command?\x1b[18;1H❯ 1. Yes\x1b[20;1H❯ /exit")]
    [InlineData("\x1b[20;1H❯ /exit\x1b[H\x1b[2J\x1b[17;1HDo you want to run this command?\x1b[18;1H❯ 1. Yes\x1b[20;1H\x1b[2K❯ /exit")]
    // The same for a question told by its heading, by its chosen line, or by neither: only that it came after the command.
    [InlineData("\x1b[20;1H│ ❯ /exit │\x1b[17;1HTrust this folder\x1b[18;1H❯ Yes, I do\x1b[20;1H│ ❯ /exit │")]
    [InlineData("\x1b[20;1H❯ /exit\x1b[H\x1b[2J\x1b[17;1HTrust this folder\x1b[20;1H❯ /exit")]
    [InlineData("\x1b[20;1H❯ /exit\x1b[H\x1b[2J\x1b[17;1HOne more thing\x1b[18;1H❯ Yes, I do\x1b[20;1H❯ /exit")]
    [InlineData("\x1b[20;1H❯ /exit\x1b[17;1HOne more thing\x1b[18;1H❯ Sure\x1b[20;1H❯ /exit")]
    [InlineData("\x1b[20;1H› /exit\x1b[17;1HOne more thing\x1b[18;1H› Sure\x1b[20;1H\x1b[2K› /exit")]
    // The question, before its choices are drawn.
    [InlineData("\x1b[20;1H❯ /exit\x1b[22;1HDo you want to run this command?")]
    [InlineData("\x1b[20;1H› /exit\x1b[22;1H  Would you like to run the following command?")]
    [InlineData("\x1b[20;1H› /exit\x1b[22;1HDo you trust the contents of this directory?")]
    [InlineData("\x1b[20;1H❯ /exit\x1b[22;1HIs this a project you created or one you trust?")]
    // In the middle of a frame, what it brings is not known yet.
    [InlineData("\x1b[20;1H❯ /exit\x1b[?2026h\x1b[17;1H────")]
    // The command is named, and stands in no input.
    [InlineData("\x1b[20;1HRun /exit now?")]
    [InlineData("\x1b[20;1H  /exit   Exit the CLI")]
    [InlineData("\x1b[20;1H❯ 4. /exit")]
    [InlineData("\x1b[20;1H❯ some more /exit")]
    public async Task SendAsync_PressesNoEnter_WhereTheCommandDoesNotStandInTheInput(string drawn)
    {
        var (exited, writes) = await Asked("claude", (terminal, text) => { if (text == "/exit") terminal.Draw(drawn); });
        Assert.False(exited);
        Assert.DoesNotContain("\r", writes);
    }

    [Theory]
    [InlineData("\x1b[20;1H❯\u00a0/exit\x1b[22;1H❯ /exit   Exit the CLI\x1b[23;1H  /export   Export the conversation")]
    [InlineData("\x1b[19;1H╭────╮\x1b[20;1H│ > /exit │\x1b[21;1H╰────╯\x1b[22;1H  ? for shortcuts")]
    [InlineData("\x1b[H\x1b[2J❯ Run the tests\r\n● 1. All passed. Press enter for more.\r\n❯ /exit\r\n  /exit   Exit the CLI")]
    // The whole screen again after the command was there, with earlier requests that were not drawn before.
    [InlineData("\x1b[20;1H❯ /exit\x1b[H\x1b[2J❯ Run the tests\r\n● All passed.\r\n\x1b[20;1H❯ /exit")]
    // The input in another line, as the list under it grew shorter, and with it the earlier requests over it; the screen emptied from its first line on.
    [InlineData("\x1b[15;1H❯ /exit\x1b[16;1H  /exit   Exit the CLI\x1b[12;1H❯ Run the tests\x1b[15;1H\x1b[2K● All passed.\x1b[18;1H❯ /exit")]
    [InlineData("\x1b[18;1H❯ /exit\x1b[9;1H❯ Run the tests\x1b[15;1H❯ /exit\x1b[16;1H  /exit   Exit the CLI\x1b[18;1H\x1b[2K")]
    [InlineData("\x1b[20;1H❯ /exit\x1b[H\x1b[J❯ Run the tests\r\n● All passed.\x1b[20;1H❯ /exit")]
    // An earlier end of the same conversation, and what was asked and answered in it since.
    [InlineData("\x1b[H\x1b[2J❯ /exit\r\n  Bye!\r\n❯ 1. Fix it 2. Test it\r\n  Do you want to go on with the next?\r\n────\r\n❯ /exit")]
    [InlineData("\x1b[20;1H❯ /exit\x1b[22;1HDo you want to run this command?\x1b[23;1H❯ 1. Yes\x1b[22;1H\x1b[J")]
    [InlineData("\x1b[?2026h\x1b[20;1H❯ /exit\x1b[?2026l")]
    public async Task SendAsync_PressesEnter_WhereEarlierRequestsAndTheListOfCommandsShowToo(string drawn)
    {
        var (exited, writes) = await Asked("claude", (terminal, text) => { if (text == "/exit") terminal.Draw(drawn); });
        Assert.True(exited);
        Assert.Equal(["\x05\x15", "/exit", "\r"], writes);
    }

    /// <summary>A command that brought up a question, as whether to leave with work under way, is not followed by another key.</summary>
    [Fact]
    public async Task SendAsync_AnswersNoQuestionItsOwnEnterBroughtUp()
    {
        var terminal = new FakeTerminal(exitAfterEnters: 2);
        terminal.Waited = () => { if (terminal.Waits.Count == 3) terminal.Draw(Question); };
        Assert.False(await AgentExit.For("claude")!.SendAsync(terminal.WriteAsync, terminal.PressAsync, terminal.WaitForExitAsync, TimeSpan.FromSeconds(8), terminal.Drawn));
        Assert.Equal(["\x05\x15", "/exit", "\r"], terminal.Writes);
    }

    [Fact]
    public async Task SendAsync_GivesAnAgentWhoseDrawingIsNotKnownOneEnter_AndNoOtherUnseen()
    {
        var terminal = new FakeTerminal(exitAfterEnters: 2, (_, _) => { });
        Assert.False(await AgentExit.For("opencode")!.SendAsync(terminal.WriteAsync, terminal.PressAsync, terminal.WaitForExitAsync, TimeSpan.FromSeconds(8), terminal.Drawn));
        Assert.Single(terminal.Writes, text => text == "\r");
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("opencode")]
    public async Task SendAsync_PressesNoEnter_WhileTheAgentReportsThatItWaitsForTheUser(string tool)
    {
        var terminal = new FakeTerminal(exitAfterEnters: 1);
        Assert.False(await AgentExit.For(tool)!.SendAsync(terminal.WriteAsync, terminal.PressAsync, terminal.WaitForExitAsync, TimeSpan.FromSeconds(8), terminal.Drawn, () => true));
        Assert.DoesNotContain("\r", terminal.Writes);
    }

    /// <summary>Looked at while the agent was in the middle of drawing its screen again, the command is not there for a moment: it is looked for again, not given up.</summary>
    [Fact]
    public async Task SendAsync_LooksAgain_WhereTheScreenWasBeingDrawnAsEnterWasWritten()
    {
        var terminal = new FakeTerminal(exitAfterEnters: 1);
        terminal.Pressing = () => { terminal.Pressing = null; terminal.Draw("\x1b[2J"); };
        terminal.Waited = () => { if (terminal.Waits.Count == 3) terminal.Draw("\x1b[20;1H❯ /exit"); };
        Assert.True(await AgentExit.For("claude")!.SendAsync(terminal.WriteAsync, terminal.PressAsync, terminal.WaitForExitAsync, TimeSpan.FromSeconds(8), terminal.Drawn));
        Assert.Equal(["\x05\x15", "/exit", "\r"], terminal.Writes);
    }

    /// <summary>What an agent draws for what is typed, by the terminal it types to: Codex's offer, a folder's trust and a command's question draw nothing.</summary>
    private static async Task<(bool Exited, List<string> Writes)> Asked(string tool, Action<FakeTerminal, string> draws)
    {
        var terminal = new FakeTerminal(exitAfterEnters: 1, draws);
        var exited = await AgentExit.For(tool)!.SendAsync(terminal.WriteAsync, terminal.PressAsync, terminal.WaitForExitAsync, TimeSpan.FromSeconds(8), terminal.Drawn);
        return (exited, terminal.Writes);
    }

    [Theory]
    [InlineData("codex", "")]
    [InlineData("claude", "")]
    // The question drawn again at each key, over a conversation that names the command.
    [InlineData("codex", "\x1b[H\x1b[2J› /quit\r\nDo you trust the contents of this directory?\r\n› 1. Yes, continue")]
    [InlineData("claude", "\x1b[3;1H❯ /exit\x1b[5;1HDo you want to run this command?\x1b[6;1H❯ 1. Yes")]
    public async Task SendAsync_NeverPressesEnter_WhereTheAgentDoesNotTakeTheCommand(string tool, string redrawn)
    {
        var (exited, writes) = await Asked(tool, (terminal, _) => terminal.Draw(redrawn));
        Assert.False(exited);
        Assert.DoesNotContain("\r", writes);
        Assert.Equal(AgentExit.Tries, writes.Count(text => text.StartsWith('/')));
    }

    public static TheoryData<string, string[]> Healthy => new()
    {
        // The whole input line at once, with the list of commands under it.
        { "in one piece", ["\x1b[?2026h\x1b[20;1H\x1b[2m›\x1b[22m /quit\x1b[K\x1b[21;1H  /quit   exit Codex\x1b[?2026l"] },
        // Only the cells that changed, a letter at a time, the list between them.
        { "letter by letter", ["\x1b[20;3H/\x1b[21;3H/model", "\x1b[20;4Hq\x1b[21;3H\x1b[K/quit", "\x1b[20;5Hu", "\x1b[20;6H\x1b[36mi\x1b[0m", "\x1b[1D\x1b[Ct"] },
        // From where the cursor was, which is not known, over a placeholder.
        { "from the cursor", ["\x1b[2D> /quit\x1b[0K\r\n"] },
        { "in a title and after", ["\x1b]0;codex\x07\r\x1b[2K> /qu", "it"] },
    };

    [Theory, MemberData(nameof(Healthy))]
    public async Task SendAsync_PressesEnter_HoweverTheAgentDrawsTheCommand(string how, string[] frames)
    {
        var (exited, writes) = await Asked("codex", (terminal, text) => { if (text == "/quit") foreach (var frame in frames) terminal.Draw(frame); });
        Assert.True(exited, how);
        Assert.Equal(["\x05\x15", "/quit", "\r"], writes);
    }

    [Fact]
    public async Task SendAsync_PressesEnter_WhereTheCommandWasThereAlready()
    {
        // The user had typed it, and it was sent before in this conversation, all of which is drawn at each key.
        var input = "/exit";
        var (exited, writes) = await Asked("claude", (terminal, text) =>
        {
            input = text == "/exit" ? text : "";
            terminal.Draw("\x1b[H\x1b[2J❯ /exit\r\n  Bye!\r\n────\r\n❯ " + input);
        });
        Assert.True(exited);
        Assert.Equal(["\x05\x15", "/exit", "\r"], writes);
    }

    [Fact]
    public async Task SendAsync_WaitsForAnAgentThatDrawsLate_AndTypesAgainWhereTheFirstKeysClosedAView()
    {
        var terminal = new FakeTerminal(exitAfterEnters: 1, (_, _) => { });
        terminal.Waited = () => { if (terminal.Waits.Count == 4) terminal.Draw("› /quit"); };
        Assert.True(await AgentExit.For("codex")!.SendAsync(terminal.WriteAsync, terminal.PressAsync, terminal.WaitForExitAsync, TimeSpan.FromSeconds(8), terminal.Drawn));
        Assert.Equal(["\x05\x15", "/quit", "\r"], terminal.Writes);

        // The q closes the transcript Codex showed over its input, which takes the rest.
        var typed = 0;
        var (exited, writes) = await Asked("codex", (shown, text) => { if (text == "/quit") shown.Draw(++typed == 1 ? "› uit" : "\x1b[1G› /quit"); });
        Assert.True(exited);
        Assert.Equal(["\x05\x15", "/quit", "\x05\x15", "/quit", "\r"], writes);
    }

    [Fact]
    public async Task SendAsync_AsksTheOthersAsBefore()
    {
        // How they draw what is typed is not known.
        var (exited, writes) = await Asked("opencode", (_, _) => { });
        Assert.True(exited);
        Assert.Equal(["\x05\x15", "/exit", "\r"], writes);
    }

    /// <summary>A letter the command has too does not have its whole row put together: a flood of output has many.</summary>
    [Fact]
    public void DrawnText_ReadsALongRowOnlyWhereItMayBeTheCommand()
    {
        var drawn = new DrawnText();
        drawn.Restart("/exit");
        var row = Encoding.UTF8.GetBytes("\x1b[5;1H" + string.Concat(Enumerable.Repeat("exit ", 40)));
        drawn.Add(row);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var again = 0; again < 20; again++) drawn.Add(row);
        Assert.InRange((GC.GetAllocatedBytesForCurrentThread() - before) / (20 * 160), 0, 1000);
        Assert.Equal((0, false, true), drawn.Input());
        drawn.Add(Encoding.UTF8.GetBytes("\x1b[5;1H\x1b[K\x1b[5;3H│ ❯ /exit\x1b[5;60H│"));
        Assert.Equal((1, false, true), drawn.Input());
        // Neither with a gap in it, nor with another mark or more text.
        foreach (var other in new[] { "❯ /ex\x1b[2Cit", "❯ ❯ /exit", "❯ /exit now", "❯ /exi", "/exit❯" })
        {
            drawn.Restart("/exit");
            drawn.Add(Encoding.UTF8.GetBytes("\x1b[5;1H" + other));
            Assert.Equal(0, drawn.Input().Lines);
        }
    }

    /// <summary>
    /// PSReadLine is kept away from the user's history: with it, a prediction from that history (once a failed run had saved
    /// "Write-Output DRAFTexit" there) was drawn after the typed W, and the console host now passes every frame through, so the
    /// check below found the prediction rather than a draft that ran. Up to October 6, 2026 the host painted only some frames,
    /// which is why this test failed in some runs and not others. Nothing this test types is saved to that history any more.
    /// </summary>
    [Fact]
    public async Task SendAsync_EndsARealPowerShellWithoutRunningItsUnsentDraft()
    {
        await using var session = ConPtySession.Start(new TerminalLaunchRequest(PowerShell,
            ["-NoLogo", "-NoProfile", "-NoExit", "-Command", "Set-PSReadLineOption -PredictionSource None -HistorySaveStyle SaveNothing"], AppContext.BaseDirectory));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var prompt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var capture = CaptureAsync(session, prompt, timeout.Token);
        await prompt.Task.WaitAsync(timeout.Token);
        await session.WriteInputAsync("Write-Output DRAFT", timeout.Token);
        async Task<bool> WaitForExitAsync(TimeSpan budget)
        {
            try { await session.Completion.WaitAsync(budget, timeout.Token); return true; }
            catch (TimeoutException) { return false; }
        }
        Assert.True(await AgentExit.For("shell")!.SendAsync(text => session.WriteInputAsync(text, timeout.Token), guard => session.WriteInputGuardedAsync("\r", guard, timeout.Token), WaitForExitAsync, TimeSpan.FromSeconds(8), new DrawnText()));
        Assert.Equal(0, await session.Completion.WaitAsync(timeout.Token));
        Assert.DoesNotContain("DRAFTexit", await capture);
    }

    private static async Task<string> CaptureAsync(ConPtySession session, TaskCompletionSource prompt, CancellationToken cancellationToken)
    {
        var text = new StringBuilder();
        await foreach (var bytes in session.Output.ReadAllAsync(cancellationToken))
        {
            text.Append(Encoding.UTF8.GetString(bytes));
            if (text.ToString().Contains("PS ")) prompt.TrySetResult();
        }
        return text.ToString();
    }

    /// <summary>A terminal whose process ends once it has seen the given number of Enter presses, and which draws what is typed unless told otherwise.</summary>
    private sealed class FakeTerminal(int exitAfterEnters, Action<FakeTerminal, string>? draws = null)
    {
        internal List<string> Writes { get; } = [];
        internal List<TimeSpan> Waits { get; } = [];
        internal DrawnText Drawn { get; } = new();
        internal Action? Waited { get; set; }
        /// <summary>What happens as an Enter waits for its turn to be written, before it is looked at whether it may be.</summary>
        internal Action? Pressing { get; set; }
        internal bool Asked { get; set; }

        /// <summary>As the output pump hands it over, cut anywhere.</summary>
        internal void Draw(string output)
        {
            var bytes = Encoding.UTF8.GetBytes(output);
            for (var at = 0; at < bytes.Length; at += 3) Drawn.Add(bytes.AsSpan(at, Math.Min(3, bytes.Length - at)));
        }

        internal Task WriteAsync(string text)
        {
            Writes.Add(text);
            if (draws is not null) draws(this, text); else if (text[0] >= ' ') Draw(text);
            return Task.CompletedTask;
        }

        internal Task<GuardedWrite> PressAsync(Func<bool> guard)
        {
            Pressing?.Invoke();
            if (!guard()) return Task.FromResult(GuardedWrite.RejectedBeforeWrite);
            Writes.Add("\r");
            return Task.FromResult(GuardedWrite.Written);
        }

        internal Task<bool> WaitForExitAsync(TimeSpan budget)
        {
            Waits.Add(budget);
            Waited?.Invoke();
            return Task.FromResult(Writes.Count(text => text == "\r") >= exitAfterEnters);
        }
    }
}
