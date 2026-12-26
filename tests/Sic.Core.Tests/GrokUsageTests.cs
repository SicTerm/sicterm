using System.Diagnostics;
using System.Text.Json.Nodes;
using Sic.Core.Agents;
using Sic.Core.Limits;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

public sealed class GrokUsageTests
{
    private const string Sample = """
        {"status":"ok","plan":"Premium","period":"weekly","usedPercent":0.10834236186348863,"resetsAt":"2026-12-26T23:47:15Z","payAsYouGo":{"mode":"unlimited","usedCents":0},"partialFailure":null}
        """;
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    // Process tests read the real clock. Keep their reset inside the weekly window on any test date.
    private static string CurrentReport => Sample.Replace("2026-12-26T23:47:15Z", DateTimeOffset.UtcNow.AddDays(2).ToString("O"));

    [Fact]
    public void WeeklyReadingKeepsTheExactPercentAndBillingTerms()
    {
        var reading = GrokUsage.Parse(Sample, Now)!;
        Assert.Equal(Now, reading.ReadAt);
        Assert.Null(reading.Short);
        var window = Assert.Single(reading.Windows);
        Assert.Equal(UsageLimits.SevenDays, window.Length);
        Assert.Equal(0.10834236186348863, window.UsedPercent);
        Assert.Equal(0, Math.Round(window.UsedPercent));
        Assert.Equal(new DateTimeOffset(2026, 12, 26, 23, 47, 15, TimeSpan.Zero), window.ResetsAt);
        Assert.Equal(new GrokPayAsYouGo("unlimited", 0), reading.PayAsYouGo);
        Assert.Equal("pay as you go", reading.PayAsYouGo!.Note);
        Assert.NotEqual(reading, reading with { PayAsYouGo = null });
        var folder = Directory.CreateTempSubdirectory("sic-grok-usage-");
        try
        {
            Assert.Null(GrokUsage.Read(folder.FullName, Now));
            GrokUsage.Write(folder.FullName, reading);
            Assert.Equal(reading, GrokUsage.Read(folder.FullName, Now));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void KeptWindowIsSkippedAtAndAfterItsReset()
    {
        var reading = GrokUsage.Parse(Sample, Now)!;
        var reset = reading.Long!.ResetsAt;
        var folder = Directory.CreateTempSubdirectory("sic-grok-reset-");
        try
        {
            GrokUsage.Write(folder.FullName, reading);
            Assert.Equal(reading, GrokUsage.Read(folder.FullName, reset.AddTicks(-1)));
            Assert.Null(GrokUsage.Read(folder.FullName, reset));
            Assert.Null(GrokUsage.Read(folder.FullName, reset.AddDays(1)));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("weekly", 0.10834236186348863, "7 d 0%")]
    [InlineData("weekly", 100.01, "7 d 100%+")]
    [InlineData("custom", 1000, "100%+")]
    public async Task LimitsShowsOnlyTheReportedWindowAndKeepsBillingInJson(string period, double percent, string display)
    {
        var report = JsonNode.Parse(Sample)!;
        report["period"] = period;
        report["usedPercent"] = percent;
        var reading = GrokUsage.Parse(report.ToJsonString(), Now)!;
        Assert.Equal(percent, reading.Long!.UsedPercent);
        var folder = Directory.CreateTempSubdirectory("sic-grok-limits-");
        try
        {
            GrokUsage.Write(folder.FullName, reading);
            var result = SicCommands.Local(SicCommands.Limits, new JsonObject(), folder.FullName);
            Assert.Equal(reading, UsageLimits.Deserialize(result["grok"]!.ToJsonString()));

            var output = new StringWriter();
            var context = new SicContext(folder.FullName, null, null, null, TextReader.Null, output, TextWriter.Null);
            Assert.Equal(0, await SicCommands.RunAsync(["limits"], context, "test"));
            Assert.StartsWith($"grok: {display} used, resets ", output.ToString());
            Assert.Contains("pay as you go", output.ToString());
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("unlimited", 0, null, true)]
    [InlineData("limited", 499, 500, true)]
    [InlineData("limited", 500, 500, false)]
    [InlineData("limited", 501, 500, false)]
    [InlineData("limited", 0, 0, false)]
    [InlineData("noPersonalLimit", 10, null, false)]
    [InlineData("disabled", null, null, false)]
    public void OnlyConfirmedExtraSpendContinuesPastTheLimit(string mode, int? used, int? limit, bool continues)
    {
        var billing = new GrokPayAsYouGo(mode, used, limit);
        Assert.Equal(continues, billing.ContinuesPastLimit);
        Assert.Equal(continues, billing.Note is not null);
    }

    [Theory]
    [InlineData("weekly", -25, false)]
    [InlineData("weekly", -24, true)]
    [InlineData("weekly", 192, true)]
    [InlineData("weekly", 193, false)]
    [InlineData("custom", -25, false)]
    [InlineData("custom", 240, true)]
    public void ResetBoundsAllowOneDayOfClockSkew(string period, int hours, bool valid)
    {
        var report = JsonNode.Parse(Sample)!;
        report["period"] = period;
        report["resetsAt"] = Now.AddHours(hours);
        Assert.Equal(valid, GrokUsage.Parse(report.ToJsonString(), Now) is not null);
    }

    [Fact]
    public void SpendingCapAndDisabledBillingRemainDistinctAtTheLimit()
    {
        var report = JsonNode.Parse(Sample)!;
        report["usedPercent"] = 100;
        report["payAsYouGo"] = new JsonObject { ["mode"] = "limited", ["usedCents"] = 125, ["limitCents"] = 500 };
        var capped = GrokUsage.Parse(report.ToJsonString(), Now)!;
        Assert.Equal(new GrokPayAsYouGo("limited", 125, 500), capped.PayAsYouGo);
        Assert.Contains("pay as you go", capped.PayAsYouGo!.Note);
        report["payAsYouGo"] = new JsonObject { ["mode"] = "disabled" };
        var stopped = GrokUsage.Parse(report.ToJsonString(), Now)!;
        Assert.Null(stopped.PayAsYouGo!.Note);
        Assert.Equal(100, stopped.Long!.UsedPercent);
        Assert.NotEqual(capped, stopped);
    }

    [Fact]
    public void ConflictingStatusIsNotAReading() =>
        Assert.Null(GrokUsage.Parse(Sample.Replace("{\"status\"", "{\"status\":\"error\",\"status\""), Now));

    [Theory]
    [InlineData("custom")]
    [InlineData("daily")]
    [InlineData("monthly")]
    [InlineData("7d")]
    public void UnknownPeriodKeepsTheShareAndResetWithoutInventingAPace(string period)
    {
        var report = JsonNode.Parse(Sample)!;
        report["period"] = period;
        report["usedPercent"] = 65;
        var window = GrokUsage.Parse(report.ToJsonString(), Now)!.Long!;
        Assert.Equal(TimeSpan.Zero, window.Length);
        Assert.Empty(window.Label);
        Assert.Equal(65, window.UsedPercent);
        Assert.Equal(LimitState.UnknownPace, UsageLimits.State(window, Now));
        Assert.Equal(LimitState.Unknown, UsageLimits.State(window, window.ResetsAt));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("Error: Grok's background service can't report usage yet")]
    [InlineData("""{"status":"managedByTeam"}""")]
    public void NoReport(string output) => Assert.Null(GrokUsage.Parse(output, Now));

    [Theory]
    [InlineData("status", "\"error\"")]
    [InlineData("partialFailure", "\"onDemandOnly\"")]
    [InlineData("partialFailure", "{}")]
    [InlineData("partialFailure", "false")]
    [InlineData("plan", "\" \"")]
    [InlineData("period", "null")]
    [InlineData("usedPercent", "\"1\"")]
    [InlineData("usedPercent", "-0.01")]
    [InlineData("usedPercent", "1000.01")]
    [InlineData("usedPercent", "1e500")]
    [InlineData("resetsAt", "\"2026-12-26\"")]
    [InlineData("resetsAt", "\"invalid\"")]
    [InlineData("payAsYouGo", "null")]
    [InlineData("payAsYouGo", """{"mode":"unlimited"}""")]
    [InlineData("payAsYouGo", """{"mode":"unlimited","usedCents":-1}""")]
    [InlineData("payAsYouGo", """{"mode":"limited","usedCents":0}""")]
    [InlineData("payAsYouGo", """{"mode":"other","usedCents":0}""")]
    public void IncompleteOrInvalidReport(string field, string value)
    {
        var report = JsonNode.Parse(Sample)!.AsObject();
        report.Remove(field);
        Assert.Null(GrokUsage.Parse(report.ToJsonString(), Now));
        report[field] = JsonNode.Parse(value);
        Assert.Null(GrokUsage.Parse(report.ToJsonString(), Now));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task OnlyASuccessfulExitCanSupplyAReading(int exitCode, bool expected)
    {
        var log = new List<string>();
        var shell = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var agent = new AgentDefinition("grok", "Grok", shell, [], Path.GetTempPath());
        var start = GrokUsage.StartInfo(agent, shell);
        start.ArgumentList.Clear();
        start.Arguments = $"/d /c echo {CurrentReport} & echo private-message 1>&2 & exit /b {exitCode}";
        var reading = await GrokUsage.RunAsync(() => start, TimeSpan.FromSeconds(5), log.Add);
        Assert.Equal(expected, reading is not null);
        if (expected) Assert.Empty(log);
        else Assert.Contains("exited 1", Assert.Single(log));
        Assert.DoesNotContain("private-message", string.Join("", log));
    }

    private static ProcessStartInfo StandIn(string script)
    {
        var shell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var agent = new AgentDefinition("grok", "Grok", shell, [], Path.GetTempPath());
        var start = GrokUsage.StartInfo(agent, shell);
        start.ArgumentList.Clear();
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add(script);
        return start;
    }

    [Fact]
    public async Task Utf8ByteOrderMarkBeforeTheReportIsSkipped()
    {
        var log = new List<string>();
        var start = StandIn($"$bytes = [Text.Encoding]::UTF8.GetBytes([char]0xFEFF + '{CurrentReport}'); [Console]::OpenStandardOutput().Write($bytes, 0, $bytes.Length)");
        var reading = await GrokUsage.RunAsync(() => start, TimeSpan.FromSeconds(10), log.Add);
        Assert.Equal(0.10834236186348863, reading!.Long!.UsedPercent);
        Assert.Empty(log);
    }

    [Theory]
    [InlineData(65536, true)]
    [InlineData(65537, false)]
    public async Task StdoutIsBoundedEvenForValidJson(int bytes, bool expected)
    {
        var log = new List<string>();
        var start = StandIn($"[Console]::Out.Write('{CurrentReport}'.PadRight({bytes}))");
        var reading = await GrokUsage.RunAsync(() => start, TimeSpan.FromSeconds(10), log.Add);
        Assert.Equal(expected, reading is not null);
        if (!expected) Assert.Contains("64 KB", Assert.Single(log));
    }

    [Fact]
    public async Task StderrIsDrainedBeforeTheCommandWritesItsReport()
    {
        var log = new List<string>();
        var start = StandIn($"[Console]::Error.Write('x' * 1048576); [Console]::Out.Write('{CurrentReport}')");
        Assert.NotNull(await GrokUsage.RunAsync(() => start, TimeSpan.FromSeconds(10), log.Add));
        Assert.Empty(log);
    }

    [Fact]
    public async Task TimeoutStopsTheCommandAndItsChild()
    {
        var log = new List<string>();
        var start = StandIn("""
            $child = Start-Process -FilePath "$PSHOME\powershell.exe" -ArgumentList '-NoProfile -NonInteractive -Command Start-Sleep -Seconds 30' -PassThru -WindowStyle Hidden
            [IO.File]::WriteAllLines($env:SIC_TEST_PIDS, [string[]]@($PID, $child.Id))
            $child.WaitForExit()
            """);
        var file = Path.GetTempFileName();
        start.Environment["SIC_TEST_PIDS"] = file;
        try
        {
            Assert.Null(await GrokUsage.RunAsync(() => start, TimeSpan.FromSeconds(10), log.Add));
            Assert.Contains("timed out", Assert.Single(log));
            var pids = File.ReadAllLines(file).Select(int.Parse).ToArray();
            Assert.Equal(2, pids.Length);
            foreach (var pid in pids)
            {
                Process process;
                try { process = Process.GetProcessById(pid); }
                catch (ArgumentException) { continue; } // Already gone.
                using (process) Assert.True(process.WaitForExit(2000), $"PID {pid} survived the timeout.");
            }
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task UsesOnlyTheUsageCommandWithThePanesHomeAndLogsAMissingExecutable()
    {
        var home = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var executable = Path.Combine(home, "missing.exe");
        var grok = new AgentDefinition("grok", "Grok", executable, ["--model", "example"], home);
        var start = GrokUsage.StartInfo(grok, executable);
        Assert.Equal(["usage", "--json"], start.ArgumentList);
        Assert.Equal(home, start.Environment["GROK_HOME"]);
        Assert.Equal("false", start.Environment["GROK_SHARED_DAEMON"]);
        Assert.True(start.CreateNoWindow);
        var log = new List<string>();
        Assert.Null(await GrokUsage.RunAsync(grok, executable, log.Add));
        Assert.Single(log);
    }
}
