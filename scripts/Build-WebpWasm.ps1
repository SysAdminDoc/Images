[CmdletBinding()]
param(
    # An extracted wasi-sdk folder (the one holding bin\clang.exe). Downloaded when left empty.
    [string] $WasiSdkRoot,
    [string] $LibWebpSource,
    [string] $Destination = "",
    [string] $WasiSdkUrl = "https://github.com/WebAssembly/wasi-sdk/releases/download/wasi-sdk-35/wasi-sdk-35.0-x86_64-windows.tar.gz",
    [string] $WasiSdkSha256 = "1b7b1a913800d15a033e70ec0d2ea5809023e683e08d0d57fd88c752545935ab",
    [string] $LibWebpUrl = "https://github.com/webmproject/libwebp/archive/refs/tags/v1.6.0.tar.gz",
    [string] $LibWebpSha256 = "93a852c2b3efafee3723efd4636de855b46f9fe1efddd607e1f42f60fc8f2136"
)

# Builds libwebp's still-image decoder as a WebAssembly reactor (webp.wasm) for the Paranoid Mode
# prototype. The module imports nothing beyond the WASI calls its C library needs, and Images grants
# it no files, network or clock. Both downloads are checked against pinned SHA-256 values. Whether a
# module built this way may ship is the owner's decision; the output stays out of git.

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($Destination)) {
    $Destination = Join-Path $PSScriptRoot "..\src\Images\Codecs\WasmDecoders"
}

function Assert-Sha256 {
    param([string] $Path, [string] $Expected, [string] $Label)
    $actual = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $Expected.ToLowerInvariant()) {
        throw "$Label SHA-256 mismatch. Expected $Expected, got $actual."
    }
    return $actual
}

function Get-Pinned {
    param([string] $Url, [string] $Sha256, [string] $Folder, [string] $Label)
    $file = Join-Path $Folder (Split-Path ([System.Uri]::new($Url)).AbsolutePath -Leaf)
    Invoke-WebRequest -Uri $Url -OutFile $file
    Assert-Sha256 -Path $file -Expected $Sha256 -Label $Label | Out-Null
    return $file
}

# Windows' own tar, not one another shell put first on PATH.
$tar = Join-Path ([Environment]::GetFolderPath("System")) "tar.exe"
$workRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("images-webp-wasm-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $workRoot -Force | Out-Null

try {
    if ([string]::IsNullOrWhiteSpace($WasiSdkRoot)) {
        $sdkArchive = Get-Pinned -Url $WasiSdkUrl -Sha256 $WasiSdkSha256 -Folder $workRoot -Label "wasi-sdk"
        & $tar -xzf $sdkArchive -C $workRoot
        $WasiSdkRoot = (Get-ChildItem -LiteralPath $workRoot -Directory -Filter "wasi-sdk-*" | Select-Object -First 1).FullName
    }
    $clang = Join-Path $WasiSdkRoot "bin\clang.exe"
    if (-not (Test-Path -LiteralPath $clang)) {
        throw "No bin\clang.exe under $WasiSdkRoot."
    }

    if ([string]::IsNullOrWhiteSpace($LibWebpSource)) {
        $LibWebpSource = Get-Pinned -Url $LibWebpUrl -Sha256 $LibWebpSha256 -Folder $workRoot -Label "libwebp source"
    }
    else {
        Assert-Sha256 -Path $LibWebpSource -Expected $LibWebpSha256 -Label "libwebp source" | Out-Null
    }
    $sourceRoot = Join-Path $workRoot "libwebp"
    New-Item -ItemType Directory -Path $sourceRoot -Force | Out-Null
    & $tar -xzf $LibWebpSource -C $sourceRoot
    $webp = (Get-ChildItem -LiteralPath $sourceRoot -Directory | Select-Object -First 1).FullName

    # The decoder-only lists from libwebp's own makefiles (libwebpdecoder): no encoder, no SIMD,
    # no threads.
    $sources = @(
        "dec\alpha_dec.c", "dec\buffer_dec.c", "dec\frame_dec.c", "dec\idec_dec.c", "dec\io_dec.c",
        "dec\quant_dec.c", "dec\tree_dec.c", "dec\vp8_dec.c", "dec\vp8l_dec.c", "dec\webp_dec.c",
        "dsp\alpha_processing.c", "dsp\cpu.c", "dsp\dec.c", "dsp\dec_clip_tables.c", "dsp\filters.c",
        "dsp\lossless.c", "dsp\rescaler.c", "dsp\upsampling.c", "dsp\yuv.c",
        "utils\bit_reader_utils.c", "utils\color_cache_utils.c", "utils\filters_utils.c",
        "utils\huffman_utils.c", "utils\palette.c", "utils\quant_levels_dec_utils.c",
        "utils\rescaler_utils.c", "utils\random_utils.c", "utils\thread_utils.c", "utils\utils.c"
    ) | ForEach-Object { Join-Path $webp "src\$_" }

    $wrapper = Join-Path $PSScriptRoot "..\native\webp-wasm\webp_wasm.c"
    $destinationFull = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
    New-Item -ItemType Directory -Path $destinationFull -Force | Out-Null
    $output = Join-Path $destinationFull "webp.wasm"

    $arguments = @(
        "--target=wasm32-wasip1", "-O2", "-DNDEBUG", "-mexec-model=reactor",
        "-I", $webp, $wrapper
    ) + $sources + @(
        "-Wl,--strip-all", "-Wl,-z,stack-size=1048576", "-o", $output
    )
    & $clang @arguments
    if ($LASTEXITCODE -ne 0) {
        throw "clang failed with exit code $LASTEXITCODE."
    }

    $moduleHash = (Get-FileHash -LiteralPath $output -Algorithm SHA256).Hash.ToLowerInvariant()
    $clangVersion = (& $clang --version | Select-Object -First 1).Trim()
    Set-Content -LiteralPath (Join-Path $destinationFull "PROVENANCE.txt") -Encoding utf8 -Value @(
        "webp.wasm: libwebp 1.6.0 still-image decoder as a WebAssembly reactor (Paranoid Mode prototype)",
        "Built locally by scripts\Build-WebpWasm.ps1 from native\webp-wasm\webp_wasm.c",
        "libwebp source: $LibWebpUrl",
        "libwebp source SHA-256: $LibWebpSha256 (BSD-3-Clause, see the source's COPYING and PATENTS)",
        "wasi-sdk: $WasiSdkUrl",
        "wasi-sdk SHA-256: $WasiSdkSha256",
        "Compiler: $clangVersion",
        "Module size: $((Get-Item -LiteralPath $output).Length) bytes",
        "Module SHA-256: $moduleHash"
    )

    Write-Host "webp.wasm built."
    Write-Host "Output:          $output"
    Write-Host "Module SHA-256:  $moduleHash"
}
finally {
    Remove-Item -LiteralPath $workRoot -Recurse -Force -ErrorAction SilentlyContinue
}
