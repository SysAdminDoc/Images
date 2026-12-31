<#
.SYNOPSIS
Checks what a release package carries: a publish folder, an install folder or the portable ZIP.

.DESCRIPTION
Fails the package when LICENSE, NOTICE or THIRD-PARTY-NOTICES.txt is missing from its root, when
THIRD-PARTY-NOTICES.txt has no entry for a folder the package holds under Codecs, or when it holds
a pack that is held out of releases (Images.csproj publishes none of them, so one in a package was
copied in by hand). A ZIP must hold everything inside one Images-v<version>-win-x64 folder, the
folder Scoop's extract_dir names. Exit code 0 when the package passes, 1 with every reason otherwise.
#>
param(
    [Parameter(Mandatory)][string]$PackagePath
)

$ErrorActionPreference = "Stop"

$requiredFiles = @("LICENSE", "NOTICE", "THIRD-PARTY-NOTICES.txt")

# Packs builds use and releases don't carry, and why. A path ending in \ is a folder.
$heldPacks = [ordered]@{
    "Codecs\OpenSlide\" = "the OpenSlide Lab Pack: OpenSlide 4.0.1 has an open heap over-read in its MIRAX reader (CVE-2026-111130)"
    "Codecs\OpenImageIO\" = "the OpenImageIO sidecar, an opt-in download (docs\codec-support-policy.md)"
    "Codecs\WasmDecoders\" = "the Paranoid Mode WebAssembly decoders, not shipped until the owner decides"
    "wasmtime.dll" = "the Paranoid Mode Wasmtime runtime, not shipped until the owner decides"
}

if (-not (Test-Path -LiteralPath $PackagePath)) {
    $host.UI.WriteErrorLine("Package not found: $PackagePath")
    exit 1
}
$PackagePath = (Resolve-Path -LiteralPath $PackagePath).Path
$isFolder = Test-Path -LiteralPath $PackagePath -PathType Container
if (-not $isFolder) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
}

# Every file in the package, as a path relative to its root with backslashes.
function Get-PackageFiles {
    if ($isFolder) {
        $root = $PackagePath.TrimEnd('\')
        return @(Get-ChildItem -LiteralPath $root -Recurse -File -Force | ForEach-Object { $_.FullName.Substring($root.Length + 1) })
    }

    $archive = [System.IO.Compression.ZipFile]::OpenRead($PackagePath)
    try {
        $entries = @($archive.Entries | Where-Object { -not $_.FullName.EndsWith("/") } | ForEach-Object { $_.FullName.Replace('/', '\') })
    } finally {
        $archive.Dispose()
    }

    # V140-373: everything sits in one folder, so "Extract Here" can't scatter it into Downloads.
    $topLevel = @($entries | ForEach-Object { if ($_.Contains('\')) { $_.Split('\')[0] + '\' } else { $_ } } | Sort-Object -Unique)
    if ($topLevel.Count -ne 1 -or $topLevel[0] -notmatch '^Images-v[^\\]+-win-x64\\$') {
        $script:zipShapeFailure = "$PackagePath holds $($topLevel -join ', ') at its top level; it must hold one folder named Images-v<version>-win-x64. Build it with ZipFile.CreateFromDirectory(..., includeBaseDirectory: true)."
        return $entries
    }

    $script:zipPrefix = $topLevel[0]
    return @($entries | ForEach-Object { $_.Substring($script:zipPrefix.Length) })
}

$script:zipPrefix = ""
$script:zipShapeFailure = $null

function Read-PackageText {
    param([Parameter(Mandatory)][string]$RelativePath)
    if ($isFolder) {
        return [System.IO.File]::ReadAllText((Join-Path $PackagePath $RelativePath))
    }

    $archive = [System.IO.Compression.ZipFile]::OpenRead($PackagePath)
    try {
        $entry = $archive.Entries | Where-Object { $_.FullName.Replace('/', '\') -eq ($script:zipPrefix + $RelativePath) } | Select-Object -First 1
        $reader = New-Object System.IO.StreamReader($entry.Open())
        try { return $reader.ReadToEnd() } finally { $reader.Dispose() }
    } finally {
        $archive.Dispose()
    }
}

$files = Get-PackageFiles
$failures = New-Object System.Collections.Generic.List[string]
if ($script:zipShapeFailure) {
    $failures.Add($script:zipShapeFailure)
}

foreach ($required in $requiredFiles) {
    if (-not ($files -contains $required)) {
        $failures.Add("$required is missing from the root of $PackagePath. The licences of the bundled code have to ship with it.")
    }
}

if ($files -contains "THIRD-PARTY-NOTICES.txt") {
    $notices = Read-PackageText "THIRD-PARTY-NOTICES.txt"
    $packs = @($files | Where-Object { $_ -like "Codecs\*\*" } | ForEach-Object { $_.Split('\')[1] } | Sort-Object -Unique)
    foreach ($pack in $packs) {
        if ($notices.IndexOf("Codecs\$pack ", [StringComparison]::OrdinalIgnoreCase) -lt 0) {
            $failures.Add("THIRD-PARTY-NOTICES.txt has no entry for Codecs\$pack. Publish again so scripts\New-ThirdPartyNotices.ps1 writes one.")
        }
    }
}

foreach ($held in $heldPacks.Keys) {
    $found = @(if ($held.EndsWith("\")) {
        $files | Where-Object { $_.StartsWith($held, [StringComparison]::OrdinalIgnoreCase) }
    } else {
        $files | Where-Object { [string]::Equals($_, $held, [StringComparison]::OrdinalIgnoreCase) }
    })
    if ($found.Count -gt 0) {
        $failures.Add("$PackagePath carries $($found[0]), part of $($heldPacks[$held]). It is held out of releases; publish again into an empty folder.")
    }
}

if ($failures.Count -gt 0) {
    foreach ($failure in $failures) {
        $host.UI.WriteErrorLine($failure)
    }
    exit 1
}

Write-Host "Package contents checked: $PackagePath"
exit 0
