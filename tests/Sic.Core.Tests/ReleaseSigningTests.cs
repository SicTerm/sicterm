using System.Diagnostics;
using System.IO.Compression;
using Sic.Core.Shell;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>The signature checks scripts\Build-Release.ps1 makes before an upload, taken out of the script and run by themselves.</summary>
public sealed class ReleaseSigningTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("sic-signing-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static string Script => RigExclusionTests.Repo("scripts", "Build-Release.ps1");

    private static string PowerShell => PowerShellLocator.FindPowerShell7() ?? throw new InvalidOperationException("PowerShell 7 is needed to run scripts\\Build-Release.ps1.");

    /// <summary>What <paramref name="call"/> says after the script's own functions are read, and nothing else of the script is run; null when it passes.</summary>
    private static string? Run(string call)
    {
        var start = new ProcessStartInfo(PowerShell) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var word in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command",
            "$ErrorActionPreference = 'Stop'; $tree = [Management.Automation.Language.Parser]::ParseFile('" + Script.Replace("'", "''") + "', [ref]$null, [ref]$null); "
            + "foreach ($function in $tree.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] }, $false)) { . ([scriptblock]::Create($function.Extent.Text)) }; "
            + "try { " + call + "; 'PASSED' } catch { $_.Exception.Message }" }) start.ArgumentList.Add(word);
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd().Trim();
        Assert.True(process.WaitForExit(60_000));
        Assert.Equal("", errors.GetAwaiter().GetResult().Trim());
        return output == "PASSED" ? null : output;
    }

    private string Package(string name, params (string Entry, string File)[] files)
    {
        var path = Path.Combine(_folder, name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (entry, file) in files) zip.CreateEntryFromFile(file, entry);
        return "'" + path + "'";
    }

    [Fact]
    public void AFileInThePackage_HasToBeThereOnce_AndSigned()
    {
        var unsigned = Path.Combine(_folder, "unsigned.exe");
        File.WriteAllBytes(unsigned, [0x4D, 0x5A, 0, 0]);
        // Signed by its maker, inside the file.
        var signed = PowerShell;
        var good = Package("good.nupkg", ("lib/app/cli/sic.exe", signed), ("lib/app/SicTerm.exe", unsigned));
        Assert.Null(Run("Assert-Signed '" + signed + "' 'Setup'"));
        Assert.Contains("Setup has no valid signature", Run("Assert-Signed '" + unsigned + "' 'Setup'"));
        Assert.Null(Run("Assert-PackageSigned " + good + @" 'cli\sic.exe'"));
        Assert.Contains("no valid signature", Run("Assert-PackageSigned " + good + " 'SicTerm.exe'"));
        Assert.Contains("the package is missing", Run("Assert-PackageSigned '" + Path.Combine(_folder, "none.nupkg") + "' 'SicTerm.exe'"));
        var two = Package("two.nupkg", ("lib/app/SicTerm.exe", signed), ("lib/other/SicTerm.exe", signed));
        Assert.Contains("holds 2 copies", Run("Assert-PackageSigned " + two + " 'SicTerm.exe'"));
    }

    /// <summary>The script's own line for the package, run against one that is whole and ones with a program missing.</summary>
    [Fact]
    public void AnUpload_StopsWhereThePackageLacksAProgram()
    {
        var check = Assert.Single(File.ReadAllLines(Script), line => line.TrimStart().StartsWith("foreach ($program in ", StringComparison.Ordinal)).Trim();
        string[] programs = ["SicTerm.exe", "cli/sic.exe", "SicTermStatusLine.exe", "SicExplorerCommand.dll"];
        var whole = programs.Select(program => ("lib/app/" + program, PowerShell)).ToArray();
        Assert.Null(Run("$package = " + Package("whole.nupkg", whole) + "; " + check));
        foreach (var missing in programs)
            Assert.Contains("holds 0 copies of " + missing.Replace('/', '\\'),
                Run("$package = " + Package(Path.GetFileNameWithoutExtension(missing) + ".nupkg", [.. whole.Where(file => file.Item1 != "lib/app/" + missing)]) + "; " + check));
    }

    [Fact]
    public void EveryUpload_ChecksTheSignatures_BeforeAnythingIsUploaded()
    {
        Assert.Equal((byte)'[', File.ReadAllBytes(Script)[0]);
        var lines = File.ReadAllLines(Script);
        int Index(string line) { var at = Array.IndexOf(lines, line); Assert.True(at >= 0, "Build-Release.ps1 has no line: " + line); return at; }
        // As far in as the upload's own block, so inside no other condition.
        var block = Array.FindLastIndex(lines, line => line == "    if ($Upload) {");
        var checks = new[] { "        Assert-Signed $setup \"$packageId-win-Setup.exe\"",
            @"        foreach ($program in 'SicTerm.exe', 'cli\sic.exe', 'SicTermStatusLine.exe', 'SicExplorerCommand.dll') { Assert-PackageSigned $package $program }" }.Select(Index).ToList();
        var upload = Array.FindIndex(lines, line => line.Contains("vpk upload github", StringComparison.Ordinal));
        Assert.All(checks, at => Assert.InRange(at, block, upload));
        Assert.DoesNotContain(lines[(block + 1)..checks.Max()], line => line.TrimStart().StartsWith("if ", StringComparison.Ordinal));
    }
}
