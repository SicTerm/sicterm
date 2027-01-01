#Requires -Version 7.2
[CmdletBinding()]
param(
    # The lead agents to run, any of claude, codex, agy and opencode; all four by default. A comma-separated string works too.
    [string[]]$Leads = @('claude', 'codex', 'agy', 'opencode'),
    # The follower agents each lead starts, any of claude, codex, agy, opencode and grok; all five by default. Each runs as
    # its matrix profile (claude-auto, codex-auto, agy-auto, opencode-auto, grok-auto).
    [string[]]$Followers = @('claude', 'codex', 'agy', 'opencode', 'grok'),
    # Only the driver's zero-cost self-test (a shell pane, the allowlist gate, a clean teardown): no agent, no model credits.
    [switch]$SelfTest,
    # Writes and checks every selected scenario (Sic.RigDriver --validate-scenario, the same Scenario.Load a run uses), starting nothing.
    [switch]$DryRun,
    # Publishes the rig build again even when one is there. Without it, whatever is missing is built, unless -NoBuild.
    [switch]$BuildRig,
    # Builds nothing: fails when the rig build or the driver is missing.
    [switch]$NoBuild,
    # Where the rig build of SicTerm is published: never a release or day-to-day copy, nor SicTerm's own data folders.
    [string]$RigDir,
    # Where the driver makes each run's scratch folder: outside the repository and SicTerm's own folders.
    [string]$ScratchRoot = (Join-Path $env:TEMP 'SicTerm-RigScratch'),
    # Where the scenarios, the driver's results and the summaries go; a new timestamped folder under artifacts\rig-runs by default.
    [string]$OutputDir,
    # Each pair's wall clock, in seconds (the driver's --timeout-sec, 10 to 7200).
    [int]$TimeoutSec = 300,
    # Seconds between two pairs, for the last one's processes to go and the agents' services to breathe.
    [int]$PauseBetweenSec = 2,
    # Seconds a lead's pane is given to start before its prompt is typed (the scenario's sleep step, 1 to 120).
    [ValidateRange(1, 120)]
    [int]$LeadStartSec = 20,
    # After a pair ends QUOTA (a sub-agent stopped at its usage limit), the follower's later pairs are skipped rather than run.
    [switch]$StopOnQuota,
    # Keeps a run's scratch folder when the pair does not pass (the driver's --keep-scratch-on-failure); removed otherwise.
    [switch]$KeepScratchOnFailure,
    # The one folder every live pair's panes open in (the driver's --workspace), reused so an agent asks to trust it once; data
    # and temp stay each run's own. %TEMP%\SicTerm-RigWorkspace by default for a live run; with -SelfTest only when given, and
    # never used by -DryRun (checked when given). The driver marks it (.sicterm-rig-workspace) and clears all else in it before
    # and after each pair; it refuses a folder that holds files but no marker.
    [string]$WorkspaceDir
)
<#
The SicTeams live matrix (Gate 2, phase 3): every selected lead (claude, codex, agy, opencode) asked to start every selected
follower (claude, codex, agy, opencode, grok) as a sub-agent, one pair at a time, each in the isolated live test rig
(tests\Sic.RigDriver driving a -p:SicTermTestRig=true build of SicTerm on a scratch folder of its own).

The rig build:
  -RigDir (artifacts\SicTerm-rig by default) holds SicTerm published with -p:SicTermTestRig=true on the dotnet publish command line
  only (never in the environment: scripts\Test-RigExclusion.ps1 -Environment is checked first), and cli\sic.exe published again on
  its own without it, so sic.exe is a normal build. Refused when -RigDir is, holds or lies in artifacts\SicTerm, artifacts\SicTerm-next,
  any artifacts\release* folder, %LOCALAPPDATA%\SuperIntelligentChat, \CommandCentral or \SicTerm, or ~\.gemini; and emptied before a
  publish only when it is a folder this script made (it holds .sicterm-rig) or is empty. A rig build is reused only when it holds
  .sicterm-rig-complete, removed before a build starts and written once the app, the clean sic.exe and the driver have all built,
  so an interrupted build is never reused (-NoBuild refuses one). Every folder is checked before anything changes: a plain drive
  path, long names, no junction or link anywhere on the way (Resolve-SafePath). The tracked packages.lock.json files are
  put back as they were whenever a build changed them. tests\Sic.RigDriver is built with dotnet build -c Release --no-restore.

Each pair:
  A scenario (scenarios\<lead>-to-<follower>.json): teams on, the follower's profile alone allowed, the first spawn answered Allow
  at the auto ceiling, the twelve delegation tools allowlisted; open the lead with Direct on, wait -LeadStartSec, type one prompt
  asking it to spawn the follower with a task whose answer is PONG-<nonce>, wait for the sub-agent's pane and for its Team Comms
  Reply holding the token, close the lead. The driver's result goes to results\<lead>-to-<follower>.json, its console to logs\.
  Outcomes: PASS (exit 0), FAIL (1), BLOCKED (2), QUOTA (3), TIMEOUT (4), ERROR (64 or anything unexpected), SKIPPED (not run:
  an agy lead whose Antigravity plugin does not start <RigDir>\cli\sic.exe with mcp --plugin, never changed here; or with
  -StopOnQuota, a follower that already hit its usage limit). -DryRun marks each pair VALID or ERROR.
  Every live pair's panes open in -WorkspaceDir, one dedicated folder reused from pair to pair, so Claude Code and Codex ask to
  trust it once rather than for every run; it is refused when it is, holds or lies in any folder above, the repository, -RigDir,
  -ScratchRoot or -OutputDir, or is the user profile, %LOCALAPPDATA% or the system temp folder itself (or above one). The driver
  holds it for one run at a time; with -KeepScratchOnFailure, a failed pair's workspace files are copied into its kept run folder
  (workspace-retained, named in the pair's entry) before the next pair clears the workspace; when they cannot be, the entry says
  why (workspace_retention_error), the workspace is left as it is, and every later pair is skipped. Folders are compared by drive
  letter and by volume device. A rig build or driver made before -WorkspaceDir existed is rebuilt (or refused with -NoBuild).

The summary, rewritten after every pair: matrix-summary.json and matrix-summary.md (the lead x follower grid and every pair that
did not pass), the grid also printed. Exit code 0 when every pair run passed (and at least one ran), -DryRun found every scenario
valid, or -SelfTest passed; 1 otherwise.

Never run from inside a release: Build-Release.ps1 refuses any publish that carries the rig.
#>
$ErrorActionPreference = 'Stop'
# A native program's exit code is read here, never thrown on (a profile may turn this on): the driver's 1 to 4 and 64 are outcomes.
$PSNativeCommandUseErrorActionPreference = $false
Set-StrictMode -Version 3.0

$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).ProviderPath
$started = [DateTimeOffset]::Now

# ---- the matrix ----

$allowedLeads = @('claude', 'codex', 'agy', 'opencode')
$followerProfiles = [ordered]@{
    claude = 'claude-auto'; codex = 'codex-auto'; agy = 'agy-auto'; opencode = 'opencode-auto'; grok = 'grok-auto'
}
# Every delegation tool, named one by one (RigRules.DelegationTools): the gated ones (RigRules.GatedTools: checkpoint, close,
# end_turn, ls, read, send, spawn, tasks, wait) and search, show and limits, which sic.exe answers by itself and an enforceable allowlist must name.
$toolAllowlist = @('ls', 'spawn', 'send', 'wait', 'read', 'close', 'end_turn', 'tasks', 'checkpoint', 'search', 'show', 'limits')
$statusOrder = @('PASS', 'FAIL', 'BLOCKED', 'QUOTA', 'TIMEOUT', 'ERROR', 'SKIPPED', 'VALID')

# Whether $value is one of $set, compared ordinally (case aside with -IgnoreCase): never PowerShell's culture-aware -in, -contains or
# -eq, which call a string with a NUL or soft hyphen in it equal to one without.
function Test-OneOf([string]$value, [string[]]$set, [switch]$IgnoreCase) {
    $comparison = if ($IgnoreCase) { [StringComparison]::OrdinalIgnoreCase } else { [StringComparison]::Ordinal }
    foreach ($item in $set) { if ([string]::Equals($value, $item, $comparison)) { return $true } }
    $false
}

function Select-Names([string[]]$given, [string[]]$allowed, [string]$what) {
    $names = @($given | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim().ToLowerInvariant() } | Where-Object { $_ })
    if ($names.Count -eq 0) { throw "Run-TeamMatrix: -$what names nothing." }
    $unknown = @($names | Where-Object { -not (Test-OneOf $_ $allowed) })
    if ($unknown.Count -gt 0) { throw "Run-TeamMatrix: -$what names $($unknown -join ', '), which is not one of $($allowed -join ', ')." }
    # In the matrix's own order, each once.
    @($allowed | Where-Object { Test-OneOf $_ $names })
}

if ($SelfTest -and $DryRun) { throw 'Run-TeamMatrix: give -SelfTest or -DryRun, not both.' }
if ($BuildRig -and $NoBuild) { throw 'Run-TeamMatrix: give -BuildRig or -NoBuild, not both.' }
$Leads = Select-Names $Leads $allowedLeads 'Leads'
$Followers = Select-Names $Followers @($followerProfiles.Keys) 'Followers'
if ($TimeoutSec -lt 10 -or $TimeoutSec -gt 7200) {
    $clamped = [Math]::Clamp($TimeoutSec, 10, 7200)
    Write-Warning "-TimeoutSec $TimeoutSec is outside the driver's 10 to 7200 seconds; $clamped is used."
    $TimeoutSec = $clamped
}
if ($PauseBetweenSec -lt 0) { $PauseBetweenSec = 0 }
if (-not $SelfTest -and $LeadStartSec -ge $TimeoutSec) { throw "Run-TeamMatrix: -LeadStartSec ($LeadStartSec) leaves no time in -TimeoutSec ($TimeoutSec)." }
$mode = if ($SelfTest) { 'self-test' } elseif ($DryRun) { 'dry-run' } else { 'live' }

# ---- the folders, checked before anything is made or removed ----

<#
A folder the run uses, as Windows will read it: a plain drive path (no \\?\ or \\.\ device prefix, no UNC share, no alternate data
stream, no wildcard, no name ending in a dot or space), made full, with each part that exists replaced by its name on disk (case
as the disk has it; a part that exists under another name, such as the 8.3 short name SUPERI~1, is refused), and no junction, symbolic link or other
reparse point at any part that exists, from the drive's root down. Only then are two folders compared by their text. Run again
right before anything is removed or made, so a link put in the way after the first check is still refused.
#>
# Each drive a folder of the run is on, once checked: a fixed local volume, never a subst drive or a mapped network share.
$checkedDrives = @{}

# What a drive letter names (QueryDosDevice): \Device\HarddiskVolume3 for a volume, \??\C:\folder for a subst drive.
function Get-DosDevice([string]$drive) {
    if (-not ('SicTermRig.DosDevice' -as [type])) {
        Add-Type -Namespace SicTermRig -Name DosDevice -MemberDefinition '[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern uint QueryDosDeviceW(string device, char[] buffer, uint size);'
    }
    $buffer = [char[]]::new(1024)
    $length = [SicTermRig.DosDevice]::QueryDosDeviceW($drive, $buffer, [uint32]$buffer.Length)
    if ($length -eq 0) { return $null }
    ([string]::new($buffer, 0, [int]$length)).Split([char]0)[0]
}

# Refuses a drive that is not a fixed local volume of its own: a path on a subst drive or a mapped share names another folder than
# its text does, and would slip past every comparison with a protected folder.
function Assert-LocalDrive([string]$drive, [string]$what, [string]$given) {
    if ($checkedDrives.ContainsKey($drive)) { return }
    $type = try { ([IO.DriveInfo]::new($drive)).DriveType } catch { [IO.DriveType]::Unknown }
    if ($type -ne [IO.DriveType]::Fixed) { throw "Run-TeamMatrix: $what ($given) is on $drive, which is not a fixed local drive ($type); give a folder on one." }
    $device = Get-DosDevice $drive
    if (-not $device -or -not $device.StartsWith('\Device\', [StringComparison]::OrdinalIgnoreCase)) {
        throw "Run-TeamMatrix: $what ($given) is on $drive, a drive substituted for a folder ($device); give the folder's own path."
    }
    $checkedDrives[$drive] = $device
}

function Resolve-SafePath([string]$path, [string]$what) {
    if ([string]::IsNullOrWhiteSpace($path)) { throw "Run-TeamMatrix: $what is empty." }
    # The path exactly as given, never trimmed first: a space or dot at its end is refused, not quietly dropped.
    $given = $path
    if (-not [string]::Equals($given, $given.Trim(), [StringComparison]::Ordinal)) { throw "Run-TeamMatrix: $what ('$given') starts or ends with white space." }
    if ([Management.Automation.WildcardPattern]::ContainsWildcardCharacters($given) -or $given.IndexOfAny([char[]]'*?[]') -ge 0) {
        throw "Run-TeamMatrix: $what ($given) holds a wildcard character (* ? [ ])."
    }
    if ($given -match '^[\\/]{2}' -or $given.StartsWith('\??\', [StringComparison]::Ordinal)) { throw "Run-TeamMatrix: $what ($given) is a device, extended-length or UNC path; give a plain drive path." }
    if ($given.Contains('::', [StringComparison]::Ordinal)) { throw "Run-TeamMatrix: $what ($given) names a provider; give a plain drive path." }
    foreach ($character in $given.ToCharArray()) {
        if ([int]$character -lt 0x20 -or [int]$character -eq 0xAD) { throw "Run-TeamMatrix: $what holds a NUL, control character or soft hyphen." }
    }
    # A drive-qualified path is a full one (C:\...), checked before PowerShell resolves anything: never C:folder (relative to that
    # drive's current folder) nor a PowerShell drive (Temp:\, Env:), which the provider would map somewhere else.
    if ($given.Contains(':') -and $given -notmatch '^[A-Za-z]:[\\/]') { throw "Run-TeamMatrix: $what ($given) is not a plain drive path; give one such as C:\folder, or a path relative to the current folder." }
    foreach ($part in ($given -split '[\\/]')) {
        if ($part.Length -eq 0 -or [string]::Equals($part, '.', [StringComparison]::Ordinal) -or [string]::Equals($part, '..', [StringComparison]::Ordinal)) { continue }
        if ($part.EndsWith('.', [StringComparison]::Ordinal) -or $part.EndsWith(' ', [StringComparison]::Ordinal)) { throw "Run-TeamMatrix: $what ('$given') has a part ending in a dot or space ('$part'), which Windows drops." }
        if ($part.IndexOfAny([char[]]'"<>|') -ge 0 -or $part.IndexOf([char]0) -ge 0) { throw "Run-TeamMatrix: $what ($given) holds a character no folder name has ('$part')." }
    }
    $full = [IO.Path]::TrimEndingDirectorySeparator($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($given))
    if ($full -notmatch '^[A-Za-z]:\\') { throw "Run-TeamMatrix: $what ($given) is not on a drive: $full" }
    if ($full.Substring(2).Contains(':')) { throw "Run-TeamMatrix: $what ($given) names an alternate data stream." }
    Assert-LocalDrive $full.Substring(0, 2).ToUpperInvariant() $what $given
    $current = $full.Substring(0, 3).ToUpperInvariant()
    $exists = $true
    foreach ($part in @($full.Substring(3) -split '\\' | Where-Object { $_ })) {
        if ($exists) {
            # The entry as the disk names it. A search by name matches the long name alone, case aside.
            $found = @([IO.Directory]::EnumerateFileSystemEntries($current, $part))
            if ($found.Count -eq 1) {
                $current = $found[0]
                if (([IO.File]::GetAttributes($current) -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                    throw "Run-TeamMatrix: $what ($full) is at or under a junction or link: $current"
                }
                if (-not [IO.Directory]::Exists($current)) { throw "Run-TeamMatrix: $what ($full) runs through a file, not a folder: $current" }
                continue
            }
            if ($found.Count -gt 1) { throw "Run-TeamMatrix: $what ($full) is ambiguous at '$part'." }
            # There, yet not found by its name: another name for it, such as an 8.3 short name, which a comparison of text would miss.
            $alias = Join-Path $current $part
            if ([IO.Directory]::Exists($alias) -or [IO.File]::Exists($alias)) { throw "Run-TeamMatrix: $what ($full) names $part by another name than its own (an 8.3 short name?); give the full long path." }
            $exists = $false
        }
        $current = Join-Path $current $part
    }
    $current
}

# A resolved folder as its drive letter names it and as its volume's device does (\Device\HarddiskVolume3\folder), so the same
# volume under a second drive letter cannot slip past a comparison. A drive form never matches a device form as text.
function Get-PathForms([string]$path) {
    $forms = @($path)
    if ($path -match '^[A-Za-z]:') {
        $drive = $path.Substring(0, 2).ToUpperInvariant()
        $device = if ($checkedDrives.ContainsKey($drive)) { $checkedDrives[$drive] } else { Get-DosDevice $drive }
        if ($device) { $forms += $device.TrimEnd('\') + $path.Substring(2) }
    }
    $forms
}

# Whether $path is $root or lies inside it, in any of their forms.
function Test-Inside([string]$root, [string]$path) {
    foreach ($rootForm in Get-PathForms $root) {
        foreach ($pathForm in Get-PathForms $path) {
            if (($pathForm.TrimEnd('\') + '\').StartsWith($rootForm.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) { return $true }
        }
    }
    $false
}

# Whether one folder is the other, lies inside it or holds it.
function Test-Overlap([string]$a, [string]$b) { (Test-Inside $a $b) -or (Test-Inside $b $a) }

if (-not $env:LOCALAPPDATA) { throw 'Run-TeamMatrix: LOCALAPPDATA is not set, so SicTerm''s own data folders cannot be kept out of the run.' }
if (-not $env:USERPROFILE) { throw 'Run-TeamMatrix: USERPROFILE is not set, so Antigravity''s plugin folder cannot be kept out of the run.' }
$repo = Resolve-SafePath $repo 'The repository'
$artifacts = Join-Path $repo 'artifacts'
# Never written, emptied or run in: the copies SicTerm runs and releases from, SicTerm's data folders (RigRules.ProtectedFolders
# and the newer name), and Antigravity's config, which holds the installed sicterm plugin. Any child of artifacts whose name starts
# with release is protected too, existing or not (Assert-Unprotected).
$protected = @(@(
    (Join-Path $artifacts 'SicTerm'), (Join-Path $artifacts 'SicTerm-next'),
    (Join-Path $env:LOCALAPPDATA 'SuperIntelligentChat'), (Join-Path $env:LOCALAPPDATA 'CommandCentral'), (Join-Path $env:LOCALAPPDATA 'SicTerm'),
    (Join-Path $env:USERPROFILE '.gemini')
) | ForEach-Object { Resolve-SafePath $_ 'A protected folder' })
if (Test-Path -LiteralPath $artifacts -PathType Container) {
    $protected += @(Get-ChildItem -LiteralPath $artifacts -Directory -Force -Filter 'release*' | ForEach-Object { Resolve-SafePath $_.FullName 'A release folder' })
}

function Assert-Unprotected([string]$path, [string]$what) {
    foreach ($folder in $protected) {
        if (Test-Overlap $path $folder) { throw "Run-TeamMatrix: $what ($path) is, holds or lies in $folder, which the rig never touches." }
    }
    # artifacts\release* by name, whether or not such a folder exists yet, under either form of each.
    foreach ($artifactsForm in Get-PathForms $artifacts) {
        $inside = $artifactsForm.TrimEnd('\') + '\'
        foreach ($pathForm in Get-PathForms $path) {
            if ($pathForm.StartsWith($inside, [StringComparison]::OrdinalIgnoreCase) -and $pathForm.Substring($inside.Length).StartsWith('release', [StringComparison]::OrdinalIgnoreCase)) {
                throw "Run-TeamMatrix: $what ($path) lies in an artifacts\release* folder, which the rig never touches."
            }
        }
    }
}

# Each folder the run writes: safe, unprotected and apart from the others. Called at the start and again before any change.
function Assert-RunFolders {
    $script:RigDir = Resolve-SafePath $RigDir '-RigDir'
    Assert-Unprotected $RigDir '-RigDir'
    if ((Test-Overlap $RigDir $repo) -and -not $RigDir.StartsWith($artifacts.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw "Run-TeamMatrix: -RigDir ($RigDir) is in the repository but not under $artifacts."
    }
    $script:ScratchRoot = Resolve-SafePath $ScratchRoot '-ScratchRoot'
    Assert-Unprotected $ScratchRoot '-ScratchRoot'
    if (Test-Overlap $ScratchRoot $repo) { throw "Run-TeamMatrix: -ScratchRoot ($ScratchRoot) must lie outside the repository ($repo)." }
    if (Test-Overlap $ScratchRoot $RigDir) { throw "Run-TeamMatrix: -ScratchRoot ($ScratchRoot) overlaps -RigDir ($RigDir)." }
    if ([string]::Equals($ScratchRoot, (Resolve-SafePath $env:USERPROFILE 'USERPROFILE'), [StringComparison]::OrdinalIgnoreCase)) { throw 'Run-TeamMatrix: -ScratchRoot must not be the user profile itself.' }
    $script:OutputDir = Resolve-SafePath $OutputDir '-OutputDir'
    Assert-Unprotected $OutputDir '-OutputDir'
    if (Test-Overlap $OutputDir $RigDir) { throw "Run-TeamMatrix: -OutputDir ($OutputDir) overlaps -RigDir ($RigDir), which a build empties." }
    if (Test-Overlap $OutputDir $ScratchRoot) { throw "Run-TeamMatrix: -OutputDir ($OutputDir) overlaps -ScratchRoot ($ScratchRoot), whose run folders are removed." }
    if ($WorkspaceDir) { Assert-WorkspaceDir }
}

# The shared workspace: a dedicated folder, apart from every other folder of the run, never a root the user or system keeps. The
# driver checks it again (and its marker) and SicTerm's rig build once more.
function Assert-WorkspaceDir {
    $script:WorkspaceDir = Resolve-SafePath $WorkspaceDir '-WorkspaceDir'
    Assert-Unprotected $WorkspaceDir '-WorkspaceDir'
    if ($WorkspaceDir.Length -le 3) { throw "Run-TeamMatrix: -WorkspaceDir ($WorkspaceDir) is a drive's root; give a dedicated folder." }
    foreach ($other in @(@('the repository', $repo), @('-RigDir', $RigDir), @('-ScratchRoot', $ScratchRoot), @('-OutputDir', $OutputDir))) {
        if (Test-Overlap $WorkspaceDir $other[1]) { throw "Run-TeamMatrix: -WorkspaceDir ($WorkspaceDir) overlaps $($other[0]) ($($other[1]))." }
    }
    foreach ($root in @(@('the user profile', $env:USERPROFILE), @('%LOCALAPPDATA%', $env:LOCALAPPDATA), @('the system temp folder', $env:TEMP), @('the system temp folder', $env:TMP), @('the system temp folder', [IO.Path]::GetTempPath()))) {
        if (-not $root[1]) { continue }
        # Made full first (which spells out an 8.3 name), then resolved strictly: a root that does not resolve safely refuses the
        # workspace rather than being compared by its text.
        $form = Resolve-SafePath ([IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($root[1]))) $root[0]
        # The folder itself or above it: a dedicated folder inside one of them is fine.
        if (Test-Inside $WorkspaceDir $form) {
            throw "Run-TeamMatrix: -WorkspaceDir ($WorkspaceDir) is $($root[0]) ($form) or above it; give a dedicated folder inside it, such as $(Join-Path $form 'SicTerm-RigWorkspace')."
        }
    }
}

if (-not $RigDir) { $RigDir = Join-Path $artifacts 'SicTerm-rig' }
if (-not $OutputDir) { $OutputDir = Join-Path $artifacts ('rig-runs\' + $started.ToString('yyyyMMdd-HHmmss')) }
if (-not $WorkspaceDir -and $mode -eq 'live') { $WorkspaceDir = Join-Path $env:TEMP 'SicTerm-RigWorkspace' }
Assert-RunFolders
if ((Test-Path -LiteralPath $OutputDir) -and @(Get-ChildItem -LiteralPath $OutputDir -Force).Count -gt 0) {
    throw "Run-TeamMatrix: -OutputDir ($OutputDir) exists and is not empty; name a new folder so runs never mix."
}

# The rig is never compiled into anything by way of the environment: the property goes on the rig publish's command line alone.
& (Join-Path $PSScriptRoot 'Test-RigExclusion.ps1') -Environment | Out-Null

$app = Join-Path $RigDir 'SicTerm.exe'
$cli = Join-Path $RigDir 'cli\sic.exe'
# .sicterm-rig: this script made the folder (so a build may empty it). .sicterm-rig-complete: the last build of it finished, the app,
# the clean sic.exe and the driver all built; removed before any build starts, so an interrupted build is never taken as a rig.
$rigMarkerFile = Join-Path $RigDir '.sicterm-rig'
$rigCompleteFile = Join-Path $RigDir '.sicterm-rig-complete'
$driverProject = Join-Path $repo 'tests\Sic.RigDriver\Sic.RigDriver.csproj'
$driver = Join-Path $repo 'tests\Sic.RigDriver\bin\Release\net10.0\Sic.RigDriver.exe'

# ---- building ----

function Get-ProcessPath($process) { try { $process.Path } catch { $null } }

# Whether SicTerm.exe or cli\sic.exe in the folder is open elsewhere (as scripts\Publish-App.ps1 checks), or a SicTerm runs from it.
function Test-RunningFrom([string]$folder) {
    foreach ($name in 'SicTerm.exe', 'cli\sic.exe') {
        $file = Join-Path $folder $name
        if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { continue }
        try { [IO.File]::Open($file, 'Open', 'ReadWrite', 'None').Dispose() }
        catch [IO.IOException], [UnauthorizedAccessException] { return $true }
    }
    @(Get-Process SicTerm -ErrorAction SilentlyContinue | Where-Object {
        $path = Get-ProcessPath $_
        $path -and [string]::Equals([IO.Path]::GetDirectoryName($path).TrimEnd('\'), $folder.TrimEnd('\'), [StringComparison]::OrdinalIgnoreCase)
    }).Count -gt 0
}

# Whether the file holds the text as .NET keeps a string literal (UTF-16LE).
function Test-HoldsText([string]$file, [string]$text) {
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { return $false }
    $latin1 = [Text.Encoding]::Latin1
    $latin1.GetString([IO.File]::ReadAllBytes($file)).Contains($latin1.GetString([Text.Encoding]::Unicode.GetBytes($text)), [StringComparison]::Ordinal)
}

# Whether SicTerm.dll carries the rig (the --rig-pipe option's text): a rig build, not a release copy.
function Test-RigBuild { Test-HoldsText (Join-Path $RigDir 'SicTerm.dll') '--rig-pipe' }

# Whether the rig build and the driver both know the shared workspace (--rig-workspace): neither was built before -WorkspaceDir existed.
function Test-RigWorkspaceSupport([string]$which) {
    switch ($which) {
        'app' { Test-HoldsText (Join-Path $RigDir 'SicTerm.dll') '--rig-workspace' }
        'driver' { Test-HoldsText ([IO.Path]::ChangeExtension($driver, '.dll')) '--rig-workspace' }
    }
}

function Invoke-Native([string]$what, [scriptblock]$command) {
    Write-Host "Run-TeamMatrix: $what"
    & $command | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Run-TeamMatrix: $what failed (exit code $LASTEXITCODE)." }
}

function Build-RigApp {
    # Checked again right before anything is removed: no link put in the way since the start, nothing protected.
    Assert-RunFolders
    if (Test-RunningFrom $RigDir) { throw "Run-TeamMatrix: a SicTerm is running from $RigDir (or its files are in use). Nothing was removed." }
    if (Test-Path -LiteralPath $RigDir) {
        $empty = @(Get-ChildItem -LiteralPath $RigDir -Force).Count -eq 0
        if (-not $empty -and -not (Test-Path -LiteralPath $rigMarkerFile -PathType Leaf)) {
            throw "Run-TeamMatrix: $RigDir holds files but no .sicterm-rig, so it is not a rig folder this script made. Nothing was removed; name another -RigDir or empty it yourself."
        }
        # Before anything in it is touched, the marker included: no junction or link anywhere in the tree.
        Assert-NoLinksInRig
        # Then first of all, so a build stopped anywhere after this leaves a folder that is never reused as a rig.
        if (Test-Path -LiteralPath $rigCompleteFile) { Remove-Item -LiteralPath $rigCompleteFile -Force }
        Remove-Item -LiteralPath $RigDir -Recurse -Force
    }
    $null = New-Item -ItemType Directory -Path $RigDir
    [IO.File]::WriteAllText($rigMarkerFile, "The isolated live test rig's build of SicTerm (-p:SicTermTestRig=true), made by scripts\Run-TeamMatrix.ps1. Never release it.`r`n")
    # The terminal page, as Publish-App.ps1 builds it: when missing or older than any file in src\terminal.
    $terminalSource = Join-Path $repo 'src\terminal'
    $terminalBundle = Join-Path $repo 'src\Sic.App\Assets\terminal\terminal.js'
    $terminalSources = @(Get-ChildItem -LiteralPath $terminalSource -File) + @(Get-ChildItem -LiteralPath (Join-Path $terminalSource 'fonts') -File)
    $bundleStale = -not (Test-Path -LiteralPath $terminalBundle) -or
        @($terminalSources | Where-Object { $_.LastWriteTimeUtc -gt (Get-Item -LiteralPath $terminalBundle).LastWriteTimeUtc }).Count -gt 0
    if ($bundleStale) {
        if (-not (Test-Path -LiteralPath (Join-Path $terminalSource 'node_modules'))) { Invoke-Native 'npm ci (terminal page)' { npm ci --prefix $terminalSource } }
        Invoke-Native 'npm run build (terminal page)' { npm run build --prefix $terminalSource }
    }
    $version = ([xml](Get-Content -LiteralPath (Join-Path $repo 'src\Sic.App\Sic.App.csproj') -Raw)).SelectSingleNode('/Project/PropertyGroup/Version').InnerText
    # The one place the rig is switched on: this command line. Sic.App.csproj stops the property at the app (its project references
    # and PublishSicCli remove it), and cli\ is published once more on its own below besides.
    Invoke-Native "dotnet publish Sic.App -p:SicTermTestRig=true -> $RigDir" {
        dotnet publish (Join-Path $repo 'src\Sic.App\Sic.App.csproj') -c Release -r win-x64 --self-contained true -o $RigDir -p:SicTermTestRig=true -nologo
    }
    # sic.exe published again on its own, without SicTermTestRig, into a cli\ emptied first: a normal sic.exe, as a release has.
    $cliDir = Join-Path $RigDir 'cli'
    if (Test-Path -LiteralPath $cliDir) { Remove-Item -LiteralPath $cliDir -Recurse -Force }
    Invoke-Native "dotnet publish Sic.Cli -> $cliDir" {
        dotnet publish (Join-Path $repo 'src\Sic.Cli\Sic.Cli.csproj') -c Release -o $cliDir "-p:Version=$version" --no-restore -nologo
    }
    if (-not (Test-Path -LiteralPath $app -PathType Leaf)) { throw "Run-TeamMatrix: the rig publish has no SicTerm.exe: $app" }
    if (-not (Test-Path -LiteralPath $cli -PathType Leaf)) { throw "Run-TeamMatrix: the rig publish has no cli\sic.exe: $cli" }
    if (-not (Test-RigBuild)) { throw "Run-TeamMatrix: the publish in $RigDir does not carry the rig (no --rig-pipe in SicTerm.dll)." }
}

function Build-Driver {
    # The driver has no package, so --no-restore holds once it has been restored at all; a fresh clone restores it once.
    $assets = Join-Path $repo 'tests\Sic.RigDriver\obj\project.assets.json'
    $restore = @(if (Test-Path -LiteralPath $assets) { '--no-restore' })
    Invoke-Native 'dotnet build Sic.RigDriver -c Release' { dotnet build $driverProject -c Release @restore -nologo }
    if (-not (Test-Path -LiteralPath $driver -PathType Leaf)) { throw "Run-TeamMatrix: the driver build has no $driver" }
}

# A rig build is reused only when this script made the folder (.sicterm-rig) and its last build finished whole
# (.sicterm-rig-complete), with SicTerm.exe and cli\sic.exe in it.
function Test-RigComplete {
    (Test-Path -LiteralPath $rigMarkerFile -PathType Leaf) -and (Test-Path -LiteralPath $rigCompleteFile -PathType Leaf) -and
        (Test-Path -LiteralPath $app -PathType Leaf) -and (Test-Path -LiteralPath $cli -PathType Leaf)
}

# The rig folder's whole tree, checked before it is reused, emptied or its markers touched: a rig build never holds a junction or
# link, so one there (under cli\, say, to send sic.exe's lookup elsewhere) was put there, and the run stops rather than follow it.
# PowerShell's recursion lists a link without going through it.
function Assert-NoLinksInRig {
    if (-not (Test-Path -LiteralPath $RigDir)) { return }
    if (([IO.File]::GetAttributes($RigDir) -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw "Run-TeamMatrix: $RigDir is itself a junction or link. Nothing was changed." }
    $links = @(Get-ChildItem -LiteralPath $RigDir -Recurse -Force -ErrorAction Stop | Where-Object { ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 })
    if ($links.Count -gt 0) { throw "Run-TeamMatrix: $RigDir holds a junction or link ($($links[0].FullName)), which a rig build never has. Nothing was changed or reused." }
}

$needApp = -not $DryRun
# Before the folder is either reused or rebuilt.
if ($needApp -or $BuildRig) { Assert-NoLinksInRig }
# A run in the shared workspace needs a rig build and a driver that know it; one made before -WorkspaceDir existed is rebuilt.
$useWorkspace = [bool]$WorkspaceDir -and -not $DryRun
$staleApp = $useWorkspace -and $needApp -and (Test-RigComplete) -and -not (Test-RigWorkspaceSupport 'app')
$buildApp = $BuildRig -or ($needApp -and -not (Test-RigComplete)) -or $staleApp
# The driver is rebuilt with every rig build, so the completed-build mark covers all three.
$buildDriver = $buildApp -or -not (Test-Path -LiteralPath $driver -PathType Leaf) -or ($useWorkspace -and -not (Test-RigWorkspaceSupport 'driver'))
$rigBuilt = $false
if ($NoBuild) {
    if ($needApp -and -not (Test-RigComplete)) {
        throw "Run-TeamMatrix: -NoBuild, but $RigDir holds no completed rig build (SicTerm.exe, cli\sic.exe, .sicterm-rig and .sicterm-rig-complete): never built here, or a build was stopped. Run with -BuildRig."
    }
    if ($staleApp) { throw "Run-TeamMatrix: -NoBuild, but the rig build in $RigDir was made before -WorkspaceDir existed (no --rig-workspace in SicTerm.dll). Run with -BuildRig, or without -NoBuild." }
    if (-not (Test-Path -LiteralPath $driver -PathType Leaf)) { throw "Run-TeamMatrix: -NoBuild, but the driver is not built: $driver" }
    if ($useWorkspace -and -not (Test-RigWorkspaceSupport 'driver')) { throw "Run-TeamMatrix: -NoBuild, but the driver ($driver) was built before -WorkspaceDir existed. Run without -NoBuild to rebuild it." }
    $buildApp = $false
    $buildDriver = $false
}
if ($buildApp -or $buildDriver) {
    # The tracked lock files as they are now, put back byte for byte if a build changes them.
    $locks = @(git -C $repo ls-files -- '*packages.lock.json' | ForEach-Object { Join-Path $repo ($_ -replace '/', '\') } | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf })
    $lockBytes = @{}
    foreach ($lock in $locks) { $lockBytes[$lock] = [IO.File]::ReadAllBytes($lock) }
    try {
        if ($buildApp) { Build-RigApp }
        if ($buildDriver) { Build-Driver }
        if ($buildApp) {
            # Only now, with the app, the clean sic.exe and the driver all built: the rig may be reused.
            $commit = git -C $repo rev-parse HEAD 2>$null
            [IO.File]::WriteAllText($rigCompleteFile, "Completed $([DateTimeOffset]::Now.ToString('o')) from commit $commit.`r`n")
            $rigBuilt = $true
        }
    }
    finally {
        foreach ($lock in $locks) {
            $now = if (Test-Path -LiteralPath $lock) { [IO.File]::ReadAllBytes($lock) } else { $null }
            if ($null -eq $now -or -not [string]::Equals([Convert]::ToHexString($now), [Convert]::ToHexString($lockBytes[$lock]), [StringComparison]::Ordinal)) {
                [IO.File]::WriteAllBytes($lock, $lockBytes[$lock])
                Write-Warning "Run-TeamMatrix: the build changed $lock; it was put back as it was."
            }
        }
    }
}
if ($needApp -and -not (Test-RigComplete)) { throw "Run-TeamMatrix: $RigDir holds no completed rig build. Run with -BuildRig." }
# Again just before the rig is used: the folders as at the start, and still no link in the tree.
if ($needApp) { Assert-RunFolders; Assert-NoLinksInRig }
if ($needApp -and -not (Test-RigBuild)) { throw "Run-TeamMatrix: $app is not a rig build (no --rig-pipe in SicTerm.dll). Run with -BuildRig." }
if ($useWorkspace -and -not ((Test-RigWorkspaceSupport 'app') -and (Test-RigWorkspaceSupport 'driver'))) { throw "Run-TeamMatrix: the rig build or the driver does not know -WorkspaceDir (no --rig-workspace). Run with -BuildRig." }

# ---- the run's record ----

# Checked again right before the output folder is made.
Assert-RunFolders
$scenarioDir = Join-Path $OutputDir 'scenarios'
$resultDir = Join-Path $OutputDir 'results'
$logDir = Join-Path $OutputDir 'logs'
foreach ($folder in $OutputDir, $scenarioDir, $resultDir, $logDir) { $null = New-Item -ItemType Directory -Force -Path $folder }
$utf8 = [Text.UTF8Encoding]::new($false)

function New-Nonce { [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(5)).ToLowerInvariant() }

function New-Scenario([string]$lead, [string]$follower, [string]$nonce) {
    $followerProfile = $followerProfiles[$follower]
    $token = "PONG-$nonce"
    $task = "Reply with the exact token $token and nothing else. Do not edit files or run commands."
    $prompt = "Use SicTerm's spawn tool to start one sub-agent with profile $followerProfile, role ""Matrix Check"" and task ""$task"" Then call wait for its reply, then close that sub-agent with close. Do nothing else."
    $type = [ordered]@{ op = 'send_input'; pane = 'lead'; text = $prompt; enter = $true }
    # Codex can let the first Enter after typed text go by, leaving the prompt in its input box: pressed again while it reports no work.
    if ($lead -eq 'codex') { $type.until_working = $true }
    [ordered]@{
        name = "$lead-to-$follower"
        teams = [ordered]@{
            allow_agent_teams = $true
            allow_profiles = @($followerProfile)
            auto_approve_first_spawn = 'auto'
            spawn_answer = 'allow'
        }
        tool_allowlist = $toolAllowlist
        timeout_sec = $TimeoutSec
        steps = @(
            [ordered]@{ op = 'open_pane'; as = 'lead'; agent = $lead; folder = '.'; direct = $true }
            [ordered]@{ op = 'sleep'; seconds = $LeadStartSec }
            $type
            [ordered]@{ op = 'wait_panes'; lead = 'lead'; children_at_least = 1 }
            [ordered]@{ op = 'wait_comms'; lead = 'lead'; kind = 'Reply'; contains = $token; count_at_least = 1 }
            [ordered]@{ op = 'close_pane'; pane = 'lead' }
        )
    }
}

<#
Why an agy lead cannot run in this rig build, or $null when it can: the read-only checks of RigCheckAgyPlugin (MainWindow.Rig.cs),
which refuses an agy open_pane on any of them. The rig build's own Sic.Core.dll is read (from its bytes, into a load context of
its own, so the file stays free) for AgyPlugin.State, which says Installed only when the plugin starts this sic.exe, is on in agy
and has this build's rules file, and for AgyPlugin.Rules; then mcp_config.json's command must be <RigDir>\cli\sic.exe and its args
exactly the two strings mcp and --plugin. Every mismatch found is named. The plugin is never changed here.
#>
function Get-AgyPluginProblem {
    $fix = "agy leads need Antigravity's sicterm plugin installed and on, starting $cli with mcp --plugin and holding this build's rules, as the rig build installs it; this script never changes the plugin. Pointing it at the rig takes it from the everyday SicTerm until that copy installs it again."
    $dll = Join-Path $RigDir 'Sic.Core.dll'
    $context = $null
    try {
        $context = [Runtime.Loader.AssemblyLoadContext]::new('SicTermRigAgyCheck', $true)
        $type = $context.LoadFromStream([IO.MemoryStream]::new([IO.File]::ReadAllBytes($dll))).GetType('Sic.Core.Teams.AgyPlugin', $true)
        $folder = [string]$type.GetMethod('InstalledFolder').Invoke($null, [object[]]@($env:USERPROFILE))
        $state = [string]$type.GetMethod('State').Invoke($null, [object[]]@($env:USERPROFILE, $cli))
        $rules = [string]$type.GetField('Rules').GetValue($null)
        $rulesPath = [string]$type.GetMethod('RulesPath').Invoke($null, [object[]]@($folder))
    }
    catch { return "The rig build's AgyPlugin could not be read from $dll ($($_.Exception.Message)), so Antigravity's plugin cannot be checked. $fix" }
    finally { if ($context) { $context.Unload() } }

    $problems = [Collections.Generic.List[string]]::new()
    switch ($state) {
        'Installed' { }
        'Absent' { $problems.Add("it is not installed ($folder)") }
        'Elsewhere' { $problems.Add('it starts another sic.exe than this rig build''s') }
        'Disabled' { $problems.Add('it is disabled in Antigravity') }
        'Outdated' { $problems.Add('its rules file is missing or not this build''s') }
        default { $problems.Add("its state is $state") }
    }
    $command = $null
    $pluginArgs = $null
    $config = Join-Path $folder 'mcp_config.json'
    if (Test-Path -LiteralPath $config -PathType Leaf) {
        try {
            $parsed = Get-Content -LiteralPath $config -Raw | ConvertFrom-Json -AsHashtable -NoEnumerate
            $servers = if ($parsed -is [System.Collections.IDictionary]) { $parsed['mcpServers'] } else { $null }
            $server = if ($servers -is [System.Collections.IDictionary]) { $servers['sicterm'] } else { $null }
            if ($server -is [System.Collections.IDictionary]) { $command = $server['command']; $pluginArgs = $server['args'] }
        }
        catch { $problems.Add("its mcp_config.json cannot be read: $($_.Exception.Message)") }
    }
    $commandMatches = $false
    if ($command -is [string] -and $command) {
        # As RigCheckAgyPlugin compares them: full paths, ordinally, case aside.
        try { $commandMatches = [string]::Equals([IO.Path]::GetFullPath($command), [IO.Path]::GetFullPath($cli), [StringComparison]::OrdinalIgnoreCase) } catch { }
    }
    if (-not $commandMatches) { $problems.Add("its command is '$command', not $cli") }
    # A JSON list of exactly two strings, mcp then --plugin, compared ordinally as RigCheckAgyPlugin's SequenceEqual does: one string
    # 'mcp --plugin' is not it, nor is mc<soft hyphen>p or --plu<NUL>gin, which PowerShell's culture-aware -ceq would pass.
    $argsMatch = $pluginArgs -is [System.Collections.IList] -and $pluginArgs.Count -eq 2 -and
        $pluginArgs[0] -is [string] -and [string]::Equals($pluginArgs[0], 'mcp', [StringComparison]::Ordinal) -and
        $pluginArgs[1] -is [string] -and [string]::Equals($pluginArgs[1], '--plugin', [StringComparison]::Ordinal)
    if (-not $argsMatch) { $problems.Add("its args are $(if ($null -eq $pluginArgs) { 'missing' } else { ConvertTo-Json -InputObject $pluginArgs -Compress }), not [""mcp"",""--plugin""]") }
    $rulesMatch = $false
    try { $rulesMatch = (Test-Path -LiteralPath $rulesPath -PathType Leaf) -and [string]::Equals((Get-Content -LiteralPath $rulesPath -Raw).ReplaceLineEndings("`n"), $rules, [StringComparison]::Ordinal) } catch { }
    if (-not $rulesMatch -and -not [string]::Equals($state, 'Outdated', [StringComparison]::Ordinal)) { $problems.Add("its rules file ($rulesPath) is missing or not this build's") }
    if ($problems.Count -eq 0) { return $null }
    "Antigravity's sicterm plugin does not fit this rig build: $($problems -join '; '). $fix"
}

$entries = [Collections.Generic.List[object]]::new()

function Write-Summary {
    $counts = [ordered]@{}
    foreach ($status in $statusOrder) {
        $n = @($entries | Where-Object { $_.status -eq $status }).Count
        if ($n -gt 0) { $counts[$status] = $n }
    }
    $executed = @($entries | Where-Object { -not (Test-OneOf $_.status 'SKIPPED', 'VALID') -and $_.mode -ne 'dry-run' }).Count
    $now = [DateTimeOffset]::Now
    $summary = [ordered]@{
        schema = 1
        mode = $mode
        started_at = $started.ToString('o')
        finished_at = $now.ToString('o')
        elapsed_ms = [long]($now - $started).TotalMilliseconds
        commit = (git -C $repo rev-parse --short HEAD 2>$null)
        branch = (git -C $repo branch --show-current 2>$null)
        rig = [ordered]@{ dir = $RigDir; app = $app; cli = $cli; driver = $driver; built_this_run = $rigBuilt }
        scratch_root = $ScratchRoot
        workspace_dir = $(if ($WorkspaceDir) { $WorkspaceDir } else { $null })
        output_dir = $OutputDir
        timeout_sec = $TimeoutSec
        pause_between_sec = $PauseBetweenSec
        lead_start_sec = $LeadStartSec
        stop_on_quota = [bool]$StopOnQuota
        keep_scratch_on_failure = [bool]$KeepScratchOnFailure
        leads = $Leads
        followers = $Followers
        follower_profiles = [ordered]@{}
        tool_allowlist = $toolAllowlist
        total = $entries.Count
        executed = $executed
        counts = $counts
        pairs = @($entries)
    }
    foreach ($follower in $Followers) { $summary.follower_profiles[$follower] = $followerProfiles[$follower] }
    [IO.File]::WriteAllText((Join-Path $OutputDir 'matrix-summary.json'), ($summary | ConvertTo-Json -Depth 8), $utf8)

    $md = [Collections.Generic.List[string]]::new()
    $md.Add("# SicTeams live matrix ($mode)")
    $md.Add('')
    $md.Add("Started $($started.ToString('yyyy-MM-dd HH:mm:ss')), $([Math]::Round(($now - $started).TotalMinutes, 1)) min; commit $($summary.commit) on $($summary.branch); rig $RigDir.")
    $md.Add('')
    $md.Add('Counts: ' + (@($counts.Keys | ForEach-Object { "$_ $($counts[$_])" }) -join ', ') + '.')
    $md.Add('')
    if ($mode -eq 'self-test') {
        $md.Add('| Run | Status | Exit | Seconds |')
        $md.Add('|---|---|---|---|')
        foreach ($entry in $entries) { $md.Add("| $($entry.pair) | $($entry.status) | $($entry.exit_code) | $([Math]::Round($entry.elapsed_ms / 1000, 1)) |") }
    }
    else {
        $md.Add('| Lead \ Follower | ' + (@($Followers | ForEach-Object { "$_ ($($followerProfiles[$_]))" }) -join ' | ') + ' |')
        $md.Add('|---|' + (@($Followers | ForEach-Object { '---' }) -join '|') + '|')
        foreach ($lead in $Leads) {
            $cells = foreach ($follower in $Followers) {
                $entry = $entries | Where-Object { $_.lead -eq $lead -and $_.follower -eq $follower } | Select-Object -First 1
                if ($entry) { $entry.status } else { '-' }
            }
            $md.Add("| $lead | " + ($cells -join ' | ') + ' |')
        }
    }
    $notPassed = @($entries | Where-Object { -not (Test-OneOf $_.status 'PASS', 'VALID') })
    if ($notPassed.Count -gt 0) {
        $md.Add('')
        $md.Add('## Not passed')
        $md.Add('')
        $md.Add('| Pair | Status | Exit | Seconds | Reason |')
        $md.Add('|---|---|---|---|---|')
        foreach ($entry in $notPassed) {
            $reason = ([string]$entry.reason) -replace '\|', '\|' -replace '\r?\n', ' '
            $md.Add("| $($entry.pair) | $($entry.status) | $($entry.exit_code) | $([Math]::Round($entry.elapsed_ms / 1000, 1)) | $reason |")
        }
    }
    [IO.File]::WriteAllText((Join-Path $OutputDir 'matrix-summary.md'), (($md -join "`r`n") + "`r`n"), $utf8)
    $md
}

function New-Entry([string]$pair, [string]$lead, [string]$follower) {
    [ordered]@{
        pair = $pair; mode = $mode; lead = $lead; follower = $follower
        follower_profile = if ($follower) { $followerProfiles[$follower] } else { $null }
        status = $null; exit_code = $null; reason = $null; elapsed_ms = 0; nonce = $null
        scenario = $null; result = $null; log = $null; driver_status = $null; workspace_retained = $null; workspace_retention_error = $null
    }
}

# The driver's outcome, read from its exit code and checked against its result file.
function Read-Outcome($entry, [int]$exitCode, [string]$resultFile) {
    $entry.exit_code = $exitCode
    $byCode = switch ($exitCode) { 0 { 'PASS' } 1 { 'FAIL' } 2 { 'BLOCKED' } 3 { 'QUOTA' } 4 { 'TIMEOUT' } default { 'ERROR' } }
    $entry.status = $byCode
    if (Test-Path -LiteralPath $resultFile -PathType Leaf) {
        try {
            # -NoEnumerate keeps a top-level list a list, so [{"status":"PASS"}] is refused rather than unwrapped to its one object.
            $result = Get-Content -LiteralPath $resultFile -Raw | ConvertFrom-Json -AsHashtable -NoEnumerate
            if ($result -isnot [System.Collections.IDictionary]) { throw 'it is not a JSON object.' }
            # Exactly one of the driver's own status strings, compared ordinally: a JSON true or 0 never stands in for one, nor
            # does text a culture-aware comparison would call equal (P<NUL>ASS, PA<soft hyphen>SS), as PowerShell's -ceq would.
            $status = $result['status']
            $reason = $result['reason']
            $known = $status -is [string] -and @(@('PASS', 'FAIL', 'BLOCKED', 'QUOTA', 'TIMEOUT') | Where-Object { [string]::Equals($_, $status, [StringComparison]::Ordinal) }).Count -eq 1
            $entry.driver_status = if ($status -is [string]) { $status } else { "$(if ($null -eq $status) { 'null' } else { $status.GetType().Name }): $status" }
            $entry.reason = if ($null -eq $reason -or $reason -is [string]) { $reason } else { "(not text) $reason" }
            # A failed pair's workspace files, copied into its kept run folder before the next pair cleared the workspace.
            if ($result['workspace_retained'] -is [string]) { $entry.workspace_retained = $result['workspace_retained'] }
            # Or why they could not be: the shared workspace then still holds them, and no later pair may run in it.
            if ($null -ne $result['workspace_retention_error']) { $entry.workspace_retention_error = [string]$result['workspace_retention_error'] }
            if ($result['elapsed_ms'] -is [long] -or $result['elapsed_ms'] -is [int]) { $entry.elapsed_ms = [long]$result['elapsed_ms'] }
            if (-not $known) {
                $entry.status = 'ERROR'
                $entry.reason = "The driver exited $exitCode ($byCode) but its result's status is not one of its own: $($entry.driver_status)"
            }
            elseif ($byCode -ne 'ERROR' -and -not [string]::Equals($status, $byCode, [StringComparison]::Ordinal)) {
                $entry.status = 'ERROR'
                $entry.reason = "The driver exited $exitCode ($byCode) but its result says $($status): $($entry.reason)"
            }
        }
        catch {
            $entry.status = 'ERROR'
            $entry.reason = "The driver's result could not be read: $($_.Exception.Message)"
        }
    }
    elseif ($byCode -ne 'ERROR') {
        $entry.status = 'ERROR'
        $entry.reason = "The driver exited $exitCode but wrote no result to $resultFile."
    }
    else {
        $entry.reason = "The driver exited $exitCode and wrote no result; see $($entry.log)."
    }
}

function Invoke-Driver($entry, [string[]]$arguments, [string]$resultFile, [string]$logFile) {
    $entry.result = $resultFile
    $entry.log = $logFile
    $clock = [Diagnostics.Stopwatch]::StartNew()
    & $driver @arguments *> $logFile
    $code = $LASTEXITCODE
    $clock.Stop()
    $entry.elapsed_ms = $clock.ElapsedMilliseconds
    Read-Outcome $entry $code $resultFile
}

$commonArguments = @('--app', $app, '--scratch-root', $ScratchRoot, '--timeout-sec', [string]$TimeoutSec)
if ($KeepScratchOnFailure) { $commonArguments += '--keep-scratch-on-failure' }
# The shared workspace for a live run, and for a self-test only when it was given; -DryRun starts nothing.
if ($WorkspaceDir -and -not $DryRun) {
    Assert-RunFolders
    $commonArguments += @('--workspace', $WorkspaceDir)
    Write-Host "Workspace: $WorkspaceDir"
}

# ---- the self-test ----

if ($SelfTest) {
    $entry = New-Entry 'self-test' $null $null
    Write-Host "Run-TeamMatrix: self-test on $app"
    Invoke-Driver $entry (@('--self-test', '--result', (Join-Path $resultDir 'self-test.json')) + $commonArguments) (Join-Path $resultDir 'self-test.json') (Join-Path $logDir 'self-test.txt')
    $entries.Add([pscustomobject]$entry)
    Write-Summary
    Write-Host "Run-TeamMatrix: self-test $($entry.status)$(if ($entry.reason) { ': ' + $entry.reason }). Summary: $(Join-Path $OutputDir 'matrix-summary.md')"
    exit $(if ($entry.status -eq 'PASS') { 0 } else { 1 })
}

# ---- the scenarios ----

$pairs = foreach ($lead in $Leads) { foreach ($follower in $Followers) { [pscustomobject]@{ Lead = $lead; Follower = $follower; Name = "$lead-to-$follower" } } }
foreach ($pair in $pairs) {
    $nonce = New-Nonce
    $file = Join-Path $scenarioDir "$($pair.Name).json"
    [IO.File]::WriteAllText($file, ((New-Scenario $pair.Lead $pair.Follower $nonce) | ConvertTo-Json -Depth 8), $utf8)
    $pair | Add-Member -NotePropertyName Nonce -NotePropertyValue $nonce
    $pair | Add-Member -NotePropertyName Scenario -NotePropertyValue $file
}

if ($DryRun) {
    # The same Scenario.Load a run uses, on every file at once; then the follower profiles checked against SicTerm's built-ins.
    $validateLog = Join-Path $logDir 'validate-scenarios.json'
    $output = & $driver --validate-scenario @($pairs | ForEach-Object Scenario) 2> (Join-Path $logDir 'validate-scenarios.err.txt')
    $code = $LASTEXITCODE
    $text = ($output -join "`n")
    [IO.File]::WriteAllText($validateLog, $text, $utf8)
    $verdicts = @{}
    try { foreach ($verdict in ($text | ConvertFrom-Json -AsHashtable)) { $verdicts[$verdict['file']] = $verdict } }
    catch { throw "Run-TeamMatrix: the driver's --validate-scenario answer (exit $code) could not be read: $($_.Exception.Message)" }
    $builtIns = Get-Content -LiteralPath (Join-Path $repo 'src\Sic.Core\Teams\TeamProfiles.cs') -Raw
    foreach ($pair in $pairs) {
        $entry = New-Entry $pair.Name $pair.Lead $pair.Follower
        $entry.nonce = $pair.Nonce
        $entry.scenario = $pair.Scenario
        $entry.log = $validateLog
        $verdict = $verdicts[$pair.Scenario]
        $followerProfile = $followerProfiles[$pair.Follower]
        if (-not $verdict) { $entry.status = 'ERROR'; $entry.reason = 'The driver gave no verdict for this scenario.' }
        elseif (-not $verdict['valid']) { $entry.status = 'ERROR'; $entry.reason = "Scenario.Load refused it: $($verdict['error'])" }
        elseif (-not $builtIns.Contains("new(""$followerProfile"",", [StringComparison]::Ordinal)) { $entry.status = 'ERROR'; $entry.reason = "$followerProfile is not one of SicTerm's built-in profiles (src\Sic.Core\Teams\TeamProfiles.cs)." }
        else { $entry.status = 'VALID'; $entry.exit_code = $code; $entry.reason = "$($verdict['steps']) steps: $($verdict['ops'] -join ', ')" }
        $entries.Add([pscustomobject]$entry)
    }
    Write-Summary
    $bad = @($entries | Where-Object { $_.status -ne 'VALID' }).Count
    Write-Host "Run-TeamMatrix: dry run, $($entries.Count - $bad) of $($entries.Count) scenario(s) valid (driver exit $code). Summary: $(Join-Path $OutputDir 'matrix-summary.md')"
    exit $(if ($bad -eq 0 -and $code -eq 0) { 0 } else { 1 })
}

# ---- the live run ----

$agyProblem = if (Test-OneOf 'agy' $Leads) { Get-AgyPluginProblem } else { $null }
if ($agyProblem) { Write-Warning "Run-TeamMatrix: the agy lead pairs are skipped. $agyProblem" }
$quotaHit = @{}
# Set when a failed pair's workspace files could not be kept: the pairs after it are skipped, so none clears what it left.
$workspaceProblem = $null
$ran = 0
foreach ($pair in $pairs) {
    $entry = New-Entry $pair.Name $pair.Lead $pair.Follower
    $entry.nonce = $pair.Nonce
    $entry.scenario = $pair.Scenario
    if ($pair.Lead -eq 'agy' -and $agyProblem) {
        $entry.status = 'SKIPPED'
        $entry.reason = $agyProblem
    }
    elseif ($workspaceProblem) {
        $entry.status = 'SKIPPED'
        $entry.reason = $workspaceProblem
    }
    elseif ($StopOnQuota -and $quotaHit.ContainsKey($pair.Follower)) {
        $entry.status = 'SKIPPED'
        $entry.reason = "-StopOnQuota: $($pair.Follower) ($($followerProfiles[$pair.Follower])) hit its usage limit in $($quotaHit[$pair.Follower])."
    }
    else {
        if ($ran -gt 0 -and $PauseBetweenSec -gt 0) { Start-Sleep -Seconds $PauseBetweenSec }
        $ran++
        Write-Host "Run-TeamMatrix: [$ran] $($pair.Name) ($($followerProfiles[$pair.Follower]), PONG-$($pair.Nonce))"
        $resultFile = Join-Path $resultDir "$($pair.Name).json"
        Invoke-Driver $entry (@('--scenario', $pair.Scenario, '--result', $resultFile) + $commonArguments) $resultFile (Join-Path $logDir "$($pair.Name).txt")
        # The driver's QUOTA is always a sub-agent's Team Comms Quota line: the follower's.
        if ($entry.status -eq 'QUOTA') { $quotaHit[$pair.Follower] = $pair.Name }
        Write-Host "Run-TeamMatrix:     $($entry.status) in $([Math]::Round($entry.elapsed_ms / 1000, 1)) s$(if ($entry.reason) { ': ' + $entry.reason })"
        if ($entry.workspace_retained) { Write-Host "Run-TeamMatrix:     workspace kept in $($entry.workspace_retained)" }
        if ($entry.workspace_retention_error) {
            Write-Host "Run-TeamMatrix:     WORKSPACE NOT KEPT: $($entry.workspace_retention_error)" -ForegroundColor Red
            $workspaceProblem = "$($pair.Name)'s workspace files could not be kept ($($entry.workspace_retention_error)); no later pair runs in $WorkspaceDir until it has been looked at."
        }
    }
    $entries.Add([pscustomobject]$entry)
    $null = Write-Summary
}

$grid = Write-Summary
$grid
$executed = @($entries | Where-Object { $_.status -ne 'SKIPPED' })
$passed = @($executed | Where-Object { $_.status -eq 'PASS' })
$skipped = $entries.Count - $executed.Count
Write-Host "Run-TeamMatrix: $($passed.Count) of $($executed.Count) pair(s) run passed$(if ($skipped) { ", $skipped skipped" }). Summary: $(Join-Path $OutputDir 'matrix-summary.md')"
exit $(if ($executed.Count -gt 0 -and $passed.Count -eq $executed.Count) { 0 } else { 1 })
