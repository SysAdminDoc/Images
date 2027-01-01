param(
    [Parameter(Mandatory)]
    [string]$Version,

    [Parameter(Mandatory)]
    [string]$ChecksumFile,

    [string]$OutputDir = "",

    [string]$RepositoryRoot = ""
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($RepositoryRoot)) {
    $RepositoryRoot = Split-Path -Parent $PSScriptRoot
}
$RepositoryRoot = [System.IO.Path]::GetFullPath($RepositoryRoot)

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $RepositoryRoot "packaging"
    $OutputDir = Join-Path $OutputDir "output"
}
New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null

function Set-Utf8NoBomContent {
    param(
        [Parameter(Mandatory)]
        [string]$Path,

        [Parameter(Mandatory)]
        [string]$Value
    )

    $encoding = [System.Text.UTF8Encoding]::new($false)
    [System.IO.File]::WriteAllText($Path, $Value, $encoding)
}

if (-not ($Version -match '^\d+\.\d+\.\d+$')) {
    throw "Version must be in X.Y.Z format. Got: $Version"
}

if (-not (Test-Path -LiteralPath $ChecksumFile)) {
    throw "Checksum file not found: $ChecksumFile"
}

$hashValidationScript = Join-Path $PSScriptRoot "Test-PackageManifestHashes.ps1"
& $hashValidationScript `
    -RepositoryRoot $RepositoryRoot `
    -Version $Version `
    -ChecksumFile $ChecksumFile `
    -SkipCommittedManifests

$checksumContent = Get-Content -LiteralPath $ChecksumFile -Encoding ascii
$hashes = @{}
foreach ($line in $checksumContent) {
    if ($line -match '^([A-Fa-f0-9]{64})\s+(.+)$') {
        $hashes[$Matches[2].Trim()] = $Matches[1].ToUpper()
    }
}

$zipName = "Images-v${Version}-win-x64.zip"
$setupName = "Images-v${Version}-setup-win-x64.exe"

if (-not $hashes.ContainsKey($zipName)) {
    throw "Checksum file missing entry for portable ZIP: $zipName"
}
if (-not $hashes.ContainsKey($setupName)) {
    throw "Checksum file missing entry for installer: $setupName"
}

$zipHash = $hashes[$zipName]
$setupHash = $hashes[$setupName]
$ghBase = "https://github.com/SysAdminDoc/Images/releases/download/v${Version}"

# --- Scoop manifest ---

$scoopDir = Join-Path $OutputDir "scoop"
New-Item -ItemType Directory -Path $scoopDir -Force | Out-Null

$scoopJson = @"
{
  "version": "${Version}",
  "description": "Local-first Windows image viewer with broad codec support and inline rename.",
  "homepage": "https://github.com/SysAdminDoc/Images",
  "license": "MIT",
  "architecture": {
    "64bit": {
      "url": "${ghBase}/${zipName}",
      "hash": "${zipHash}"
    }
  },
  "extract_dir": "Images-v${Version}-win-x64",
  "pre_install": [
    "if (-not (Test-Path (Join-Path `$persist_dir 'Data'))) {",
    "    `$older = Get-ChildItem (Split-Path `$dir) -Directory | Where-Object { `$_.Name -notin @('current', `$version) -and (Test-Path (Join-Path `$_.FullName 'Data')) } | Sort-Object { `$_.Name -as [version] } -Descending | Select-Object -First 1",
    "    if (`$older -and -not (Test-Path (Join-Path `$dir 'Data'))) { Copy-Item (Join-Path `$older.FullName 'Data') (Join-Path `$dir 'Data') -Recurse }",
    "}"
  ],
  "persist": "Data",
  "pre_uninstall": [
    "if (`$subCommand -ne 'update') { Start-Process -FilePath (Join-Path `$dir 'Images.exe') -ArgumentList '--remove-sandboxes' -Wait -WindowStyle Hidden -ErrorAction SilentlyContinue }"
  ],
  "bin": "Images.exe",
  "shortcuts": [
    ["Images.exe", "Images"]
  ],
  "checkver": {
    "github": "https://github.com/SysAdminDoc/Images"
  },
  "autoupdate": {
    "architecture": {
      "64bit": {
        "url": "https://github.com/SysAdminDoc/Images/releases/download/v`$version/Images-v`$version-win-x64.zip"
      }
    },
    "extract_dir": "Images-v`$version-win-x64"
  }
}
"@

Set-Utf8NoBomContent -Path (Join-Path $scoopDir "images.json") -Value $scoopJson

Write-Host "Scoop manifest written to: $(Join-Path $scoopDir 'images.json')"

# --- Summary ---

Write-Host ""
Write-Host "=== Package Manifest Summary ==="
Write-Host "Version:        $Version"
Write-Host "Installer hash: $setupHash"
Write-Host "Portable hash:  $zipHash"
Write-Host ""
Write-Host "Scoop submission:"
Write-Host "  1. Test locally: scoop install $(Join-Path $scoopDir 'images.json')"
Write-Host "  2. Verify:       Images.exe --system-info"
Write-Host "  3. Submit PR to ScoopInstaller/Extras with the manifest"
