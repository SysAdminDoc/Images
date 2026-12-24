[CmdletBinding()]
param(
    [string] $Destination = "",
    [switch] $IncludeLarge
)
# Downloads real whole-slide scans from the OpenSlide test data (https://openslide.org/demo/ and
# openslide.cs.cmu.edu/download/openslide-testdata/) for WholeSlideTests, one per vendor format,
# plus slidetool.exe from the same openslide-bin release the Lab Pack uses, which the tests ask
# for OpenSlide's own read of a region. The Leica fluorescence scan is one OpenSlide can't read,
# for the test of that message. Every file is pinned by SHA-256. When the OpenSlide host
# doesn't answer, the Internet Archive's copy is tried. Files over 500 MB are fetched only with
# -IncludeLarge. Nothing here is committed: the folder is git-ignored.
$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
if ([string]::IsNullOrWhiteSpace($Destination)) {
    $Destination = Join-Path $PSScriptRoot "..\tests\Images.Tests\Fixtures\slides"
}
$Destination = [System.IO.Path]::GetFullPath($Destination)
New-Item -ItemType Directory -Path $Destination -Force | Out-Null

$base = "https://openslide.cs.cmu.edu/download/openslide-testdata"
# Path under the test data, size in bytes, SHA-256, licence (from the test data's index.json).
$slides = @(
    @{ Path = "Aperio/CMU-1-Small-Region.svs"; Size = 1938955; Sha256 = "ed92d5a9f2e86df67640d6f92ce3e231419ce127131697fbbce42ad5e002c8a7"; License = "CC0-1.0" },
    @{ Path = "Hamamatsu/CMU-1.ndpi"; Size = 198030965; Sha256 = "edf4a1ccf395c7000ae93ad3b44c07d97043810e00be0c1d167dd09bbe436e46"; License = "CC0-1.0" },
    @{ Path = "Hamamatsu-vms/CMU-1.zip"; Size = 646851266; Sha256 = "bc63f85e3de63711fd649e70ab605ef1bf81bc2e2ca2ae82e295dfaa19fddfcd"; License = "CC0-1.0" },
    @{ Path = "Leica/Leica-1.scn"; Size = 291812870; Sha256 = "63a3c00fef5215497a9725cf19092a93f7f5ff855ce8561af74b087631831a97"; License = "distributable" },
    @{ Path = "Leica/Leica-Fluorescence-1.scn"; Size = 21740518; Sha256 = "a9037f7d683dc0a95e2e5f33bceee71f0449042e70e6d1421ca580bcd97a023a"; License = "distributable" },
    @{ Path = "Mirax/CMU-1-Saved-1_16.zip"; Size = 3754715; Sha256 = "5bf66d612475e30bdc46e0f16e8e88558e02fb1fd3cb83bfd804366462b842bc"; License = "CC0-1.0" },
    @{ Path = "Ventana/OS-2.bif"; Size = 2717833684; Sha256 = "8c0bcfe258574e1ec5640d280f9c5b664b76840f52b9cdcd321ec690c113dbd2"; License = "CC0-1.0" }
)
# The Lab Pack's openslide-bin release (scripts/Prepare-OpenSlideBundle.ps1), for slidetool.exe.
$tools = @{
    Url = "https://github.com/openslide/openslide-bin/releases/download/v4.0.1.2/openslide-bin-4.0.1.2-windows-x64.zip"
    Sha256 = "841bef094e1504a831caaaf767a969be436e30d84bc16a33f4d941953409c150"
}

function Test-Sha256([string] $Path, [string] $Expected) {
    (Test-Path -LiteralPath $Path) -and
        (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant() -eq $Expected.ToLowerInvariant()
}

function Get-Pinned([string[]] $Urls, [string] $Target, [string] $Sha256) {
    if (Test-Sha256 $Target $Sha256) {
        return $true
    }
    $partial = "$Target.part"
    foreach ($url in $Urls) {
        try {
            Invoke-WebRequest -Uri $url -OutFile $partial -TimeoutSec 1800 -UserAgent "Images-test-fixtures"
            if (Test-Sha256 $partial $Sha256) {
                Move-Item -LiteralPath $partial -Destination $Target -Force
                return $true
            }
            Write-Warning "$url gave a file with the wrong SHA-256."
        }
        catch {
            Write-Warning "$url failed: $($_.Exception.Message)"
        }
        Remove-Item -LiteralPath $partial -Force -ErrorAction SilentlyContinue
    }
    return $false
}

$missing = @()
foreach ($slide in $slides) {
    $target = Join-Path $Destination ($slide.Path -replace '/', '\')
    if ($slide.Size -gt 500MB -and -not $IncludeLarge -and -not (Test-Path -LiteralPath $target)) {
        Write-Host "skipped $($slide.Path) ($([math]::Round($slide.Size / 1MB)) MB; pass -IncludeLarge)"
        continue
    }
    New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
    $primary = "$base/$($slide.Path)"
    if (-not (Get-Pinned @($primary, "https://web.archive.org/web/2026id_/$primary") $target $slide.Sha256)) {
        $missing += $slide.Path
        continue
    }
    if ($target.EndsWith(".zip", [StringComparison]::OrdinalIgnoreCase)) {
        $folder = [System.IO.Path]::ChangeExtension($target, $null).TrimEnd('.')
        if (-not (Test-Path -LiteralPath $folder)) {
            Expand-Archive -LiteralPath $target -DestinationPath $folder
        }
    }
    Write-Host "ok $($slide.Path)"
}

$toolFolder = Join-Path $Destination "slidetool"
$slidetool = Join-Path $toolFolder "slidetool.exe"
if (-not (Test-Path -LiteralPath $slidetool)) {
    $zip = Join-Path $Destination "openslide-bin.zip"
    if (Get-Pinned @($tools.Url) $zip $tools.Sha256) {
        $extract = Join-Path $Destination "openslide-bin"
        Expand-Archive -LiteralPath $zip -DestinationPath $extract -Force
        New-Item -ItemType Directory -Path $toolFolder -Force | Out-Null
        $bin = Get-ChildItem -LiteralPath $extract -Recurse -Directory -Filter bin | Select-Object -First 1
        Copy-Item -LiteralPath (Join-Path $bin.FullName "slidetool.exe"), (Join-Path $bin.FullName "libopenslide-1.dll") -Destination $toolFolder
        Remove-Item -LiteralPath $extract -Recurse -Force
        Remove-Item -LiteralPath $zip -Force
        Write-Host "ok slidetool"
    }
    else {
        $missing += "slidetool"
    }
}

if ($missing.Count -gt 0) {
    Write-Warning "Not fetched: $($missing -join ', '). The tests for those formats skip."
    exit 1
}
