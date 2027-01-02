[CmdletBinding()]
param(
    [string] $PortableDir,
    [string] $InstalledDir,
    [string] $LogDir = (Join-Path (Get-Location) "release-diagnostics"),
    [string] $ExpectedJpegTranSha256 = "2e096e7606b0d66f5ca520e20e136d778f747e17bcdddedf6518ac44a59d2eca",
    [string] $PinsPath = "",
    [switch] $RequireGhostscript,
    [switch] $RequireJpegTran,
    # Fail unless every pinned export encoder is staged and matches its pin.
    [switch] $RequireEncoders
)

$ErrorActionPreference = "Stop"

# $PSScriptRoot is still empty while Windows PowerShell binds param() defaults.
if ([string]::IsNullOrWhiteSpace($PinsPath)) {
    $PinsPath = Join-Path $PSScriptRoot "..\src\Images\Codecs\Encoders\encoders.json"
}
$encoderNames = @((Get-Content -Raw -LiteralPath $PinsPath | ConvertFrom-Json).encoders | ForEach-Object { $_.name })
if ($encoderNames.Count -eq 0) {
    throw "No export encoders are pinned in $PinsPath."
}

function Assert-Contains {
    param(
        [Parameter(Mandatory = $true)] [string] $Text,
        [Parameter(Mandatory = $true)] [string] $Pattern,
        [Parameter(Mandatory = $true)] [string] $Label
    )

    # Every missing line is collected, so one run names them all.
    if ($Text -notmatch $Pattern) {
        $script:diagnosticFailures.Add("$Label did not contain required pattern: $Pattern")
    }
}

function Invoke-DiagnosticReport {
    param(
        [Parameter(Mandatory = $true)] [string] $ExePath,
        [Parameter(Mandatory = $true)] [string] $Argument,
        [Parameter(Mandatory = $true)] [string] $OutputPath
    )

    $errorPath = "$OutputPath.err"
    # The published folder carries portable.txt, so without this the run would leave a Data
    # folder in it, and that would end up in the ZIP.
    $previousDataRoot = $env:IMAGES_DATA_ROOT
    $env:IMAGES_DATA_ROOT = Join-Path $LogDir "data"
    try {
        $process = Start-Process `
            -FilePath $ExePath `
            -ArgumentList $Argument `
            -RedirectStandardOutput $OutputPath `
            -RedirectStandardError $errorPath `
            -WindowStyle Hidden `
            -Wait `
            -PassThru
    }
    finally {
        $env:IMAGES_DATA_ROOT = $previousDataRoot
    }

    if ($process.ExitCode -ne 0) {
        throw "$ExePath $Argument failed with exit code $($process.ExitCode). See $OutputPath and $errorPath."
    }

    $item = Get-Item -LiteralPath $OutputPath
    if ($item.Length -le 0) {
        throw "$ExePath $Argument produced an empty diagnostics log at $OutputPath."
    }

    return Get-Content -Raw -LiteralPath $OutputPath
}

function Test-DiagnosticDirectory {
    param(
        [Parameter(Mandatory = $true)] [string] $Label,
        [Parameter(Mandatory = $true)] [string] $Directory
    )

    $resolvedDir = (Resolve-Path -LiteralPath $Directory).Path
    $exe = Join-Path $resolvedDir "Images.exe"
    if (-not (Test-Path -LiteralPath $exe)) {
        throw "$Label diagnostics target does not contain Images.exe: $resolvedDir"
    }

    New-Item -ItemType Directory -Path $LogDir -Force | Out-Null
    $safeLabel = $Label -replace '[^A-Za-z0-9_.-]', '-'
    $systemInfoPath = Join-Path $LogDir "$safeLabel-system-info.txt"
    $codecReportPath = Join-Path $LogDir "$safeLabel-codec-report.txt"

    $script:diagnosticFailures = [System.Collections.Generic.List[string]]::new()
    $systemInfo = Invoke-DiagnosticReport -ExePath $exe -Argument "--system-info" -OutputPath $systemInfoPath
    $codecReport = Invoke-DiagnosticReport -ExePath $exe -Argument "--codec-report" -OutputPath $codecReportPath

    Assert-Contains $systemInfo "Dependency provenance" "$Label --system-info"
    Assert-Contains $systemInfo "Windows OCR:" "$Label --system-info"
    Assert-Contains $systemInfo "Windows.Media.Ocr" "$Label --system-info"
    Assert-Contains $systemInfo "SharpCompress" "$Label --system-info"
    Assert-Contains $systemInfo "jpegtran" "$Label --system-info"
    Assert-Contains $systemInfo "Magick policy:\s+enforced" "$Label --system-info"
    Assert-Contains $systemInfo "Magick blocked:\s+.*\.pdf" "$Label --system-info"

    Assert-Contains $codecReport "Dependency provenance" "$Label --codec-report"
    Assert-Contains $codecReport "Capability matrix" "$Label --codec-report"
    Assert-Contains $codecReport "SharpCompress" "$Label --codec-report"
    Assert-Contains $codecReport "Windows.Media.Ocr" "$Label --codec-report"
    Assert-Contains $codecReport "jpegtran" "$Label --codec-report"
    Assert-Contains $codecReport "Magick security policy: enforced" "$Label --codec-report"
    Assert-Contains $codecReport "Magick blocked write targets: .*\.svg" "$Label --codec-report"

    # Fails unless the three map shapes are in the package with their pinned hashes, and the
    # report has to name each one by that hash.
    $mapShapes = @()
    try {
        $mapShapes = & (Join-Path $PSScriptRoot "Prepare-NaturalEarthBundle.ps1") -VerifyOnly -Destination (Join-Path $resolvedDir "Codecs\NaturalEarth")
    }
    catch {
        $script:diagnosticFailures.Add($_.Exception.Message)
    }
    foreach ($shape in $mapShapes) {
        Assert-Contains $systemInfo "Map shapes: $([regex]::Escape($shape.Name))" "$Label --system-info"
        Assert-Contains $systemInfo $shape.ShapeSha256 "$Label --system-info"
        Assert-Contains $codecReport $shape.ShapeSha256 "$Label --codec-report"
    }

    foreach ($name in $encoderNames) {
        $escaped = [regex]::Escape($name)
        Assert-Contains $systemInfo "(?m)^- ${escaped}:\s+(available for|not staged;|hash mismatch|unreadable)" "$Label --system-info"
        Assert-Contains $codecReport "(?m)^- ${escaped}: (available for|not staged;|hash mismatch|unreadable)" "$Label --codec-report"
        if ($RequireEncoders) {
            Assert-Contains $systemInfo "(?m)^- ${escaped}:\s+available for" "$Label --system-info"
            Assert-Contains $codecReport "(?m)^- ${escaped}: available for" "$Label --codec-report"
        }
    }

    if ($RequireGhostscript) {
        Assert-Contains $systemInfo "Ghostscript:\s+available" "$Label --system-info"
        Assert-Contains $codecReport "Ghostscript: available" "$Label --codec-report"
    }

    if ($RequireJpegTran) {
        Assert-Contains $systemInfo "jpegtran:\s+available" "$Label --system-info"
        Assert-Contains $codecReport "jpegtran: available" "$Label --codec-report"
        Assert-Contains $systemInfo $ExpectedJpegTranSha256.ToLowerInvariant() "$Label --system-info"
        Assert-Contains $codecReport $ExpectedJpegTranSha256.ToLowerInvariant() "$Label --codec-report"
    }

    if ($script:diagnosticFailures.Count -gt 0) {
        throw "$Label diagnostics failed $($script:diagnosticFailures.Count) check(s):`n" + ($script:diagnosticFailures -join "`n")
    }

    Write-Host "$Label diagnostics validated."
    Write-Host "  $systemInfoPath"
    Write-Host "  $codecReportPath"
}

if ([string]::IsNullOrWhiteSpace($PortableDir) -and [string]::IsNullOrWhiteSpace($InstalledDir)) {
    throw "Pass -PortableDir, -InstalledDir, or both."
}

if (-not [string]::IsNullOrWhiteSpace($PortableDir)) {
    Test-DiagnosticDirectory -Label "portable" -Directory $PortableDir
}

if (-not [string]::IsNullOrWhiteSpace($InstalledDir)) {
    Test-DiagnosticDirectory -Label "installed" -Directory $InstalledDir
}

Write-Host "Release diagnostics validated."
