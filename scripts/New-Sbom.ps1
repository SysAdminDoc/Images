param(
    [string]$RepositoryRoot = "",
    [string]$OutputDir = "",
    # A release lists every pinned export encoder and quality score; one not staged stops it.
    [switch]$RequireEncoders,
    # The publish or install folder the SBOM describes. Every native binary in it is listed as a
    # "file" component with the SHA-256 of the file that ships, and a NuGet package whose native
    # files are all replaced by another package's is marked excluded.
    [string]$PackageDir = "",
    # A CycloneDX SBOM of the NuGet packages made earlier; without it dotnet-CycloneDX makes one.
    [string]$NuGetBomFile = "",
    [string]$NuGetPackageRoot = ""
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($RepositoryRoot)) {
    $RepositoryRoot = Split-Path -Parent $PSScriptRoot
}
$RepositoryRoot = [System.IO.Path]::GetFullPath($RepositoryRoot)

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $RepositoryRoot "artifacts\release-readiness"
}

New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null

function ConvertFrom-JsonCompat {
    param([Parameter(Mandatory)][string]$Json)

    $convertCommand = Get-Command ConvertFrom-Json
    if ($convertCommand.Parameters.ContainsKey("Depth")) {
        return $Json | ConvertFrom-Json -Depth 50
    }

    return $Json | ConvertFrom-Json
}

$projectPath = Join-Path $RepositoryRoot "src\Images\Images.csproj"
if (-not (Test-Path -LiteralPath $projectPath)) {
    throw "Project file not found: $projectPath"
}

[xml]$project = Get-Content -Raw -LiteralPath $projectPath
$propertyGroup = @($project.Project.PropertyGroup) | Where-Object { $_.Version } | Select-Object -First 1
$version = ([string]$propertyGroup.Version).Trim()

# Export encoders are listed when staged; their pins live in one tracked file. A release needs
# them all, so that is checked before the slow SBOM tool runs.
$encoderDir = Join-Path $RepositoryRoot "src\Images\Codecs\Encoders"
$encoderPinsPath = Join-Path $RepositoryRoot "src\Images\Codecs\Encoders\encoders.json"
$stagedEncoders = @()
$metricNames = @()
if (Test-Path -LiteralPath $encoderPinsPath) {
    $encoderPins = ConvertFrom-JsonCompat -Json (Get-Content -Raw -LiteralPath $encoderPinsPath)
    $pinnedEncoders = @(@($encoderPins.encoders) + @($encoderPins.metrics | Where-Object { $_ }))
    $metricNames = @($encoderPins.metrics | Where-Object { $_ } | ForEach-Object { $_.name })
    $stagedEncoders = @($pinnedEncoders | Where-Object {
        Test-Path -LiteralPath (Join-Path $encoderDir $_.executable)
    })
    $missingEncoders = @($pinnedEncoders | Where-Object {
        -not (Test-Path -LiteralPath (Join-Path $encoderDir $_.executable))
    } | ForEach-Object { $_.name })
    if ($RequireEncoders -and $missingEncoders.Count -gt 0) {
        throw "The release SBOM must list every pinned encoder, and these are not staged in ${encoderDir}: $($missingEncoders -join ', '). Run scripts\Prepare-EncoderBundle.ps1 -Force."
    }
} elseif ($RequireEncoders) {
    throw "Encoder pins not found: $encoderPinsPath"
}

$nugetBomPath = Join-Path $OutputDir "bom.json"
if (-not [string]::IsNullOrWhiteSpace($NuGetBomFile)) {
    $nugetBomPath = [System.IO.Path]::GetFullPath($NuGetBomFile)
    Write-Host "Using the NuGet SBOM in $nugetBomPath..."
} else {
    $toolManifestPath = Join-Path $RepositoryRoot ".config\dotnet-tools.json"
    if (-not (Test-Path -LiteralPath $toolManifestPath)) {
        throw "Local tool manifest not found: $toolManifestPath"
    }

    Write-Host "Restoring pinned local SBOM tool..."
    $toolRestoreOutput = & dotnet tool restore --tool-manifest $toolManifestPath 2>&1
    if ($LASTEXITCODE -ne 0) {
        $toolRestoreText = ($toolRestoreOutput | ForEach-Object { $_.ToString().Trim() }) -join "`n  "
        throw "Local tool restore failed (exit $LASTEXITCODE):`n  $toolRestoreText"
    }

    Write-Host "Generating CycloneDX SBOM from NuGet dependencies..."

    $previousLocation = Get-Location
    try {
        Set-Location -LiteralPath $RepositoryRoot
        $cdxOutput = & dotnet tool run dotnet-CycloneDX $projectPath -o $OutputDir --filename bom.json -F Json -t -sn Images -sv $version 2>&1
        $cdxExitCode = $LASTEXITCODE
    } finally {
        Set-Location -LiteralPath $previousLocation
    }
    if ($cdxExitCode -ne 0) {
        $cdxText = ($cdxOutput | ForEach-Object { $_.ToString().Trim() }) -join "`n  "
        throw "CycloneDX generation failed (exit $cdxExitCode):`n  $cdxText"
    }
}

if (-not (Test-Path -LiteralPath $nugetBomPath)) {
    throw "CycloneDX output not found at expected path: $nugetBomPath"
}

$bom = ConvertFrom-JsonCompat -Json (Get-Content -Raw -LiteralPath $nugetBomPath)

$nativeComponents = @()

$jpegTranProvPath = Join-Path $RepositoryRoot "src\Images\Codecs\JpegTran\PROVENANCE.md"
if (Test-Path -LiteralPath $jpegTranProvPath) {
    $nativeComponents += @{
        type = "library"
        name = "jpegtran"
        version = "3.2.2"
        group = "libjpeg-turbo"
        description = "Lossless JPEG crop and rotation runtime"
        hashes = @(
            @{
                alg = "SHA-256"
                content = "2e096e7606b0d66f5ca520e20e136d778f747e17bcdddedf6518ac44a59d2eca"
            }
        )
        licenses = @(
            @{
                license = @{
                    id = "IJG"
                    name = "Independent JPEG Group License"
                }
            }
        )
        externalReferences = @(
            @{
                type = "distribution"
                url = "https://github.com/libjpeg-turbo/libjpeg-turbo/releases/download/3.2.2/libjpeg-turbo-3.2.2-vc-x64.exe"
            }
        )
        scope = "optional"
        purl = "pkg:github/libjpeg-turbo/libjpeg-turbo@3.2.2"
    }
}

foreach ($encoder in $stagedEncoders) {
    $nativeComponents += @{
        type = "application"
        name = $encoder.name
        version = $encoder.version
        description = $(if ($encoder.description) { $encoder.description } else { "$($encoder.format) export encoder" })
        hashes = @(
            @{
                alg = "SHA-256"
                content = $encoder.executableSha256
            }
        )
        licenses = @(
            @{
                license = @{
                    id = $encoder.license
                }
            }
        )
        externalReferences = @(
            @{
                type = "distribution"
                url = $encoder.artifact
            }
        )
        scope = "optional"
        purl = $encoder.purl
    }
}

$gsDir = Join-Path $RepositoryRoot "src\Images\Codecs\Ghostscript\bin"
if (Test-Path -LiteralPath $gsDir) {
    $nativeComponents += @{
        type = "library"
        name = "ghostscript"
        version = "10.08.1"
        group = "artifex"
        description = "PDF/EPS/PS/AI preview runtime"
        licenses = @(
            @{
                license = @{
                    id = "AGPL-3.0-only"
                    name = "GNU Affero General Public License v3.0"
                }
            }
        )
        externalReferences = @(
            @{
                type = "distribution"
                url = "https://github.com/ArtifexSoftware/ghostpdl-downloads/releases/download/gs10081/gs10081w64.exe"
            },
            @{
                type = "source-distribution"
                url = "https://github.com/ArtifexSoftware/ghostpdl-downloads/releases/download/gs10081/ghostscript-10.08.1.tar.xz"
                comment = "Also attached to the Images release that ships this runtime."
            }
        )
        scope = "optional"
        purl = "pkg:github/ArtifexSoftware/ghostpdl-downloads@gs10081"
    }
}

$modelDefinitions = @(
    @{ name = "clip-vit-b32-text.onnx"; purpose = "Semantic search text embeddings"; license = "MIT"; sha256 = "4dbe762b11e36488304471e439cde89da053ad7acaddbf9e096745d142ec8d8b"; source = "https://huggingface.co/Qdrant/clip-ViT-B-32-text" },
    @{ name = "clip-vit-b32-vision.onnx"; purpose = "Semantic search image embeddings"; license = "MIT"; sha256 = "c68d3d9a200ddd2a8c8a5510b576d4c94d1ae383bf8b36dd8c084f94e1fb4d63"; source = "https://huggingface.co/Qdrant/clip-ViT-B-32-vision" },
    @{ name = "face_detection_yunet_2023mar.onnx"; purpose = "Face detection and landmarks"; license = "MIT"; sha256 = "8f2383e4dd3cfbb4553ea8718107fc0423210dc964f9f4280604804ed2552fa4"; source = "https://huggingface.co/opencv/face_detection_yunet" },
    @{ name = "face_recognition_sface_2021dec.onnx"; purpose = "Face recognition embeddings"; license = "Apache-2.0"; sha256 = "0ba9fbfa01b5270c96627c4ef784da859931e02f04419c829e83484087c34e79"; source = "https://huggingface.co/opencv/face_recognition_sface" },
    @{ name = "object_detection_yolox_2022nov.onnx"; purpose = "COCO object detection"; license = "Apache-2.0"; sha256 = "c5c2d13e59ae883e6af3b45daea64af4833a4951c92d116ec270d9ddbe998063"; source = "https://huggingface.co/opencv/object_detection_yolox" },
    @{ name = "fachuan-orientation-classifier.onnx"; purpose = "Document orientation suggestions"; license = "MIT"; sha256 = "50ec8fd24fb08e23aaac8ae657f2756c9251b5f052b00a1e3af8c128e4796b54"; source = "https://huggingface.co/Fachuan/orientation-classifier" },
    @{ name = "idealo-nima-mobilenet-aesthetic.onnx"; purpose = "NIMA aesthetic score distributions"; license = "Apache-2.0"; sha256 = "35e73929cb5d92602760f4011c71faf355a8c98dfd711025c5a96d8cbbfafeea"; source = "https://github.com/idealo/image-quality-assessment" },
    @{ name = "places365-resnet18.onnx"; purpose = "Places365 scene classification"; licenseName = "CC BY attribution required; upstream does not state a version"; sha256 = "449af931452719ff8ae03c5b9afb096d04120d52f3e5cf54e5ddd1c082a3d2c5"; source = "https://github.com/CSAILVision/places365" }
    @{ name = "marqo-nsfw-image-detection-384.onnx"; purpose = "Optional local NSFW/SFW review scores"; license = "Apache-2.0"; sha256 = "b62f7bebe571a425629a42374df204fc8d345918314f231ce13702446c9b91e3"; source = "https://huggingface.co/Marqo/nsfw-image-detection-384" }
)

foreach ($model in $modelDefinitions) {
    $modelLicense = if ([string]::IsNullOrWhiteSpace($model.licenseName)) {
        @{ id = $model.license }
    } else {
        @{ name = $model.licenseName }
    }
    $nativeComponents += @{
        type = "machine-learning-model"
        name = $model.name
        description = $model.purpose
        hashes = @(
            @{
                alg = "SHA-256"
                content = $model.sha256
            }
        )
        licenses = @(
            @{
                license = $modelLicense
            }
        )
        externalReferences = @(
            @{
                type = "distribution"
                url = $model.source
            }
        )
        scope = "optional"
    }
}

if ($null -eq $bom.components) {
    $bom | Add-Member -MemberType NoteProperty -Name "components" -Value @()
}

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

function Read-ProvenanceValue {
    param([string]$Path, [string]$Pattern)
    if (-not (Test-Path -LiteralPath $Path)) { return $null }
    foreach ($line in Get-Content -LiteralPath $Path) {
        if ($line -match $Pattern) { return $Matches[1].Trim() }
    }
    return $null
}

# Every native binary in the package, under its path in the package, with the SHA-256 of the file
# that ships and the package or release it comes from.
$fileComponents = @()
if (-not [string]::IsNullOrWhiteSpace($PackageDir)) {
    $packageRoot = (Resolve-Path -LiteralPath $PackageDir).Path.TrimEnd('\')
    if ([string]::IsNullOrWhiteSpace($NuGetPackageRoot)) {
        $NuGetPackageRoot = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE ".nuget\packages" }
    }

    $natives = @(Get-ChildItem -LiteralPath $packageRoot -Recurse -File -Force |
        Where-Object { $_.Extension -in @(".dll", ".exe") -and (Test-NativeBinary $_.FullName) } |
        ForEach-Object {
            [pscustomobject]@{
                Path = $_.FullName.Substring($packageRoot.Length + 1)
                Name = $_.Name
                FullName = $_.FullName
                Sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
            }
        })
    $nativeNames = @{}
    foreach ($native in $natives) { $nativeNames[$native.Name] = $true }

    # The files of the NuGet packages that share a name with a shipped native binary, by SHA-256.
    $nugetFiles = @{}
    foreach ($component in @($bom.components)) {
        if ([string]$component.purl -notmatch '^pkg:nuget/([^@]+)@(.+)$') { continue }
        $id = $Matches[1]
        $packageVersion = $Matches[2]
        $folder = Join-Path $NuGetPackageRoot (Join-Path $id.ToLowerInvariant() $packageVersion.ToLowerInvariant())
        if (-not (Test-Path -LiteralPath $folder)) { continue }
        $folder = (Resolve-Path -LiteralPath $folder).Path.TrimEnd('\')

        $candidates = @(Get-ChildItem -LiteralPath $folder -Recurse -File | Where-Object { $nativeNames.ContainsKey($_.Name) })
        $matched = $false
        foreach ($candidate in $candidates) {
            $hash = (Get-FileHash -LiteralPath $candidate.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
            if (-not $nugetFiles.ContainsKey($hash)) {
                $nugetFiles[$hash] = [pscustomobject]@{ Id = $id; Version = $packageVersion; Purl = [string]$component.purl }
            }
            if (@($natives | Where-Object { $_.Sha256 -eq $hash }).Count -gt 0) { $matched = $true }
        }

        # A package that brings only native files, all of them replaced in the package by another
        # package's copy, ships nothing: SQLite's e_sqlite3.dll gives way to SourceGear.sqlite3's.
        $managed = @(Get-ChildItem -LiteralPath $folder -Recurse -File -Filter "*.dll" | Where-Object { $_.FullName.Substring($folder.Length) -like "\lib\*" })
        if ($candidates.Count -gt 0 -and -not $matched -and $managed.Count -eq 0) {
            $component | Add-Member -NotePropertyName scope -NotePropertyValue "excluded" -Force
            $note = "None of its native files ship: the package holds $(@($candidates | ForEach-Object { $_.Name } | Sort-Object -Unique) -join ', ') from another package."
            $component | Add-Member -NotePropertyName properties -NotePropertyValue @(@{ name = "images:not-shipped"; value = $note }) -Force
        }
    }

    # A self-contained publish copies the .NET and Windows Desktop runtimes' own native files from
    # their runtime packs, at the versions its runtimeconfig names.
    $runtimeFiles = @{}
    $runtimeConfigs = @(Get-ChildItem -LiteralPath $packageRoot -File -Filter "*.runtimeconfig.json")
    foreach ($runtimeConfig in $runtimeConfigs) {
        $frameworks = @((Get-Content -LiteralPath $runtimeConfig.FullName -Raw | ConvertFrom-Json).runtimeOptions.includedFrameworks | Where-Object { $_ })
        foreach ($framework in $frameworks) {
            $packId = "$($framework.name).Runtime.win-x64"
            $packFolder = Join-Path $NuGetPackageRoot (Join-Path $packId.ToLowerInvariant() ([string]$framework.version))
            if (-not (Test-Path -LiteralPath $packFolder)) { continue }
            foreach ($file in @(Get-ChildItem -LiteralPath $packFolder -Recurse -File | Where-Object { $nativeNames.ContainsKey($_.Name) })) {
                $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
                if (-not $runtimeFiles.ContainsKey($hash)) {
                    $runtimeFiles[$hash] = [pscustomobject]@{ Id = $packId; Version = [string]$framework.version }
                }
            }
        }
    }

    $encoderPinsByHash = @{}
    if (Test-Path -LiteralPath $encoderPinsPath) {
        foreach ($pin in @($encoderPins.encoders) + @($encoderPins.metrics | Where-Object { $_ })) {
            $encoderPinsByHash[([string]$pin.executableSha256).ToLowerInvariant()] = $pin
        }
    }

    foreach ($native in $natives) {
        $entry = $null
        $parts = $native.Path.Split('\')
        if ($nugetFiles.ContainsKey($native.Sha256)) {
            $package = $nugetFiles[$native.Sha256]
            $entry = @{ version = $package.Version; purl = $package.Purl; source = "NuGet package $($package.Id) $($package.Version)" }
            if ($package.Id -eq "SourceGear.sqlite3") {
                $entry.description = "SQLite $($package.Version)"
                $entry.cpe = "cpe:2.3:a:sqlite:sqlite:$($package.Version):*:*:*:*:*:*:*"
            }
        } elseif ($runtimeFiles.ContainsKey($native.Sha256)) {
            $pack = $runtimeFiles[$native.Sha256]
            $entry = @{ version = $pack.Version; purl = "pkg:nuget/$($pack.Id)@$($pack.Version)"; source = "NuGet runtime pack $($pack.Id) $($pack.Version)" }
        } elseif ($parts.Count -eq 1 -and $native.Name -like "Images*") {
            $entry = @{ version = $version; purl = "pkg:github/SysAdminDoc/Images@v$version"; source = "Images $version, built from this source" }
        } elseif ($parts.Count -gt 2 -and $parts[0] -eq "Codecs") {
            switch ($parts[1]) {
                "Encoders" {
                    $pin = $encoderPinsByHash[$native.Sha256]
                    if ($pin) {
                        $entry = @{ version = $pin.version; purl = $pin.purl; source = "$($pin.name) $($pin.version), $($pin.artifact)" }
                    }
                }
                "JpegTran" {
                    $jpegVersion = Read-ProvenanceValue (Join-Path $packageRoot "Codecs\JpegTran\PROVENANCE.md") '^- Version:\s*(.+)$'
                    if ($jpegVersion) {
                        $entry = @{ version = $jpegVersion; purl = "pkg:github/libjpeg-turbo/libjpeg-turbo@$jpegVersion"; source = "libjpeg-turbo $jpegVersion" }
                    }
                }
                "C2paTool" {
                    $c2paVersion = Read-ProvenanceValue (Join-Path $packageRoot "Codecs\C2paTool\PROVENANCE.txt") '^- Release: c2patool (\S+)'
                    if ($c2paVersion) {
                        $entry = @{ version = $c2paVersion; purl = "pkg:github/contentauth/c2patool@v$c2paVersion"; source = "c2patool $c2paVersion" }
                    }
                }
                "Ghostscript" {
                    $gsDll = Get-ChildItem -LiteralPath (Join-Path $packageRoot "Codecs\Ghostscript") -Recurse -File -Filter "gsdll64.dll" | Select-Object -First 1
                    $gsVersion = if ($gsDll) { [string]$gsDll.VersionInfo.ProductVersion } else { "" }
                    if ($gsVersion) {
                        $entry = @{ version = $gsVersion; purl = "pkg:github/ArtifexSoftware/ghostpdl-downloads@gs$($gsVersion -replace '\D', '')"; source = "Ghostscript $gsVersion (Artifex)" }
                    }
                }
            }
        }
        if (-not $entry) {
            throw "$($native.Path) is a native binary in $packageRoot whose source the SBOM can't name. Add it to $([System.IO.Path]::GetFileName($PSCommandPath)) before releasing it."
        }

        $fileComponent = @{
            type = "file"
            "bom-ref" = "file:$($native.Path)"
            name = $native.Path
            version = $entry.version
            hashes = @(@{ alg = "SHA-256"; content = $native.Sha256 })
            purl = $entry.purl
            properties = @(@{ name = "images:source"; value = $entry.source })
        }
        if ($entry.description) { $fileComponent.description = $entry.description }
        if ($entry.cpe) { $fileComponent.cpe = $entry.cpe }
        $fileComponents += $fileComponent
    }
}

$existingComponents = @($bom.components)
$bom.components = $existingComponents + $nativeComponents + $fileComponents

$bom.metadata.component = @{
    type = "application"
    name = "Images"
    version = $version
    description = "A premium, local-first Windows image viewer with an image-first workspace"
    licenses = @(
        @{
            license = @{
                id = "MIT"
            }
        }
    )
    purl = "pkg:github/SysAdminDoc/Images@v$version"
}

$sbomPath = Join-Path $OutputDir "Images-v${version}-sbom.cdx.json"
$bom | ConvertTo-Json -Depth 50 | Set-Content -LiteralPath $sbomPath -Encoding utf8

$provenancePath = Join-Path $OutputDir "Images-v${version}-provenance.txt"
$provenanceLines = @(
    "Images v$version - Release Provenance Summary"
    "Generated: $([DateTime]::UtcNow.ToString('yyyy-MM-dd HH:mm:ss UTC', [Globalization.CultureInfo]::InvariantCulture))"
    ""
    "== NuGet Dependencies =="
)

foreach ($comp in $existingComponents) {
    $compName = if ($comp.group) { "$($comp.group).$($comp.name)" } else { $comp.name }
    $compVersion = $comp.version
    $excluded = if ($comp.scope -eq "excluded") { " (not shipped: another package's native files replace its own)" } else { "" }
    $provenanceLines += "  $compName $compVersion$excluded"
}

$provenanceLines += ""
$provenanceLines += "== Native Runtimes =="

if (Test-Path -LiteralPath $jpegTranProvPath) {
    $provenanceLines += "  jpegtran 3.2.2 (libjpeg-turbo) - optional, lossless JPEG writeback"
    $provenanceLines += "    SHA-256: 2e096e7606b0d66f5ca520e20e136d778f747e17bcdddedf6518ac44a59d2eca"
}
if (Test-Path -LiteralPath $gsDir) {
    $provenanceLines += "  Ghostscript 10.08.1 (Artifex) - optional, PDF/EPS/PS/AI preview"
    $provenanceLines += "    Source: ghostscript-10.08.1.tar.xz, attached to this release (AGPL-3.0)"
}
foreach ($encoder in $stagedEncoders) {
    $role = if ($metricNames -contains $encoder.name) { $encoder.description } else { "$($encoder.format) export encoder" }
    $provenanceLines += "  $($encoder.name) $($encoder.version) [$($encoder.license)] - optional, $role"
    $provenanceLines += "    SHA-256: $($encoder.executableSha256)"
}

if ($fileComponents.Count -gt 0) {
    $provenanceLines += ""
    $provenanceLines += "== Native Binaries In The Package =="
    foreach ($file in $fileComponents) {
        $provenanceLines += "  $($file.name) $($file.version) - $($file.properties[0].value)"
        $provenanceLines += "    SHA-256: $($file.hashes[0].content)"
    }
}

$provenanceLines += ""
$provenanceLines += "== Approved Model Definitions (user-supplied, not bundled) =="
foreach ($model in $modelDefinitions) {
    $modelLicenseLabel = if ([string]::IsNullOrWhiteSpace($model.licenseName)) { $model.license } else { $model.licenseName }
    $provenanceLines += "  $($model.name) [$modelLicenseLabel] - $($model.purpose)"
    $provenanceLines += "    SHA-256: $($model.sha256)"
}

$provenanceLines += ""
$provenanceLines += "== Verification =="
$provenanceLines += "  Run: Images.exe --system-info"
$provenanceLines += "  Run: Images.exe --codec-report"
$provenanceLines += "  SBOM: $([System.IO.Path]::GetFileName($sbomPath))"

Set-Content -LiteralPath $provenancePath -Value ($provenanceLines -join "`n") -Encoding utf8

Write-Host "SBOM written to: $sbomPath"
Write-Host "Provenance summary written to: $provenancePath"
