using System.ComponentModel;
using System.Diagnostics;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

public sealed class ProcessJobTests
{
    /// <summary>
    /// The program has another process start a third and end at once, so that nothing leads from the program to the third. That one has the errors open, which
    /// tells whether it is there: they end when all of it is ended, and only then. The program itself has ended as well, or has not.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhatWasStartedByOneThatIsGone_IsEndedToo(bool programStays)
    {
        if (!OperatingSystem.IsWindows()) return;
        for (var time = 0; time < 5; time++)
        {
            using var job = ProcessJob.Start(Command("cmd /d /c start /b ping -n 30 127.0.0.1 >nul" + (programStays ? "& ping -n 30 127.0.0.1 >nul 2>&1" : "")));
            var errors = job.Errors.ReadToEndAsync();
            if (!programStays) Assert.True(job.Program.WaitForExit(10_000));
            await Task.Delay(300);
            Assert.False(errors.IsCompleted);
            Assert.True(job.Running > 0);
            Assert.True(job.End());
            Assert.Equal(0, job.Running);
            Assert.True(job.Program.HasExited);
            await errors.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task WhatIsLeftOfIt_EndsWithIt()
    {
        if (!OperatingSystem.IsWindows()) return;
        var job = ProcessJob.Start(Command("ping -n 30 127.0.0.1 >nul"));
        using var program = Process.GetProcessById(job.Program.Id);
        Assert.False(program.HasExited);
        job.Dispose();
        await program.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ItIsStartedAsItWasAsked()
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var command = Command("set SIC_JOB_TEST& cd& echo wrong 1>&2& exit 3");
        command.WorkingDirectory = folder;
        command.Environment["SIC_JOB_TEST"] = "a b=c";
        using (var job = ProcessJob.Start(command))
        {
            var (output, errors) = (job.Output.ReadToEndAsync(), job.Errors.ReadToEndAsync());
            Assert.True(job.Program.WaitForExit(10_000));
            Assert.Equal((3, "SIC_JOB_TEST=a b=c\r\n" + folder + "\r\n", "wrong"), (job.Program.ExitCode, await output, (await errors).Trim()));
        }
        // Found on PATH, and its arguments as they were given.
        const string value = "a \"b\" c\\ é ^%PATH%";
        var git = new ProcessStartInfo("git") { WorkingDirectory = folder };
        foreach (var argument in new[] { "-c", "sic.test=" + value, "config", "--get", "sic.test" }) git.ArgumentList.Add(argument);
        using (var job = ProcessJob.Start(git)) Assert.Equal(value + "\n", await job.Output.ReadToEndAsync());
        Assert.Throws<Win32Exception>(() => ProcessJob.Start(new ProcessStartInfo("no-such-program-" + Guid.NewGuid().ToString("N"))));
    }

    /// <summary>What was made for a program that then could not be started is closed at once, and not when it is collected: two ends of pipes would be left of each.</summary>
    [Fact]
    public void OneThatCannotBeStarted_LeavesNothingOpen()
    {
        if (!OperatingSystem.IsWindows()) return;
        const int times = 400;
        var missing = new ProcessStartInfo("no-such-program-" + Guid.NewGuid().ToString("N"));
        using var self = Process.GetCurrentProcess();
        int Open() { self.Refresh(); return self.HandleCount; }
        Assert.Throws<Win32Exception>(() => ProcessJob.Start(missing));
        var before = Open();
        for (var time = 0; time < times; time++) Assert.Throws<Win32Exception>(() => ProcessJob.Start(missing));
        // Other tests open some of their own meanwhile.
        Assert.InRange(Open() - before, int.MinValue, times / 2);
    }

    /// <summary>Through a variable, since cmd reads its command line in a way of its own.</summary>
    private static ProcessStartInfo Command(string line)
    {
        var start = new ProcessStartInfo("cmd.exe") { WorkingDirectory = Path.GetTempPath() };
        foreach (var argument in new[] { "/d", "/c", "%SIC_JOB_LINE%" }) start.ArgumentList.Add(argument);
        start.Environment["SIC_JOB_LINE"] = line;
        return start;
    }
}
