[CmdletBinding()]
param(
    [string] $Source,
    [string] $Destination = "",
    [string] $ArtifactUrl = "https://github.com/contentauth/c2patool/releases/download/v0.29.1/v0.29.1-x86_64-pc-windows-msvc.zip",
    [string] $ArtifactSha256 = "3cbcdd94b351df5024b6a36c9569624ce7d45ea730f7fbb024f4ea0f7ff1d93e",
    [string] $ExpectedC2paToolSha256 = "83977351b9fb8c2ff662efca60e316bf7e69ffd547a721103c0c252cd69a6b51",
    [switch] $Force
)

# Stages the official c2patool Windows build in src/Images/Codecs/C2paTool, where the app looks
# for it, so Content Credentials can be checked against the shipped trust lists without a
# separate install. Both the release zip and the extracted exe are checked against pinned hashes.

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($Destination)) {
    $Destination = Join-Path $PSScriptRoot "..\src\Images\Codecs\C2paTool"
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

$workRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("images-c2patool-" + [guid]::NewGuid().ToString("N"))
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

    $artifactHash = Assert-Sha256 -Path $artifact -Expected $ArtifactSha256 -Label "c2patool release zip"

    $extractRoot = Join-Path $workRoot "extracted"
    Expand-Archive -LiteralPath $artifact -DestinationPath $extractRoot -Force
    # The 0.29 zip carries the exe twice, once packaged and once among its build output. The
    # packaged one sits nearest the top.
    $tool = Get-ChildItem -LiteralPath $extractRoot -Recurse -File -Filter "c2patool.exe" |
        Sort-Object { $_.FullName.Length } |
        Select-Object -First 1
    if (-not $tool) {
        throw "The release zip has no c2patool.exe."
    }

    Assert-Sha256 -Path $tool.FullName -Expected $ExpectedC2paToolSha256 -Label "c2patool.exe" | Out-Null

    $destinationFull = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
    New-Item -ItemType Directory -Path $destinationFull -Force | Out-Null
    $runtimeDestination = Join-Path $destinationFull "c2patool.exe"
    if ((Test-Path -LiteralPath $runtimeDestination) -and -not $Force) {
        throw "Destination already has c2patool.exe. Re-run with -Force to replace it."
    }

    Copy-Item -LiteralPath $tool.FullName -Destination $runtimeDestination -Force
    $stagedHash = Assert-Sha256 -Path $runtimeDestination -Expected $ExpectedC2paToolSha256 -Label "staged c2patool.exe"

    Write-Host "c2patool staged."
    Write-Host "Destination:       $destinationFull"
    Write-Host "Artifact URL:      $ArtifactUrl"
    Write-Host "Artifact SHA-256:  $artifactHash"
    Write-Host "c2patool SHA-256:  $stagedHash"
}
finally {
    Remove-Item -LiteralPath $workRoot -Recurse -Force -ErrorAction SilentlyContinue
}
