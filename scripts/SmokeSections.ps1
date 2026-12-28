# Dot-sourced by Publish-App.ps1 and Test-AppSmoke.ps1: which smoke sections -SmokeSection asks for, and whether a report is of just those.

# The names, from the app's own list (SmokeSections.All), so that a wrong one is refused before anything is built or started.
function Get-SmokeSection {
    $list = [regex]::Match((Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\src\Sic.Core\Shell\SmokeSections.cs') -Raw), '(?s)\bAll =\s*\[(.*?)\]').Groups[1].Value
    [regex]::Matches($list, '"([a-z-]+)"') | ForEach-Object { $_.Groups[1].Value }
}

# What $Text asks for as the app reads it: each once, in the list's order, whatever the case and the spaces. None at all, or one the app does not have, is refused.
function Resolve-SmokeSection([string]$Text) {
    $valid = @(Get-SmokeSection)
    $asked = @($Text -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    if ($asked.Count -eq 0) { throw "-SmokeSection needs at least one section name. Valid sections: $($valid -join ', '). Leave it out for the full suite." }
    $unknown = @($asked | Where-Object { $_ -notin $valid })
    if ($unknown.Count -gt 0) { throw "Unknown smoke section(s) '$($unknown -join "', '")'. Valid sections: $($valid -join ', ')." }
    $valid | Where-Object { $_ -in $asked }
}

# Throws unless $Report is of a scoped run that passed, of every section in $Asked and of no other.
function Assert-ScopedSmoke($Report, [string[]]$Asked, [string]$ReportPath) {
    $has = $Report.PSObject.Properties.Name
    foreach ($field in 'success', 'scoped') {
        if ($has -notcontains $field -or $Report.$field -ne $true) { throw "The scoped smoke did not report '$field'. Report: $ReportPath" }
    }
    $ran = @(if ($has -contains 'sections') { $Report.sections })
    $missing = @($Asked | Where-Object { $_ -notin $ran })
    $extra = @($ran | Where-Object { $_ -notin $Asked })
    if ($missing.Count -gt 0) { throw "Smoke section(s) '$($missing -join "', '")' were asked for and did not run. Report: $ReportPath" }
    if ($extra.Count -gt 0) { throw "Smoke section(s) '$($extra -join "', '")' ran and were not asked for. Report: $ReportPath" }
    $results = if ($has -contains 'sectionResults') { $Report.sectionResults }
    foreach ($section in $Asked) {
        if ($null -eq $results -or $results.PSObject.Properties.Name -notcontains $section -or $results.$section -ne $true) { throw "Smoke section '$section' failed. Report: $ReportPath" }
    }
}
