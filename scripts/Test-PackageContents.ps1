<#
.SYNOPSIS
Checks what a release package carries: a publish folder, an install folder or the portable ZIP.

.DESCRIPTION
Fails the package when LICENSE, NOTICE or THIRD-PARTY-NOTICES.txt is missing from its root, or
when THIRD-PARTY-NOTICES.txt has no entry for a folder the package holds under Codecs.
Exit code 0 when the package passes, 1 with every reason otherwise.
#>
param(
    [Parameter(Mandatory)][string]$PackagePath
)

$ErrorActionPreference = "Stop"

$requiredFiles = @("LICENSE", "NOTICE", "THIRD-PARTY-NOTICES.txt")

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
        return @($archive.Entries | Where-Object { -not $_.FullName.EndsWith("/") } | ForEach-Object { $_.FullName.Replace('/', '\') })
    } finally {
        $archive.Dispose()
    }
}

function Read-PackageText {
    param([Parameter(Mandatory)][string]$RelativePath)
    if ($isFolder) {
        return [System.IO.File]::ReadAllText((Join-Path $PackagePath $RelativePath))
    }

    $archive = [System.IO.Compression.ZipFile]::OpenRead($PackagePath)
    try {
        $entry = $archive.Entries | Where-Object { $_.FullName.Replace('/', '\') -eq $RelativePath } | Select-Object -First 1
        $reader = New-Object System.IO.StreamReader($entry.Open())
        try { return $reader.ReadToEnd() } finally { $reader.Dispose() }
    } finally {
        $archive.Dispose()
    }
}

$files = Get-PackageFiles
$failures = New-Object System.Collections.Generic.List[string]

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

if ($failures.Count -gt 0) {
    foreach ($failure in $failures) {
        $host.UI.WriteErrorLine($failure)
    }
    exit 1
}

Write-Host "Package contents checked: $PackagePath"
exit 0
