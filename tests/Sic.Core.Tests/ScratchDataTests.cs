using Sic.Core.Shell;
using Xunit;

namespace Sic.Core.Tests;

public sealed class ScratchDataTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("sic-scratch-").FullName;
    private string Own => Path.Combine(_folder, "SuperIntelligentChat");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string? Problem(string directory) => ScratchData.Problem(directory, [Own]);

    [Fact]
    public void AFolderThatIsEmpty_OrNotThereYet_MayBeUsed()
    {
        Assert.Null(Problem(Path.Combine(_folder, "run", "data")));
        Directory.CreateDirectory(Path.Combine(_folder, "run", "data"));
        Assert.Null(Problem(Path.Combine(_folder, "run", "data")));
        Assert.Null(Problem(Own + "-scratch"));
    }

    [Fact]
    public void AnythingInIt_IsSomebodys()
    {
        var used = Directory.CreateDirectory(Path.Combine(_folder, "used")).FullName;
        File.WriteAllText(Path.Combine(used, "settings.json"), "{}");
        Assert.Equal("it is not empty", Problem(used));
        Assert.Equal("it is not empty", Problem(used + @"\"));
        Assert.Equal("it is a file", Problem(Path.Combine(used, "settings.json")));
        Assert.Equal("it is not a full path", Problem("used"));
    }

    [Fact]
    public void SicTermsOwnFolder_IsRefusedHoweverItIsNamed_EvenEmpty()
    {
        foreach (var named in new[] { Own, Own.ToUpperInvariant() + @"\", Path.Combine(_folder, "x", "..", "SuperIntelligentChat"), Path.Combine(Own, "data"), _folder }) Assert.Equal("it is SicTerm's own", Problem(named));
    }
}
