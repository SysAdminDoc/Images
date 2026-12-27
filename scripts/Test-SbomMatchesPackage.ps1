<#
.SYNOPSIS
Checks a release SBOM against the package folder it describes.

.DESCRIPTION
scripts\New-Sbom.ps1 -PackageDir lists every native binary in the package as a "file" component
with its SHA-256. This fails when a native binary in the folder has no such entry or a different
hash, and when the SBOM lists a file the folder doesn't hold. Exit code 0 when they match, 1 with
every difference otherwise.
#>
param(
    [Parameter(Mandatory)][string]$SbomPath,
    [Parameter(Mandatory)][string]$PackageDir
)

$ErrorActionPreference = "Stop"

foreach ($required in @($SbomPath, $PackageDir)) {
    if (-not (Test-Path -LiteralPath $required)) {
        $host.UI.WriteErrorLine("Not found: $required")
        exit 1
    }
}
$root = (Resolve-Path -LiteralPath $PackageDir).Path.TrimEnd('\')

# A .dll or .exe without .NET metadata. Managed assemblies are covered by their NuGet packages.
function Test-NativeBinary {
    param([Parameter(Mandatory)][string]$Path)
    try {
        [void][System.Reflection.AssemblyName]::GetAssemblyName($Path)
        return $false
    } catch [System.BadImageFormatException] {
        return $true
    }
}

$natives = @{}
Get-ChildItem -LiteralPath $root -Recurse -File -Force |
    Where-Object { $_.Extension -in @(".dll", ".exe") -and (Test-NativeBinary $_.FullName) } |
    ForEach-Object {
        $natives[$_.FullName.Substring($root.Length + 1)] = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    }

$sbom = Get-Content -Raw -LiteralPath $SbomPath | ConvertFrom-Json
$listed = @{}
foreach ($component in @($sbom.components | Where-Object { $_.type -eq "file" })) {
    $hash = @($component.hashes | Where-Object { $_.alg -eq "SHA-256" } | Select-Object -First 1)
    $listed[[string]$component.name] = if ($hash.Count -gt 0) { ([string]$hash[0].content).ToLowerInvariant() } else { "" }
}

$failures = New-Object System.Collections.Generic.List[string]
foreach ($path in ($natives.Keys | Sort-Object)) {
    if (-not $listed.ContainsKey($path)) {
        $failures.Add("$path is in the package but not in the SBOM.")
    } elseif ($listed[$path] -ne $natives[$path]) {
        $failures.Add("$path has SHA-256 $($natives[$path]) in the package, but the SBOM says '$($listed[$path])'.")
    }
}
foreach ($path in ($listed.Keys | Sort-Object)) {
    if (-not $natives.ContainsKey($path)) {
        $failures.Add("The SBOM lists $path, which the package doesn't hold as a native binary.")
    }
}

if ($failures.Count -gt 0) {
    foreach ($failure in $failures) {
        $host.UI.WriteErrorLine($failure)
    }
    $host.UI.WriteErrorLine("The SBOM doesn't match $root. Generate it again with scripts\New-Sbom.ps1 -PackageDir.")
    exit 1
}

Write-Host "SBOM matches the $($natives.Count) native binaries in $root."
exit 0
