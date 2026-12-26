<#
Checks SicTerm's WSL2 shells on a real distribution. Opt-in: nothing runs it, it needs WSL2, and it starts the distribution.

The published app does the work (SicTerm.exe --wsl-check, src\Sic.App\MainWindow.WslCheck.cs) with a data folder of its own under
-ScratchRoot: it enables the distribution, opens shells in it, kills its own bridge, closes panes with processes left running in them,
and disables the distribution again. This script makes sure of what may be touched first, bounds the run, and reads the report. In the
distribution it writes SicTerm's helper (~/.local/share/sicterm) and ~/sicterm-check-..., and takes both out again. The settings and
panes of an installed SicTerm are not read or changed.

The run is stopped after five minutes. PASS and exit code 0, or FAIL with the reason and 1.
#>
[CmdletBinding()]
param(
    # The registered name of a WSL2 distribution, as wsl.exe --list has it.
    [string]$Distribution = 'Ubuntu',
    # SicTerm.exe as scripts\Publish-App.ps1 leaves it, with cli\linux-x64 beside it.
    [Parameter(Mandatory)] [string]$ApplicationPath,
    [Parameter(Mandatory)] [string]$ScratchRoot,
    # Also check a distribution stopped under its shells: wsl.exe --terminate ends everything that runs in it. Refused when it is
    # running already, as what runs there may be somebody's work.
    [switch]$AllowDistroShutdown,
    # Also look for the distribution's agents and read their history over the bridge, into the run's own data folder. No agent is started.
    [switch]$CheckAgents
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# What wsl.exe prints, a line each. A list that fails is nothing to go by, so it throws, unless -AnyExit has the caller judge the exit code.
function Get-WslList([string[]]$Arguments, [switch]$AnyExit) {
    # wsl.exe writes UTF-16 whatever the console's encoding, unless told otherwise.
    $start = [Diagnostics.ProcessStartInfo]::new((Join-Path ([Environment]::SystemDirectory) 'wsl.exe'))
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.StandardOutputEncoding = [Text.Encoding]::UTF8
    $start.Environment['WSL_UTF8'] = '1'
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    $wsl = [Diagnostics.Process]::Start($start)
    try {
        $reading = $wsl.StandardOutput.ReadToEndAsync()
        if (-not $wsl.WaitForExit(20000)) { $wsl.Kill(); throw 'wsl.exe did not answer within 20 seconds.' }
        $lines = @($reading.GetAwaiter().GetResult() -split '\r?\n' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
        if ($wsl.ExitCode -ne 0 -and -not $AnyExit) { throw "wsl.exe $($Arguments -join ' ') failed with exit code $($wsl.ExitCode): $($lines -join ' ')" }
        [pscustomobject]@{ ExitCode = $wsl.ExitCode; Lines = $lines }
    }
    finally { $wsl.Dispose() }
}

try {
    if (-not (Test-Path -LiteralPath $ApplicationPath -PathType Leaf)) { throw "The runnable application does not exist: $ApplicationPath" }
    $application = (Resolve-Path -LiteralPath $ApplicationPath).ProviderPath
    & (Join-Path $PSScriptRoot 'Test-LinuxHelper.ps1') -Published (Split-Path $application -Parent)

    # Neither list starts a distribution.
    $registered = @((Get-WslList '--list', '--quiet').Lines)
    if ($registered -notcontains $Distribution) { throw "$Distribution is not registered with WSL (registered: $(if ($registered) { $registered -join ', ' } else { 'none' }))." }
    $row = @((Get-WslList '--list', '--verbose').Lines) | Where-Object { $_ -match ('^(\*\s*)?' + [regex]::Escape($Distribution) + '\s+\S+( \S+)*\s+\d+$') } | Select-Object -First 1
    if (-not $row -or $row -notmatch '\s2$') { throw "$Distribution is not a WSL 2 distribution, or its version could not be read." }
    if ($AllowDistroShutdown) {
        # Stopping it ends whatever runs in it, so it has to be certain that nothing does. The app makes sure of the same for itself. Only the
        # word Stopped will do: a distribution that is being installed or converted is not among the running ones either, and with none
        # running at all that list ends with an exit code as for a failure.
        $active = Get-WslList '--list', '--running', '--quiet' -AnyExit
        $state = $row -replace ('^(\*\s*)?' + [regex]::Escape($Distribution) + '\s+') -replace '\s+\d+$'
        if ($active.Lines -contains $Distribution -or $state -eq 'Running') { throw "$Distribution is running, and -AllowDistroShutdown would end what runs in it. Stop it first, or leave the switch out." }
        if ($state -cne 'Stopped') { throw "Whether $Distribution is stopped could not be established (WSL says: $state), and -AllowDistroShutdown would end what runs in it. Leave the switch out." }
    }

    $runDirectory = Join-Path ([IO.Path]::GetFullPath($ScratchRoot)) ('sic-wsl-' + [Guid]::NewGuid().ToString('N'))
    $data = Join-Path $runDirectory 'data'
    $null = New-Item -ItemType Directory -Path $data -Force
    $reportPath = Join-Path $runDirectory 'wsl-check.json'
    Write-Host "WSL check report: $reportPath"

    $start = [Diagnostics.ProcessStartInfo]::new($application)
    $start.WorkingDirectory = Split-Path $application -Parent
    $start.UseShellExecute = $false
    foreach ($argument in @('--wsl-check', $Distribution, '--data-dir', $data, '--report', $reportPath) + @(if ($AllowDistroShutdown) { '--wsl-allow-shutdown' }) + @(if ($CheckAgents) { '--wsl-check-agents' })) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($start)
    try {
        if (-not $process.WaitForExit(300000)) {
            # The app and what it started on Windows; its shells in Linux end with their terminals.
            $process.Kill($true)
            $process.WaitForExit()
            $trace = if (Test-Path -LiteralPath "$reportPath.trace") { Get-Content -LiteralPath "$reportPath.trace" -Tail 1 } else { 'nothing' }
            throw "The check exceeded 300 seconds; the last it did: $trace. $Distribution may still hold ~/.local/share/sicterm and ~/sicterm-check-..."
        }
        if (-not (Test-Path -LiteralPath $reportPath -PathType Leaf)) { throw "The app exited with code $($process.ExitCode) and left no report." }
        $report = Get-Content -LiteralPath $reportPath -Raw | ConvertFrom-Json
        $report | ConvertTo-Json -Depth 6
        if (-not $report.success) { throw ($report.error -split '\r?\n')[0] }
        if ($report.facts.PSObject.Properties.Name -contains 'cleanup') { throw "The check passed, but not everything was taken out of ${Distribution}: $($report.facts.cleanup)" }
        if ($process.ExitCode -ne 0) { throw "The app returned exit code $($process.ExitCode)." }
    }
    finally { $process.Dispose() }

    Write-Host "PASS: $($report.passed.Count) checks in $Distribution in $($report.seconds) s: installation, shells, a killed bridge, cleanup after closed panes, secrets$(if ($CheckAgents) { ', agents and their history' })$(if ($AllowDistroShutdown) { ', shutdown' }) and removal."
    if (-not $CheckAgents) { Write-Host 'Not checked: agents and their history (-CheckAgents).' }
    elseif (@($report.facts.agents.PSObject.Properties | Where-Object Value -eq 'found').Count -eq 0) { Write-Host "Not checked: an agent that is found, as $Distribution has none." }
    if (-not $AllowDistroShutdown) { Write-Host 'Not checked: a distribution stopped under its shells (-AllowDistroShutdown).' }
    if (-not $report.facts.controlGroups) { Write-Host "Not checked: cleanup by control group, which $Distribution does not allow here; the process tree alone was." }
}
catch {
    Write-Host "FAIL: $($_.Exception.Message)"
    exit 1
}
