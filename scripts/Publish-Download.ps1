[CmdletBinding()]
param(
    # The release's version: the file goes to v<Version>/ in the bucket.
    [Parameter(Mandatory)] [string]$Version,
    # The signed SicTerm-win-Setup.exe to publish. Not read with -CheckOnly.
    [Parameter(Mandatory)] [string]$Setup,
    # Only check, without uploading, that the token is there and R2 accepts it, and that v<Version> holds no file yet.
    # Build-Release.ps1 does this before the build, so a missing or refused token, or a version already used, stops it early.
    [switch]$CheckOnly
)
<#
Publishes Setup to https://download.sicterm.app/v<version>/SicTerm-win-Setup.exe, a Cloudflare R2 bucket on SicTerm's domain, and
outputs that address. The Microsoft Store installs SicTerm from it: Partner Center takes an installer URL only when it answers
the file itself, and a GitHub release asset answers with a redirect. The file at an address must never change once the Store
has it, so a version already there is left as it is when it is the same file, and refused when it is not. Whether it is there
is asked of R2, never of the public address, which Cloudflare would then answer with a cached 404 for hours.

It uploads with the S3 API that R2 offers, through the curl.exe that Windows ships (--aws-sigv4), and needs an R2 API token for
the bucket. The token is read from Windows Credential Manager when the script runs (scripts\Read-Credential.ps1), so it is in no
environment variable and on no command line. In Credential Manager > Windows Credentials > Add a generic credential:

  Internet or network address  SicTerm-R2
  User name                    the token's Access Key ID
  Password                     the token's Secret Access Key

The Cloudflare account's ID, which is no secret, is in the environment variable SICTERM_R2_ACCOUNT_ID.

Create the token in Cloudflare (R2 → Manage API tokens) with Object Read & Write on the sicterm-downloads bucket only. After the
upload the file is downloaded from its public address, which must answer without a redirect, and its SHA-256 compared with Setup's.

-CheckOnly uploads nothing: it asks R2 for v<version>'s file, so a token R2 refuses, or a version that already holds a file,
stops before the build. It does not read Setup, so Build-Release.ps1 passes '.' for it.
#>
$ErrorActionPreference = 'Stop'
$bucket = 'sicterm-downloads'
$publicBase = 'https://download.sicterm.app'
$token = & (Join-Path $PSScriptRoot 'Read-Credential.ps1') -Name 'SicTerm-R2' -UserNameHolds "the R2 API token's Access Key ID" -PasswordHolds "the token's Secret Access Key"
if (-not $env:SICTERM_R2_ACCOUNT_ID) { throw "Publishing to download.sicterm.app needs the Cloudflare account's ID in SICTERM_R2_ACCOUNT_ID. See scripts\Publish-Download.ps1." }
$curl = Join-Path $env:SystemRoot 'System32\curl.exe'
if (-not (Test-Path -LiteralPath $curl)) { throw "Windows' curl.exe is not at $curl." }

$key = "v$Version/SicTerm-win-Setup.exe"
$public = "$publicBase/$key"

# The credentials reach curl through its standard input as a config file, never as an argument another process could read.
# --disable, which must come first, leaves out a personal curl configuration, which could have curl write them to a file.
$endpoint = "https://$($env:SICTERM_R2_ACCOUNT_ID).r2.cloudflarestorage.com/$bucket/$key"
function Get-CurlLogin {
    # Hidden from Set-PSDebug -Trace, which prints every value a script assigns. Its output goes straight to curl, never to a variable.
    [System.Diagnostics.DebuggerHidden()] param()
    $pair = "$($token.UserName):$([Net.NetworkCredential]::new('', $token.Password).Password)"
    # curl's config file would end the value at a quote or a line break, and could name the rest in a warning.
    if ($pair -match '[\s"\\]') { throw 'The credential SicTerm-R2 holds a space, a line break, a quote or a backslash, which no R2 token has. Save it again in Windows Credential Manager.' }
    "user = `"$pair`""
}
Get-CurlLogin | Out-Null

function Get-StoredETag {
    # The object's ETag from R2 itself, or null when there is none. Asked of R2, not of the public address: Cloudflare caches
    # a public 404 for hours, so asking there before the upload would leave the address answering 404 after it.
    $answer = Get-CurlLogin | & $curl --disable --silent --show-error --config - --aws-sigv4 'aws:amz:auto:s3' --head --output NUL `
        --dump-header - --write-out '%{http_code}' $endpoint
    if ($LASTEXITCODE -ne 0) { throw "Asking R2 for $key failed (curl exit code $LASTEXITCODE)." }
    $code = @($answer)[-1]
    if ($code -eq '404') { return $null }
    if ($code -in '401', '403') { throw "R2 refused the token in the credential SicTerm-R2 (HTTP $code for $key)." }
    if ($code -ne '200') { throw "R2 answered HTTP $code for $key." }
    ($answer | Where-Object { $_ -match '^etag:\s*"?([^"\s]+)' } | ForEach-Object { $Matches[1] } | Select-Object -First 1)
}

function Get-PublicHash {
    # The public file's SHA-256, or null when it is not there; throws when the address redirects.
    $file = Join-Path ([IO.Path]::GetTempPath()) ('sicterm-download-' + [guid]::NewGuid().ToString('N'))
    try {
        $answer = & $curl --disable --silent --show-error --output $file --write-out '%{http_code} %{num_redirects}' $public
        if ($LASTEXITCODE -ne 0) { throw "Downloading $public failed (curl exit code $LASTEXITCODE)." }
        $code, $redirects = $answer -split ' '
        if ($code -eq '404') { return $null }
        if ($code -ne '200') { throw "$public answered HTTP $code." }
        if ($redirects -ne '0') { throw "$public redirects; the Store needs an address that answers the file itself." }
        (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
    }
    finally { Remove-Item -LiteralPath $file -ErrorAction Ignore }
}

$stored = Get-StoredETag
if ($CheckOnly) {
    # Before a build: a rebuilt Setup is signed again, so it never matches a file already there.
    if ($stored) { throw "$public already holds a file. A Store submission may point at it, so it is never replaced; release under a new version." }
    Write-Host "R2 accepts the token, and $key is free."
    return
}

$Setup = (Resolve-Path -LiteralPath $Setup).Path
$hash = (Get-FileHash -LiteralPath $Setup -Algorithm SHA256).Hash
if ($stored) {
    # A single upload's ETag is the file's MD5; one uploaded in parts (from the dashboard, say) has a -<parts> suffix, and is
    # compared by downloading it instead, which is safe now that it is known to be there.
    $same = if ($stored -match '-') { (Get-PublicHash) -eq $hash } else { $stored -eq (Get-FileHash -LiteralPath $Setup -Algorithm MD5).Hash }
    if ($same) { Write-Host "$public is already this Setup; left as it is."; return $public }
    throw "$public already holds a different file. A Store submission may point at it, so it is never replaced; publish under a new version."
}

Get-CurlLogin | & $curl --disable --silent --show-error --fail-with-body --config - --aws-sigv4 'aws:amz:auto:s3' --upload-file $Setup `
    --header 'Content-Type: application/x-msdownload' $endpoint | Out-Host
if ($LASTEXITCODE -ne 0) { throw "Uploading $key to R2 failed (curl exit code $LASTEXITCODE)." }

$published = Get-PublicHash
if ($published -ne $hash) { throw "$public does not match Setup after the upload (SHA-256 $published, expected $hash)." }
Write-Host "Published $public (SHA-256 $hash)."
$public
