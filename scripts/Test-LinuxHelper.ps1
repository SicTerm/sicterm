[CmdletBinding()]
param(
    # The folder to check, as scripts\Publish-App.ps1 leaves it.
    [Parameter(Mandatory)]
    [string]$Published,
    # Also check that each of these packages, Velopack's portable .zip or .nupkg, holds that folder's Linux sic and its digest, byte for
    # byte, where an installed or unzipped SicTerm looks for them.
    [string[]]$Package = @()
)
<#
Checks the two command-line programs a publish carries: cli\sic.exe, a Windows program, and cli\linux-x64\sic, which SicTerm puts
into a WSL distribution and nothing on this PC runs. A Linux file built for the wrong system or damaged on the way would show only
there, so it is checked here: a 64-bit x86-64 ELF executable, with sic.sha256 beside it holding its SHA-256 as 64 lowercase
hexadecimal digits and one line feed, and nothing else in the folder.

Publish-App.ps1 runs it on every publish, Test-RigExclusion.ps1 on every release, and Build-Release.ps1 with -Package once vpk has
packed, before anything is uploaded. Each failure throws with what it found; success prints one line.
#>
$ErrorActionPreference = 'Stop'

function Get-Digest([byte[]]$bytes) { [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant() }

$folder = Join-Path $Published 'cli\linux-x64'
$windows = Join-Path $Published 'cli\sic.exe'
$linux = Join-Path $folder 'sic'
$manifest = Join-Path $folder 'sic.sha256'
foreach ($file in $windows, $linux, $manifest) {
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw "Linux helper: missing from the publish: $file" }
}
$extra = @(Get-ChildItem -LiteralPath $folder -Force | Where-Object Name -CNotIn 'sic', 'sic.sha256')
if ($extra) { throw "Linux helper: $folder holds $($extra[0].Name), which does not ship." }

$start = [byte[]]::new(2)
$stream = [IO.File]::OpenRead((Resolve-Path -LiteralPath $windows).ProviderPath)
try { $null = $stream.Read($start, 0, 2) } finally { $stream.Dispose() }
if ($start[0] -ne 0x4D -or $start[1] -ne 0x5A) { throw "Linux helper: $windows is not a Windows program." }

$elf = [IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $linux).ProviderPath)
# ELF's header: its four magic bytes, then 2 for 64-bit and 1 for little-endian; at 16 the type (2 an executable, 3 one that loads
# anywhere) and at 18 the machine, 0x3E being x86-64.
if ($elf.Length -lt 64 -or $elf[0] -ne 0x7F -or $elf[1] -ne 0x45 -or $elf[2] -ne 0x4C -or $elf[3] -ne 0x46) { throw "Linux helper: $linux is not an ELF file." }
if ($elf[4] -ne 2 -or $elf[5] -ne 1 -or [BitConverter]::ToUInt16($elf, 18) -ne 0x3E) { throw "Linux helper: $linux is not built for 64-bit x86-64." }
if ([BitConverter]::ToUInt16($elf, 16) -notin 2, 3) { throw "Linux helper: $linux is not an executable." }

$digest = Get-Digest $elf
$expected = [Text.Encoding]::ASCII.GetBytes("$digest`n")
if ((Get-Digest ([IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $manifest).ProviderPath))) -cne (Get-Digest $expected)) {
    throw "Linux helper: $manifest does not hold the SHA-256 of sic ($digest) and one line feed."
}

foreach ($path in $Package) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Linux helper: there is no package $path." }
    # Where vpk puts the folder it packs: beside Update.exe in the .zip, and under NuGet's lib in the .nupkg.
    $root = switch ([IO.Path]::GetExtension($path)) { '.zip' { 'current' } '.nupkg' { 'lib/app' } default { throw "Linux helper: $path is neither a .zip nor a .nupkg." } }
    $archive = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $path).ProviderPath)
    try {
        foreach ($wanted in @{ Name = 'sic'; Digest = $digest }, @{ Name = 'sic.sha256'; Digest = Get-Digest $expected }) {
            $exact = "$root/cli/linux-x64/$($wanted.Name)"
            # Every file of that name in any cli\linux-x64, so that a second copy, or one where nothing looks for it, is seen.
            $entries = @($archive.Entries | Where-Object { ('/' + $_.FullName.Replace('\', '/')).EndsWith("/linux-x64/$($wanted.Name)", [StringComparison]::OrdinalIgnoreCase) })
            if ($entries.Count -ne 1 -or $entries[0].FullName -cne $exact) { throw "Linux helper: $path does not hold $exact once and nowhere else (found: $(if ($entries) { $entries.FullName -join ', ' } else { 'none' }))." }
            $content = $entries[0].Open()
            try { $packed = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($content)).ToLowerInvariant() } finally { $content.Dispose() }
            if ($packed -cne $wanted.Digest) { throw "Linux helper: $exact in $path is not the one that was published." }
        }
    }
    finally { $archive.Dispose() }
}
"Linux helper: cli\linux-x64\sic is an x86-64 ELF executable with SHA-256 $digest$(if ($Package) { ", the same in $($Package.Count) package(s)" })."
