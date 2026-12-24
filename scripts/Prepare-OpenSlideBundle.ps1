[CmdletBinding()]
param(
    [string] $Source,
    [string] $Destination = "",
    [string] $ArtifactUrl = "https://github.com/openslide/openslide-bin/releases/download/v4.0.1.2/openslide-bin-4.0.1.2-windows-x64.zip",
    [string] $ArtifactSha256 = "841bef094e1504a831caaaf767a969be436e30d84bc16a33f4d941953409c150",
    [string] $ExpectedLibrarySha256 = "dc8e35ad0ce001c4e878f2bebc23e87fb85d2bdebec5a542af2ecec3cb5cd635",
    [switch] $Force
)

# Stages the optional OpenSlide Lab Pack: libopenslide-1.dll (LGPL-2.1, every dependency linked
# in), the licence texts of OpenSlide and each bundled library, and versions.json. Only the decode
# host loads the DLL. The debug symbols, headers, import library and slidetool.exe are left out.

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($Destination)) {
    $Destination = Join-Path $PSScriptRoot "..\src\Images\Codecs\OpenSlide"
}

function Assert-Sha256 {
    param(
        [Parameter(Mandatory = $true)] [string] $Path,
        [Parameter(Mandatory = $true)] [string] $Expected,
        [Parameter(Mandatory = $true)] [string] $Label
    )

    if ($Expected -notmatch '^[A-Fa-f0-9]{64}$') {
        throw "$Label expected SHA-256 is not a 64-character hex digest."
    }

    $actual = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
    $expectedLower = $Expected.ToLowerInvariant()
    if ($actual -ne $expectedLower) {
        throw "$Label SHA-256 mismatch. Expected $expectedLower, got $actual."
    }

    return $actual
}

function Get-WorkRoot {
    $root = Join-Path (Split-Path -Parent $PSScriptRoot) ".tmp-openslide-bundle"
    if (Test-Path -LiteralPath $root) {
        Remove-Item -LiteralPath $root -Recurse -Force
    }

    New-Item -ItemType Directory -Path $root -Force | Out-Null
    return $root
}

function Expand-Artifact {
    param([string] $ZipPath, [string] $WorkRoot)

    Assert-Sha256 -Path $ZipPath -Expected $ArtifactSha256 -Label "openslide-bin artifact" | Out-Null
    $extractRoot = Join-Path $WorkRoot "extracted"
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::ExtractToDirectory($ZipPath, $extractRoot)
    return $extractRoot
}

function Resolve-SourceRoot {
    $workRoot = Get-WorkRoot

    if ([string]::IsNullOrWhiteSpace($Source)) {
        $uri = [System.Uri]::new($ArtifactUrl)
        if ($uri.Scheme -ne "https") {
            throw "ArtifactUrl must use HTTPS."
        }

        $artifact = Join-Path $workRoot (Split-Path $uri.AbsolutePath -Leaf)
        Invoke-WebRequest -Uri $ArtifactUrl -OutFile $artifact
        return Expand-Artifact -ZipPath $artifact -WorkRoot $workRoot
    }

    $resolved = (Resolve-Path -LiteralPath $Source).Path
    if (Test-Path -LiteralPath $resolved -PathType Leaf) {
        return Expand-Artifact -ZipPath $resolved -WorkRoot $workRoot
    }

    return $resolved
}

$sourceRoot = Resolve-SourceRoot
$library = Get-ChildItem -LiteralPath $sourceRoot -Recurse -File -Filter "libopenslide-1.dll" | Select-Object -First 1
if (-not $library) {
    throw "Could not find libopenslide-1.dll under '$sourceRoot'."
}

$packageRoot = Split-Path -Parent (Split-Path -Parent $library.FullName)
$licenses = Join-Path $packageRoot "licenses"
$versions = Join-Path $packageRoot "versions.json"
foreach ($required in @($licenses, $versions, (Join-Path $licenses "OpenSlide\COPYING.LESSER"))) {
    if (-not (Test-Path -LiteralPath $required)) {
        throw "The openslide-bin package is missing '$required'."
    }
}

$libraryHash = Assert-Sha256 -Path $library.FullName -Expected $ExpectedLibrarySha256 -Label "libopenslide-1.dll"

$destinationFull = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
New-Item -ItemType Directory -Path $destinationFull -Force | Out-Null
$libraryDestination = Join-Path $destinationFull "libopenslide-1.dll"
if ((Test-Path -LiteralPath $libraryDestination) -and -not $Force) {
    throw "Destination already contains libopenslide-1.dll. Re-run with -Force to overwrite it."
}

Copy-Item -LiteralPath $library.FullName -Destination $libraryDestination -Force
Copy-Item -LiteralPath $versions -Destination (Join-Path $destinationFull "versions.json") -Force
$licensesDestination = Join-Path $destinationFull "licenses"
if (Test-Path -LiteralPath $licensesDestination) {
    Remove-Item -LiteralPath $licensesDestination -Recurse -Force
}
Copy-Item -LiteralPath $licenses -Destination $licensesDestination -Recurse -Force

Assert-Sha256 -Path $libraryDestination -Expected $ExpectedLibrarySha256 -Label "staged libopenslide-1.dll" | Out-Null
$stagedBytes = (Get-ChildItem -LiteralPath $destinationFull -Recurse -File | Measure-Object -Property Length -Sum).Sum

Write-Host "OpenSlide Lab Pack staged."
Write-Host "Source root:          $sourceRoot"
Write-Host "Destination:          $destinationFull"
Write-Host "Artifact URL:         $ArtifactUrl"
Write-Host "Artifact SHA-256:     $($ArtifactSha256.ToLowerInvariant())"
Write-Host "libopenslide SHA-256: $libraryHash"
Write-Host "Staged bytes:         $stagedBytes"
Write-Host "Turn on Settings > Advanced > Open whole-slide images (Lab Pack) to use it."
