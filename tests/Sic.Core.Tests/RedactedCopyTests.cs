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
}
