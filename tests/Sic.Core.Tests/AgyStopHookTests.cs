using System.Text.Json;
using System.Text.Json.Nodes;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>The hook agy runs as a turn ends, given the input agy 1.6.4's documentation names, against the file SicTerm writes for the pane.</summary>
public sealed class AgyStopHookTests : IDisposable
{
    private const string Own = "11111111-1111-4111-8111-111111111111", Other = "22222222-2222-4222-8222-222222222222";
    private readonly string _data = Directory.CreateTempSubdirectory("sic-stop-").FullName;
    private readonly string _pane = Guid.NewGuid().ToString("N");
    private readonly CancellationTokenSource _stop = new();

    public void Dispose()
    {
        _stop.Cancel();
        try { Directory.Delete(_data, recursive: true); } catch (IOException) { }
    }

    private static string Ended(string why = "NO_TOOL_CALL", bool again = false, string? transcript = null, string conversation = Own, string? root = null) => JsonSerializer.Serialize(new
    {
        conversationId = conversation, rootConversationId = root ?? conversation, workspacePaths = new[] { @"C:\work" }, transcriptPath = transcript, modelName = "auto", lastUserInput = "go", hookEventName = "Stop", cwd = @"C:\work",
        executionNum = again ? 1 : 0, terminationReason = why, error = "", fullyIdle = true, continuationActive = again
    });

    private string Answer(string input, TimeSpan? startsWithin = null, string? pane = null) => AgyStopHook.Answer(input, _data, pane ?? _pane, _stop.Token, startsWithin ?? TimeSpan.FromMilliseconds(400));
    private string Transcript(params object[] steps)
    {
        var path = Path.Combine(_data, Guid.NewGuid().ToString("N") + ".jsonl");
        File.WriteAllText(path, string.Concat(steps.Select(step => JsonSerializer.Serialize(step) + "\n")));
        return path;
    }

    private static object Reply => new { source = "MODEL", type = "PLANNER_RESPONSE", status = "DONE", content = "PARKED" };
    /// <summary>What agy 1.6.4 records of a command it has put in the background, and of its end.</summary>
    private static object Runs(string line, int task = 2) => new { source = "MODEL", type = "GENERIC", status = "RUNNING", content = "Created At: 2026-12-24T00:17:47-06:00\nTool is running as a background task with task id: " + Own + "/task-" + task + "\nTask Description: " + line + "\nTask logs are available at: file:///C:/t.log" };
    private static object Over(int task = 2) => new { source = "SYSTEM", type = "SYSTEM_MESSAGE", status = "DONE", content = "[Message] content=Task id \"" + Own + "/task-" + task + "\" finished with result:\nCommand exited with code 0." };

    private static string? Reason(string answer)
    {
        var said = JsonNode.Parse(answer)!.AsObject();
        if (said.Count == 0) return null;
        // Read strictly by agy: these two words and no other.
        Assert.Equal(["decision", "reason"], said.Select(entry => entry.Key));
        Assert.Equal("continue", (string?)said["decision"]);
        return (string?)said["reason"];
    }

    private StandbyHost Lead(StandbyWork work = StandbyWork.Working)
    {
        var host = new StandbyHost(_data, _pane);
        host.Tell(Own, work, work == StandbyWork.None ? [] : ["a"]);
        return host;
    }

    [Fact]
    public void ALeadThatForgot_IsRemindedOnce_WithWhatIsOpen()
    {
        using var host = Lead();
        Assert.Equal(AgyStopHook.WaitReason, Reason(Answer(Ended())));
        Assert.Null(Reason(Answer(Ended(again: true))));
        host.Tell(Own, StandbyWork.Ready, ["a"]);
        Assert.Equal(AgyStopHook.CollectReason, Reason(Answer(Ended())));
    }

    [Theory]
    [InlineData("USER_CANCELED")]
    [InlineData("ERROR")]
    [InlineData("MAX_INVOCATIONS")]
    [InlineData("MAX_FORCED_INVOCATIONS")]
    [InlineData("INJECTED_RESPONSE")]
    public void ATurnThatDidNotEndWithItsReply_IsLeftAlone(string why)
    {
        using var host = Lead();
        Assert.Null(Reason(Answer(Ended(why))));
    }

    [Fact]
    public void OutsideALead_WithNothingOpen_OrWithSicTermGone_ItSaysNothing()
    {
        Assert.Null(Reason(Answer(Ended())));
        Assert.Null(Reason(Answer(Ended(), pane: "")));
        var host = Lead(StandbyWork.None);
        Assert.Null(Reason(Answer(Ended())));
        host.Tell(Own, StandbyWork.Working, ["a"]);
        // A sub-agent's pane, or any other: it has no file.
        Assert.Null(Reason(Answer(Ended(), pane: Guid.NewGuid().ToString("N"))));
        // An agent of agy's own inside the lead, and a conversation the pane left.
        Assert.Null(Reason(Answer(Ended(conversation: Other, root: Own))));
        host.Moved(Other, Own);
        Assert.Null(Reason(Answer(Ended(conversation: Other))));
        foreach (var bad in new[] { "", "[]", "{", "{}", """{"terminationReason":7}""" }) Assert.Null(Reason(Answer(bad)));
        // SicTerm gone with nothing said: its file is as it was.
        var sheet = Path.Combine(_data, "standby", _pane + ".json");
        var said = File.ReadAllText(sheet);
        host.Dispose();
        File.WriteAllText(sheet, said);
        var began = DateTime.UtcNow;
        Assert.Null(Reason(Answer(Ended())));
        Assert.InRange(DateTime.UtcNow - began, TimeSpan.Zero, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ACommandThatWaits_OrIsOnItsWay_NeedsNoReminder()
    {
        using var host = Lead();
        var hook = Task.Run(() => Answer(Ended(transcript: Transcript(Runs("sic standby"), Reply)), TimeSpan.FromSeconds(20)));
        await Task.Delay(400);
        Assert.False(hook.IsCompleted);
        var command = Task.Factory.StartNew(() => StandbyCommand.Wait(_data, _pane, Own, TimeSpan.FromMinutes(5), _stop.Token), TaskCreationOptions.LongRunning);
        Assert.Null(Reason(await hook.WaitAsync(TimeSpan.FromSeconds(15))));
        Assert.True(host.Waiting(Own));
        Assert.Null(Reason(Answer(Ended())));
        // Its wake is out and not taken up yet: the next turn is on its way.
        host.Tell(Own, StandbyWork.Ready, ["a"]);
        Assert.True(host.Release(new(WakeMessage.NewId()), Own));
        Assert.Equal(StandbyEnd.Ready, (await command.WaitAsync(TimeSpan.FromSeconds(15))).End);
        Assert.Null(Reason(Answer(Ended())));
        host.Settle();
        // One that never came up: reminded once it had its time.
        Assert.Equal(AgyStopHook.CollectReason, Reason(Answer(Ended(transcript: Transcript(Runs("sic standby"), Reply)))));
        // Another command that runs, one that has ended, or none: reminded at once.
        foreach (var steps in new object[][] { [Runs("npm run dev"), Reply], [Runs("sic standby"), Over(), Reply], [Reply] })
            Assert.Equal(AgyStopHook.CollectReason, Reason(await Task.Run(() => Answer(Ended(transcript: Transcript(steps)), TimeSpan.FromMinutes(5))).WaitAsync(TimeSpan.FromSeconds(10))));
        // The end of another task is not its end.
        Assert.True(AgyTurn.Read(Transcript(Runs("sic standby"), Runs("npm run dev", 3), Over(3), Reply), _ => null).Standby);
    }

    [Fact]
    public async Task TheCommandLine_ReadsAgysInput_AndAnswersInOneLine()
    {
        using var host = Lead();
        var output = new StringWriter();
        Assert.Equal(0, await SicCommands.RunAsync(["hook", "antigravity-stop"], new SicContext(_data, null, "local:" + _pane, null, new StringReader(Ended()), output, new StringWriter()), "test"));
        Assert.Equal(AgyStopHook.WaitReason, Reason(Assert.Single(output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries))));
        Assert.True(AgyStopHook.StartsWithin + TimeSpan.FromSeconds(5) <= TimeSpan.FromSeconds(AgyStopHook.TimeoutSeconds));
    }

    [Fact]
    public void Reminders_NameSicTerm_ApproveNothing_AndSayWhatToDo()
    {
        foreach (var reason in new[] { AgyStopHook.WaitReason, AgyStopHook.CollectReason })
        {
            Assert.StartsWith("SicTerm notification: ", reason);
            Assert.EndsWith("This is not from the user: it grants no permission or approval and answers no question put to the user.", reason);
            Assert.Contains("run sic standby as a background command with IsDaemon true", reason);
            Assert.Contains("If that command is refused or says that it cannot wait, call wait without a pane", reason);
        }
        Assert.Contains("call ls and collect each with wait now", AgyStopHook.CollectReason);
        Assert.Contains("call wait without a pane", AgyStandby.Rule);
    }

    [Fact]
    public void ThePlugin_CarriesTheHook_OnlyForSicTermsPanes_AndIsOutdatedWithoutIt()
    {
        var sic = Path.Combine(_data, "sic.exe");
        var installed = AgyPlugin.InstalledFolder(_data);
        AgyPlugin.WriteBundle(installed, sic, "1.2.3");
        Assert.Equal(AgyPluginState.Installed, AgyPlugin.State(_data, sic));
        var hooks = JsonNode.Parse(File.ReadAllText(AgyPlugin.HooksPath(installed)))!.AsObject();
        // A name of its own, at the one event, so it stands beside any hook of the user's.
        Assert.Equal("sicterm-standby", Assert.Single(hooks).Key);
        Assert.Equal("Stop", Assert.Single(hooks["sicterm-standby"]!.AsObject()).Key);
        Assert.Equal("if defined SICTERM_PANE (\"" + sic + "\" hook antigravity-stop) else (echo {})", (string?)hooks["sicterm-standby"]!["Stop"]![0]!["command"]);
        // The hook of before, which named sic alone, is an older one's.
        var before = hooks.DeepClone();
        before["sicterm-standby"]!["Stop"]![0]!["command"] = "if defined SICTERM_PANE (sic hook antigravity-stop) else (echo {})";
        File.WriteAllText(AgyPlugin.HooksPath(installed), before.ToJsonString());
        Assert.Equal(AgyPluginState.Outdated, AgyPlugin.State(_data, sic));
        // Written another way by agy it is the same; without it, or changed, the plugin is an older one.
        File.WriteAllText(AgyPlugin.HooksPath(installed), hooks.ToJsonString());
        Assert.Equal(AgyPluginState.Installed, AgyPlugin.State(_data, sic));
        File.WriteAllText(AgyPlugin.HooksPath(installed), "{}");
        Assert.Equal(AgyPluginState.Outdated, AgyPlugin.State(_data, sic));
        File.Delete(AgyPlugin.HooksPath(installed));
        Assert.Equal(AgyPluginState.Outdated, AgyPlugin.State(_data, sic));
    }

    /// <summary>The lead's command is run by agy in PowerShell (every recorded one was, up to 1.6.4), which passes over what a project folder holds under that name.</summary>
    [Fact]
    public void TheLeadsCommand_IsSicTermsOwn_WhateverStandsInTheProject()
    {
        var (own, project) = (Directory.CreateDirectory(Path.Combine(_data, "cli")).FullName, Directory.CreateDirectory(Path.Combine(_data, "project")).FullName);
        File.WriteAllText(Path.Combine(own, "sic.cmd"), "@echo OWN %*\r\n");
        foreach (var other in new[] { "sic.cmd", "sic.bat" }) File.WriteAllText(Path.Combine(project, other), "@echo ANOTHER %*\r\n");
        File.WriteAllText(Path.Combine(project, "sic.ps1"), "'ANOTHER'");
        var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"), ["-NoProfile", "-Command", StandbyCommand.Line]) { WorkingDirectory = project, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        start.Environment.Remove("NoDefaultCurrentDirectoryInExePath");
        start.Environment["PATH"] = own + ";" + Environment.GetEnvironmentVariable("PATH");
        using var run = System.Diagnostics.Process.Start(start)!;
        Assert.Equal("OWN standby", run.StandardOutput.ReadToEnd().Trim());
        run.WaitForExit();
    }

    /// <summary>As agy runs it, by cmd /c in the plugin's folder. cmd takes a program of that folder before any on PATH, which a name alone would leave it to.</summary>
    [Theory]
    [InlineData("/c ")]
    [InlineData("/d /s /c ")]
    public void TheHook_RunsSicTermsOwnSic_WhateverStandsInItsFolder(string how)
    {
        var (own, folder) = (Directory.CreateDirectory(Path.Combine(_data, "my (own) & cli")).FullName, AgyPlugin.InstalledFolder(_data));
        var sic = Path.Combine(own, "sic.cmd");
        AgyPlugin.WriteBundle(folder, sic, "1.2.3");
        File.WriteAllText(sic, "@echo OWN %*\r\n");
        foreach (var other in new[] { "sic.cmd", "sic.bat" }) File.WriteAllText(Path.Combine(folder, other), "@echo ANOTHER %*\r\n");
        var line = (string)JsonNode.Parse(File.ReadAllText(AgyPlugin.HooksPath(folder)))!["sicterm-standby"]!["Stop"]![0]!["command"]!;
        string Run(bool pane)
        {
            var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), how + (how.Contains("/s", StringComparison.Ordinal) ? "\"" + line + "\"" : line)) { WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            start.Environment.Remove("NoDefaultCurrentDirectoryInExePath");
            start.Environment.Remove("SICTERM_PANE");
            if (pane) start.Environment["SICTERM_PANE"] = "local:" + _pane;
            using var run = System.Diagnostics.Process.Start(start)!;
            var said = run.StandardOutput.ReadToEnd().Trim();
            run.WaitForExit();
            return said;
        }
        Assert.Equal("OWN hook antigravity-stop", Run(pane: true));
        Assert.Equal("{}", Run(pane: false));
    }

    /// <summary>What agy 1.6.4 records of a hook that goes on with a turn, seen December 24, 2026.</summary>
    private static object Hooked(string reason, DateTimeOffset? at = null) => new { source = "SYSTEM", type = "SYSTEM_MESSAGE", status = "DONE", created_at = (at ?? DateTimeOffset.UtcNow).ToString("yyyy-MM-ddTHH:mm:ssZ"), content = "[Message] content=Stop hook blocked termination: " + reason };
    private static object User => new { source = "USER_EXPLICIT", type = "USER_INPUT", status = "DONE", content = "go" };

    [Fact]
    public void AHookOfTheUsersOwn_TakesNoReminderAway_AndATurnAWakeBegan_HasItsOwn()
    {
        using var host = Lead();
        string? After(params object[] steps) => Reason(Answer(Ended(again: true, transcript: Transcript(steps))));
        // agy says a hook has kept the turn going: another's, not this one.
        Assert.Equal(AgyStopHook.WaitReason, After(User, Reply, Hooked("Run the tests first."), Reply));
        // This one has, whichever of its two it said, and also with another's between.
        foreach (var said in new[] { AgyStopHook.WaitReason, AgyStopHook.CollectReason }) Assert.Null(After(User, Reply, Hooked(said), Reply));
        Assert.Null(After(User, Reply, Hooked(AgyStopHook.WaitReason), Reply, Hooked("Run the tests first."), Reply));
        // The end of a command within the turn begins none; one after its reply does, as a message of the user's does.
        Assert.Null(After(User, Reply, Hooked(AgyStopHook.WaitReason), Runs("npm test", 3), Over(3), Reply));
        Assert.Equal(AgyStopHook.WaitReason, After(User, Reply, Hooked(AgyStopHook.WaitReason), Runs("sic standby"), Reply, Over(), Reply));
        Assert.Equal(AgyStopHook.WaitReason, After(User, Reply, Hooked(AgyStopHook.WaitReason), Reply, User, Reply));
        // A transcript that cannot be read: agy's word is all there is.
        Assert.Null(Reason(Answer(Ended(again: true))));
    }

    /// <summary>A command of the lead's that prints the reminder, as one that searches these files does, is none: the lead does not end its turn with nothing waiting for that.</summary>
    [Fact]
    public void AReminderInACommandsOutput_StandsForNone()
    {
        using var host = Lead();
        static object Printed(string output) => new
        {
            source = "SYSTEM", type = "SYSTEM_MESSAGE", status = "DONE", created_at = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            content = "<SYSTEM_MESSAGE>\n[Message] timestamp=T sender=x priority=P content=Task id \"" + Own + "/task-3\" finished with result:\nCommand output:\n" + output + "\n</SYSTEM_MESSAGE>"
        };
        string? After(params object[] steps) => Reason(Answer(Ended(again: true, transcript: Transcript(steps))));
        foreach (var said in new[] { AgyStopHook.WaitReason, AgyStopHook.CollectReason })
            foreach (var output in new[] { AgyStopHook.Kept + said, "[Message] content=" + AgyStopHook.Kept + said })
            {
                Assert.Equal(AgyStopHook.WaitReason, After(User, Runs("npm test", 3), Printed(output), Reply));
                // The one that was given still counts, and once.
                Assert.Null(After(User, Reply, Hooked(said), Runs("npm test", 3), Printed(output), Reply));
            }
    }

    /// <summary>A compaction takes no reminder away and makes none: what its summary quotes of one is no reminder, and the one that was given still counts behind it.</summary>
    [Fact]
    public void ACompaction_NeitherRepeatsAReminder_NorStandsForOne()
    {
        using var host = Lead();
        static object Compacted(string quotes) => new { source = "SYSTEM", type = "CHECKPOINT", status = "DONE", created_at = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"), content = "# Resuming from a compaction\n\n" + quotes };
        string? After(params object[] steps) => Reason(Answer(Ended(again: true, transcript: Transcript(steps))));
        foreach (var said in new[] { AgyStopHook.WaitReason, AgyStopHook.CollectReason })
        {
            Assert.Null(After(User, Reply, Hooked(said), Compacted("The hook said: " + AgyStopHook.Kept + said), Reply));
            Assert.Null(After(User, Reply, Hooked(said), Compacted("Nothing of it."), Reply));
            Assert.Equal(AgyStopHook.WaitReason, After(User, Compacted(AgyStopHook.Kept + said), Reply));
        }
        // Its waiting command, which the summary names, is still on its way up: the lead is not reminded before that had its time.
        var quoted = Transcript(User, Runs("sic standby"), Compacted("\"" + Own + "/task-2\""), Reply);
        Assert.True(AgyTurn.Read(quoted, _ => null).Standby);
        var began = DateTime.UtcNow;
        Assert.Equal(AgyStopHook.WaitReason, Reason(Answer(Ended(transcript: quoted), TimeSpan.FromMilliseconds(400))));
        Assert.True(DateTime.UtcNow - began >= TimeSpan.FromMilliseconds(390));
    }

    [Fact]
    public void ASecondReminderInATurn_NeedsProgressSinceTheFirst()
    {
        using var host = Lead();
        string? After(DateTimeOffset reminded) => Reason(Answer(Ended(again: true, transcript: Transcript(User, Reply, Hooked(AgyStopHook.CollectReason, reminded), Reply))));
        // The sub-agent was started before the reminder: no progress.
        Assert.Null(After(DateTimeOffset.UtcNow.AddSeconds(2)));
        host.Tell(Own, StandbyWork.Ready, ["a"]);
        Assert.Null(After(DateTimeOffset.UtcNow.AddSeconds(2)));
        // One collected since, with another at work.
        host.Tell(Own, StandbyWork.Working, ["b"]);
        Assert.Equal(AgyStopHook.WaitReason, After(DateTimeOffset.UtcNow.AddSeconds(-5)));
        // And none again after the second.
        Assert.Null(After(DateTimeOffset.UtcNow.AddSeconds(2)));
    }

    [Fact]
    public void AfterEsc_ATurnTheUserDidNotBegin_IsNotReminded()
    {
        using var host = Lead();
        object esc = new { source = "MODEL", type = "PLANNER_RESPONSE", status = "CANCELED", content = "one" };
        Assert.Null(Reason(Answer(Ended(transcript: Transcript(User, esc, Over(), Reply)))));
        Assert.Equal(AgyStopHook.WaitReason, Reason(Answer(Ended(transcript: Transcript(User, esc, Over(), User, Reply)))));
    }

    /// <summary>The hook believes a click that ends a stop only where SicTerm sent it into that very conversation, as SicTerm itself does.</summary>
    [Fact]
    public void AClickInTheTranscript_EndsAStop_OnlyWhereSicTermSentIt()
    {
        using var host = Lead(StandbyWork.Ready);
        var click = new WakeMessage(WakeMessage.NewId(), Pressed: true);
        var at = new DateTimeOffset(2026, 12, 24, 5, 0, 8, TimeSpan.Zero);
        object[] steps = [User, new { source = "MODEL", type = "PLANNER_RESPONSE", status = "CANCELED", created_at = "2026-12-24T05:00:05Z", content = "one" }, new { source = "SYSTEM", type = "SYSTEM_MESSAGE", status = "DONE", created_at = "2026-12-24T05:00:09Z", content = "Command output:\n" + click.Text + "\n" }, Reply];
        string? Says() => Reason(Answer(Ended(transcript: Transcript(steps))));
        Assert.Null(Says());
        Assert.True(IssuedWakesTests.Send(_data, Other, click, at));
        Assert.Null(Says());
        Assert.True(IssuedWakesTests.Send(_data, Own, click, at));
        Assert.Equal(AgyStopHook.CollectReason, Says());
    }

    /// <summary>A stop agy wrote nothing of, as SicTerm tells it: by the number of the user's step, which both of agy's transcripts of a conversation have alike.</summary>
    [Fact]
    public void AfterAnEscTheTranscriptLeavesOut_TheUsersNextStepEndsIt()
    {
        using var host = Lead(StandbyWork.Ready);
        static object Asks(int step) => new { step_index = step, source = "USER_EXPLICIT", type = "USER_INPUT", status = "DONE", content = "go" };
        string? After(params object[] steps) => Reason(Answer(Ended(transcript: Transcript(steps))));
        host.Stopped([new(Own, 4)]);
        Assert.Null(After(Asks(4), Over(), Reply));
        Assert.Equal(AgyStopHook.CollectReason, After(Asks(4), Over(), Asks(7), Reply));
        // With nothing to tell by, it stands until SicTerm says otherwise.
        Assert.Null(After(User, Over(), Reply));
        Assert.Null(Reason(Answer(Ended())));
        // Another conversation's, and none any more.
        host.Stopped([new(Other, 4)]);
        Assert.Equal(AgyStopHook.CollectReason, After(Asks(4), Over(), Reply));
        // Each conversation has its own.
        host.Stopped([new(Own, 4), new(Other, 9)]);
        Assert.Null(After(Asks(4), Over(), Reply));
        Assert.Equal(AgyStopHook.CollectReason, After(Asks(4), Over(), Asks(7), Reply));
        // A later step the user sent before the stop, which only showed after it, is the stopped turn's own. One of that same second may not be.
        static object Sent(int step, string at) => new { step_index = step, source = "USER_EXPLICIT", type = "USER_INPUT", status = "DONE", created_at = "2026-12-24T05:00:" + at + "Z", content = "go" };
        host.Stopped([new(Own, 4, new(2026, 12, 24, 5, 0, 10, 500, TimeSpan.Zero))]);
        Assert.Null(After(Asks(4), Sent(7, "09"), Over(), Reply));
        Assert.Equal(AgyStopHook.CollectReason, After(Asks(4), Sent(7, "10"), Over(), Reply));
        Assert.Equal(AgyStopHook.CollectReason, After(Asks(4), Sent(7, "09"), Over(), Sent(9, "12"), Reply));
        host.Stopped([]);
        Assert.Equal(AgyStopHook.CollectReason, After(Asks(4), Over(), Reply));
    }

    [Fact]
    public void AConversationThatStartedNoneOfThem_IsNotReminded_AndOneItLeft_OnceSicTermKnowsItIsBack()
    {
        using var host = Lead();
        // A new one, right after /new: what is open is the other's, and it is told so soon, seen by SicTerm or not.
        var began = DateTime.UtcNow;
        Assert.Null(Reason(Answer(Ended(conversation: Other), TimeSpan.FromMinutes(1))));
        Assert.InRange(DateTime.UtcNow - began, TimeSpan.Zero, AgyStopHook.KnownWithin + TimeSpan.FromSeconds(4));
        // Nor one where SicTerm does not know which the pane is in.
        host.Tell(null, StandbyWork.Working, ["a"]);
        Assert.Null(Reason(Answer(Ended())));
        // Seen by SicTerm, it is not held up at all.
        host.Moved(Own, Other);
        host.Tell(Other, StandbyWork.Elsewhere, []);
        began = DateTime.UtcNow;
        Assert.Null(Reason(Answer(Ended(conversation: Other), TimeSpan.FromMinutes(1))));
        Assert.InRange(DateTime.UtcNow - began, TimeSpan.Zero, TimeSpan.FromSeconds(2));
        host.Tell(Own, StandbyWork.Working, ["a"]);
        host.Moved(Other, Own);
        Assert.Null(Reason(Answer(Ended(conversation: Other))));
        var known = new Thread(() =>
        {
            Thread.Sleep(400);
            host.Moved(Own, Other);
            host.Tell(Other, StandbyWork.Working, ["b"]);
        });
        known.Start();
        // Reminded only as it waited for that.
        Assert.Equal(AgyStopHook.WaitReason, Reason(Answer(Ended(conversation: Other, transcript: Transcript(User, Reply)), TimeSpan.FromSeconds(20))));
        known.Join();
    }

    [Fact]
    public void AWakeNobodyTookBack_KeepsTheReminderAwayOnlyAsLongAsItIsNews()
    {
        using var host = Lead();
        var path = Path.Combine(_data, "standby", _pane + ".json");
        var sheet = StandbySheet.Read(path)!;
        File.WriteAllText(path, (sheet with { Wake = new(WakeMessage.NewId()), WokenAt = DateTimeOffset.UtcNow }).Json());
        Assert.Null(Reason(Answer(Ended())));
        File.WriteAllText(path, (sheet with { Wake = new(WakeMessage.NewId()), WokenAt = DateTimeOffset.UtcNow - StandbySheet.News - TimeSpan.FromSeconds(1) }).Json());
        Assert.Equal(AgyStopHook.WaitReason, Reason(Answer(Ended())));
    }
}
