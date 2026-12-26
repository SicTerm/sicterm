using System.Runtime.InteropServices;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

public sealed class WindowsCommandLineTests
{
    [Theory]
    [InlineData("hello")]
    [InlineData("two words")]
    [InlineData("")]
    [InlineData("C:\\space path\\trailing\\")]
    [InlineData("a\"b")]
    [InlineData("a\\\"b")]
    [InlineData("literal;&|$()%!")]
    [InlineData("日本語 résumé")]
    [InlineData("\t")]
    public void Arguments_RoundTripThroughTheWindowsArgumentParser(string argument)
    {
        Assert.Equal(["probe.exe", argument], Parse("probe.exe " + WindowsCommandLine.QuoteArgument(argument)));
        Assert.Equal(["probe.exe", argument, "next"], Parse(WindowsCommandLine.Build("probe.exe", [argument, "next"])));
    }

    [Theory]
    [InlineData("-d")]
    [InlineData("Ubuntu")]
    [InlineData("Ubuntu-24.04")]
    [InlineData("--exec")]
    [InlineData("/home/me/.local/share/sicterm/0.9.80/sic")]
    [InlineData(@"C:\Windows\System32\wsl.exe")]
    public void APlainWord_IsNotQuoted(string argument) => Assert.Equal(argument, WindowsCommandLine.FormatArgument(argument));

    // Whatever a space, a quote, cmd.exe or PowerShell could make something else of.
    [Theory]
    [InlineData("")]
    [InlineData("My Distro")]
    [InlineData("tab\there")]
    [InlineData("line\nbreak")]
    [InlineData("a\"b")]
    [InlineData("a&b")]
    [InlineData("a|b")]
    [InlineData("a^b")]
    [InlineData("a%b%")]
    [InlineData("a;b")]
    [InlineData("a,b")]
    [InlineData("a=b")]
    [InlineData("$HOME")]
    [InlineData("(a)")]
    [InlineData("a'b")]
    [InlineData("a`b")]
    [InlineData("*")]
    public void AnythingElse_IsQuoted(string argument) => Assert.Equal(WindowsCommandLine.QuoteArgument(argument), WindowsCommandLine.FormatArgument(argument));

    [Fact]
    public void AWslStart_HasItsSwitchesBare_AndItsProgramQuoted()
    {
        var line = WindowsCommandLine.Build(@"C:\Windows\System32\wsl.exe", ["-d", "My Distro", "--exec", "/home/me/sic", "run", "--instance", "0123"]);
        Assert.Equal("\"C:\\Windows\\System32\\wsl.exe\" -d \"My Distro\" --exec /home/me/sic run --instance 0123", line);
    }

    private static string[] Parse(string commandLine)
    {
        var pointer = CommandLineToArgvW(commandLine, out var count);
        Assert.NotEqual(IntPtr.Zero, pointer);
        try { return [.. Enumerable.Range(0, count).Select(index => Marshal.PtrToStringUni(Marshal.ReadIntPtr(pointer, index * IntPtr.Size))!)]; }
        finally { _ = LocalFree(pointer); }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("bad\0argument")]
    public void QuoteArgument_RejectsNullOrNul(string? argument)
    {
        Assert.ThrowsAny<ArgumentException>(() => WindowsCommandLine.QuoteArgument(argument!));
        Assert.ThrowsAny<ArgumentException>(() => WindowsCommandLine.FormatArgument(argument!));
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CommandLineToArgvW(string commandLine, out int argumentCount);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
