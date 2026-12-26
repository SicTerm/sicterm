using Sic.Core.Limits;
using Xunit;

namespace Sic.Core.Tests;

public sealed class ChatGptPlanTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sic-chatgpt-tests-" + Guid.NewGuid().ToString("N"));
    public ChatGptPlanTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void AKeptReadingRoundTrips()
    {
        Assert.Null(ChatGptPlan.Read(_root));
        var reading = new LimitReading(null, new LimitWindow(8, DateTimeOffset.Parse("2026-10-20T05:37:12Z"), UsageLimits.SevenDays), DateTimeOffset.Parse("2026-10-13T05:40:41Z"));
        ChatGptPlan.Write(_root, reading);
        Assert.Equal(reading, ChatGptPlan.Read(_root));
        // The Claude plan's file is apart from the ChatGPT plan's.
        Assert.Null(ClaudeStatusLine.Read(_root));
        var claude = reading with { Short = new LimitWindow(26, DateTimeOffset.Parse("2026-10-18T20:09:59Z"), UsageLimits.FiveHours) };
        ClaudeStatusLine.WriteReading(_root, ClaudeStatusLine.ReadingFile, claude);
        Assert.Equal(claude, ClaudeStatusLine.Read(_root));
        Assert.Equal(reading, ChatGptPlan.Read(_root));
    }
}
