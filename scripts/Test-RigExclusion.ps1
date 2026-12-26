[CmdletBinding(DefaultParameterSetName = 'Published')]
param(
    # Before the publish: refuse to go on while SicTermTestRig is set in the environment, which MSBuild would read as the property
    # that compiles the isolated live test rig into the app.
    [Parameter(ParameterSetName = 'Environment', Mandatory)]
    [switch]$Environment,
    # After the publish: the folder to check.
    [Parameter(ParameterSetName = 'Published', Mandatory)]
    [string]$Published,
    # With -Published: the repository whose build made the publish, for the uncompressed assemblies of sic.exe and the Linux sic; this script's own by default.
    [Parameter(ParameterSetName = 'Published')]
    [string]$Repository = (Join-Path $PSScriptRoot '..')
)
<#
The release's guard against the isolated live test rig (src\Sic.App\MainWindow.Rig.cs, src\Sic.App\Rig and tests\Sic.RigDriver),
which only a build made with -p:SicTermTestRig=true carries. scripts\Build-Release.ps1 runs both checks on every release, -SkipSmoke
or not:

  -Environment         fails when $env:SicTermTestRig holds anything at all.
  -Published <folder>  fails when any Sic.RigDriver* file is anywhere in the folder, or when SicTerm.dll, SicTerm.exe, cli\sic.exe,
                       cli\linux-x64\sic or any other .dll or .exe anywhere in the folder holds a rig marker (SICTERM_TEST_RIG, --rig-pipe, --rig-workspace, .sicterm-rig-workspace, sic-rig-, MainWindow.Rig) as UTF-8 or as UTF-16LE text,
                       which is how .NET keeps its string literals. A missing file of the four fails too: the folder is not a whole
                       publish; and so does a Linux sic that its digest does not match (scripts\Test-LinuxHelper.ps1). Each sic is one
                       compressed single file, whose managed code a byte search cannot see, so the assemblies its publish bundled are
                       searched too, uncompressed, from the repository's build of Sic.Cli (linked\sic.dll and linked\Sic.Core.dll, the
                       trimmed copies the bundle holds, and the untrimmed sic.dll beside them, under src\Sic.Cli\obj\Release\net10.0\
                       win-x64 and linux-x64, with src\Sic.Core\bin\Release\net10.0\Sic.Core.dll), each required; and
                       Sic.Cli.csproj and Sic.Core.csproj must carry no rig define or rig file.

Each failure throws with what it found; success prints one line.
#>
$ErrorActionPreference = 'Stop'

$markers = @('SICTERM_TEST_RIG', '--rig-pipe', '--rig-workspace', '.sicterm-rig-workspace', 'sic-rig-', 'MainWindow.Rig')

if ($Environment) {
    $value = [Environment]::GetEnvironmentVariable('SicTermTestRig')
    if (-not [string]::IsNullOrEmpty($value)) {
        throw "SicTermTestRig is set in the environment ('$value'): MSBuild would compile the isolated live test rig into the release. Clear it (Remove-Item Env:SicTermTestRig) and build again."
    }
    'Rig exclusion: SicTermTestRig is not set.'
    return
}

if (-not (Test-Path -LiteralPath $Published -PathType Container)) { throw "Rig exclusion: the published folder does not exist: $Published" }
$Published = (Resolve-Path -LiteralPath $Published).ProviderPath

$driver = @(Get-ChildItem -LiteralPath $Published -Recurse -Force -File -Filter 'Sic.RigDriver*' -ErrorAction Stop)
if ($driver) { throw "Rig exclusion: the publish holds the test rig's driver: $($driver[0].FullName)" }

# Bytes read as Latin-1 map one to one onto characters, so an ordinal search of that text is a search of the bytes.
$latin1 = [Text.Encoding]::Latin1
$patterns = foreach ($marker in $markers) {
    [pscustomobject]@{ Marker = $marker; Encoding = 'UTF-8'; Text = $latin1.GetString([Text.Encoding]::UTF8.GetBytes($marker)) }
    [pscustomobject]@{ Marker = $marker; Encoding = 'UTF-16LE'; Text = $latin1.GetString([Text.Encoding]::Unicode.GetBytes($marker)) }
}
function Assert-NoMarker([string]$file, [string]$label, [string]$where) {
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw "Rig exclusion: $label is missing $where, so it cannot be checked: $file" }
    $text = $latin1.GetString([IO.File]::ReadAllBytes($file))
    foreach ($pattern in $patterns) {
        if ($text.IndexOf($pattern.Text, [StringComparison]::Ordinal) -ge 0) {
            throw "Rig exclusion: $label holds the rig marker '$($pattern.Marker)' ($($pattern.Encoding)). This publish was built with the isolated live test rig (-p:SicTermTestRig=true) and must never be released."
        }
    }
}
foreach ($relative in @('SicTerm.dll', 'SicTerm.exe', 'cli\sic.exe', 'cli\linux-x64\sic')) { Assert-NoMarker (Join-Path $Published $relative) $relative 'from the publish' }
# Then every other program and library in it, wherever it is: the rig's code could be carried by any of them.
$checked = @('SicTerm.dll', 'SicTerm.exe', 'cli\sic.exe') | ForEach-Object { (Join-Path $Published $_).ToLowerInvariant() }
foreach ($binary in @(Get-ChildItem -LiteralPath $Published -Recurse -Force -File -ErrorAction Stop | Where-Object { $_.Extension -in '.dll', '.exe' })) {
    if ($checked -contains $binary.FullName.ToLowerInvariant()) { continue }
    Assert-NoMarker $binary.FullName $binary.FullName.Substring($Published.TrimEnd('\').Length + 1) 'from the publish'
}
$null = & (Join-Path $PSScriptRoot 'Test-LinuxHelper.ps1') -Published $Published

# The managed code of sic.exe and the Linux sic, uncompressed: what each single-file bundle holds, and the projects it is built from.
if (-not (Test-Path -LiteralPath $Repository -PathType Container)) { throw "Rig exclusion: the repository does not exist: $Repository" }
$Repository = (Resolve-Path -LiteralPath $Repository).ProviderPath
foreach ($runtime in @('win-x64', 'linux-x64')) {
    $cliObj = Join-Path $Repository "src\Sic.Cli\obj\Release\net10.0\$runtime"
    foreach ($relative in @('linked\sic.dll', 'linked\Sic.Core.dll', 'sic.dll')) { Assert-NoMarker (Join-Path $cliObj $relative) "the $runtime sic's $relative" "from Sic.Cli's Release build" }
}
Assert-NoMarker (Join-Path $Repository 'src\Sic.Core\bin\Release\net10.0\Sic.Core.dll') 'Sic.Core.dll' "from Sic.Core's Release build"
foreach ($project in @('src\Sic.Cli\Sic.Cli.csproj', 'src\Sic.Core\Sic.Core.csproj')) {
    $path = Join-Path $Repository $project
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Rig exclusion: $project is missing from the repository: $path" }
    $text = Get-Content -LiteralPath $path -Raw
    foreach ($word in @('SICTERM_TEST_RIG', 'SicTermTestRig', 'SIC_RIG_SHARED', 'RigRules', 'MainWindow.Rig', 'Rig\')) {
        if ($text.Contains($word, [StringComparison]::Ordinal)) { throw "Rig exclusion: $project mentions '$word': sic and Sic.Core never carry the test rig." }
    }
}
"Rig exclusion: no rig driver and no rig marker in $Published, the assemblies of either sic or its projects."
