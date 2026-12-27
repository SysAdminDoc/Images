[CmdletBinding()]
param(
    # A folder that already holds the three zips, for staging without a download.
    [string] $Source,
    [string] $Destination = "",
    [string] $BaseUrl = "https://naciscdn.org/naturalearth/50m",
    # Check the shapes already in -Destination against the pins and stage nothing. A release
    # always ships the map shapes, so a missing file fails as surely as a wrong one. The pins
    # are written to the output stream, one object per layer, for the diagnostics gate.
    [switch] $VerifyOnly,
    [switch] $Force
)

# Stages the optional map shapes for the photo map: Natural Earth's 1:50m land, country borders
# and state and province borders. Natural Earth is in the public domain
# (https://www.naturalearthdata.com/about/terms-of-use/, read 2026-12-24). Only the .shp
# geometry and each layer's VERSION.txt are kept; Images reads them from this folder and makes no
# network request. Without them the map still shows its pins, on a plain background.

$ErrorActionPreference = "Stop"

# Every archive, and the shape file inside it, is pinned by SHA-256.
$layers = @(
    [pscustomobject]@{
        Name = "ne_50m_land"
        Path = "physical"
        ArchiveSha256 = "0b8e670cf80dce9cbebe2a193bc44ba5602758c22e1fa603980553646d7ff162"
        ShapeSha256 = "140d1419f7ace66bf0ea8ceb068cab544d413170f4e8c48e0a11bde6c978b319"
    },
    [pscustomobject]@{
        Name = "ne_50m_admin_0_boundary_lines_land"
        Path = "cultural"
        ArchiveSha256 = "02f369ae10578c4ce33fc4a08f8cdd69ea11eb39b44d7923e88eb7199aaff8ea"
        ShapeSha256 = "16950c1695e39b2721f0c19ecd3b4be6a13565c6c8cbe61b2b834694984a9c40"
    },
    [pscustomobject]@{
        Name = "ne_50m_admin_1_states_provinces_lines"
        Path = "cultural"
        ArchiveSha256 = "464e762020d198257a07f5f62eb7cbfc287fccbc0a6db788d8068b49844d951e"
        ShapeSha256 = "c117e2f2d2776e2d0504f32be833bbbd9fb7b4683cf70e2298b5cc385a25b883"
    }
)

if ([string]::IsNullOrWhiteSpace($Destination)) {
    $Destination = Join-Path $PSScriptRoot "..\src\Images\Codecs\NaturalEarth"
}

function Assert-Sha256 {
    param(
        [Parameter(Mandatory = $true)] [string] $Path,
        [Parameter(Mandatory = $true)] [string] $Expected,
        [Parameter(Mandatory = $true)] [string] $Label
    )

    $actual = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $Expected.ToLowerInvariant()) {
        throw "$Label SHA-256 mismatch. Expected $Expected, got $actual."
    }

    return $actual
}

$destinationFull = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)

if ($VerifyOnly) {
    $missing = @($layers | Where-Object { -not (Test-Path -LiteralPath (Join-Path $destinationFull "$($_.Name).shp")) } | ForEach-Object { "$($_.Name).shp" })
    if ($missing.Count -gt 0) {
        throw "The map shapes are not staged in '$destinationFull': $($missing -join ', '). Run scripts\Prepare-NaturalEarthBundle.ps1 first."
    }

    foreach ($layer in $layers) {
        Assert-Sha256 -Path (Join-Path $destinationFull "$($layer.Name).shp") -Expected $layer.ShapeSha256 -Label "staged $($layer.Name).shp" | Out-Null
        Write-Host "$($layer.Name).shp: staged, SHA-256 matches the pin"
        $layer
    }
    return
}

$uri = [System.Uri]::new($BaseUrl)
if ($uri.Scheme -ne "https") {
    throw "BaseUrl must use HTTPS."
}

$existing = @($layers | Where-Object { Test-Path -LiteralPath (Join-Path $destinationFull "$($_.Name).shp") })
if ($existing.Count -gt 0 -and -not $Force) {
    throw "Destination already holds the map shapes. Re-run with -Force to overwrite them."
}

$workRoot = Join-Path (Split-Path -Parent $PSScriptRoot) ".tmp-naturalearth-bundle"
if (Test-Path -LiteralPath $workRoot) {
    Remove-Item -LiteralPath $workRoot -Recurse -Force
}
New-Item -ItemType Directory -Path $workRoot -Force | Out-Null

try {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    New-Item -ItemType Directory -Path $destinationFull -Force | Out-Null
    $provenance = [System.Collections.Generic.List[string]]::new()
    $provenance.Add("Map shapes: Natural Earth 1:50m land, admin 0 boundary lines (land) and admin 1 state and province lines")
    $provenance.Add("Source: $BaseUrl/ (https://www.naturalearthdata.com/)")
    $provenance.Add("Terms: public domain. ""All versions of Natural Earth raster + vector map data found on this website are in the public domain."" (https://www.naturalearthdata.com/about/terms-of-use/, read 2026-12-24)")
    $provenance.Add("Credit (optional): Made with Natural Earth.")
    $provenance.Add("Staged (UTC): $([DateTime]::UtcNow.ToString('yyyy-MM-dd'))")

    foreach ($layer in $layers) {
        $archiveName = "$($layer.Name).zip"
        if ([string]::IsNullOrWhiteSpace($Source)) {
            $archive = Join-Path $workRoot $archiveName
            Invoke-WebRequest -Uri "$BaseUrl/$($layer.Path)/$archiveName" -OutFile $archive -UseBasicParsing
        }
        else {
            $archive = Join-Path (Resolve-Path -LiteralPath $Source).Path $archiveName
        }

        $archiveHash = Assert-Sha256 -Path $archive -Expected $layer.ArchiveSha256 -Label $archiveName
        $extracted = Join-Path $workRoot $layer.Name
        [System.IO.Compression.ZipFile]::ExtractToDirectory($archive, $extracted)

        $shape = Join-Path $extracted "$($layer.Name).shp"
        $version = Join-Path $extracted "$($layer.Name).VERSION.txt"
        foreach ($required in @($shape, $version)) {
            if (-not (Test-Path -LiteralPath $required)) {
                throw "$archiveName is missing '$(Split-Path -Leaf $required)'."
            }
        }

        $shapeHash = Assert-Sha256 -Path $shape -Expected $layer.ShapeSha256 -Label "$($layer.Name).shp"
        Copy-Item -LiteralPath $shape -Destination (Join-Path $destinationFull "$($layer.Name).shp") -Force
        Copy-Item -LiteralPath $version -Destination (Join-Path $destinationFull "$($layer.Name).VERSION.txt") -Force
        $layerVersion = (Get-Content -LiteralPath $version -Raw).Trim()
        $provenance.Add("$($layer.Name) $layerVersion")
        $provenance.Add("  SHA-256 $archiveName`: $archiveHash")
        $provenance.Add("  SHA-256 $($layer.Name).shp: $shapeHash")
    }

    $provenance.Add("Refresh: scripts/Prepare-NaturalEarthBundle.ps1")
    $utf8 = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllLines((Join-Path $destinationFull "PROVENANCE.txt"), $provenance, $utf8)

    foreach ($layer in $layers) {
        Assert-Sha256 -Path (Join-Path $destinationFull "$($layer.Name).shp") -Expected $layer.ShapeSha256 -Label "staged $($layer.Name).shp" | Out-Null
    }

    $stagedBytes = (Get-ChildItem -LiteralPath $destinationFull -File | Measure-Object -Property Length -Sum).Sum
    Write-Host "Natural Earth map shapes staged."
    Write-Host "Destination:  $destinationFull"
    Write-Host "Staged bytes: $stagedBytes"
}
finally {
    Remove-Item -LiteralPath $workRoot -Recurse -Force -ErrorAction SilentlyContinue
}
