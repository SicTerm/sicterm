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
            var errors = new StreamReader(job.Errors).ReadToEndAsync();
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
            var (output, errors) = await job.ReadToEndAsync();
            Assert.True(job.Program.WaitForExit(10_000));
            Assert.Equal((3, "SIC_JOB_TEST=a b=c\r\n" + folder + "\r\n", "wrong"), (job.Program.ExitCode, output, errors.Trim()));
        }
        // Found on PATH, and its arguments as they were given.
        const string value = "a \"b\" c\\ é ^%PATH%";
        var git = new ProcessStartInfo("git") { WorkingDirectory = folder };
        foreach (var argument in new[] { "-c", "sic.test=" + value, "config", "--get", "sic.test" }) git.ArgumentList.Add(argument);
        using (var job = ProcessJob.Start(git)) Assert.Equal(value + "\n", (await job.ReadToEndAsync()).Output);
        Assert.Throws<Win32Exception>(() => ProcessJob.Start(new ProcessStartInfo("no-such-program-" + Guid.NewGuid().ToString("N"))));
    }

    /// <summary>
    /// Another program, started in the very moment this one is, has the other ends of its pipes as well, and keeps them: what this one wrote is read to the last byte
    /// all the same, far more than a pipe holds, and nobody waits for the other.
    /// </summary>
    [Fact]
    public async Task PipesThatAnotherProgramKeepsOpen_AreReadToTheEndOfWhatWasWritten()
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = Directory.CreateTempSubdirectory("sic-job-").FullName;
        Process? other = null;
        try
        {
            // Lines of odd lengths and letters of two to four bytes, so that some are cut wherever a read ends.
            var (said, wrong) = (Lines(9000, "é漢😀 said "), Lines(7000, "ß語🎉 wrong "));
            File.WriteAllText(Path.Combine(folder, "said"), said);
            File.WriteAllText(Path.Combine(folder, "wrong"), wrong);
            var command = Command("type said& type wrong 1>&2& exit 5");
            command.WorkingDirectory = folder;
            ProcessJob.Making = () => other = Other();
            using var job = ProcessJob.Start(command);
            ProcessJob.Making = null;
            var clock = Stopwatch.StartNew();
            var read = await job.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), clock.Elapsed.ToString());
            Assert.False(other!.HasExited);
            // They are open still, and empty: that is what was not waited for.
            foreach (var pipe in new[] { job.Output, job.Errors })
            {
                Assert.True(ConPtyNative.PeekNamedPipe(pipe.SafePipeHandle, IntPtr.Zero, 0, IntPtr.Zero, out var left, IntPtr.Zero));
                Assert.Equal(0u, left);
            }
            Assert.True(job.Program.WaitForExit(10_000));
            Assert.Equal(5, job.Program.ExitCode);
            Assert.True(said == read.Output, $"{read.Output.Length} of {said.Length}");
            Assert.True(wrong == read.Errors, $"{read.Errors.Length} of {wrong.Length}");
        }
        finally
        {
            End(other);
            Directory.Delete(folder, recursive: true);
        }
        static string Lines(int count, string words) => string.Concat(Enumerable.Range(0, count).Select(number => words + new string('x', number % 37) + number + "\r\n"));
    }

    /// <summary>By who asked for it or since the job is disposed of, with another program that has the pipes open or without: it ends soon, and all is closed.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ReadingEnds_WhenItIsStopped(bool disposed, bool besideAnother)
    {
        if (!OperatingSystem.IsWindows()) return;
        Process? other = null;
        try
        {
            if (besideAnother) ProcessJob.Making = () => other = Other();
            using var job = ProcessJob.Start(Command("ping -n 30 127.0.0.1 >nul"));
            using var stop = new CancellationTokenSource();
            var read = job.ReadToEndAsync(stop.Token);
            await Task.Delay(200);
            Assert.False(read.IsCompleted);
            if (disposed) job.Dispose(); else await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(besideAnother, other is { HasExited: false });
            job.Dispose();
            AssertClosed(job);
        }
        finally { End(other); }
    }

    /// <summary>
    /// Nobody waits any more for what was read when it is about to be made into text: it is not, and the one that left has not waited for that nor closed anything
    /// that is still read from. The one that reads does, as it ends.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LeftWhileItIsMadeIntoText_ItIsClosedByTheOneThatReads(bool besideAnother)
    {
        if (!OperatingSystem.IsWindows()) return;
        Process? other = null;
        using ManualResetEventSlim reached = new(), goOn = new();
        try
        {
            if (besideAnother) ProcessJob.Making = () => other = Other();
            ProcessJob.Decoding = () => { reached.Set(); goOn.Wait(TimeSpan.FromSeconds(30)); };
            var (command, encoding) = (Command("echo said"), new Counted());
            (command.StandardOutputEncoding, command.StandardErrorEncoding) = (encoding, encoding);
            var job = ProcessJob.Start(command);
            ProcessJob.Making = null;
            using var stop = new CancellationTokenSource();
            var read = job.ReadToEndAsync(stop.Token);
            Assert.True(reached.Wait(TimeSpan.FromSeconds(10)));
            await stop.CancelAsync();
            var clock = Stopwatch.StartNew();
            job.Dispose();
            job.Dispose();
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), clock.Elapsed.ToString());
            Assert.False(read.IsCompleted);
            Assert.False(job.Output.SafePipeHandle.IsClosed);
            Assert.False(job.Errors.SafePipeHandle.IsClosed);
            Assert.Equal(0, job.Running);
            Assert.Throws<ObjectDisposedException>(() => { _ = job.ReadToEndAsync(); });
            goOn.Set();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(0, encoding.Used);
            AssertClosed(job);
            // It is used for one that is waited for.
            using (var waited = ProcessJob.Start(command)) Assert.Equal("said\r\n", (await waited.ReadToEndAsync()).Output);
            Assert.Equal(2, encoding.Used);
            Assert.Equal(besideAnother, other is { HasExited: false });
        }
        finally { goOn.Set(); End(other); }
    }

    /// <summary>Tells how often something was made into text by it.</summary>
    private sealed class Counted() : System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
    {
        public int Used { get; private set; }
        public override System.Text.Decoder GetDecoder() { Used++; return base.GetDecoder(); }
    }

    private static void AssertClosed(ProcessJob job)
    {
        Assert.Throws<ObjectDisposedException>(() => job.Output.SafePipeHandle);
        Assert.Throws<ObjectDisposedException>(() => job.Errors.SafePipeHandle);
        Assert.Throws<ObjectDisposedException>(() => { _ = job.Running; });
    }

    /// <summary>Another program, which is given all that may be inherited when it is started.</summary>
    private static Process Other() => Process.Start(new ProcessStartInfo("ping", "-n 30 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;

    private static void End(Process? other)
    {
        (ProcessJob.Making, ProcessJob.Decoding) = (null, null);
        if (other is { HasExited: false }) other.Kill();
        other?.Dispose();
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
