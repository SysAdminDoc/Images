[CmdletBinding()]
param(
    [string] $Source,
    [string] $Destination = "",
    [string] $ArtifactUrl = "https://files.pythonhosted.org/packages/18/f7/eaeac9b63ee0dfd30b10abe36ded82e94d5f6d3c4c49796d8fe80cd779e1/openimageio-3.2.4.0-cp312-cp312-win_amd64.whl",
    [string] $ArtifactSha256 = "4119acc32a40c9a99ece756cb79ddd7615389f06d67b119873487a28e220911c",
    [string] $ExpectedVersion = "3.2.4.0",
    [switch] $Force
)

# Stages OpenImageIO's oiiotool and idiff in src/Images/Codecs/OpenImageIO, where the app looks for
# them. They come from the official OpenImageIO wheel on PyPI, which carries the command-line
# tools and every DLL they load; no Python is needed to run them. The wheel is checked against a
# pinned SHA-256, and the staged oiiotool must report the expected version.

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($Destination)) {
    $Destination = Join-Path $PSScriptRoot "..\src\Images\Codecs\OpenImageIO"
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

$workRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("images-oiio-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $workRoot -Force | Out-Null

try {
    if ([string]::IsNullOrWhiteSpace($Source)) {
        $uri = [System.Uri]::new($ArtifactUrl)
        if ($uri.Scheme -ne "https") {
            throw "ArtifactUrl must use HTTPS."
        }

        $artifact = Join-Path $workRoot (Split-Path $uri.AbsolutePath -Leaf)
        Invoke-WebRequest -Uri $ArtifactUrl -OutFile $artifact
    }
    else {
        $artifact = (Resolve-Path -LiteralPath $Source).Path
    }

    $artifactHash = Assert-Sha256 -Path $artifact -Expected $ArtifactSha256 -Label "OpenImageIO wheel"

    # A wheel is a zip; Expand-Archive only accepts the .zip extension.
    $zip = Join-Path $workRoot "openimageio.zip"
    Copy-Item -LiteralPath $artifact -Destination $zip
    $extractRoot = Join-Path $workRoot "extracted"
    Expand-Archive -LiteralPath $zip -DestinationPath $extractRoot -Force

    $bin = Join-Path $extractRoot "OpenImageIO\bin"
    foreach ($tool in "oiiotool.exe", "idiff.exe") {
        if (-not (Test-Path -LiteralPath (Join-Path $bin $tool))) {
            throw "The wheel has no OpenImageIO\bin\$tool."
        }
    }

    $destinationFull = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
    New-Item -ItemType Directory -Path $destinationFull -Force | Out-Null
    if ((Test-Path -LiteralPath (Join-Path $destinationFull "oiiotool.exe")) -and -not $Force) {
        throw "Destination already has oiiotool.exe. Re-run with -Force to replace it."
    }

    # The library DLLs carry their version in their names, so the old bundle's files go first.
    # Left behind, an old OpenEXR DLL would count as the bundle's OpenEXR and hold EXR back.
    # README.txt is the checked-in note and stays.
    Get-ChildItem -LiteralPath $destinationFull -File |
        Where-Object { $_.Extension -in ".dll", ".exe" -or $_.Name -eq "PROVENANCE.txt" } |
        Remove-Item -Force
    $oldLicenses = Join-Path $destinationFull "licenses"
    if (Test-Path -LiteralPath $oldLicenses) {
        Remove-Item -LiteralPath $oldLicenses -Recurse -Force
    }

    # The two tools and the DLLs they load. maketx and the Python module stay out.
    Copy-Item -LiteralPath (Join-Path $bin "oiiotool.exe"), (Join-Path $bin "idiff.exe") -Destination $destinationFull -Force
    Get-ChildItem -LiteralPath $bin -Filter "*.dll" | Copy-Item -Destination $destinationFull -Force

    # The wheel relies on the Visual C++ 2015-2022 runtime. Copy it beside the tools so they run
    # on a PC without the redistributable installed (app-local deployment of these files is allowed).
    foreach ($runtime in "msvcp140.dll", "vcruntime140.dll", "vcruntime140_1.dll") {
        $systemCopy = Join-Path ([Environment]::GetFolderPath("System")) $runtime
        if (-not (Test-Path -LiteralPath $systemCopy)) {
            throw "$runtime is missing from System32. Install the Visual C++ 2015-2022 x64 redistributable first."
        }
        Copy-Item -LiteralPath $systemCopy -Destination $destinationFull -Force
    }

    $licenses = Join-Path $destinationFull "licenses"
    New-Item -ItemType Directory -Path $licenses -Force | Out-Null
    Get-ChildItem -LiteralPath $extractRoot -Directory -Filter "*.dist-info" |
        ForEach-Object { Get-ChildItem -LiteralPath (Join-Path $_.FullName "licenses") -File } |
        Copy-Item -Destination $licenses -Force

    $oiiotool = Join-Path $destinationFull "oiiotool.exe"
    $version = (& $oiiotool --version | Select-Object -First 1).Trim()
    if ($version -ne $ExpectedVersion) {
        throw "Staged oiiotool reports '$version', expected '$ExpectedVersion'."
    }

    # Images sends multi-part and deep EXR to oiiotool only when the bundle's OpenEXR has the
    # fixes for GHSA-frx8-5p4h-j8m7 and GHSA-hjw7-cqx6-rwq5. It reads the version the same way,
    # from the DLL names, and the oldest one counts.
    $minimumOpenExr = [version]"3.5.5"
    $openExr = Get-ChildItem -LiteralPath $destinationFull -Filter "OpenEXR*.dll" |
        ForEach-Object {
            if ($_.Name -match '^OpenEXR(?:Core|Util)?_v_(\d+)_(\d+)_(\d+)_') {
                [version]("{0}.{1}.{2}" -f $Matches[1], $Matches[2], $Matches[3])
            }
        } |
        Sort-Object |
        Select-Object -First 1
    $openExrText = if ($openExr) { $openExr.ToString() } else { "unknown" }

    $files = Get-ChildItem -LiteralPath $destinationFull -File | Sort-Object Name
    $sizeMiB = [math]::Round((($files | Measure-Object Length -Sum).Sum) / 1MB, 1)
    $lines = @(
        "OpenImageIO $version command-line tools (oiiotool, idiff)",
        "Source: $ArtifactUrl",
        "Wheel SHA-256: $artifactHash",
        "OpenEXR: $openExrText",
        "License: Apache-2.0 (licenses\LICENSE.md); bundled libraries in licenses\THIRD-PARTY.md",
        "Visual C++ runtime copied from this PC's System32.",
        "Size: $sizeMiB MiB",
        "",
        "Files:"
    )
    foreach ($file in $files) {
        if ($file.Name -eq "PROVENANCE.txt") { continue }
        $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        $lines += "  $($file.Name)  $($file.Length)  $hash"
    }
    Set-Content -LiteralPath (Join-Path $destinationFull "PROVENANCE.txt") -Value $lines -Encoding utf8

    Write-Host "OpenImageIO tools staged."
    Write-Host "Destination:      $destinationFull"
    Write-Host "Version:          $version"
    Write-Host "Wheel SHA-256:    $artifactHash"
    Write-Host "Size:             $sizeMiB MiB"
    Write-Host "OpenEXR:          $openExrText"
    if (-not $openExr -or $openExr -lt $minimumOpenExr) {
        Write-Warning "This bundle's OpenEXR is older than $minimumOpenExr, so Images keeps multi-part and deep EXR on its built-in decoder. DPX, Cineon and idiff work as usual."
    }
}
finally {
    Remove-Item -LiteralPath $workRoot -Recurse -Force -ErrorAction SilentlyContinue
}
