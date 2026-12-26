#Requires -Version 7
[CmdletBinding()]
param(
    # The release's version: the package becomes https://download.sicterm.app/v<Version>/SicTerm-win-Setup.exe.
    [string]$Version,
    # A plain-text file with the listing's What's new for this version, as approved. Up to 1500 characters.
    [string]$WhatsNew,
    # Only check, changing nothing, that the API accepts the credentials and no submission is in progress, and that the What's
    # new file is usable. Build-Release.ps1 does this before the build.
    [switch]$CheckOnly,
    # Update the package and What's new, and leave the draft in Partner Center to look over and submit there.
    [switch]$NoSubmit,
    # Only show the submission in progress, if any, and its publishing status.
    [switch]$Status,
    # The product's ID in Partner Center; for an EXE app, the API takes its Store ID.
    [string]$ProductId = 'XP8LFDMF8JNJZ3'
)
<#
Updates SicTerm in the Microsoft Store with the Microsoft Store submission API for EXE apps: points the package at the version's
Setup on download.sicterm.app (which scripts\Publish-Download.ps1 published), waits for Partner Center to validate it, sets the
listing's What's new from -WhatsNew, and submits the draft for certification. Every other field (description, features,
screenshots, notes for certification) is left as it is, and checked to be so before the submission. Certification then takes
up to three business days; -Status shows where it is.

It stops before changing anything when a submission is already in progress: the API can neither change nor cancel one, so
wait for it to be published, or cancel it in Partner Center (the update's ... menu). Run again after a failure: a package
already at the version's address is left as it is.

It needs the Microsoft Entra application that has the Manager role in Partner Center. Its client ID and secret are read from
Windows Credential Manager when the script runs (scripts\Read-Credential.ps1), so they are in no environment variable and on no
command line. In Credential Manager > Windows Credentials > Add a generic credential:

  Internet or network address  SicTerm-Store
  User name                    the application's client ID
  Password                     a client secret of the application (it expires; make a new one in Entra before it does)

Two IDs that are no secrets are in environment variables:

  SICTERM_STORE_TENANT_ID  the Entra tenant's ID
  SICTERM_STORE_SELLER_ID  the Partner Center account's seller ID
#>
$ErrorActionPreference = 'Stop'
$api = 'https://api.store.microsoft.com'
$base = "/submission/v1/product/$ProductId"
$application = & (Join-Path $PSScriptRoot 'Read-Credential.ps1') -Name 'SicTerm-Store' -UserNameHolds "the Entra application's client ID" -PasswordHolds "the application's client secret"
$missing = @('SICTERM_STORE_TENANT_ID', 'SICTERM_STORE_SELLER_ID' | Where-Object { -not [Environment]::GetEnvironmentVariable($_) })
if ($missing) { throw "Updating the Microsoft Store needs $($missing -join ', '). See scripts\Publish-Store.ps1." }

if (-not $Status) {
    if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Not a release version: '$Version'." }
    if (-not $WhatsNew) { throw "-WhatsNew needs the approved What's new text for $Version, in a plain-text file." }
    $notes = ([IO.File]::ReadAllText((Resolve-Path -LiteralPath $WhatsNew).Path) -replace "`r`n", "`n").Trim()
    if (-not $notes) { throw "$WhatsNew is empty." }
    if ($notes.Length -gt 1500) { throw "What's new is $($notes.Length) characters; the Store takes 1500 at most." }
    $packageUrl = "https://download.sicterm.app/v$Version/SicTerm-win-Setup.exe"
}

# PowerShell 7 writes a request's body and headers, the secret and the token among them, to its debug output.
$quiet = @{ Debug = $false; Verbose = $false }
$script:token = $null
$script:tokenUntil = [datetime]::MinValue
function Get-Token {
    # Hidden from Set-PSDebug -Trace, which prints every value a script assigns, the token among them.
    [System.Diagnostics.DebuggerHidden()] param()
    # A token lasts an hour, and waiting for package validation can take longer, so a fresh one is asked for well before then.
    if ([datetime]::UtcNow -lt $script:tokenUntil) { return $script:token }
    $answer = Invoke-RestMethod -Method Post -Uri "https://login.microsoftonline.com/$env:SICTERM_STORE_TENANT_ID/oauth2/v2.0/token" @quiet -Body @{
        grant_type = 'client_credentials'; client_id = $application.UserName; client_secret = [Net.NetworkCredential]::new('', $application.Password).Password
        scope = "$api/.default"
    }
    $script:token = $answer.access_token
    $script:tokenUntil = [datetime]::UtcNow.AddSeconds([int]$answer.expires_in - 600)
    $script:token
}

function Invoke-Store([string]$Method, [string]$Path, $Body) {
    # The answer's object. Its errors can be warnings, or the note that a submission is in progress, so those are left to the
    # caller; a refused request throws with Microsoft's messages and the correlation ID their support asks for.
    $request = @{ Method = $Method; Uri = "$api$Path"; SkipHttpErrorCheck = $true
        Headers = @{ Authorization = "Bearer $(Get-Token)"; 'X-Seller-Account-Id' = $env:SICTERM_STORE_SELLER_ID } }
    if ($null -ne $Body) { $request.Body = $Body | ConvertTo-Json -Depth 20; $request.ContentType = 'application/json; charset=utf-8' }
    for ($try = 1; ; $try++) {
        try { $response = Invoke-WebRequest @request @quiet }
        catch {
            # The error of a failed connection holds the request, which Get-Error shows: the token comes off it first.
            if ($_.TargetObject -is [Net.Http.HttpRequestMessage]) { $null = $_.TargetObject.Headers.Remove('Authorization') }
            throw
        }
        if ($response.StatusCode -ne 429 -or $try -ge 5) { break }
        $wait = [int]("$($response.Headers['Retry-After'])" -replace '\D', '')
        Start-Sleep -Seconds ([Math]::Max($wait, 10))
    }
    $answer = if ($response.Content) { $response.Content | ConvertFrom-Json } else { $null }
    if ($response.StatusCode -ge 400 -or ($answer -and $answer.isSuccess -eq $false)) {
        $messages = @($answer.errors | ForEach-Object { "$($_.code): $($_.message)" }) -join '; '
        throw "The Store API refused $Method $Path (HTTP $($response.StatusCode)): $messages (correlation ID $($response.Headers['X-Correlation-ID']))."
    }
    $answer
}

function Get-Ongoing {
    $answer = Invoke-Store Get "$base/status"
    [pscustomobject]@{ Id = $answer.responseData.ongoingSubmissionId; Ready = [bool]$answer.responseData.isReady; Errors = @($answer.errors) }
}

function Show-Submission([string]$Id) {
    $answer = Invoke-Store Get "$base/submission/$Id/status"
    $failed = if ($answer.responseData.hasFailed) { ', failed' } else { '' }
    "Submission $Id`: $($answer.responseData.publishingStatus)$failed."
    $answer.errors | Where-Object { $_ } | ForEach-Object { "  $($_.code): $($_.message)" }
}

$ongoing = Get-Ongoing
if ($Status) {
    if ($ongoing.Id) { Show-Submission $ongoing.Id } else { 'No submission in progress.' }
    return
}
if ($ongoing.Id) {
    throw "A Store submission is already in progress ($($ongoing.Id)), and the API can neither change nor cancel it. Wait until it is published (scripts\Publish-Store.ps1 -Status), or cancel it in Partner Center, then run scripts\Publish-Store.ps1 -Version $Version -WhatsNew `"$WhatsNew`"."
}

$packages = @((Invoke-Store Get "$base/packages").responseData.packages)
if ($packages.Count -ne 1 -or $packages[0].packageType -ne 'exe' -or @($packages[0].architectures) -join ',' -ne 'X64') {
    throw "The Store draft has $($packages.Count) package(s), not the one x64 EXE this script updates. Fix the draft in Partner Center first."
}
$package = $packages[0]
if ($CheckOnly) {
    Write-Host "The Store API accepts the credentials, no submission is in progress, and What's new is $($notes.Length) characters."
    return
}

# The Store downloads the package from this address, which must answer the file itself, without a redirect.
$head = Invoke-WebRequest -Method Head -Uri $packageUrl -MaximumRedirection 0 -SkipHttpErrorCheck
if ($head.StatusCode -ne 200) { throw "$packageUrl answers HTTP $($head.StatusCode). Publish Setup there first with scripts\Publish-Download.ps1." }

if ($package.packageUrl -eq $packageUrl) { Write-Host "The Store package is already $packageUrl." }
else {
    # Only the address changes: a patch keeps the installer switch, languages and error codes as they are.
    $patch = [ordered]@{ packageUrl = $packageUrl; languages = @($package.languages); architectures = @($package.architectures)
        isSilentInstall = [bool]$package.isSilentInstall; installerParameters = $package.installerParameters; packageType = $package.packageType }
    $null = Invoke-Store Patch "$base/packages/$($package.packageId)" $patch
    $null = Invoke-Store Post "$base/packages/commit"
    Write-Host "The Store package is now $packageUrl; waiting for Partner Center to validate it."
    # So the first look sees the new package's validation, not the draft's state before the commit.
    Start-Sleep -Seconds 30
}

# Validation took about half an hour in Partner Center; it is given two hours.
$until = [datetime]::UtcNow.AddHours(2)
$started = [datetime]::UtcNow
while (-not ($ongoing = Get-Ongoing).Ready) {
    if ($ongoing.Errors | Where-Object code -eq 'packageuploaderror') { throw "Partner Center could not validate the package at $packageUrl. Run scripts\Publish-Store.ps1 -Version $Version -WhatsNew `"$WhatsNew`" again, or see the package's report in Partner Center." }
    if ($ongoing.Id) { throw "A Store submission ($($ongoing.Id)) started while this one waited." }
    if ([datetime]::UtcNow -gt $until) { throw "Partner Center has not finished validating the package after two hours. Run scripts\Publish-Store.ps1 -Version $Version -WhatsNew `"$WhatsNew`" again later." }
    Write-Host "  still validating ($([int]([datetime]::UtcNow - $started).TotalMinutes) min)"
    Start-Sleep -Seconds 60
}
$after = @((Invoke-Store Get "$base/packages").responseData.packages)
if (@($after).Count -ne 1 -or $after[0].packageUrl -ne $packageUrl) { throw "After validation the Store draft's package is not $packageUrl." }

# The listing goes back whole with only What's new changed, so nothing else can fall back to a default; it is then read
# again and compared field by field before anything is submitted.
$listings = @((Invoke-Store Get "$base/metadata/listings").responseData.listings)
if ($listings.Count -ne 1) { throw "The Store listing has $($listings.Count) languages, not the one this script updates." }
$listing = $listings[0]
$rest = { param($l) $c = $l | ConvertTo-Json -Depth 20 | ConvertFrom-Json; $c.PSObject.Properties.Remove('whatsNew'); $c | ConvertTo-Json -Depth 20 -Compress }
$before = & $rest $listing
if ($listing.whatsNew -ne $notes) {
    $listing.whatsNew = $notes
    $null = Invoke-Store Patch "$base/metadata" @{ listings = $listing }
}
$check = @((Invoke-Store Get "$base/metadata/listings").responseData.listings)[0]
if ($check.whatsNew -ne $notes) { throw "The Store listing's What's new did not take the new text. The draft is not submitted; see it in Partner Center." }
if ((& $rest $check) -ne $before) { throw "Updating What's new changed other fields of the Store listing. The draft is not submitted; see it in Partner Center." }
Write-Host "The Store listing's What's new is the text in $WhatsNew."

if ($NoSubmit) { "The Store draft for $Version is ready in Partner Center and not submitted."; return }
if (-not (Get-Ongoing).Ready) { throw "Partner Center does not have the draft ready to submit. Look at it there." }
$submitted = Invoke-Store Post "$base/submit"
$id = $submitted.responseData.submissionId
if (-not $id) { throw "The Store API answered the submission without an ID: $($submitted.errors | ForEach-Object message)" }
Write-Host "Submitted SicTerm $Version to the Microsoft Store for certification."
Show-Submission $id
