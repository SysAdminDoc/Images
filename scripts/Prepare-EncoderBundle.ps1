[CmdletBinding()]
param(
    # A folder that already holds the pinned archives (matched by SHA-256, any file name).
    # Without it the archives are downloaded from the pinned HTTPS URLs.
    [string] $Source,
    [string] $Destination = "",
    [string] $PinsPath = "",
    # Stage or check only these tools (oxipng, cwebp, avifenc, cjxl, and the ssimulacra2 and
    # butteraugli_main quality scores). Default: all of them.
    [string[]] $Encoder = @(),
    # Check what is already staged against the pins instead of staging.
    [switch] $VerifyOnly,
    # With -VerifyOnly, also fail when a pinned encoder is not staged.
    [switch] $RequireAll,
    [switch] $Force
)

$ErrorActionPreference = "Stop"

# $PSScriptRoot is still empty while Windows PowerShell binds param() defaults.
if ([string]::IsNullOrWhiteSpace($Destination)) {
    $Destination = Join-Path $PSScriptRoot "..\src\Images\Codecs\Encoders"
}
if ([string]::IsNullOrWhiteSpace($PinsPath)) {
    $PinsPath = Join-Path $PSScriptRoot "..\src\Images\Codecs\Encoders\encoders.json"
}

function Get-Sha256 {
    param([Parameter(Mandatory = $true)] [string] $Path)
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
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

    $actual = Get-Sha256 -Path $Path
    $expectedLower = $Expected.ToLowerInvariant()
    if ($actual -ne $expectedLower) {
        throw "$Label SHA-256 mismatch. Expected $expectedLower, got $actual."
    }

    return $actual
}

function Read-Pins {
    $resolved = (Resolve-Path -LiteralPath $PinsPath).Path
    $pins = Get-Content -Raw -LiteralPath $resolved | ConvertFrom-Json
    # The quality-score tools stage the same way; the app reads only "encoders" as export encoders.
    $all = @($pins.encoders) + @($pins.metrics | Where-Object { $_ })
    if ($all.Count -eq 0) {
        throw "No encoders are pinned in $resolved."
    }

    if ($Encoder.Count -eq 0) {
        return $all
    }

    $chosen = @()
    foreach ($name in $Encoder) {
        $match = $all | Where-Object { $_.name -eq $name } | Select-Object -First 1
        if (-not $match) {
            throw "Unknown encoder '$name'. Pinned encoders: $(($all | ForEach-Object { $_.name }) -join ', ')."
        }
        $chosen += $match
    }
    return $chosen
}

function Get-WorkRoot {
    return Join-Path (Split-Path -Parent $PSScriptRoot) ".tmp-encoder-bundle"
}

$script:ArtifactCache = @{}
$script:SourceIndex = $null

function Get-SourceIndex {
    if ($null -ne $script:SourceIndex) {
        return $script:SourceIndex
    }

    $index = @{}
    $root = (Resolve-Path -LiteralPath $Source).Path
    foreach ($file in Get-ChildItem -LiteralPath $root -Recurse -File) {
        $hash = Get-Sha256 -Path $file.FullName
        if (-not $index.ContainsKey($hash)) {
            $index[$hash] = $file.FullName
        }
    }
    $script:SourceIndex = $index
    return $index
}

# Returns a local, hash-checked copy of one pinned archive. Each download gets its own empty folder.
function Resolve-Artifact {
    param(
        [Parameter(Mandatory = $true)] [string] $Url,
        [Parameter(Mandatory = $true)] [string] $Sha256
    )

    $key = $Sha256.ToLowerInvariant()
    if ($script:ArtifactCache.ContainsKey($key)) {
        return $script:ArtifactCache[$key]
    }

    if (-not [string]::IsNullOrWhiteSpace($Source)) {
        $index = Get-SourceIndex
        if (-not $index.ContainsKey($key)) {
            throw "No file under '$Source' has the pinned SHA-256 $key of $Url."
        }
        $path = $index[$key]
    } else {
        $uri = [System.Uri]::new($Url)
        if ($uri.Scheme -ne "https") {
            throw "Artifact URL must use HTTPS: $Url"
        }

        $folder = Join-Path (Get-WorkRoot) $key.Substring(0, 16)
        New-Item -ItemType Directory -Path $folder -Force | Out-Null
        $path = Join-Path $folder (Split-Path $uri.AbsolutePath -Leaf)
        if (-not (Test-Path -LiteralPath $path) -or (Get-Sha256 -Path $path) -ne $key) {
            Invoke-WebRequest -Uri $Url -OutFile $path -UseBasicParsing
        }
    }

    Assert-Sha256 -Path $path -Expected $key -Label $Url | Out-Null
    $script:ArtifactCache[$key] = $path
    return $path
}

function Get-SevenZipPath {
    $candidates = @(
        (Get-Command 7z.exe -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty Source),
        (Join-Path $env:ProgramFiles "7-Zip\7z.exe"),
        $(if (${env:ProgramFiles(x86)}) { Join-Path ${env:ProgramFiles(x86)} "7-Zip\7z.exe" })
    ) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }

    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate) {
            return (Resolve-Path -LiteralPath $candidate).Path
        }
    }

    throw "7-Zip was not found. Install 7-Zip or put 7z.exe on PATH; the libjxl archive uses Deflate64, which Windows PowerShell cannot read."
}

function Test-ZipArchive {
    param([Parameter(Mandatory = $true)] [string] $Path)

    $stream = [System.IO.File]::OpenRead($Path)
    try {
        $header = New-Object byte[] 4
        $read = $stream.Read($header, 0, 4)
        return $read -eq 4 -and $header[0] -eq 0x50 -and $header[1] -eq 0x4B -and $header[2] -eq 0x03 -and $header[3] -eq 0x04
    } finally {
        $stream.Dispose()
    }
}

# Copies one named entry out of an archive into an empty folder, without unpacking the rest of it.
# Zips go through 7-Zip; tar archives (.tar.gz, .tar.xz, .crate) through the tar.exe that ships with Windows.
function Copy-ArchiveEntry {
    param(
        [Parameter(Mandatory = $true)] [string] $ArchivePath,
        [Parameter(Mandatory = $true)] [string] $EntryPath,
        [Parameter(Mandatory = $true)] [string] $Target
    )

    if ($EntryPath.StartsWith("-") -or $EntryPath.StartsWith("/") -or $EntryPath.Contains("..")) {
        throw "Archive entry path '$EntryPath' must be relative and must not start with '-'."
    }

    $wanted = $EntryPath.Replace('/', '\')
    $extractFolder = Join-Path (Split-Path -Parent $Target) ("entry-" + [Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Path $extractFolder -Force | Out-Null
    try {
        if (Test-ZipArchive -Path $ArchivePath) {
            $sevenZip = Get-SevenZipPath
            & $sevenZip e -y "-o$extractFolder" -- $ArchivePath $wanted | Out-Null
            $extracted = Join-Path $extractFolder (Split-Path $wanted -Leaf)
            $tool = "7-Zip"
        } else {
            $tar = Join-Path $env:SystemRoot "System32\tar.exe"
            if (-not (Test-Path -LiteralPath $tar)) {
                throw "tar.exe was not found in System32; it ships with Windows 10 1803 and later."
            }
            & $tar -xf $ArchivePath -C $extractFolder $EntryPath | Out-Null
            $extracted = Join-Path $extractFolder $wanted
            $tool = "tar"
        }
        if ($LASTEXITCODE -ne 0) {
            throw "$tool could not extract '$EntryPath' from $ArchivePath (exit code $LASTEXITCODE)."
        }

        if (-not (Test-Path -LiteralPath $extracted -PathType Leaf)) {
            throw "Could not find '$EntryPath' in $ArchivePath."
        }
        Move-Item -LiteralPath $extracted -Destination $Target -Force
    } finally {
        Remove-Item -LiteralPath $extractFolder -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Test-StagedEncoder {
    param(
        [Parameter(Mandatory = $true)] $Pin,
        [Parameter(Mandatory = $true)] [string] $Folder
    )

    $exe = Join-Path $Folder $Pin.executable
    if (-not (Test-Path -LiteralPath $exe)) {
        return "missing"
    }

    $actual = Get-Sha256 -Path $exe
    if ($actual -ne $Pin.executableSha256.ToLowerInvariant()) {
        throw "$($Pin.executable) in '$Folder' does not match the pinned $($Pin.name) $($Pin.version) SHA-256. Expected $($Pin.executableSha256.ToLowerInvariant()), got $actual."
    }

    foreach ($license in @($Pin.licenseFiles)) {
        $licensePath = Join-Path $Folder $license.stagedAs
        if (-not (Test-Path -LiteralPath $licensePath)) {
            throw "$($Pin.name) is staged in '$Folder' without its licence file $($license.stagedAs)."
        }
        Assert-Sha256 -Path $licensePath -Expected $license.sha256 -Label "staged $($license.stagedAs)" | Out-Null
    }

    return "ok"
}

function Write-Provenance {
    param(
        [Parameter(Mandatory = $true)] [string] $Folder,
        [Parameter(Mandatory = $true)] $AllPins
    )

    $lines = @(
        "# Export encoder bundle provenance",
        "",
        "Generated by scripts\Prepare-EncoderBundle.ps1 from src\Images\Codecs\Encoders\encoders.json.",
        "Images checks each executable against the pinned SHA-256 before it runs it and uses Magick.NET otherwise.",
        ""
    )

    foreach ($pin in $AllPins) {
        $exe = Join-Path $Folder $pin.executable
        if (-not (Test-Path -LiteralPath $exe)) {
            continue
        }

        $lines += "## $($pin.name) $($pin.version) ($($pin.format))"
        $lines += ""
        $lines += "- Licence: $($pin.license)"
        $lines += "- Release: $($pin.release)"
        $lines += "- Artifact: $($pin.artifact)"
        $lines += "- Artifact SHA-256: ``$($pin.artifactSha256)``"
        $lines += "- Executable in artifact: ``$($pin.executableInArtifact)``"
        $lines += "- ``$($pin.executable)`` SHA-256: ``$($pin.executableSha256)``"
        $lines += "- Links: $($pin.links)"
        if ($pin.needs) {
            $lines += "- Needs: $($pin.needs)"
        }
        foreach ($license in @($pin.licenseFiles)) {
            $from = if ([string]::IsNullOrWhiteSpace($license.pathInArtifact)) { $license.artifact } else { "``$($license.pathInArtifact)`` in $($license.artifact)" }
            $lines += "- Licence file ``$($license.stagedAs)`` from $from (SHA-256 ``$($license.sha256)``)"
            if ($license.note) {
                $lines += "  $($license.note)"
            }
        }
        $lines += ""
    }

    $path = Join-Path $Folder "PROVENANCE.md"
    [System.IO.File]::WriteAllText($path, (($lines -join "`n") + "`n"), [System.Text.UTF8Encoding]::new($false))
}

$pins = Read-Pins
$destinationFull = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)

if ($VerifyOnly) {
    $missing = @()
    foreach ($pin in $pins) {
        $state = Test-StagedEncoder -Pin $pin -Folder $destinationFull
        if ($state -eq "missing") {
            $missing += $pin.name
            Write-Host "$($pin.name): not staged"
        } else {
            Write-Host "$($pin.name) $($pin.version): staged, SHA-256 matches the pin"
        }
    }

    if ($RequireAll -and $missing.Count -gt 0) {
        throw "Pinned encoders are not staged in '$destinationFull': $($missing -join ', '). Every release carries all of them: run scripts\Prepare-EncoderBundle.ps1 -Force, then publish again."
    }

    Write-Host "Encoder bundle in '$destinationFull' matches the pins."
    return
}

New-Item -ItemType Directory -Path $destinationFull -Force | Out-Null
$workRoot = Get-WorkRoot
$entryRoot = Join-Path $workRoot "entries"
New-Item -ItemType Directory -Path $entryRoot -Force | Out-Null

foreach ($pin in $pins) {
    $exeTarget = Join-Path $destinationFull $pin.executable
    if ((Test-Path -LiteralPath $exeTarget) -and -not $Force) {
        throw "Destination already contains $($pin.executable). Re-run with -Force to overwrite it."
    }

    $artifact = Resolve-Artifact -Url $pin.artifact -Sha256 $pin.artifactSha256
    $entryFolder = Join-Path $entryRoot $pin.name
    if (Test-Path -LiteralPath $entryFolder) {
        Remove-Item -LiteralPath $entryFolder -Recurse -Force
    }
    New-Item -ItemType Directory -Path $entryFolder -Force | Out-Null

    $exeEntry = Join-Path $entryFolder $pin.executable
    Copy-ArchiveEntry -ArchivePath $artifact -EntryPath $pin.executableInArtifact -Target $exeEntry
    Assert-Sha256 -Path $exeEntry -Expected $pin.executableSha256 -Label "$($pin.name) $($pin.executable)" | Out-Null

    foreach ($license in @($pin.licenseFiles)) {
        $licenseArtifact = Resolve-Artifact -Url $license.artifact -Sha256 $license.artifactSha256
        $licenseEntry = Join-Path $entryFolder $license.stagedAs
        if ([string]::IsNullOrWhiteSpace($license.pathInArtifact)) {
            # No path inside an archive: the pinned download is the licence text itself.
            Copy-Item -LiteralPath $licenseArtifact -Destination $licenseEntry -Force
        } else {
            Copy-ArchiveEntry -ArchivePath $licenseArtifact -EntryPath $license.pathInArtifact -Target $licenseEntry
        }
        Assert-Sha256 -Path $licenseEntry -Expected $license.sha256 -Label "$($pin.name) $($license.stagedAs)" | Out-Null
        Copy-Item -LiteralPath $licenseEntry -Destination (Join-Path $destinationFull $license.stagedAs) -Force
    }

    Copy-Item -LiteralPath $exeEntry -Destination $exeTarget -Force
    Test-StagedEncoder -Pin $pin -Folder $destinationFull | Out-Null
    Write-Host "$($pin.name) $($pin.version) staged ($($pin.license)); SHA-256 $($pin.executableSha256.ToLowerInvariant())"
}

$pinsDocument = Get-Content -Raw -LiteralPath (Resolve-Path -LiteralPath $PinsPath).Path | ConvertFrom-Json
$allPins = @($pinsDocument.encoders) + @($pinsDocument.metrics | Where-Object { $_ })
Write-Provenance -Folder $destinationFull -AllPins $allPins

Write-Host "Destination: $destinationFull"
Write-Host "Next: dotnet publish src/Images -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -o publish"
