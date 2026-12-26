using System.Text.Json;
using Sic.Core.Hosts;
using Xunit;

namespace Sic.Core.Tests;

public sealed class HostTargetTests
{
    [Theory]
    [InlineData(HostKind.Local, null, "local")]
    [InlineData(HostKind.Wsl, "Ubuntu", "wsl:Ubuntu")]
    [InlineData(HostKind.Wsl, "Ubuntu-24.04", "wsl:Ubuntu-24.04")]
    [InlineData(HostKind.Wsl, "My Distro", "wsl:My%20Distro")]
    [InlineData(HostKind.Wsl, "a:b", "wsl:a%3Ab")]
    [InlineData(HostKind.Wsl, "50%", "wsl:50%25")]
    [InlineData(HostKind.Wsl, "Käse", "wsl:K%C3%A4se")]
    [InlineData(HostKind.Ssh, "devbox", "ssh:devbox")]
    [InlineData(HostKind.Ssh, "chris@10.0.0.5", "ssh:chris%4010.0.0.5")]
    [InlineData(HostKind.Ssh, "\U0001F427", "ssh:%F0%9F%90%A7")]
    public void WrittenForm_RoundTrips(HostKind kind, string? name, string text)
    {
        var host = new HostTarget(kind, name);
        Assert.Equal(text, host.ToString());
        Assert.True(HostTarget.TryParse(text, out var read));
        Assert.Equal(host, read);
        Assert.Equal((kind, name), (read.Kind, read.Name));
        Assert.Equal(1, text.Count(c => c == ':') + (kind == HostKind.Local ? 1 : 0));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Local")]
    [InlineData("local:")]
    [InlineData("local:pc")]
    [InlineData("wsl")]
    [InlineData("wsl:")]
    [InlineData("WSL:Ubuntu")]
    [InlineData("ssh:")]
    [InlineData("docker:web")]
    [InlineData("wsl:My Distro")]
    [InlineData("wsl:a:b")]
    [InlineData("wsl:a/b")]
    [InlineData("wsl:%")]
    [InlineData("wsl:%2")]
    [InlineData("wsl:%zz")]
    // Another spelling of a name that has one: never taken for the same host.
    [InlineData("wsl:%55buntu")]
    [InlineData("wsl:a%3ab")]
    // Decodes to a name no host can have.
    [InlineData("wsl:%00")]
    [InlineData("wsl:%0A")]
    [InlineData("wsl:a%2Fb")]
    [InlineData("wsl:a%5Cb")]
    [InlineData("wsl:..")]
    [InlineData("wsl:-e")]
    [InlineData("ssh:-oProxyCommand")]
    // Not UTF-8.
    [InlineData("wsl:%FF")]
    public void TryParse_RefusesAnythingButTheOneForm(string? text)
    {
        Assert.False(HostTarget.TryParse(text, out var host));
        Assert.Null(host);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(" Ubuntu")]
    [InlineData("Ubuntu ")]
    [InlineData("a\nb")]
    [InlineData("a\0b")]
    [InlineData("a\u202Eb")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("-d")]
    public void Names_ThatNoHostCanHave_AreRefused(string? name)
    {
        Assert.False(HostTarget.IsValidName(name));
        Assert.Throws<ArgumentException>(() => new HostTarget(HostKind.Wsl, name));
        Assert.Throws<ArgumentException>(() => new HostTarget(HostKind.Ssh, name));
    }

    [Fact]
    public void Names_LongOrBroken_AreRefused_AndALocalHostHasNone()
    {
        Assert.True(HostTarget.IsValidName(new string('a', HostTarget.MaxNameLength)));
        Assert.False(HostTarget.IsValidName(new string('a', HostTarget.MaxNameLength + 1)));
        Assert.False(HostTarget.IsValidName("a" + (char)0xD800));
        Assert.Throws<ArgumentException>(() => new HostTarget(HostKind.Local, "pc"));
    }

    [Fact]
    public void Equality_IgnoresCaseForDistributionsOnly()
    {
        Assert.Equal(HostTarget.Wsl("Ubuntu"), HostTarget.Wsl("ubuntu"));
        Assert.Equal(HostTarget.Wsl("Ubuntu").GetHashCode(), HostTarget.Wsl("ubuntu").GetHashCode());
        Assert.NotEqual(HostTarget.Ssh("Dev"), HostTarget.Ssh("dev"));
        Assert.NotEqual(HostTarget.Wsl("dev"), HostTarget.Ssh("dev"));
        Assert.True(HostTarget.Local == new HostTarget(HostKind.Local, null));
        Assert.Null(HostTarget.OrNull(HostTarget.Local));
    }

    [Fact]
    public void Json_IsTheWrittenForm_AndAnUnknownHostNeverReadsAsLocal()
    {
        Assert.Equal("\"wsl:Ubuntu-24.04\"", JsonSerializer.Serialize(HostTarget.Wsl("Ubuntu-24.04")));
        Assert.Equal(HostTarget.Ssh("devbox"), JsonSerializer.Deserialize<HostTarget>("\"ssh:devbox\""));
        foreach (var bad in new[] { "\"docker:web\"", "\"\"", "3", "{}" })
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<HostTarget>(bad));
    }
}
