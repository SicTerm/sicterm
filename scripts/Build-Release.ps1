[CmdletBinding()]
param(
    # The release's version. The project's <Version> when not given; another, such as 0.9.1-trial, only for a local trial.
    [string]$Version,
    # Also create the GitHub release v<Version> in the repository with the packages, and publish Setup to download.sicterm.app.
    [switch]$Upload,
    # With -Upload, also open the pull request that adds the version to winget (scripts\New-WingetPullRequest.ps1).
    [switch]$Winget,
    # With -Upload, also update the Microsoft Store to the version and submit it for certification (scripts\Publish-Store.ps1).
    [switch]$Store,
    # With -Store, the plain-text file with the Store listing's approved What's new for the version.
    [string]$StoreWhatsNew,
    # Leave the app and Setup unsigned, for a local trial on a PC that cannot sign; never with -Upload.
    [switch]$Unsigned,
    [switch]$SkipSmoke,
    # Also build SicTerm-win.msi, which installs SicTerm for every user of a PC into Program Files (an administrator's install).
    [switch]$Msi,
    [string]$ScratchRoot = (Join-Path $env:TEMP 'sic-smoke'),
    # Where the packages go. artifacts\releases unless a trial needs a folder of its own.
    [string]$OutputDir
)
<#
Builds an installable SIC release with Velopack (docs\decisions\installer.md). Publishes the app with scripts\Publish-App.ps1,
smoke-tests it unless -SkipSmoke, and packs that folder into the releases folder, artifacts\releases by default:

  SicTerm-win-Setup.exe          the installer: for the current user, no admin rights, into %LOCALAPPDATA%\SicTerm, with Start
                                 menu and desktop shortcuts and an entry in Settings → Apps to uninstall it
  SicTerm-win-Portable.zip       the same app to unzip and run anywhere
  SicTerm-<version>-full.nupkg   what an installed SIC downloads to update, with a -delta package from the release before when
                                 that one is still in the folder
  releases.win.json              the list of releases an installed SIC reads
  SicTerm-win.msi                with -Msi: SicTerm for every user of a PC, into Program Files\Christopher Luton\SicTerm, for an
                                 administrator (msiexec /i SicTerm-win.msi /qn, VELOPACK_INSTALLDIR="<folder>" for another
                                 folder); each user keeps their own settings, and the copy does not update itself

The package id is SicTerm, so Setup installs to %LOCALAPPDATA%\SicTerm. It must never be SuperIntelligentChat, SIC's data
folder, which an uninstall would then take with it.

The release is signed with Azure Artifact Signing (docs\decisions\code-signing.md): Publish-App.ps1 signs the identity package,
and vpk signs SicTerm.exe, our other files, Update.exe and the Setup with scripts\artifact-signing.json, leaving files
already signed, such as Microsoft's, as they are. It needs the Azure CLI signed in as an account that may sign, which
scripts\Use-ArtifactSigning.ps1 checks before the build. -Unsigned leaves the app and Setup unsigned for a local trial.

The package id was SIChat until October 13, 2026. vpk takes every package in the output folder for the same app: with SIChat's
packages there it builds a delta from the last of them and lists both ids in releases.win.json. So a folder that holds another
id's packages is refused before the build; move them to a folder of their own, such as artifacts\releases-SIChat.

-Upload creates the GitHub release v<version> in the repository and attaches those files. It needs a clean working
tree whose commit is on origin, so the tag names the code the release was built from, and the personal account's login in
the GitHub CLI (gh auth login as chris-luton); its token goes to vpk in its environment (VPK_TOKEN), never on a command line, and is never printed. After the GitHub release, it
publishes the same Setup to https://download.sicterm.app/v<version>/SicTerm-win-Setup.exe with scripts\Publish-Download.ps1, the
address a Microsoft Store submission takes; that needs the R2 API token Publish-Download.ps1 describes, which R2 is asked to
accept before the build, when v<version> must also hold no file yet. GitHub comes first because R2 never replaces a file and a
rebuild signs again: a failed GitHub upload leaves nothing on R2, and a failed R2 step leaves a Setup that
Publish-Download.ps1 -Version <version> -Setup <path> publishes by itself, the command the failure names.

-Winget, with -Upload, then opens the winget pull request for the version with scripts\New-WingetPullRequest.ps1, after the R2
step.

-Store, with -Upload, then points the Microsoft Store's package at the download.sicterm.app address, sets the listing's What's
new from -StoreWhatsNew, and submits it for certification with scripts\Publish-Store.ps1, after the R2 step and before winget.
Before the build it checks that the Store API accepts its credentials and that no Store submission is in progress, which the
API could neither change nor cancel. A release that skips -Store still reaches Store installs, which update themselves from
GitHub; the Store's listing then keeps offering the version before to new installs.
#>
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $repo 'src\Sic.App\Sic.App.csproj'
$repositoryUrl = 'https://github.com/SicTerm/sicterm'
$account = 'chris-luton'
$packageId = 'SicTerm'
if (-not $Version) { $Version = @(([xml](Get-Content -LiteralPath $project -Raw)).Project.PropertyGroup.Version | Where-Object { $_ })[0] }
if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') { throw "Not a release version: '$Version'." }
if (-not $OutputDir) { $OutputDir = Join-Path $repo 'artifacts\releases' }
$foreign = @(Get-ChildItem -LiteralPath $OutputDir -Filter *.nupkg -ErrorAction Ignore | Where-Object { -not $_.Name.StartsWith("$packageId-", [StringComparison]::OrdinalIgnoreCase) })
if ($foreign) { throw "$OutputDir holds packages of another package id, such as $($foreign[0].Name). Move them, or the whole folder, to a folder of their own (artifacts\releases-SIChat, say) and build again." }

if ($Upload -and $Unsigned) { throw 'A release is never uploaded unsigned.' }
if ($Winget -and -not $Upload) { throw '-Winget needs -Upload: winget installs from the GitHub release.' }
if ($Store -and -not $Upload) { throw '-Store needs -Upload: the Store installs from the download.sicterm.app address -Upload publishes.' }
if ($Store -and -not $StoreWhatsNew) { throw "-Store needs -StoreWhatsNew, the plain-text file with the Store listing's approved What's new." }
# A full path from here on: the check below runs in the caller's folder and the update itself in the repository's, where a
# relative path named another file or none.
if ($Store) { $StoreWhatsNew = (Resolve-Path -LiteralPath $StoreWhatsNew).ProviderPath }
if ($Upload) { & (Join-Path $PSScriptRoot 'Publish-Download.ps1') -Version $Version -Setup . -CheckOnly }
if ($Store) { & (Join-Path $PSScriptRoot 'Publish-Store.ps1') -Version $Version -WhatsNew $StoreWhatsNew -CheckOnly }
# Checked before the build, so a missing sign-in stops it before the smoke rather than after it.
$signing = if ($Unsigned) { $null } else { & (Join-Path $PSScriptRoot 'Use-ArtifactSigning.ps1') }

if ($Upload) {
    # Checked before the build, not after it: a release is tagged at the commit it was built from, so that commit must be pushed.
    if (git -C $repo status --porcelain) { throw 'The working tree has changes. Commit and push them first, so the release is tagged at the code it was built from.' }
    $head = (git -C $repo rev-parse HEAD).Trim()
    git -C $repo fetch --quiet origin
    if (-not (git -C $repo branch --remotes --contains $head)) { throw "Commit $head is not on origin. Push it first." }
}

$published = $null
# An unsigned trial has no signing sign-in, which the identity package needs, so it is left out with the rest of the signing.
& (Join-Path $PSScriptRoot 'Publish-App.ps1') -Smoke:(-not $SkipSmoke) -SkipIdentity:$Unsigned -LockedRestore -ScratchRoot $ScratchRoot -Version $Version -PassThru | ForEach-Object {
    if ($_ -is [pscustomobject] -and $_.PSObject.Properties.Name -contains 'PublishedTo') { $published = $_.PublishedTo } else { $_ | Out-Host }
}
if (-not $published) { throw 'Publish-App.ps1 did not say where it published.' }

Push-Location $repo
try {
    dotnet tool restore | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "dotnet tool restore failed (exit code $LASTEXITCODE)." }
    # The MSI installs for every user of the PC, into Program Files (an administrator can name another folder with
    # VELOPACK_INSTALLDIR); a copy there leaves its updates to the next MSI (Updates.IsManaged).
    $msiArguments = if ($Msi) { @('--msi', '--instLocation', 'PerMachine') } else { @() }
    $signArguments = if ($signing) { @('--azureTrustedSignFile', $signing.Metadata) } else { @() }
    dotnet vpk pack --packId $packageId --packVersion $Version --packDir $published --mainExe SicTerm.exe --runtime win-x64 `
        --packTitle SicTerm --packAuthors 'Christopher Luton' --icon (Join-Path $repo 'src\Sic.App\Assets\brand\sic.ico') --outputDir $OutputDir @msiArguments @signArguments | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "vpk pack failed (exit code $LASTEXITCODE)." }

    if ($Upload) {
        $setup = Join-Path $OutputDir "$packageId-win-Setup.exe"
        # GitHub before R2: R2 never replaces a file and a rebuild signs again, so R2 first would strand the version on a
        # failed GitHub upload. In this order a failed R2 step is finished by publishing this same Setup again.
        $token = gh auth token --hostname github.com --user $account 2>$null
        if ($LASTEXITCODE -ne 0 -or -not $token) { throw "The GitHub CLI has no login for $account. Run gh auth login and sign in as $account, then build again." }
        # The token reaches vpk through VPK_TOKEN, which vpk reads for --token, not on its command line, where any process on
        # the PC can read a command line while it runs. It is set for the upload alone.
        $env:VPK_TOKEN = $token
        try { dotnet vpk upload github --outputDir $OutputDir --repoUrl $repositoryUrl --publish --releaseName "SicTerm $Version" --tag "v$Version" --targetCommitish $head | Out-Host }
        finally { Remove-Item Env:VPK_TOKEN -ErrorAction SilentlyContinue; $token = $null }
        if ($LASTEXITCODE -ne 0) { throw "vpk upload failed (exit code $LASTEXITCODE)." }
        "Released SicTerm $Version as $repositoryUrl/releases/tag/v$Version"
        try { $download = & (Join-Path $PSScriptRoot 'Publish-Download.ps1') -Version $Version -Setup $setup | Select-Object -Last 1 }
        catch {
            $then = if ($Winget) { ", then scripts\New-WingetPullRequest.ps1 -Version $Version -Setup `"$setup`"" } else { '' }
            throw "SicTerm $Version is released on GitHub, but publishing Setup to download.sicterm.app failed: $($_.Exception.Message) Publish the same Setup with scripts\Publish-Download.ps1 -Version $Version -Setup `"$setup`"$then. Do not build again: a rebuild is signed again and differs from the GitHub release's Setup."
        }
        if ($Store) {
            try { & (Join-Path $PSScriptRoot 'Publish-Store.ps1') -Version $Version -WhatsNew $StoreWhatsNew | ForEach-Object { "Microsoft Store: $_" } }
            catch {
                $then = if ($Winget) { ", then scripts\New-WingetPullRequest.ps1 -Version $Version -Setup `"$setup`"" } else { '' }
                throw "SicTerm $Version is released on GitHub and download.sicterm.app, but the Store update failed: $($_.Exception.Message) Finish it with scripts\Publish-Store.ps1 -Version $Version -WhatsNew `"$StoreWhatsNew`"$then. Do not build again."
            }
        }
        if ($Winget) { & (Join-Path $PSScriptRoot 'New-WingetPullRequest.ps1') -Version $Version -Setup $setup -Account $account | Select-Object -Last 1 | ForEach-Object { "winget: $_" } }
        if (-not $Store) { "Microsoft Store: scripts\Publish-Store.ps1 -Version $Version -WhatsNew <file> updates it, or in Partner Center set the package URL to $download (silent switch --silent)." }
    }
}
finally { Pop-Location }
"Packed SicTerm $Version into $OutputDir. Install it with $(Join-Path $OutputDir "$packageId-win-Setup.exe")."
