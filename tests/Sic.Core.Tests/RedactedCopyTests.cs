using Sic.Core.Shell;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>What SicTerm writes down of a team's messages, without the keys in them.</summary>
public sealed class RedactedCopyTests
{
    // Made up as the test runs, so that no scanner takes this file for one that holds a key.
    private static readonly string Key = "sk-ant-" + string.Concat(Enumerable.Repeat("aB3_", 8));

    [Fact]
    public void ATextWithoutAKey_StaysAsItIs()
    {
        const string text = "# Done\n\nThe `token` counter is **fixed**.\n";
        Assert.Equal((SecretVerdict.Clear, new Redacted(text, 0)), RedactedCopy.LookAtMarkdown(text));
    }

    [Fact]
    public void AKey_IsTakenOut_AndTheRestStaysAsWritten()
    {
        var (verdict, clean) = RedactedCopy.LookAtMarkdown("**Use** " + Key + " there, and password: hunter2hunter2 here.");
        Assert.Equal(SecretVerdict.Found, verdict);
        Assert.Equal(new Redacted("**Use** " + SecretScanner.HiddenMark + " there, and password: " + SecretScanner.HiddenMark + " here.", 2), clean);
    }

    public static TheoryData<string> OnlyAsItReads => new() { Key.Replace("_", "\\_"), Key[..20] + "\u001b[31m" + Key[20..], "`password`: `hunter2hunter2`" };

    [Theory]
    [MemberData(nameof(OnlyAsItReads))]
    public void AKeyThatIsOneOnlyAsTheTextReads_IsTakenOutToo_AndTheWordsAroundItStay(string secret)
    {
        var (verdict, clean) = RedactedCopy.LookAtMarkdown("Before it. " + secret + " After it.");
        Assert.Equal(SecretVerdict.Found, verdict);
        Assert.Contains(SecretScanner.HiddenMark, clean.Text);
        Assert.StartsWith("Before it. ", clean.Text);
        Assert.Contains(" After it.", clean.Text);
        Assert.DoesNotContain("aB3", clean.Text);
        Assert.DoesNotContain("hunter2", clean.Text);
        Assert.Equal(SecretVerdict.Clear, CleanCopy.Look(clean.Text));
        Assert.DoesNotContain("Before", clean.ToString());
    }

    // Long enough to be a key before the mark as well as with what comes after it.
    private static readonly string Start = "sk-ant-" + "abcdefghijklm" + "nopqrst", Rest = "uvwxyz" + "ABCDEF";

    public static TheoryData<string> AKeyInTwo => new()
    {
        Start + "\\_" + Rest, Start + "\u001b[31m" + Rest, Start + "**" + Rest + "**", "**" + Start + "**" + Rest, Start + "`" + Rest + "`", Start + "\\_" + Rest + " and " + Start + "_" + Rest
    };

    /// <summary>What stands before the mark is a key by itself, and was hidden alone: what is left looks like nothing.</summary>
    [Theory]
    [MemberData(nameof(AKeyInTwo))]
    public void AKeyWhoseStartIsOneAsWritten_IsHiddenWhole(string secret)
    {
        var (verdict, clean) = RedactedCopy.LookAtMarkdown("Before it. " + secret + " After it.");
        Assert.Equal(SecretVerdict.Found, verdict);
        Assert.StartsWith("Before it. " + SecretScanner.HiddenMark, clean.Text);
        Assert.EndsWith(SecretScanner.HiddenMark + " After it.", clean.Text.TrimEnd());
        Assert.DoesNotContain("uvwxyz", clean.Text);
        Assert.DoesNotContain("abcdef", clean.Text);
    }

    /// <summary>A key that is whole as written is taken out there, whatever its place becomes of it as it reads.</summary>
    [Fact]
    public void AKeyWholeAsWritten_LeavesTheTextItsForm()
    {
        var key = Start + "_" + Rest;
        foreach (var text in new[] { "# Done\n\n- **Key**: `{0}`\n- [page](https://example.org/?key={0})\n", "| Key | Of |\n| --- | --- |\n| {0} | *me* |\n", "```\nset KEY={0}\n```\n\nIt \\_works\\_." })
            Assert.Equal(new Redacted(text.Replace("{0}", SecretScanner.HiddenMark), 1 + (text.Split("{0}").Length - 2)), RedactedCopy.LookAtMarkdown(text.Replace("{0}", key)).Clean);
    }
}
