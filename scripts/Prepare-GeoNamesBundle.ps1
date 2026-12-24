[CmdletBinding()]
param(
    [string] $Destination = "",
    [string] $BaseUrl = "https://download.geonames.org/export/dump",
    [string] $Dataset = "cities5000"
)

# Builds the offline place-name table the viewer uses to name the town nearest a photo's GPS
# position. GeoNames rebuilds these dumps daily and keeps no versioned copies, so the generated
# table is committed and PROVENANCE.txt records the date and the SHA-256 of every input; run this
# again to refresh it. Data: GeoNames (https://www.geonames.org/), CC BY 4.0.

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.IO.Compression.FileSystem

if ([string]::IsNullOrWhiteSpace($Destination)) {
    $Destination = Join-Path $PSScriptRoot "..\src\Images\Codecs\GeoNames"
}

$work = Join-Path ([System.IO.Path]::GetTempPath()) ("images-geonames-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $work | Out-Null

function Get-Dump([string] $Name) {
    $target = Join-Path $work $Name
    Invoke-WebRequest -Uri "$BaseUrl/$Name" -OutFile $target -UseBasicParsing
    return $target
}

function Get-Sha256([string] $Path) {
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

try {
    $zip = Get-Dump "$Dataset.zip"
    $admin1 = Get-Dump "admin1CodesASCII.txt"
    $countries = Get-Dump "countryInfo.txt"
    [System.IO.Compression.ZipFile]::ExtractToDirectory($zip, $work)
    $cities = Join-Path $work "$Dataset.txt"
    if (-not (Test-Path -LiteralPath $cities)) {
        throw "$Dataset.zip did not hold $Dataset.txt."
    }

    $utf8 = New-Object System.Text.UTF8Encoding($false)

    # admin1CodesASCII.txt: "US.FL<TAB>Florida<TAB>Florida<TAB>4155751"
    $regions = @{}
    foreach ($line in [System.IO.File]::ReadLines($admin1, $utf8)) {
        $parts = $line.Split("`t")
        if ($parts.Length -ge 2) { $regions[$parts[0]] = $parts[1] }
    }

    # countryInfo.txt: comment lines start with '#'; column 0 is the ISO code, column 4 the name.
    $countryNames = @{}
    foreach ($line in [System.IO.File]::ReadLines($countries, $utf8)) {
        if ($line.StartsWith("#")) { continue }
        $parts = $line.Split("`t")
        if ($parts.Length -ge 5) { $countryNames[$parts[0]] = $parts[4] }
    }

    New-Item -ItemType Directory -Force -Path $Destination | Out-Null
    $output = Join-Path $Destination "cities.tsv.gz"
    $invariant = [System.Globalization.CultureInfo]::InvariantCulture
    $rows = 0
    $file = [System.IO.File]::Create($output)
    try {
        $gzip = New-Object System.IO.Compression.GZipStream($file, [System.IO.Compression.CompressionLevel]::SmallestSize)
        $writer = New-Object System.IO.StreamWriter($gzip, $utf8)
        $writer.NewLine = "`n"
        # cities*.txt columns: 1 name, 4 latitude, 5 longitude, 8 country code, 10 admin1 code.
        foreach ($line in [System.IO.File]::ReadLines($cities, $utf8)) {
            $parts = $line.Split("`t")
            if ($parts.Length -lt 11) { continue }
            $country = $parts[8]
            $region = $regions["$country.$($parts[10])"]
            $lat = [double]::Parse($parts[4], $invariant).ToString("0.####", $invariant)
            $lon = [double]::Parse($parts[5], $invariant).ToString("0.####", $invariant)
            $writer.WriteLine("$($parts[1])`t$region`t$($countryNames[$country])`t$lat`t$lon")
            $rows++
        }
        $writer.Dispose()
    }
    finally {
        $file.Dispose()
    }

    $provenance = @(
        "Place names: GeoNames $Dataset, admin1CodesASCII and countryInfo",
        "Source: $BaseUrl/ (https://www.geonames.org/)",
        "License: Creative Commons Attribution 4.0 (https://creativecommons.org/licenses/by/4.0/)",
        "Attribution: Contains data from GeoNames (https://www.geonames.org/), licensed under CC BY 4.0.",
        "Downloaded (UTC): $([DateTime]::UtcNow.ToString('yyyy-MM-dd'))",
        "SHA-256 $Dataset.zip: $(Get-Sha256 $zip)",
        "SHA-256 admin1CodesASCII.txt: $(Get-Sha256 $admin1)",
        "SHA-256 countryInfo.txt: $(Get-Sha256 $countries)",
        "SHA-256 cities.tsv.gz: $(Get-Sha256 $output)",
        "Places: $rows",
        "Columns: name, first-level region, country, latitude, longitude (tab-separated, UTF-8, gzip)",
        "Refresh: scripts/Prepare-GeoNamesBundle.ps1"
    )
    [System.IO.File]::WriteAllLines((Join-Path $Destination "PROVENANCE.txt"), $provenance, $utf8)
    Write-Host "Wrote $rows places to $output"
}
finally {
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
