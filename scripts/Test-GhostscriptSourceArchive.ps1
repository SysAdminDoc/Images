<#
.SYNOPSIS
Fails a release that ships Ghostscript without its pinned source archive beside the ZIP.

.DESCRIPTION
Ghostscript is AGPL-3.0, so a release whose portable folder or ZIP holds
Codecs\Ghostscript must carry the matching source archive as a release asset. The
archive name and SHA-256 come from docs\codec-bundling.md ("- Source:" and
"- Source SHA-256:"); -SourceName and -SourceSha256 override them.
Exit code 0 when the archive is there or no Ghostscript ships, 1 otherwise.
#>
param(
    [Parameter(Mandatory)][string]$ReleaseAssetsDir,
    [string]$PortableDir = "",
    [string]$RepositoryRoot = "",
    [string]$SourceName = "",
    [string]$SourceSha256 = ""
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($RepositoryRoot)) {
    $RepositoryRoot = Split-Path -Parent $PSScriptRoot
}

function Write-Failure {
    param([Parameter(Mandatory)][string]$Message)
    $host.UI.WriteErrorLine($Message)
    exit 1
}

function Get-PinnedSource {
    $docPath = Join-Path $RepositoryRoot "docs\codec-bundling.md"
    if (-not (Test-Path -LiteralPath $docPath)) {
        Write-Failure "Cannot read the Ghostscript source pin: $docPath is missing."
    }

    $text = Get-Content -Raw -LiteralPath $docPath
    $name = [regex]::Match($text, '(?m)^- Source: `(ghostscript-[0-9.]+\.tar\.xz)`').Groups[1].Value
    $sha256 = [regex]::Match($text, '(?m)^- Source SHA-256: `([0-9A-Fa-f]{64})`').Groups[1].Value
    if ([string]::IsNullOrWhiteSpace($name) -or [string]::IsNullOrWhiteSpace($sha256)) {
        Write-Failure "docs\codec-bundling.md does not pin a Ghostscript source archive ('- Source:' and '- Source SHA-256:' lines)."
    }

    return @{ Name = $name; Sha256 = $sha256.ToLowerInvariant() }
}

function Test-ShipsGhostscript {
    param([Parameter(Mandatory)][string]$AssetsDir)

    if (-not [string]::IsNullOrWhiteSpace($PortableDir) -and
        (Test-Path -LiteralPath (Join-Path $PortableDir "Codecs\Ghostscript\bin\gsdll64.dll"))) {
        return $true
    }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    foreach ($zip in Get-ChildItem -LiteralPath $AssetsDir -Filter "Images-v*-win-x64.zip" -File) {
        $archive = [System.IO.Compression.ZipFile]::OpenRead($zip.FullName)
        try {
            foreach ($entry in $archive.Entries) {
                if (($entry.FullName -replace '\\', '/') -match '(^|/)Codecs/Ghostscript/bin/gsdll64\.dll$') {
                    return $true
                }
            }
        } finally {
            $archive.Dispose()
        }
    }

    return $false
}

if (-not (Test-Path -LiteralPath $ReleaseAssetsDir -PathType Container)) {
    Write-Failure "Release assets folder not found: $ReleaseAssetsDir"
}
$assetsDir = (Resolve-Path -LiteralPath $ReleaseAssetsDir).Path

if (-not (Test-ShipsGhostscript -AssetsDir $assetsDir)) {
    Write-Host "No Ghostscript in this release, so no Ghostscript source archive is needed."
    exit 0
}

$pin = if (-not [string]::IsNullOrWhiteSpace($SourceName) -and -not [string]::IsNullOrWhiteSpace($SourceSha256)) {
    @{ Name = $SourceName; Sha256 = $SourceSha256.ToLowerInvariant() }
} else {
    Get-PinnedSource
}

$sourcePath = Join-Path $assetsDir $pin.Name
if (-not (Test-Path -LiteralPath $sourcePath -PathType Leaf)) {
    Write-Failure ("This release ships Ghostscript (AGPL-3.0) but {0} is not in {1}. Download it from Artifex's release and attach it with the ZIP (SHA-256 {2})." -f $pin.Name, $assetsDir, $pin.Sha256)
}

$actual = (Get-FileHash -LiteralPath $sourcePath -Algorithm SHA256).Hash.ToLowerInvariant()
if ($actual -ne $pin.Sha256) {
    Write-Failure ("{0} has SHA-256 {1}, but the pinned source archive has {2}." -f $pin.Name, $actual, $pin.Sha256)
}

Write-Host ("Ghostscript source archive {0} is attached (SHA-256 {1})." -f $pin.Name, $actual)
exit 0
