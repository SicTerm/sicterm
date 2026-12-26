<#
Checks real sub-agents in a WSL2 distribution under a lead on this PC, with the isolated live test rig. Opt-in: nothing runs it, it needs WSL2
with Claude Code or Codex signed in, it starts the distribution, and a few short turns are taken from their plans.

The rig's driver does the work (tests\Sic.RigDriver, --wsl-teams, WslTeamRun.cs) on a rig build of SicTerm with a data folder of its own. The lead
is a stand-in, so no agent runs on Windows. The parts, each of its own:

  refusals  starts that have to be refused, with nothing of them left behind. No model is asked.
  claude    a Claude Code sub-agent (Ask): a reply, a second one after a send, its command lines, its context and plan.
  bridge    the bridge ended while that sub-agent writes, then made again; and once more with a takeover and a hand-back between.
  codex     Codex Read-only the same way as claude, and then Codex Auto-edit, which writes a file. A usage limit ends it as QUOTA.
  clean     alone: takes out what a run that was killed left behind. No model is asked.

In the distribution it makes ~/sicterm-team-check-<32 digits>, or the same in -Parent, and SicTerm's helper, and takes both out again. The agents
write their own session files as they always do. A question whether to trust a folder is never answered here: it waits -PromptSeconds for a person
at SicTerm's window, and then the part ends as BLOCKED. Claude Code's trust of a folder outside a repository covers the folders in it, so one made
for this, trusted once by hand and given as -Parent, is asked about no more.

Exit codes: 0 PASS, 1 FAIL, 2 BLOCKED, 3 QUOTA, 4 TIMEOUT, 64 a command line that could not be used.
#>
[CmdletBinding()]
param(
    # The registered name of a WSL2 distribution, as wsl.exe --list has it.
    [string]$Distribution = 'Ubuntu',
    [ValidateSet('refusals', 'claude', 'bridge', 'codex', 'clean')]
    [string[]]$Parts = @('refusals', 'claude', 'bridge', 'codex'),
    # A full path of a folder in the distribution that is there already; the home folder when left out.
    [string]$Parent,
    [ValidateRange(0, 600)] [int]$PromptSeconds = 60,
    [ValidateRange(60, 3600)] [int]$TimeoutSeconds = 900,
    # Build the rig into artifacts\SicTerm-rig, and the driver, first. Nothing is restored, so the lock files stay as they are.
    [switch]$Build,
    # Build and check the build, and run nothing.
    [switch]$BuildOnly,
    [string]$ScratchRoot = (Join-Path ([IO.Path]::GetTempPath()) 'SicTerm-RigScratch'),
    # The result, as JSON; in the scratch root when left out.
    [string]$ResultPath
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).ProviderPath
$rig = Join-Path $repo 'artifacts\SicTerm-rig'
$app = Join-Path $rig 'SicTerm.exe'
$marker = Join-Path $rig '.sicterm-rig'
$complete = Join-Path $rig '.sicterm-rig-complete'
$driver = Join-Path $repo 'tests\Sic.RigDriver\bin\Release\net10.0\Sic.RigDriver.exe'

function Invoke-Build([string]$what, [string[]]$arguments) {
    Write-Host $what
    & dotnet @arguments | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "$what failed with exit code $LASTEXITCODE." }
}

if ($Build -or $BuildOnly) {
    if (Test-Path -LiteralPath $rig) {
        if (@(Get-ChildItem -LiteralPath $rig -Force).Count -gt 0 -and -not (Test-Path -LiteralPath $marker -PathType Leaf)) { throw "$rig holds files but no .sicterm-rig, so it is not a rig folder. Nothing was changed." }
        $running = @(Get-Process -Name 'SicTerm' -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($rig + '\', [StringComparison]::OrdinalIgnoreCase) })
        if ($running) { throw "A SicTerm runs from $rig (process $($running[0].Id)). Nothing was changed." }
        # First, so that a build stopped after this leaves a folder no run takes for a whole one.
        if (Test-Path -LiteralPath $complete) { Remove-Item -LiteralPath $complete -Force }
    }
    else { $null = New-Item -ItemType Directory -Path $rig }
    [IO.File]::WriteAllText($marker, "The isolated live test rig's build of SicTerm (-p:SicTermTestRig=true), made by scripts\Test-WslTeams.ps1. Never release it.`r`n")
    # The publish builds cli\sic.exe and cli\linux-x64\sic by itself, neither with the rig in it (Sic.App.csproj, PublishSicCli).
    Invoke-Build "dotnet publish Sic.App -p:SicTermTestRig=true -> $rig" @('publish', (Join-Path $repo 'src\Sic.App\Sic.App.csproj'), '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '--no-restore', '-o', $rig, '-p:SicTermTestRig=true', '-p:SkipTerminalBuild=true', '-nologo', '-v', 'q')
    Invoke-Build 'dotnet build Sic.RigDriver' @('build', (Join-Path $repo 'tests\Sic.RigDriver\Sic.RigDriver.csproj'), '-c', 'Release', '--no-restore', '-nologo', '-v', 'q')
    & (Join-Path $PSScriptRoot 'Test-LinuxHelper.ps1') -Published $rig | Out-Host
    [IO.File]::WriteAllText($complete, "Completed $([DateTimeOffset]::Now.ToString('O')) by scripts\Test-WslTeams.ps1.`r`n")
}
foreach ($file in $app, $marker, $complete, $driver) { if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw "There is no whole rig build ($file is missing). -Build makes one." } }
& (Join-Path $PSScriptRoot 'Test-LinuxHelper.ps1') -Published $rig | Out-Host
# The newest of its calls: a rig without it may take out briefs that other instances of SicTerm still need.
if (-not [Text.Encoding]::Latin1.GetString([IO.File]::ReadAllBytes((Join-Path $rig 'SicTerm.dll'))).Contains([Text.Encoding]::Latin1.GetString([Text.Encoding]::Unicode.GetBytes('exit_pane')))) { throw "The rig build in $rig is from before this check. -Build makes a new one." }
if ($BuildOnly) { return }

# Neither the registry nor this list starts a distribution.
$registered = @(Get-ChildItem 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Lxss' -ErrorAction SilentlyContinue | Get-ItemProperty | Where-Object { $_.PSObject.Properties['DistributionName'] -and $_.DistributionName -eq $Distribution })
if (-not $registered) { throw "$Distribution is not registered with WSL." }
if ($registered[0].Version -ne 2) { throw "$Distribution is not a WSL 2 distribution." }

if (-not $ResultPath) { $ResultPath = Join-Path $ScratchRoot ('wsl-teams-' + [DateTime]::Now.ToString('yyyyMMdd-HHmmss') + '.json') }
$arguments = @('--app', $app, '--scratch-root', $ScratchRoot, '--wsl-teams', $registered[0].DistributionName, '--wsl-parts', ($Parts -join ','), '--wsl-prompt-sec', $PromptSeconds, '--timeout-sec', $TimeoutSeconds, '--result', $ResultPath)
if ($Parent) { $arguments += @('--wsl-parent', $Parent) }
# The whole result is in the file; what a reader wants first is said here.
& $driver @arguments | Out-Null
$code = $LASTEXITCODE
if (-not (Test-Path -LiteralPath $ResultPath -PathType Leaf)) { exit $code }
$result = Get-Content -LiteralPath $ResultPath -Raw | ConvertFrom-Json
foreach ($step in $result.steps) { Write-Host ('{0} {1,7} ms  {2}{3}' -f $(if ($step.ok) { 'ok  ' } else { 'FAIL' }), $step.ms, $step.name, $(if ($step.detail) { ': ' + $step.detail } else { '' })) }
foreach ($part in $result.wsl.parts.PSObject.Properties) { Write-Host "$($part.Name): $($part.Value)" }
Write-Host "$($result.status)$(if ($result.reason) { ': ' + $result.reason })"
Write-Host "Result: $ResultPath"
exit $code
