using System.Diagnostics;
using Sic.Core.Limits;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

public sealed class ProcessJobTests
{
    /// <summary>A program that had started another before it was put in the job: both are ended, and gone when that returns.</summary>
    [Fact]
    public void WhatWasStartedBeforeTheJob_IsEndedWithIt()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var program = Process.Start(new ProcessStartInfo("cmd.exe", "/d /c \"cmd /d /c \"ping -n 30 127.0.0.1 >nul\" & rem\"") { UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            var below = new List<int>();
            Assert.True(SpinWait.SpinUntil(() => (below = Below(program.Id)).Count(id => PaneOrigin.Snapshot().TryGetValue(id, out var entry) && entry.Image.Equals("PING.EXE", StringComparison.OrdinalIgnoreCase)) == 1, TimeSpan.FromSeconds(10)));
            var others = below.Select(id => Process.GetProcessById(id)).ToList();
            // Each is known by its handle from here on, whatever has its number later.
            Assert.All(others, other => Assert.False(other.SafeHandle.IsInvalid));
            using var job = ProcessJob.Of(program);
            Assert.NotNull(job);
            Assert.True(job.End());
            Assert.True(program.HasExited);
            Assert.All(others, other => Assert.True(other.HasExited));
            others.ForEach(other => other.Dispose());
        }
        finally { if (!program.HasExited) program.Kill(entireProcessTree: true); }
    }

    [Fact]
    public void AProgramThatHasEnded_IsInNoJob()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var program = Process.Start(new ProcessStartInfo("cmd.exe", "/d /c exit") { UseShellExecute = false, CreateNoWindow = true })!;
        program.WaitForExit();
        Assert.Null(ProcessJob.Of(program));
    }

    private static List<int> Below(int program)
    {
        var processes = PaneOrigin.Snapshot();
        var found = new List<int> { program };
        for (var at = 0; at < found.Count; at++) found.AddRange(processes.Where(entry => entry.Value.Parent == found[at] && !found.Contains(entry.Key)).Select(entry => entry.Key).ToList());
        return found[1..];
    }
}
