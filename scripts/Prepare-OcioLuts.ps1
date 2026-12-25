[CmdletBinding()]
param(
    [string] $Source,
    [string] $Destination = "",
    [string] $WheelUrl = "https://files.pythonhosted.org/packages/08/95/fe9d212fc50e3a576883924fec9c6202bb615b0116bfc45cb36316ed8e0e/opencolorio-2.6.0-cp312-cp312-win_amd64.whl",
    [string] $WheelSha256 = "89fd094448a0cacc8998fcc8e3631f3721548c106c592aad90bd8cbaf1165d5d",
    [string] $BakeLutSha256 = "5f14483e68056a53cf88202750cc45bd2f7bd0938a90fef204a0ea9e015a3e66",
    [string] $LibrarySha256 = "67efbf135b3bb8eff388a9810e685829e366ca9b666df2b271ee6e712a1c0e4d",
    [string] $Config = "ocio://studio-config-v4.0.0_aces-v2.0_ocio-v2.5",
    [string] $Display = "sRGB - Display",
    [string] $View = "ACES 2.0 - SDR 100 nits (Rec.709)",
    [ValidateRange(17, 129)] [int] $CubeSize = 129,
    [switch] $Force
)

# Bakes the OpenColorIO view the viewer can use for EXR, HDR and PFM pictures. The opencolorio
# 2.6.0 wheel from PyPI is a zip: ociobakelut.exe and OpenColorIO_2_6.dll are taken out of it and
# checked by SHA-256; nothing is pip-installed. The config is one built into that OCIO release, so
# the bake needs no other download. These files come out:
#   aces2-sdr-srgb.lut3d ACEScct in, the chosen display and view out (display-encoded), CubeSize^3.
#                        ociobakelut writes a text .cube (60 MB at 129 points) into the work folder;
#                        what is staged is that cube packed as 16-bit floats (12.9 MB), which the
#                        viewer loads without parsing. Layout: "IMGLUT3D", the version (1) and the
#                        cube size as 32-bit little-endian numbers, then three 16-bit floats per
#                        entry in the cube's order.
#   aces2-sdr-p3.lut3d   the same for "Display P3 - Display" with its "ACES 2.0 - SDR 100 nits (P3 D65)"
#                        view, which the viewer uses on a Display P3 monitor or when Settings picks it.
#                        129 points keep every channel within 1/255 of ocioconvert on the tests'
#                        ramps and colour patches stored in Rec.709, ACES AP0 and AP1 primaries;
#                        97 points miss by up to 3/255 on AP0 and 2/255 on AP1, 65 by 2/255 on
#                        bright Rec.709 blues.
#   ocio-view.json       the config, the first view and OCIO version, the packed table's SHA-256,
#                        every view baked under "views" with its table, its SHA-256 and the
#                        SHA-256 of the text cube it was packed from, the matrix from
#                        "Linear Rec.709 (sRGB)" to ACEScg read from the same config, and one such
#                        matrix for every scene space in $sceneSpaces, with the primaries an EXR's
#                        chromaticities attribute names it by.
# The viewer encodes its linear pixels to ACEScct itself, so the cube needs no 1D shaper.

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($Destination)) {
    $Destination = Join-Path $PSScriptRoot "..\src\Images\Codecs\Ocio"
}

$sceneSpace = "Linear Rec.709 (sRGB)"
# The config's linear spaces an EXR can declare, each with its chromaticities as OpenEXR stores
# them: red x, y, green x, y, blue x, y, white x, y. Other primaries get a matrix worked out in the app.
$sceneSpaces = @(
    [ordered]@{ space = $sceneSpace; chromaticities = @(0.64, 0.33, 0.30, 0.60, 0.15, 0.06, 0.3127, 0.3290) },
    [ordered]@{ space = "ACES2065-1"; chromaticities = @(0.7347, 0.2653, 0.0, 1.0, 0.0001, -0.077, 0.32168, 0.33767) },
    [ordered]@{ space = "ACEScg"; chromaticities = @(0.713, 0.293, 0.165, 0.830, 0.128, 0.044, 0.32168, 0.33767) },
    [ordered]@{ space = "Linear P3-D65"; chromaticities = @(0.680, 0.320, 0.265, 0.690, 0.150, 0.060, 0.3127, 0.3290) },
    [ordered]@{ space = "Linear Rec.2020"; chromaticities = @(0.708, 0.292, 0.170, 0.797, 0.131, 0.046, 0.3127, 0.3290) },
    [ordered]@{ space = "Linear AdobeRGB"; chromaticities = @(0.64, 0.33, 0.21, 0.71, 0.15, 0.06, 0.3127, 0.3290) }
)
$inputSpace = "ACEScct"
$workingSpace = "ACEScg"
# The views baked. The first is the default and is also described at the manifest's top level,
# where builds from before the Display P3 view look for it.
$viewSpecs = @(
    [ordered]@{ display = $Display; view = $View; lut = "aces2-sdr-srgb.lut3d" },
    [ordered]@{ display = "Display P3 - Display"; view = "ACES 2.0 - SDR 100 nits (P3 D65)"; lut = "aces2-sdr-p3.lut3d" }
)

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

function Get-WorkRoot {
    $root = Join-Path (Split-Path -Parent $PSScriptRoot) ".tmp-ocio-luts"
    if (Test-Path -LiteralPath $root) {
        Remove-Item -LiteralPath $root -Recurse -Force
    }

    New-Item -ItemType Directory -Path $root -Force | Out-Null
    return $root
}

# Takes only the two files the bake needs out of the wheel, into a folder of their own.
function Expand-Tools {
    param([string] $WheelPath, [string] $WorkRoot)

    Assert-Sha256 -Path $WheelPath -Expected $WheelSha256 -Label "opencolorio wheel" | Out-Null
    $tools = Join-Path $WorkRoot "tools"
    New-Item -ItemType Directory -Path $tools -Force | Out-Null
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [System.IO.Compression.ZipFile]::OpenRead($WheelPath)
    try {
        foreach ($name in @("PyOpenColorIO/bin/ociobakelut.exe", "PyOpenColorIO/bin/OpenColorIO_2_6.dll", "opencolorio-2.6.0.dist-info/licenses/LICENSE")) {
            $entry = $zip.GetEntry($name)
            if (-not $entry) {
                throw "The opencolorio wheel has no '$name'."
            }
            [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $tools (Split-Path $name -Leaf)), $true)
        }
    }
    finally {
        $zip.Dispose()
    }

    return $tools
}

function Resolve-Tools {
    $workRoot = Get-WorkRoot

    if ([string]::IsNullOrWhiteSpace($Source)) {
        $uri = [System.Uri]::new($WheelUrl)
        if ($uri.Scheme -ne "https") {
            throw "WheelUrl must use HTTPS."
        }

        $downloads = Join-Path $workRoot "download"
        New-Item -ItemType Directory -Path $downloads -Force | Out-Null
        $wheel = Join-Path $downloads (Split-Path $uri.AbsolutePath -Leaf)
        Invoke-WebRequest -Uri $WheelUrl -OutFile $wheel
        return Expand-Tools -WheelPath $wheel -WorkRoot $workRoot
    }

    $resolved = (Resolve-Path -LiteralPath $Source).Path
    if (Test-Path -LiteralPath $resolved -PathType Leaf) {
        return Expand-Tools -WheelPath $resolved -WorkRoot $workRoot
    }

    return $resolved
}

function Invoke-Bake {
    param([string] $Tool, [string[]] $Arguments)

    & $Tool @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "ociobakelut failed (exit $LASTEXITCODE): $($Arguments -join ' ')"
    }
}

function Read-CubeEntries {
    param([string] $Path)

    $entries = New-Object System.Collections.Generic.List[double[]]
    foreach ($line in Get-Content -LiteralPath $Path) {
        $parts = $line.Trim() -split '\s+'
        if ($parts.Count -eq 3 -and $parts[0] -match '^[-+0-9.eE]+$') {
            $entries.Add(@($parts | ForEach-Object { [double]::Parse($_, [System.Globalization.CultureInfo]::InvariantCulture) }))
        }
    }

    return $entries
}

# Packs a text .cube as 16-bit floats. Compiled C#, so two million lines take a second or two, and
# written for the C# 5 compiler that Windows PowerShell 5.1 has.
Add-Type -TypeDefinition @'
using System;
using System.Globalization;
using System.IO;
using System.Text;

public static class ImagesLutPacker
{
    public static int Pack(string cubePath, string packedPath)
    {
        int size = 0;
        int count = 0;
        ushort[] table = null;
        foreach (string raw in File.ReadLines(cubePath))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            string[] parts = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (parts[0] == "TITLE")
            {
                continue;
            }

            if (parts[0] == "LUT_3D_SIZE")
            {
                if (size != 0 || parts.Length != 2 || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out size) || size < 2 || size > 129)
                {
                    throw new InvalidDataException("The cube's LUT_3D_SIZE is missing or out of range.");
                }

                table = new ushort[size * size * size * 3];
                continue;
            }

            if (parts[0] == "LUT_1D_SIZE" || parts[0] == "LUT_1D_INPUT_RANGE")
            {
                throw new InvalidDataException("The cube has a 1D shaper; bake it without --shaperspace.");
            }

            if (parts[0] == "DOMAIN_MIN" || parts[0] == "DOMAIN_MAX" || parts[0] == "LUT_3D_INPUT_RANGE")
            {
                RequireUnitDomain(parts);
                continue;
            }

            if (table == null || parts.Length != 3)
            {
                throw new InvalidDataException("Unexpected line in the cube: '" + line + "'.");
            }

            if (count == table.Length)
            {
                throw new InvalidDataException("The cube has more entries than LUT_3D_SIZE allows.");
            }

            for (int channel = 0; channel < 3; channel++)
            {
                float value;
                if (!float.TryParse(parts[channel], NumberStyles.Float, CultureInfo.InvariantCulture, out value) || float.IsNaN(value) || float.IsInfinity(value))
                {
                    throw new InvalidDataException("The cube has an entry that is not a number: '" + line + "'.");
                }

                ushort half = ToHalf(value);
                if ((half & 0x7C00) == 0x7C00)
                {
                    throw new InvalidDataException("The cube has an entry too large for a 16-bit float: '" + line + "'.");
                }

                table[count++] = half;
            }
        }

        if (table == null || count != table.Length)
        {
            throw new InvalidDataException("The cube has " + (count / 3) + " entries; LUT_3D_SIZE " + size + " needs " + (size * size * size) + ".");
        }

        byte[] bytes = new byte[16 + table.Length * 2];
        Encoding.ASCII.GetBytes("IMGLUT3D", 0, 8, bytes, 0);
        bytes[8] = 1;
        bytes[12] = (byte)size;
        for (int index = 0; index < table.Length; index++)
        {
            bytes[16 + index * 2] = (byte)table[index];
            bytes[17 + index * 2] = (byte)(table[index] >> 8);
        }

        File.WriteAllBytes(packedPath, bytes);
        return size;
    }

    private static void RequireUnitDomain(string[] parts)
    {
        float[] expected = parts[0] == "DOMAIN_MIN" ? new float[] { 0f, 0f, 0f }
            : parts[0] == "DOMAIN_MAX" ? new float[] { 1f, 1f, 1f }
            : new float[] { 0f, 1f };
        bool same = parts.Length == expected.Length + 1;
        for (int index = 0; same && index < expected.Length; index++)
        {
            float value;
            same = float.TryParse(parts[index + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out value) && value == expected[index];
        }

        if (!same)
        {
            throw new InvalidDataException("The cube's " + parts[0] + " must be the 0-1 range.");
        }
    }

    // IEEE 754 single to half, rounding to the nearest value and to even on a tie.
    private static ushort ToHalf(float value)
    {
        int bits = BitConverter.ToInt32(BitConverter.GetBytes(value), 0);
        int sign = (bits >> 16) & 0x8000;
        int exponent = ((bits >> 23) & 0xFF) - 127 + 15;
        int mantissa = bits & 0x7FFFFF;
        if (exponent >= 31)
        {
            return (ushort)(sign | 0x7C00);
        }

        if (exponent <= 0)
        {
            if (exponent < -10)
            {
                return (ushort)sign;
            }

            mantissa |= 0x800000;
            int shift = 14 - exponent;
            int small = mantissa >> shift;
            int rest = mantissa & ((1 << shift) - 1);
            int middle = 1 << (shift - 1);
            if (rest > middle || (rest == middle && (small & 1) == 1))
            {
                small++;
            }

            return (ushort)(sign | small);
        }

        int result = sign | (exponent << 10) | (mantissa >> 13);
        int remainder = mantissa & 0x1FFF;
        if (remainder > 0x1000 || (remainder == 0x1000 && (result & 1) == 1))
        {
            result++;
        }

        return (ushort)result;
    }
}
'@

$tools = Resolve-Tools
$bakeLut = Join-Path $tools "ociobakelut.exe"
$library = Join-Path $tools "OpenColorIO_2_6.dll"
foreach ($required in @($bakeLut, $library)) {
    if (-not (Test-Path -LiteralPath $required)) {
        throw "'$required' is missing."
    }
}
$bakeLutHash = Assert-Sha256 -Path $bakeLut -Expected $BakeLutSha256 -Label "ociobakelut.exe"
$libraryHash = Assert-Sha256 -Path $library -Expected $LibrarySha256 -Label "OpenColorIO_2_6.dll"

$destinationFull = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
New-Item -ItemType Directory -Path $destinationFull -Force | Out-Null
# A bundle staged before the packed tables holds each view as a text .cube of the same name.
foreach ($spec in $viewSpecs) {
    foreach ($name in @($spec.lut, [System.IO.Path]::ChangeExtension($spec.lut, ".cube"))) {
        if ((Test-Path -LiteralPath (Join-Path $destinationFull $name)) -and -not $Force) {
            throw "Destination already contains $name. Re-run with -Force to overwrite it."
        }
    }
}

# The view cube, baked as text into the work folder and staged as a packed table.
$viewEntries = @()
foreach ($spec in $viewSpecs) {
    $cubeName = [System.IO.Path]::ChangeExtension($spec.lut, ".cube")
    $cubePath = Join-Path (Split-Path -Parent $tools) $cubeName
    $packedPath = Join-Path $destinationFull $spec.lut
    Invoke-Bake -Tool $bakeLut -Arguments @("--iconfig", $Config, "--inputspace", $inputSpace, "--displayview", $spec.display, $spec.view, "--format", "iridas_cube", "--cubesize", "$CubeSize", $cubePath)
    [ImagesLutPacker]::Pack($cubePath, $packedPath) | Out-Null
    $viewEntries += [ordered]@{
        display = $spec.display
        view = $spec.view
        lut = $spec.lut
        lutSha256 = (Get-FileHash -LiteralPath $packedPath -Algorithm SHA256).Hash.ToLowerInvariant()
        cubeSha256 = (Get-FileHash -LiteralPath $cubePath -Algorithm SHA256).Hash.ToLowerInvariant()
    }

    # The text cube an older run left in the bundle is not read any more.
    $staleCube = Join-Path $destinationFull $cubeName
    if (Test-Path -LiteralPath $staleCube) {
        Remove-Item -LiteralPath $staleCube -Force
    }
}

# A scene space's matrix to ACEScg: a linear transform, so a two-point cube's corners are its columns.
function Get-SceneMatrix {
    param([string] $Space)

    $matrixCube = Join-Path (Split-Path -Parent $tools) "scene-to-acescg.cube"
    Invoke-Bake -Tool $bakeLut -Arguments @("--iconfig", $Config, "--inputspace", $Space, "--outputspace", $workingSpace, "--format", "iridas_cube", "--cubesize", "2", $matrixCube)
    $corners = Read-CubeEntries -Path $matrixCube
    if ($corners.Count -ne 8) {
        throw "The '$Space' matrix bake gave $($corners.Count) entries, not 8."
    }
    # Red changes fastest: entry 1 is (1,0,0), 2 is (0,1,0), 4 is (0,0,1), 7 is (1,1,1).
    $columns = @($corners[1], $corners[2], $corners[4])
    $result = @()
    for ($row = 0; $row -lt 3; $row++) {
        for ($column = 0; $column -lt 3; $column++) {
            $result += $columns[$column][$row]
        }
    }
    for ($channel = 0; $channel -lt 3; $channel++) {
        $sum = $columns[0][$channel] + $columns[1][$channel] + $columns[2][$channel]
        if ([Math]::Abs($corners[0][$channel]) -gt 1e-6 -or [Math]::Abs($corners[7][$channel] - $sum) -gt 1e-5) {
            throw "'$Space' to '$workingSpace' is not linear in this config; the viewer's matrix would be wrong."
        }
    }
    return , $result
}

$spaceEntries = @()
foreach ($entry in $sceneSpaces) {
    $spaceEntries += [ordered]@{
        space = $entry.space
        chromaticities = $entry.chromaticities
        toInputMatrix = (Get-SceneMatrix -Space $entry.space)
    }
}
$matrix = $spaceEntries[0].toInputMatrix

$lutHash = $viewEntries[0].lutSha256
$manifest = [ordered]@{
    opencolorio = "2.6.0"
    config = $Config
    sceneSpace = $sceneSpace
    inputSpace = $inputSpace
    display = $viewEntries[0].display
    view = $viewEntries[0].view
    cubeSize = $CubeSize
    lut = $viewEntries[0].lut
    lutSha256 = $lutHash
    views = $viewEntries
    sceneToInputMatrix = $matrix
    sceneSpaces = $spaceEntries
    ociobakelutSha256 = $bakeLutHash
    wheelSha256 = $WheelSha256.ToLowerInvariant()
}
$manifestText = ($manifest | ConvertTo-Json -Depth 5) -replace "`r`n", "`n"
[System.IO.File]::WriteAllText((Join-Path $destinationFull "ocio-view.json"), $manifestText + "`n", [System.Text.UTF8Encoding]::new($false))
Copy-Item -LiteralPath (Join-Path $tools "LICENSE") -Destination (Join-Path $destinationFull "LICENSE-OpenColorIO.txt") -Force

Write-Host "OpenColorIO view staged."
Write-Host "Destination:          $destinationFull"
Write-Host "Config:               $Config"
foreach ($entry in $viewEntries) {
    Write-Host "View:                 $($entry.display) / $($entry.view) ($CubeSize-point cube, ACEScct in)"
    Write-Host "Packed LUT SHA-256:   $($entry.lutSha256)"
    Write-Host "Text cube SHA-256:    $($entry.cubeSha256)"
}
Write-Host "ociobakelut SHA-256:  $bakeLutHash"
Write-Host "OpenColorIO SHA-256:  $libraryHash"
Write-Host "Matrix ($sceneSpace to $workingSpace): $($matrix -join ', ')"
Write-Host "Scene spaces:         $(($sceneSpaces | ForEach-Object { $_.space }) -join ', ')"
Write-Host "Turn on Settings > General > OpenColorIO view for EXR, HDR and PFM to use it."
