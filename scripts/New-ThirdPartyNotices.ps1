<#
.SYNOPSIS
Writes THIRD-PARTY-NOTICES.txt into a publish folder.

.DESCRIPTION
Lists every NuGet package the release carries (from the lock files of Images, its script host
and its filter host, the same packages the SBOM is built from), every pack under Codecs in the
folder, and then copies in, word for word, each notice and licence file those packages supply.
Magick.NET's Notice.txt is one of them: the ImageMagick licence asks for its attribution notices
to travel with the binaries. The MIT and Apache 2.0 terms follow at the end.

Images.csproj runs this after every publish, so the file always matches the folder it sits in.
A folder under Codecs that this script has no entry for stops the publish: add one.
#>
param(
    [Parameter(Mandatory)][string]$PackageDir,
    [string]$OutputPath = "",
    [string]$RepositoryRoot = "",
    [string]$NuGetPackageRoot = ""
)

$ErrorActionPreference = "Stop"
$scriptName = Split-Path -Leaf $PSCommandPath

if ([string]::IsNullOrWhiteSpace($RepositoryRoot)) {
    $RepositoryRoot = Split-Path -Parent $PSScriptRoot
}
$RepositoryRoot = [System.IO.Path]::GetFullPath($RepositoryRoot)
$PackageDir = [System.IO.Path]::GetFullPath($PackageDir)
if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path $PackageDir "THIRD-PARTY-NOTICES.txt"
}
if ([string]::IsNullOrWhiteSpace($NuGetPackageRoot)) {
    $NuGetPackageRoot = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE ".nuget\packages" }
}
$NuGetPackageRoot = [System.IO.Path]::GetFullPath($NuGetPackageRoot)

$lockFiles = @(
    "src\Images\packages.lock.json",
    "src\Images.ScriptHost\packages.lock.json",
    "src\Images.FilterHost\packages.lock.json"
)

# Packages whose nuspec leaves the licence out, and the licence their project states.
$licenseOverrides = @{
    "OpenTK.Compute" = "MIT (the OpenTK licence)"
    "OpenTK.Core" = "MIT (the OpenTK licence)"
    "OpenTK.Graphics" = "MIT (the OpenTK licence)"
    "OpenTK.Input" = "MIT (the OpenTK licence)"
    "OpenTK.Mathematics" = "MIT (the OpenTK licence)"
    "OpenTK.OpenAL" = "MIT (the OpenTK licence)"
    "OpenTK.Windowing.Common" = "MIT (the OpenTK licence)"
    "OpenTK.Windowing.Desktop" = "MIT (the OpenTK licence)"
    "OpenTK.Windowing.GraphicsLibraryFramework" = "MIT (the OpenTK licence)"
    "OpenTK.GLWpfControl" = "MIT (https://github.com/varon/GLWpfControl/blob/master/LICENSE.md)"
    "PSFilterHost" = "MS-PL (the full text is in NOTICE)"
}

$noticeFilePattern = '^(?i)(notice|third-?party-?notices|thirdpartynotices|license|licence|copying|copyright)(\.(txt|md|rtf))?$'

function Read-NormalizedText {
    param([Parameter(Mandatory)][string]$Path)
    $text = [System.IO.File]::ReadAllText($Path)
    if ($Path -match '(?i)\.rtf$') {
        $text = ConvertFrom-Rtf $text
    }
    # Stray NULs and byte order marks inside a file would make the result read as binary.
    $text = $text -replace "`r`n", "`n" -replace "`r", "`n" -replace "[\x00-\x08\x0B\x0C\x0E-\x1F\uFEFF]", ""
    return @(($text.TrimEnd() -split "`n") | ForEach-Object { $_.TrimEnd() })
}

# Enough of RTF for a notice: paragraphs, hex escapes and plain text; formatting is dropped.
function ConvertFrom-Rtf {
    param([Parameter(Mandatory)][string]$Rtf)
    $start = $Rtf.IndexOf('\pard')
    $body = if ($start -ge 0) { $Rtf.Substring($start) } else { $Rtf }
    $body = [regex]::Replace($body, '\{\\\*\\fldinst\{[^{}]*\}\}', '')
    # A line break in RTF source only ends a control word, so \par is marked before they go.
    $body = [regex]::Replace($body, '\\par\b ?(\r?\n)?', [string][char]0x1E)
    $body = $body -replace "[`r`n]", ""
    $body = [regex]::Replace($body, "\\'([0-9a-fA-F]{2})", { param($m) [string][char][Convert]::ToInt32($m.Groups[1].Value, 16) })
    $body = [regex]::Replace($body, '\\[a-zA-Z]+-?\d* ?', '')
    return ($body -replace '[{}]', '').Replace([string][char]0x1E, "`n")
}

function Get-ShippedPackages {
    $packages = @{}
    foreach ($relative in $lockFiles) {
        $path = Join-Path $RepositoryRoot $relative
        if (-not (Test-Path -LiteralPath $path)) {
            throw "Lock file not found: $path"
        }
        $lock = Get-Content -Raw -LiteralPath $path | ConvertFrom-Json
        foreach ($framework in $lock.dependencies.PSObject.Properties) {
            foreach ($dependency in $framework.Value.PSObject.Properties) {
                if ($dependency.Value.type -eq "Project") { continue }
                $key = "$($dependency.Name)|$($dependency.Value.resolved)"
                $packages[$key] = [pscustomobject]@{ Id = $dependency.Name; Version = [string]$dependency.Value.resolved }
            }
        }
    }

    $result = foreach ($package in $packages.Values) {
        $folder = Join-Path $NuGetPackageRoot (Join-Path $package.Id.ToLowerInvariant() $package.Version.ToLowerInvariant())
        $nuspecPath = Join-Path $folder "$($package.Id.ToLowerInvariant()).nuspec"
        if (-not (Test-Path -LiteralPath $nuspecPath)) {
            throw "$($package.Id) $($package.Version) is not restored under $NuGetPackageRoot. Restore Images.sln first."
        }
        [xml]$nuspec = Get-Content -Raw -LiteralPath $nuspecPath
        $metadata = $nuspec.package.metadata
        # Build-only packages (reference assemblies, analyzers) put nothing in the release.
        if ([string]$metadata.developmentDependency -eq "true") { continue }

        $license = $metadata.license
        $licenseText = if ($licenseOverrides.ContainsKey($package.Id)) {
            $licenseOverrides[$package.Id]
        } elseif ($null -ne $license -and $license.type -eq "expression") {
            $license.InnerText
        } elseif ($null -ne $license -and $license.type -eq "file") {
            "see $($license.InnerText) in section 3"
        } elseif (-not [string]::IsNullOrWhiteSpace([string]$metadata.licenseUrl)) {
            [string]$metadata.licenseUrl
        } else {
            throw "$($package.Id) $($package.Version) names no licence. Add it to the overrides in $scriptName."
        }

        $copyright = [string]$metadata.copyright
        if ([string]::IsNullOrWhiteSpace($copyright) -and -not [string]::IsNullOrWhiteSpace([string]$metadata.authors)) {
            $copyright = "By $([string]$metadata.authors)"
        }
        $projectUrl = [string]$metadata.projectUrl
        if ([string]::IsNullOrWhiteSpace($projectUrl)) {
            $projectUrl = "https://www.nuget.org/packages/$($package.Id)"
        }
        $notices = @(Get-ChildItem -LiteralPath $folder -File | Where-Object { $_.Name -match $noticeFilePattern } | Sort-Object Name | ForEach-Object {
            [pscustomobject]@{ Name = $_.Name; Path = $_.FullName; Sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
        })

        [pscustomobject]@{
            Id = $package.Id
            Version = $package.Version
            License = $licenseText
            Copyright = $copyright
            Project = $projectUrl
            Notices = $notices
        }
    }

    return @($result | Sort-Object { $_.Id.ToLowerInvariant() }, Version)
}

function Read-Line {
    param([string]$Path, [string]$Pattern)
    if (-not (Test-Path -LiteralPath $Path)) { return $null }
    $match = [regex]::Match((Get-Content -Raw -LiteralPath $Path), $Pattern, [System.Text.RegularExpressions.RegexOptions]::Multiline)
    if ($match.Success) { return $match.Groups[1].Value.Trim() }
    return $null
}

function Get-PackEntry {
    param([Parameter(Mandatory)][System.IO.DirectoryInfo]$Pack)

    $dir = $Pack.FullName
    $label = "Codecs\$($Pack.Name)"
    switch ($Pack.Name) {
        "C2paTool" {
            if (-not (Test-Path -LiteralPath (Join-Path $dir "c2patool.exe"))) {
                return @("$label - c2patool, not in this build.")
            }
            $release = Read-Line (Join-Path $dir "PROVENANCE.txt") '^- Release:\s*(.+)$'
            $license = Read-Line (Join-Path $dir "PROVENANCE.txt") '^- License:\s*(.+)$'
            return @(
                "$label - $release",
                "  Licence: $license",
                "  Project: https://github.com/contentauth/c2patool (built on the c2pa crate, https://github.com/contentauth/c2pa-rs)",
                "  Where it came from: $label\PROVENANCE.txt"
            )
        }
        "C2paTrust" {
            return @(
                "$label - Content Credentials trust lists (public certificates only)",
                "  Licences: CC BY 4.0 and Apache-2.0, as $label\NOTICE gives for each list",
                "  Licence texts: $label\NOTICE and $label\LICENSE-APACHE-2.0.txt"
            )
        }
        "Encoders" {
            $pinsPath = Join-Path $dir "encoders.json"
            if (-not (Test-Path -LiteralPath $pinsPath)) {
                $pinsPath = Join-Path $RepositoryRoot "src\Images\Codecs\Encoders\encoders.json"
            }
            $pins = Get-Content -Raw -LiteralPath $pinsPath | ConvertFrom-Json
            $staged = @(@($pins.encoders) + @($pins.metrics | Where-Object { $_ }) | Where-Object {
                Test-Path -LiteralPath (Join-Path $dir $_.executable)
            })
            if ($staged.Count -eq 0) {
                return @("$label - optional export encoders, none in this build.")
            }
            $lines = @("$label - optional export encoders, unmodified upstream Windows x64 builds")
            foreach ($pin in $staged) {
                $lines += "  $($pin.name) $($pin.version) - $($pin.license)"
                $lines += "    $label\$($pin.executable), SHA-256 $($pin.executableSha256)"
                if ($pin.links) { $lines += "    Links: $($pin.links)" }
                $licenceFiles = @($pin.licenseFiles | ForEach-Object { $_.stagedAs })
                if ($licenceFiles.Count -gt 0) { $lines += "    Licence texts: $($licenceFiles -join ', ')" }
            }
            $lines += "  Where each file came from: $label\PROVENANCE.md"
            return $lines
        }
        "GeoNames" {
            return @(
                "$label - place names from GeoNames (https://www.geonames.org/)",
                "  Licence: Creative Commons Attribution 4.0 (https://creativecommons.org/licenses/by/4.0/); attribution in NOTICE",
                "  Where it came from: $label\PROVENANCE.txt"
            )
        }
        "Ghostscript" {
            $dll = Join-Path $dir "bin\gsdll64.dll"
            if (-not (Test-Path -LiteralPath $dll)) {
                return @("$label - Ghostscript, not in this build.")
            }
            $version = (Get-Item -LiteralPath $dll).VersionInfo.ProductVersion
            $source = Read-Line (Join-Path $RepositoryRoot "docs\codec-bundling.md") '^- Source: `([^`]+)`'
            return @(
                "$label - Ghostscript $version (Artifex Software)",
                "  Licence: AGPL-3.0-only; the full text is $label\doc\COPYING",
                "  Source: $source, attached to the Images release that ships this runtime",
                "  Project: https://ghostscript.com/"
            )
        }
        "JpegTran" {
            if (-not (Test-Path -LiteralPath (Join-Path $dir "jpegtran.exe"))) {
                return @("$label - jpegtran (libjpeg-turbo), not in this build.")
            }
            $version = Read-Line (Join-Path $dir "PROVENANCE.md") '^- Version:\s*(.+)$'
            return @(
                "$label - jpegtran and jpeg62.dll from libjpeg-turbo $version",
                "  Licences: the IJG licence, BSD-3-Clause and Zlib",
                "  Licence texts: $label\LICENSE.md and $label\README.ijg",
                "  Project: https://libjpeg-turbo.org/"
            )
        }
        "NaturalEarth" {
            return @(
                "$label - map shapes made with Natural Earth (https://www.naturalearthdata.com/)",
                "  Licence: public domain; see NOTICE",
                "  Where it came from: $label\PROVENANCE.txt"
            )
        }
        "Ocio" {
            if (-not (Test-Path -LiteralPath (Join-Path $dir "ocio-view.json"))) {
                return @("$label - OpenColorIO view tables, not in this build.")
            }
            return @(
                "$label - view tables baked with OpenColorIO from its ACES studio config",
                "  Licence: BSD-3-Clause; the full text is $label\LICENSE-OpenColorIO.txt",
                "  Project: https://opencolorio.org/"
            )
        }
        "OpenSlide" {
            $versionsPath = Join-Path $dir "versions.json"
            if (-not (Test-Path -LiteralPath (Join-Path $dir "libopenslide-1.dll")) -or -not (Test-Path -LiteralPath $versionsPath)) {
                return @("$label - OpenSlide Lab Pack, not in this build.")
            }
            $versions = @((Get-Content -Raw -LiteralPath $versionsPath | ConvertFrom-Json).versions)
            $primary = $versions | Where-Object { $_.type -eq "primary" } | Select-Object -First 1
            $dependencies = @($versions | Where-Object { $_.type -ne "primary" } | ForEach-Object { "$($_.display) $($_.version)" })
            return @(
                "$label - OpenSlide $($primary.version) Lab Pack (libopenslide-1.dll)",
                "  Licence: LGPL-2.1; every bundled library's licence is under $label\licenses",
                "  Links: $($dependencies -join ', ')",
                "  Project: https://openslide.org/"
            )
        }
        default {
            throw "$label has no entry in $scriptName. Add one that names its licence before publishing it."
        }
    }
}

if (-not (Test-Path -LiteralPath $PackageDir -PathType Container)) {
    throw "Package folder not found: $PackageDir"
}

[xml]$project = Get-Content -Raw -LiteralPath (Join-Path $RepositoryRoot "src\Images\Images.csproj")
$version = ([string](@($project.Project.PropertyGroup) | Where-Object { $_.Version } | Select-Object -First 1).Version).Trim()

$packages = Get-ShippedPackages
$codecsDir = Join-Path $PackageDir "Codecs"
$packs = if (Test-Path -LiteralPath $codecsDir) { @(Get-ChildItem -LiteralPath $codecsDir -Directory | Sort-Object Name) } else { @() }

$lines = New-Object System.Collections.Generic.List[string]
function Add-Lines { param([string[]]$Text) foreach ($line in $Text) { $lines.Add($line) } }

Add-Lines @(
    "Third-party software in Images $version",
    "=========================================",
    "",
    "Images is MIT licensed (LICENSE). NOTICE covers its data files and optional parts.",
    "This file lists everything else this copy of Images carries: the NuGet packages",
    "it is built from, the tools and data under Codecs, the notice and licence files",
    "those packages supply (copied word for word, Magick.NET's ImageMagick notice",
    "among them), and the MIT and Apache 2.0 terms many of them use.",
    "",
    "",
    "1. NuGet packages",
    "-----------------",
    ""
)

foreach ($package in $packages) {
    $lines.Add("$($package.Id) $($package.Version) - $($package.License)")
    if ($package.Copyright) { $lines.Add("  $($package.Copyright)") }
    $lines.Add("  $($package.Project)")
    if ($package.Notices.Count -gt 0) {
        $lines.Add("  Notices in section 3: $(($package.Notices | ForEach-Object { $_.Name }) -join ', ')")
    }
}

Add-Lines @("", "", "2. Tools and data under Codecs", "------------------------------", "")
if ($packs.Count -eq 0) {
    $lines.Add("None in this build.")
}
foreach ($pack in $packs) {
    Add-Lines (Get-PackEntry -Pack $pack)
}
$lines.Add("Images.ThumbnailProvider.dll - built from the Images source, MIT (LICENSE).")

Add-Lines @("", "", "3. Notices supplied with the packages", "-------------------------------------")
$written = @{}
foreach ($package in $packages) {
    foreach ($notice in $package.Notices) {
        if ($written.ContainsKey($notice.Sha256)) { continue }
        $written[$notice.Sha256] = $true
        $sharers = @(foreach ($other in $packages) {
            if (@($other.Notices | Where-Object { $_.Sha256 -eq $notice.Sha256 }).Count -gt 0) { "$($other.Id) $($other.Version)" }
        })
        Add-Lines @("", "==== $($notice.Name) from $($sharers -join ', ') ====", "")
        Add-Lines (Read-NormalizedText -Path $notice.Path)
    }
}

# Images' own LICENSE is the MIT text; everything after its copyright line is the licence itself.
$licenseLines = @(Read-NormalizedText -Path (Join-Path $RepositoryRoot "LICENSE"))
$firstTermLine = [Array]::FindIndex($licenseLines, [Predicate[string]]{ param($line) $line -like "Permission is hereby granted*" })
$mitTerms = $licenseLines[$firstTermLine..($licenseLines.Count - 1)]
Add-Lines @("", "", "4. Licence terms", "----------------", "")
Add-Lines @("The MIT licence, for every package above listed as MIT, with the copyright line given for it:", "")
Add-Lines $mitTerms
Add-Lines @("", "The Apache License 2.0, for every package above listed as Apache-2.0:", "")
Add-Lines (Read-NormalizedText -Path (Join-Path $RepositoryRoot "src\Images\Codecs\C2paTrust\LICENSE-APACHE-2.0.txt"))

$outputFolder = Split-Path -Parent $OutputPath
if (-not (Test-Path -LiteralPath $outputFolder)) {
    New-Item -ItemType Directory -Path $outputFolder -Force | Out-Null
}
[System.IO.File]::WriteAllText($OutputPath, (($lines -join "`r`n") + "`r`n"), [System.Text.UTF8Encoding]::new($true))
Write-Host "Third-party notices written to $OutputPath ($($packages.Count) packages, $($packs.Count) Codecs folders)."
