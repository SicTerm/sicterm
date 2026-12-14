using Sic.Core.Agents;
using Sic.Core.Limits;
using Xunit;

namespace Sic.Core.Tests;

public sealed class HermesUsageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sic-hermes-usage-tests-" + Guid.NewGuid().ToString("N"));
    public HermesUsageTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private AgentDefinition Hermes() => new("hermes", "Hermes", "hermes", [], Path.Combine(_root, "hermes-home"));

    [Theory]
    [InlineData("hermes.cmd")]
    [InlineData("hermes.bat")]
    public void ShimStartInfoDisablesCurrentDirectoryExeLookupAndUsesUserProfile(string fileName)
    {
        var shim = Path.Combine(_root, fileName);
        File.WriteAllText(shim, "@echo off\r\n");

        var start = HermesUsage.StartInfo(Hermes(), shim, HermesUsage.ChatGptProvider);

        Assert.Equal(Path.Combine(Environment.SystemDirectory, "cmd.exe"), start.FileName);
        Assert.Equal(["/d", "/c", shim, "usage", "--provider", HermesUsage.ChatGptProvider, "--json"], start.ArgumentList);
        Assert.Equal("1", start.Environment["NoDefaultCurrentDirectoryInExePath"]);
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), start.WorkingDirectory);
        Assert.Equal(Path.Combine(_root, "hermes-home"), start.Environment["HERMES_HOME"]);
    }

    [Fact]
    public void StartInfoPrefersSiblingExeOverCmdShim()
    {
        var shim = Path.Combine(_root, "hermes.cmd");
        var exe = Path.Combine(_root, "hermes.exe");
        File.WriteAllText(shim, "@echo off\r\n");
        File.WriteAllText(exe, "");

        var start = HermesUsage.StartInfo(Hermes(), shim, HermesUsage.ClaudeProvider);

        Assert.Equal(exe, start.FileName);
        Assert.Equal(["usage", "--provider", HermesUsage.ClaudeProvider, "--json"], start.ArgumentList);
    }

    [Fact]
    public void RunExecutesCmdShimWithSafeEnvironmentAndParsesUsageJson()
    {
        var shim = Path.Combine(_root, "fake-hermes.cmd");
        var expectedProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        File.WriteAllText(shim, """
            @echo off
            if not "%NoDefaultCurrentDirectoryInExePath%"=="1" exit /b 2
            if /i not "%CD%"=="%USERPROFILE%" exit /b 3
            echo {"provider":"openai-codex","fetched_at":"2026-12-13T18:00:00Z","windows":[{"label":"Session","used_percent":17.5,"resets_at":"2026-12-13T22:00:00Z"}]}
            """);

        var reading = HermesUsage.Run(Hermes(), shim, HermesUsage.ChatGptProvider);

        Assert.NotNull(reading);
        Assert.Equal(17.5, reading!.Short!.UsedPercent);
        Assert.Equal(expectedProfile, HermesUsage.StartInfo(Hermes(), shim, HermesUsage.ChatGptProvider).WorkingDirectory);
    }

    [Fact]
    public void RunReturnsNullWhenProcessTimesOut()
    {
        var shim = Path.Combine(_root, "slow-hermes.cmd");
        File.WriteAllText(shim, "@echo off\r\nping -n 10 127.0.0.1 >nul\r\n");

        var reading = HermesUsage.Run(Hermes(), shim, HermesUsage.ChatGptProvider, TimeSpan.FromMilliseconds(150));

        Assert.Null(reading);
    }

    [Fact]
    public void TryKillTreeSwallowsProcessTreeKillErrors()
    {
        HermesUsage.TryKillTree(() => throw new InvalidOperationException("gone"));
        HermesUsage.TryKillTree(() => throw new System.ComponentModel.Win32Exception(5));
        HermesUsage.TryKillTree(() => throw new AggregateException(new System.ComponentModel.Win32Exception(5), new InvalidOperationException("exited")));
    }

    [Fact]
    public void AnotherWindowHermesReportsIsAPoolOfItsOwn()
    {
        const string json = """{"provider":"anthropic","fetched_at":"2026-12-13T23:00:00Z","windows":[{"label":"Current session","used_percent":10,"resets_at":"2026-12-14T02:00:00Z"},{"label":"Current week","used_percent":30,"resets_at":"2026-12-18T00:00:00Z"},{"label":"Opus week","used_percent":60,"resets_at":"2026-12-18T00:00:00Z"},{"label":"Credits","used_percent":5,"resets_at":"2026-12-31T00:00:00Z"}],"details":[]}""";
        var reading = HermesUsage.Parse(json, HermesUsage.ClaudeProvider)!;
        Assert.Equal(10, reading.Short!.UsedPercent);
        Assert.Equal(["All models", "Opus week"], reading.Pools!.Select(pool => pool.DisplayName));
        Assert.Equal(60, reading.Pools![1].Long!.UsedPercent);
        Assert.Null(reading.Pools![1].Short);
    }
}
