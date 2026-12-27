param(
    [string]$Version = "",
    [string]$RepositoryRoot = "",
    [string]$PortableDir = "",
    [string]$InstalledDir = "",
    [string]$ReleaseAssetsDir = "",
    [string]$ChecksumFile = "",
    [string]$PackageManifestOutputDir = "",
    [string]$ReleaseDiagnosticsLogDir = "",
    [switch]$RequireGhostscript,
    [switch]$RequireJpegTran,
    [switch]$RequireEncoders,
    [switch]$AllowMissingEncoders,
    [switch]$SkipTests,
    [switch]$SkipLocalization,
    [switch]$SkipReleaseDiagnostics,
    [switch]$SkipPackageManifestValidation
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($RepositoryRoot)) {
    $RepositoryRoot = Split-Path -Parent $PSScriptRoot
}

$RepositoryRoot = [System.IO.Path]::GetFullPath($RepositoryRoot)

# A release run, one given a package folder or the release assets, needs every pinned export
# encoder and quality score: releases offer the encoder-backed exports and best-of export, which
# needs ssimulacra2. -AllowMissingEncoders is only for a private build that leaves them out.
$isReleaseRun = -not ([string]::IsNullOrWhiteSpace($PortableDir) -and [string]::IsNullOrWhiteSpace($InstalledDir) -and [string]::IsNullOrWhiteSpace($ReleaseAssetsDir))
if ($isReleaseRun -and -not $AllowMissingEncoders) {
    $RequireEncoders = [switch]$true
}

function Resolve-RepoPath {
    param([string]$RelativePath)
    return Join-Path $RepositoryRoot $RelativePath
}

function Read-RepoText {
    param([string]$RelativePath)
    $path = Resolve-RepoPath $RelativePath
    if (-not (Test-Path -LiteralPath $path)) {
        throw "Required release-readiness file is missing: $RelativePath"
    }
    return Get-Content -Raw -LiteralPath $path
}

function Invoke-NativeCommand {
    param([Parameter(Mandatory)][scriptblock]$Command)

    $previousErrorActionPreference = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        return & $Command 2>&1
    } finally {
        $script:LastNativeExitCode = $LASTEXITCODE
        $ErrorActionPreference = $previousErrorActionPreference
    }
}

function Invoke-RepoNativeCommand {
    param([Parameter(Mandatory)][scriptblock]$Command)

    $previousLocation = Get-Location
    try {
        Set-Location -LiteralPath $RepositoryRoot
        return Invoke-NativeCommand -Command $Command
    } finally {
        Set-Location -LiteralPath $previousLocation
    }
}

function Get-ProjectVersion {
    $projectPath = Resolve-RepoPath "src\Images\Images.csproj"
    [xml]$project = Get-Content -Raw -LiteralPath $projectPath
    $propertyGroup = @($project.Project.PropertyGroup) | Where-Object { $_.Version } | Select-Object -First 1
    if (-not $propertyGroup) {
        throw "Could not read version metadata from $projectPath."
    }

    $projectVersion = ([string]$propertyGroup.Version).Trim()
    if ($projectVersion -notmatch '^\d+\.\d+\.\d+$') {
        throw "Project version must be plain SemVer X.Y.Z, got '$projectVersion'."
    }

    return $projectVersion
}

function Assert-NativeSqliteFloor {
    $minimum = [Version]"3.55.0"
    $projectPath = Resolve-RepoPath "src\Images\Images.csproj"
    [xml]$project = Get-Content -Raw -LiteralPath $projectPath
    $reference = @($project.Project.ItemGroup.PackageReference) |
        Where-Object { $_.Include -eq "SourceGear.sqlite3" } |
        Select-Object -First 1

    if (-not $reference) {
        throw "Images.csproj must directly pin SourceGear.sqlite3 at $minimum or newer."
    }

    try {
        $projectVersion = [Version]([string]$reference.Version)
    } catch {
        throw "SourceGear.sqlite3 project pin '$([string]$reference.Version)' is not a valid version."
    }
    if ($projectVersion -lt $minimum) {
        throw "SourceGear.sqlite3 project pin $projectVersion is below the reviewed SQLite floor $minimum."
    }

    $lockPath = Resolve-RepoPath "src\Images\packages.lock.json"
    $lock = Get-Content -Raw -LiteralPath $lockPath | ConvertFrom-Json
    $resolvedVersions = @(
        foreach ($framework in $lock.dependencies.PSObject.Properties) {
            $package = $framework.Value.PSObject.Properties["SourceGear.sqlite3"]
            if ($package) { [string]$package.Value.resolved }
        }
    )

    if ($resolvedVersions.Count -eq 0) {
        throw "src\Images\packages.lock.json does not resolve SourceGear.sqlite3."
    }

    foreach ($resolved in $resolvedVersions) {
        $resolvedVersion = [Version]$resolved
        if ($resolvedVersion -lt $minimum) {
            throw "SourceGear.sqlite3 lock resolution $resolvedVersion is below the reviewed SQLite floor $minimum."
        }
    }
}

function Read-ChecksumEntries {
    param([Parameter(Mandatory)][string]$Path)

    if (-not (Test-Path -LiteralPath $Path)) {
        throw "Checksum file not found: $Path"
    }

    $entries = @{}
    foreach ($line in (Get-Content -LiteralPath $Path -Encoding ascii)) {
        if ($line -match '^([A-Fa-f0-9]{64})\s+(.+)$') {
            $entries[$Matches[2].Trim()] = $Matches[1].ToUpperInvariant()
        }
    }

    return $entries
}

function New-ChecksumFileFromAssets {
    param(
        [Parameter(Mandatory)][string]$AssetsDir,
        [Parameter(Mandatory)][string]$ReleaseVersion
    )

    $resolvedAssetsDir = (Resolve-Path -LiteralPath $AssetsDir).Path
    $zipName = "Images-v${ReleaseVersion}-win-x64.zip"
    $setupName = "Images-v${ReleaseVersion}-setup-win-x64.exe"
    $expectedAssets = @($zipName, $setupName)

    $readinessDir = Resolve-RepoPath "artifacts\release-readiness"
    New-Item -ItemType Directory -Path $readinessDir -Force | Out-Null
    $generatedChecksumFile = Join-Path $readinessDir "Images-v${ReleaseVersion}-checksums.txt"

    $lines = foreach ($assetName in $expectedAssets) {
        $assetPath = Join-Path $resolvedAssetsDir $assetName
        if (-not (Test-Path -LiteralPath $assetPath)) {
            throw "Release asset validation expected '$assetName' in $resolvedAssetsDir."
        }

        $stream = [System.IO.File]::OpenRead($assetPath)
        $sha256 = [System.Security.Cryptography.SHA256]::Create()
        try {
            $hashBytes = $sha256.ComputeHash($stream)
            $hash = ([BitConverter]::ToString($hashBytes) -replace "-", "").ToUpperInvariant()
        } finally {
            $sha256.Dispose()
            $stream.Dispose()
        }
        "$hash  $assetName"
    }

    Set-Content -LiteralPath $generatedChecksumFile -Value $lines -Encoding ascii
    return $generatedChecksumFile
}

function Assert-PackageManifestOutput {
    param(
        [Parameter(Mandatory)][string]$OutputDir,
        [Parameter(Mandatory)][string]$ReleaseVersion,
        [Parameter(Mandatory)][hashtable]$Checksums
    )

    $zipName = "Images-v${ReleaseVersion}-win-x64.zip"
    $setupName = "Images-v${ReleaseVersion}-setup-win-x64.exe"
    if (-not $Checksums.ContainsKey($zipName)) {
        throw "Checksum file missing entry for portable ZIP: $zipName"
    }
    if (-not $Checksums.ContainsKey($setupName)) {
        throw "Checksum file missing entry for installer: $setupName"
    }

    $wingetDir = Join-Path $OutputDir "winget\manifests\s\SysAdminDoc\Images\$ReleaseVersion"
    $versionManifestPath = Join-Path $wingetDir "SysAdminDoc.Images.yaml"
    $installerManifestPath = Join-Path $wingetDir "SysAdminDoc.Images.installer.yaml"
    $localeManifestPath = Join-Path $wingetDir "SysAdminDoc.Images.locale.en-US.yaml"
    $scoopManifestPath = Join-Path $OutputDir "scoop\images.json"

    foreach ($path in @($versionManifestPath, $installerManifestPath, $localeManifestPath, $scoopManifestPath)) {
        if (-not (Test-Path -LiteralPath $path)) {
            throw "Package manifest output missing: $path"
        }
    }

    $versionManifest = Get-Content -Raw -LiteralPath $versionManifestPath
    if ($versionManifest -notmatch "PackageIdentifier:\s+SysAdminDoc\.Images" -or
        $versionManifest -notmatch "PackageVersion:\s+$([regex]::Escape($ReleaseVersion))") {
        throw "WinGet version manifest does not match SysAdminDoc.Images v$ReleaseVersion."
    }

    $installerManifest = Get-Content -Raw -LiteralPath $installerManifestPath
    if ($installerManifest -notmatch "InstallerUrl:\s+https://github\.com/SysAdminDoc/Images/releases/download/v$([regex]::Escape($ReleaseVersion))/$([regex]::Escape($setupName))" -or
        $installerManifest -notmatch "InstallerSha256:\s+$($Checksums[$setupName])") {
        throw "WinGet installer manifest does not match the release asset URL/checksum."
    }

    $scoop = Get-Content -Raw -LiteralPath $scoopManifestPath | ConvertFrom-Json
    if ($scoop.version -ne $ReleaseVersion) {
        throw "Scoop manifest version '$($scoop.version)' does not match '$ReleaseVersion'."
    }
    if ($scoop.architecture.'64bit'.url -ne "https://github.com/SysAdminDoc/Images/releases/download/v${ReleaseVersion}/${zipName}" -or
        $scoop.architecture.'64bit'.hash.ToUpperInvariant() -ne $Checksums[$zipName]) {
        throw "Scoop manifest does not match the release ZIP URL/checksum."
    }
}

# The licence and notice files, and the rest of what a package must or must not carry.
function Assert-PackageContents {
    param([Parameter(Mandatory)][string]$Path)

    Write-Host "Checking what $Path carries..."
    $global:LASTEXITCODE = 0
    & (Join-Path $PSScriptRoot "Test-PackageContents.ps1") -PackagePath $Path
    if ($LASTEXITCODE -ne 0) {
        throw "The release package $Path failed its contents check; the reasons are above."
    }
}

$versionScript = Join-Path $PSScriptRoot "Test-VersionSync.ps1"
if ([string]::IsNullOrWhiteSpace($Version)) {
    & $versionScript -RepositoryRoot $RepositoryRoot
} else {
    & $versionScript -Version $Version -RepositoryRoot $RepositoryRoot
}

if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = Get-ProjectVersion
}

Write-Host "Validating native SQLite security floor..."
Assert-NativeSqliteFloor

if (-not $SkipPackageManifestValidation) {
    $packageHashScript = Join-Path $PSScriptRoot "Test-PackageManifestHashes.ps1"
    & $packageHashScript `
        -RepositoryRoot $RepositoryRoot `
        -Version $Version
}

$runtimeDocsScript = Join-Path $PSScriptRoot "Test-RuntimeProvenanceDocs.ps1"
& $runtimeDocsScript -RepositoryRoot $RepositoryRoot

$slnPath = Resolve-RepoPath "Images.sln"
if (-not (Test-Path -LiteralPath $slnPath)) {
    throw "Images.sln not found at $slnPath."
}

Write-Host "Validating pinned .NET SDK..."
$sdkOutput = Invoke-RepoNativeCommand { dotnet --version }
$sdkExitCode = $script:LastNativeExitCode
$sdkVersion = ($sdkOutput | Select-Object -First 1).ToString().Trim()
# The feature band comes from global.json, so bumping the pin never leaves this check behind.
$pinnedSdk = [string](Read-RepoText "global.json" | ConvertFrom-Json).sdk.version
if ($pinnedSdk -notmatch '^(\d+)\.(\d+)\.(\d)\d{2}$') {
    throw "global.json SDK pin '$pinnedSdk' is not a release SDK version."
}
$sdkBand = "$($Matches[1]).$($Matches[2]).$($Matches[3])xx"
$sdkBandPattern = "^$($Matches[1])\.$($Matches[2])\.$($Matches[3])\d{2}$"
if ($sdkExitCode -ne 0 -or $sdkVersion -notmatch $sdkBandPattern) {
    throw "Pinned .NET SDK feature band $sdkBand is required; resolved '$sdkVersion'."
}

Write-Host "Validating NuGet package resolution..."
$restoreOutput = Invoke-RepoNativeCommand { dotnet restore $slnPath --locked-mode }
$restoreExitCode = $script:LastNativeExitCode
if ($restoreExitCode -ne 0) {
    $errors = $restoreOutput | Where-Object { $_ -match "error NU" }
    $errorText = ($errors | ForEach-Object { $_.ToString().Trim() }) -join "`n  "
    throw "dotnet restore failed (exit $restoreExitCode). Fix package references before release:`n  $errorText"
}

Write-Host "Validating solution build..."
$buildOutput = Invoke-RepoNativeCommand { dotnet build $slnPath -c Release --no-restore }
$buildExitCode = $script:LastNativeExitCode
if ($buildExitCode -ne 0) {
    $errors = $buildOutput | Where-Object { $_ -match "error CS|error MSB" }
    $errorText = ($errors | Select-Object -First 10 | ForEach-Object { $_.ToString().Trim() }) -join "`n  "
    throw "dotnet build failed (exit $buildExitCode). Fix build errors before release:`n  $errorText"
}

if (-not $SkipTests) {
    Write-Host "Running release test suite..."
    $testOutput = Invoke-RepoNativeCommand { dotnet test $slnPath -c Release --no-build }
    $testExitCode = $script:LastNativeExitCode
    if ($testExitCode -ne 0) {
        $failures = $testOutput | Where-Object { $_ -match "Failed|Error Message|Failed!" }
        $failureText = ($failures | Select-Object -First 20 | ForEach-Object { $_.ToString().Trim() }) -join "`n  "
        throw "dotnet test failed (exit $testExitCode). Fix local tests before release:`n  $failureText"
    }

    # The plain run skips every test that opens a window. The background lane runs them off-screen
    # and never activated, so a release still opens nothing on the active desktop.
    Write-Host "Running WPF smoke tests in the background lane..."
    $previousSmokeFlag = $env:RUN_BACKGROUND_SMOKE_TESTS
    $env:RUN_BACKGROUND_SMOKE_TESTS = '1'
    try {
        $smokeOutput = Invoke-RepoNativeCommand { dotnet test $slnPath -c Release --no-build --filter 'Category=BackgroundSmoke' }
        $smokeExitCode = $script:LastNativeExitCode
    }
    finally {
        $env:RUN_BACKGROUND_SMOKE_TESTS = $previousSmokeFlag
    }
    if ($smokeExitCode -ne 0) {
        $smokeFailures = $smokeOutput | Where-Object { $_ -match "Failed|Error Message|Failed!" }
        $smokeFailureText = ($smokeFailures | Select-Object -First 20 | ForEach-Object { $_.ToString().Trim() }) -join "`n  "
        throw "WPF smoke tests failed (exit $smokeExitCode):`n  $smokeFailureText"
    }

    $smokeTotals = @($smokeOutput |
        ForEach-Object { [regex]::Match([string]$_, '(?i)\btotal(?: tests)?:\s*(\d+)') } |
        Where-Object { $_.Success } |
        ForEach-Object { [int]$_.Groups[1].Value })
    $smokeCount = if ($smokeTotals.Count -gt 0) { ($smokeTotals | Measure-Object -Maximum).Maximum } else { 0 }
    if ($smokeCount -lt 1) {
        throw "No WPF smoke test ran. Check that RUN_BACKGROUND_SMOKE_TESTS reaches the test host."
    }
    Write-Host "WPF smoke tests run in the background lane: $smokeCount"
}

Write-Host "Checking for vulnerable NuGet packages..."
$vulnOutput = Invoke-RepoNativeCommand { dotnet list $slnPath package --vulnerable --include-transitive }
$vulnExitCode = $script:LastNativeExitCode
if ($vulnExitCode -ne 0) {
    $vulnErrorText = ($vulnOutput | Select-Object -First 20 | ForEach-Object { $_.ToString().Trim() }) -join "`n  "
    throw "dotnet vulnerability scan failed (exit $vulnExitCode). Fix package scanning before release:`n  $vulnErrorText"
}

$vulnLines = $vulnOutput | Where-Object { $_ -match ">\s+\S+" -and $_ -match "High|Critical" }
if ($vulnLines) {
    $vulnText = ($vulnLines | ForEach-Object { $_.ToString().Trim() }) -join "`n  "
    throw "High/Critical vulnerable transitive packages detected:`n  $vulnText"
}

if (-not $SkipLocalization) {
    Write-Host "Validating localization resources..."
    $localizationScript = Join-Path $PSScriptRoot "Test-LocalizationResources.ps1"
    & $localizationScript `
        -ResourcesRoot (Resolve-RepoPath "src\Images\Localization") `
        -SourceRoot (Resolve-RepoPath "src\Images")
}

$checklist = Read-RepoText "docs\release-checklist.md"
$requiredChecklistSections = @(
    "Current-State Audit",
    "Shipped-Roadmap Closure Pass",
    "Version/Date Consistency Check",
    "Runtime And Artifact Checks"
)

foreach ($section in $requiredChecklistSections) {
    if ($checklist -notmatch [regex]::Escape($section)) {
        throw "docs\release-checklist.md is missing required section '$section'."
    }
}

$roadmapBlockedPath = Resolve-RepoPath "Roadmap_Blocked.md"
if (-not (Test-Path -LiteralPath $roadmapBlockedPath)) {
    throw "Roadmap_Blocked.md is missing. Blocked items must be tracked separately from ROADMAP.md."
}

$requiredRuntimeFiles = @(
    "scripts\Prepare-JpegTranBundle.ps1",
    "scripts\Prepare-EncoderBundle.ps1",
    "scripts\Prepare-NaturalEarthBundle.ps1",
    "src\Images\Codecs\Encoders\encoders.json",
    "scripts\Test-ReleaseDiagnostics.ps1",
    "src\Images\Codecs\JpegTran\PROVENANCE.md",
    "src\Images\Codecs\JpegTran\LICENSE.md",
    "src\Images\Codecs\JpegTran\README.ijg"
)

foreach ($relativePath in $requiredRuntimeFiles) {
    $path = Resolve-RepoPath $relativePath
    if (-not (Test-Path -LiteralPath $path)) {
        throw "Required runtime provenance file is missing: $relativePath"
    }
}

$jpegTranProvenance = Read-RepoText "src\Images\Codecs\JpegTran\PROVENANCE.md"
if ($jpegTranProvenance -notmatch "libjpeg-turbo-3\.2\.2-vc-x64\.exe" -or
    $jpegTranProvenance -notmatch "840e57bcadd672694fdd7e5c1dee92b46a388a5c07d86cdd7189353ed1f4d702" -or
    $jpegTranProvenance -notmatch "2e096e7606b0d66f5ca520e20e136d778f747e17bcdddedf6518ac44a59d2eca" -or
    $jpegTranProvenance -notmatch "jpeg62\.dll" -or
    $jpegTranProvenance -notmatch "4babc77702147038a39d0538581aa1b86052a938e6c05e1308750feae3fc9b37") {
    throw "jpegtran provenance must include the approved artifact URL and SHA-256 values."
}

# A staged export encoder that is not the pinned release fails the release, here and in the outputs below.
$encoderBundleScript = Join-Path $PSScriptRoot "Prepare-EncoderBundle.ps1"
$encoderPinsPath = Resolve-RepoPath "src\Images\Codecs\Encoders\encoders.json"
Write-Host "Checking staged export encoders against their pins..."
& $encoderBundleScript -VerifyOnly -PinsPath $encoderPinsPath -Destination (Resolve-RepoPath "src\Images\Codecs\Encoders") -RequireAll:$RequireEncoders

# The photo map's shapes are gitignored, so a build from a clean checkout would ship pins on a
# plain background. The release always carries them: missing or wrong, it fails here.
$naturalEarthScript = Join-Path $PSScriptRoot "Prepare-NaturalEarthBundle.ps1"
Write-Host "Checking the staged map shapes against their pins..."
& $naturalEarthScript -VerifyOnly -Destination (Resolve-RepoPath "src\Images\Codecs\NaturalEarth") | Out-Null

$changelog = Read-RepoText "CHANGELOG.md"
$headingPattern = "(?m)^## v(?<version>\d+\.\d+\.\d+)\s+.+?\s+(?<date>\d{4}-\d{2}-\d{2})\s*$"
$headings = [regex]::Matches($changelog, $headingPattern)
if ($headings.Count -eq 0) {
    throw "CHANGELOG.md has no release headings matching '## vX.Y.Z - YYYY-MM-DD'."
}

$todayUtc = [DateTime]::UtcNow.Date
foreach ($heading in $headings) {
    $dateText = $heading.Groups["date"].Value
    $releaseVersion = $heading.Groups["version"].Value
    $parsedDate = [DateTime]::ParseExact(
        $dateText,
        "yyyy-MM-dd",
        [Globalization.CultureInfo]::InvariantCulture
    ).Date

    if ($parsedDate -gt $todayUtc) {
        throw "CHANGELOG.md release v$releaseVersion has future date $dateText."
    }
}

if (-not [string]::IsNullOrWhiteSpace($Version) -and
    $changelog -notmatch "(?m)^## v$([regex]::Escape($Version))\s+.+?\s+\d{4}-\d{2}-\d{2}\s*$") {
    Write-Warning "CHANGELOG.md does not yet contain a dated v$Version section. Promote Unreleased before publishing."
}

if (-not $SkipReleaseDiagnostics) {
    if ([string]::IsNullOrWhiteSpace($PortableDir) -and [string]::IsNullOrWhiteSpace($InstalledDir)) {
        $defaultPortableDir = Resolve-RepoPath "publish"
        if (Test-Path -LiteralPath (Join-Path $defaultPortableDir "Images.exe")) {
            $PortableDir = $defaultPortableDir
        }
    }

    if (-not [string]::IsNullOrWhiteSpace($PortableDir) -or -not [string]::IsNullOrWhiteSpace($InstalledDir)) {
        if ([string]::IsNullOrWhiteSpace($ReleaseDiagnosticsLogDir)) {
            $ReleaseDiagnosticsLogDir = Resolve-RepoPath "artifacts\release-readiness\diagnostics"
        }

        Write-Host "Validating release diagnostics..."
        $diagnosticsScript = Join-Path $PSScriptRoot "Test-ReleaseDiagnostics.ps1"
        $diagnosticsArgs = @{
            LogDir = $ReleaseDiagnosticsLogDir
        }
        if (-not [string]::IsNullOrWhiteSpace($PortableDir)) {
            $diagnosticsArgs["PortableDir"] = $PortableDir
        }
        if (-not [string]::IsNullOrWhiteSpace($InstalledDir)) {
            $diagnosticsArgs["InstalledDir"] = $InstalledDir
        }
        if ($RequireGhostscript) {
            $diagnosticsArgs["RequireGhostscript"] = $true
        }
        if ($RequireJpegTran) {
            $diagnosticsArgs["RequireJpegTran"] = $true
        }
        if ($RequireEncoders) {
            $diagnosticsArgs["RequireEncoders"] = $true
        }

        & $diagnosticsScript @diagnosticsArgs
    } else {
        Write-Warning "Release diagnostics skipped because no portable or installed Images.exe output was provided."
    }
}

if (-not $SkipPackageManifestValidation) {
    $effectiveChecksumFile = $ChecksumFile
    if (-not [string]::IsNullOrWhiteSpace($ReleaseAssetsDir)) {
        Write-Host "Generating checksum file from release assets..."
        $effectiveChecksumFile = New-ChecksumFileFromAssets -AssetsDir $ReleaseAssetsDir -ReleaseVersion $Version
    }

    if (-not [string]::IsNullOrWhiteSpace($effectiveChecksumFile)) {
        if ([string]::IsNullOrWhiteSpace($PackageManifestOutputDir)) {
            $PackageManifestOutputDir = Resolve-RepoPath "artifacts\release-readiness\package_manifests"
        }

        Write-Host "Validating package manifests against checksums..."
        $checksums = Read-ChecksumEntries -Path $effectiveChecksumFile
        $packageScript = Join-Path $PSScriptRoot "New-PackageManifests.ps1"
        $packageArgs = @{
            Version = $Version
            ChecksumFile = $effectiveChecksumFile
            OutputDir = $PackageManifestOutputDir
            RepositoryRoot = $RepositoryRoot
        }
        & $packageScript @packageArgs

        Assert-PackageManifestOutput `
            -OutputDir $PackageManifestOutputDir `
            -ReleaseVersion $Version `
            -Checksums $checksums
    } else {
        Write-Warning "Package manifest/checksum validation skipped because no -ReleaseAssetsDir or -ChecksumFile was provided."
    }
}

if (-not [string]::IsNullOrWhiteSpace($ReleaseAssetsDir)) {
    Write-Host "Checking the Ghostscript source archive..."
    $sourceArgs = @{
        ReleaseAssetsDir = $ReleaseAssetsDir
        RepositoryRoot = $RepositoryRoot
    }
    if (-not [string]::IsNullOrWhiteSpace($PortableDir)) {
        $sourceArgs["PortableDir"] = $PortableDir
    }
    $global:LASTEXITCODE = 0
    & (Join-Path $PSScriptRoot "Test-GhostscriptSourceArchive.ps1") @sourceArgs
    if ($LASTEXITCODE -ne 0) {
        throw "This release ships Ghostscript without its pinned source archive."
    }

    $releaseZip = Join-Path $ReleaseAssetsDir "Images-v${Version}-win-x64.zip"
    if (Test-Path -LiteralPath $releaseZip) {
        Assert-PackageContents -Path $releaseZip
    }
}

foreach ($outputDir in @($PortableDir, $InstalledDir)) {
    if (-not [string]::IsNullOrWhiteSpace($outputDir)) {
        Write-Host "Checking export encoders in $outputDir..."
        & $encoderBundleScript -VerifyOnly -PinsPath $encoderPinsPath -Destination (Join-Path $outputDir "Codecs\Encoders") -RequireAll:$RequireEncoders
        Write-Host "Checking the map shapes in $outputDir..."
        & $naturalEarthScript -VerifyOnly -Destination (Join-Path $outputDir "Codecs\NaturalEarth") | Out-Null
        Assert-PackageContents -Path $outputDir
    }
}

Write-Host "Generating SBOM and provenance bundle..."
$sbomScript = Join-Path $PSScriptRoot "New-Sbom.ps1"
$sbomOutputDir = Resolve-RepoPath "artifacts\release-readiness"
# Given the publish folder, the SBOM lists every native binary in it, and the folder has to match
# the SBOM. An install folder also holds the uninstaller, which the release doesn't ship as such.
$sbomPackageArgs = @{}
if (-not [string]::IsNullOrWhiteSpace($PortableDir)) {
    $sbomPackageArgs["PackageDir"] = $PortableDir
}
& $sbomScript -RepositoryRoot $RepositoryRoot -OutputDir $sbomOutputDir -RequireEncoders:$RequireEncoders @sbomPackageArgs
if ($sbomPackageArgs.Count -gt 0) {
    $sbomFile = Join-Path $sbomOutputDir "Images-v$(Get-ProjectVersion)-sbom.cdx.json"
    Write-Host "Comparing the SBOM with $PortableDir..."
    $global:LASTEXITCODE = 0
    & (Join-Path $PSScriptRoot "Test-SbomMatchesPackage.ps1") -SbomPath $sbomFile -PackageDir $PortableDir
    if ($LASTEXITCODE -ne 0) {
        throw "The SBOM doesn't match $PortableDir; the differences are above."
    }
}

Write-Host "Release readiness validated."
