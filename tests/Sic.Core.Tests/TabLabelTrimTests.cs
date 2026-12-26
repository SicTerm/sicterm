using Sic.Core.Appearance;
using Xunit;

namespace Sic.Core.Tests;

public sealed class TabLabelTrimTests
{
    [Theory]
    [InlineData("sicterm", 28, "sicterm")]
    [InlineData("  padded title  ", 28, "padded title")]
    [InlineData("Review pane layout tests and fix the flaky one", 24, "Review pane layout…")]
    [InlineData("Review pane layout tests and fix the flaky one", 48, "Review pane layout tests and fix the flaky one")]
    [InlineData("Review pane layout tests and fix the flaky one", 28, "Review pane layout tests…")]
    [InlineData("Fix the bug, then the docs", 16, "Fix the bug…")]
    [InlineData("C:/Batch/Repos/personal/sicterm", 24, "C:/Batch/Repos/personal…")]
    [InlineData("Supercalifragilisticexpialidocious", 12, "Supercalifr…")]
    [InlineData("A Supercalifragilisticexpialidocious word", 20, "A Supercalifragilis…")]
    [InlineData("exactly twenty chars", 20, "exactly twenty chars")]
    public void TruncateWordsCutsAtAWordBreakInTheBackHalf(string title, int max, string expected)
    {
        var cut = TabLabels.TruncateWords(title, max);
        Assert.Equal(expected, cut);
        Assert.True(cut.Length <= max, $"'{cut}' is {cut.Length} characters, more than {max}");
    }

    [Fact]
    public void TruncateWordsNeverEndsOnASeparator()
    {
        var cut = TabLabels.TruncateWords("Claude Code · repo · some long purpose here", 20);
        Assert.Equal("Claude Code · repo…", cut);
        Assert.Equal("ab…", TabLabels.TruncateWords("ab cd ef", 3));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("   ", true)]
    [InlineData("New session - 2026-12-17T10:00:00.000Z", true)]
    [InlineData("new session - today", true)]
    [InlineData("Untitled conversation", true)]
    [InlineData("Untitled session", true)]
    [InlineData("Untitled Codex session", true)]
    [InlineData("New session planning for Q3", false)]
    [InlineData("Friendly greeting", false)]
    [InlineData("Untitled draft of the plan", false)]
    [InlineData("Task file gvdsxu", true)]
    [InlineData("Task file task-k6t4uf", true)]
    [InlineData("TASK FILE 7ds3k3", true)]
    [InlineData("Task file review for the plan", false)]
    [InlineData("Task file", false)]
    public void IsPlaceholderTitleKnowsTheUntitledForms(string? title, bool expected) => Assert.Equal(expected, TabLabels.IsPlaceholderTitle(title));

    [Theory]
    [InlineData("Claude Code · sicterm", true)]
    [InlineData("OpenCode · cobalt", true)]
    [InlineData("Untitled conversation", true)]
    [InlineData("Claude Code · ", false)]
    [InlineData("Review pane layout tests", false)]
    [InlineData("UX Implementer", false)]
    public void IsDefaultTitleIsTheNewSessionTitleOrAPlaceholder(string title, bool expected) => Assert.Equal(expected, TabLabels.IsDefaultTitle(title));
}
