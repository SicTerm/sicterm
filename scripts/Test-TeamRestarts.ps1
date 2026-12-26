<#
Checks that real sub-agents go on as they were after SicTerm was ended and started again, with the isolated live test rig. Opt-in: nothing runs it,
it needs Claude Code or Codex signed in, and each sub-agent takes a few short turns from its plan (Claude Code three, Codex two; with -Check joined
some fifteen, and the lead two).

There are two checks, one at a time. -Check limits, below, is of what a resumed sub-agent may do. -Check joined is of whether its lead has it again: that
one is a real agent of the same kind then, and is described at the end.

The rig's driver does the work (tests\Sic.RigDriver, --restarts, RestartRun.cs) on a rig build of SicTerm with a data folder of its own. The lead is
a stand-in, so no agent runs as one. The sub-agents, Claude Code (Ask) and Codex (Auto-edit) on this PC and in a WSL2 distribution, go through the
same restarts together:

  1  Each is started, with a profile of the run's own, and answers with a word.
  2  SicTerm quits and starts again. The profiles allow everything by then, name every folder and another model. Each is resumed, and answers with a word that only
     its first conversation has the beginning of.
  3  SicTerm is ended hard. Codex's conversations are struck out of the saved layout, as if it had ended before it found them. The profiles are
     deleted. Each is resumed, and Claude Code answers once more.
  4  SicTerm quits. No conversation begins with Codex's saved first request any more: its resume has to be refused, with nothing started. Claude Code is
     resumed in a tab that is never shown, and has to exit there by itself when it is asked to.

After each start the agent's own process is asked for its command line: what it says of the permission mode, the sandbox, the model, the effort and
the folders has to be what the first start's said; Codex, which would go on with the folders of its conversation, is held to its own with two options
more. The agents' transcripts are read for the limits they worked under, before the restarts and after them.

On this PC the folders are in -Workspace, which the rig marks and clears; in the distribution in a folder of the run's in -Parent. A question whether
to trust a folder is never answered here. After the first start it waits -PromptSeconds for a person at SicTerm's window; after that, and later at
once, it ends that sub-agent's part as BLOCKED. Codex's offer of an update is passed over with Escape, for that start alone. A usage limit ends it as QUOTA. The others go on. In the end the run takes out its folders, SicTerm's
helper and the conversations its sub-agents began, by their ids; what an agent notes of them elsewhere, such as a list of prompts, is left to it.
Test-WslTeams.ps1 -Parts clean takes out what a run that was killed left in the distribution.

-Check joined starts a lead on this PC, Claude Code or Codex as -Tools names one, and a sub-agent of the same kind in each of -Places. Four times each
sub-agent is left with a reply its lead has not collected and at work on another request, and is parted from its lead: SicTerm quits (the lead is resumed
first), SicTerm is ended hard (the sub-agents first), their panes are closed and the conversations opened from Sessions, and they end and are resumed in
their panes. Each has to be joined to its lead again within 15 seconds, with its first limits and nothing typed; the reply is then collected, the open
request is interrupted, and a new one is answered. Direct is off after a restart until it is turned on, and nothing of before wakes the lead. Then each is used
by hand and is the user's until it is handed back, and the lead goes on to another conversation, which ends the team. The lead's calls are made with
sic.exe and its own pane's token, not by the agent itself.

Exit codes: 0 PASS, 1 FAIL, 2 BLOCKED, 3 QUOTA, 4 TIMEOUT, 64 a command line that could not be used.
#>
[CmdletBinding()]
param(
    [ValidateSet('limits', 'joined')] [string]$Check = 'limits',
    [ValidateSet('pc', 'wsl')] [string[]]$Places = @('pc', 'wsl'),
    # Both when left out; one with -Check joined, Claude Code when left out.
    [ValidateSet('claude', 'codex')] [string[]]$Tools = $(if ($Check -eq 'joined') { 'claude' } else { 'claude', 'codex' }),
    # The registered name of a WSL2 distribution, as wsl.exe --list has it.
    [string]$Distribution = 'Ubuntu',
    # A full path of a folder in the distribution that is there already; the home folder when left out.
    [string]$Parent,
    # The folder on this PC, made and marked by the rig (.sicterm-rig-workspace); all else in it is cleared before and after.
    [string]$Workspace = (Join-Path ([IO.Path]::GetTempPath()) 'SicTerm-RigWorkspace'),
    # Models each agent has. Both are named, since a command line that names none could not show that it is the same.
    [string]$ClaudeModel = 'sonnet',
    [Parameter(HelpMessage = 'A model Codex offers in its model list.')] [string]$CodexModel,
    [ValidateRange(0, 600)] [int]$PromptSeconds = 60,
    [ValidateRange(60, 3600)] [int]$TimeoutSeconds = 900,
    # Build the rig and the driver first, as Test-WslTeams.ps1 does.
    [switch]$Build,
    [string]$ScratchRoot = (Join-Path ([IO.Path]::GetTempPath()) 'SicTerm-RigScratch'),
    # The result, as JSON; in the scratch root when left out.
    [string]$ResultPath
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if ($Check -eq 'joined' -and @($Tools).Count -ne 1) { throw '-Check joined takes one of -Tools, which the lead is too.' }
if ($Tools -contains 'codex' -and -not $CodexModel) { throw '-CodexModel is needed: a model Codex offers in its model list.' }
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).ProviderPath
$rig = Join-Path $repo 'artifacts\SicTerm-rig'
$app = Join-Path $rig 'SicTerm.exe'
$driver = Join-Path $repo 'tests\Sic.RigDriver\bin\Release\net10.0\Sic.RigDriver.exe'
if ($Build) { & (Join-Path $PSScriptRoot 'Test-WslTeams.ps1') -BuildOnly }
foreach ($file in $app, (Join-Path $rig '.sicterm-rig'), (Join-Path $rig '.sicterm-rig-complete'), $driver) { if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw "There is no whole rig build ($file is missing). -Build makes one." } }
# The newest of its calls.
if (-not [Text.Encoding]::Latin1.GetString([IO.File]::ReadAllBytes((Join-Path $rig 'SicTerm.dll'))).Contains([Text.Encoding]::Latin1.GetString([Text.Encoding]::Unicode.GetBytes('team_cli')))) { throw "The rig build in $rig is from before this check. -Build makes a new one." }

if (-not $ResultPath) { $ResultPath = Join-Path $ScratchRoot ('team-restarts-' + [DateTime]::Now.ToString('yyyyMMdd-HHmmss') + '.json') }
$arguments = @('--app', $app, '--scratch-root', $ScratchRoot, '--restarts', '--restart-check', $Check, '--restart-places', ($Places -join ','), '--restart-tools', ($Tools -join ','), '--claude-model', $ClaudeModel, '--wsl-prompt-sec', $PromptSeconds, '--timeout-sec', $TimeoutSeconds, '--result', $ResultPath)
if ($CodexModel) { $arguments += @('--codex-model', $CodexModel) }
if ($Places -contains 'pc') { $arguments += @('--workspace', $Workspace) }
if ($Places -contains 'wsl') {
    # Neither the registry nor this list starts a distribution.
    $registered = @(Get-ChildItem 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Lxss' -ErrorAction SilentlyContinue | Get-ItemProperty | Where-Object { $_.PSObject.Properties['DistributionName'] -and $_.DistributionName -eq $Distribution })
    if (-not $registered) { throw "$Distribution is not registered with WSL." }
    if ($registered[0].Version -ne 2) { throw "$Distribution is not a WSL 2 distribution." }
    $arguments += @('--wsl', $registered[0].DistributionName)
    if ($Parent) { $arguments += @('--wsl-parent', $Parent) }
}
# The whole result is in the file; what a reader wants first is said here.
& $driver @arguments | Out-Null
$code = $LASTEXITCODE
if (-not (Test-Path -LiteralPath $ResultPath -PathType Leaf)) { exit $code }
$result = Get-Content -LiteralPath $ResultPath -Raw | ConvertFrom-Json
foreach ($step in $result.steps) { Write-Host ('{0} {1,7} ms  {2}{3}' -f $(if ($step.ok) { 'ok  ' } else { 'FAIL' }), $step.ms, $step.name, $(if ($step.detail) { ': ' + $step.detail } else { '' })) }
foreach ($member in $result.restarts.members.PSObject.Properties) { Write-Host "$($member.Name): $($member.Value.status)" }
Write-Host "$($result.status)$(if ($result.reason) { ': ' + $result.reason })"
Write-Host "Result: $ResultPath"
exit $code
