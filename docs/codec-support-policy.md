# Codec support policy

What "broad codec support" means for Images, what's bundled vs optional, and how we decide to add or drop a decoder.

## Tiers

| Tier | What it means | Examples |
|---|---|---|
| **Bundled, in-process** | Always available, ships inside the app's directory. | WIC (via Windows), Magick.NET (Apache 2.0, NuGet), SharpCompress (MIT, NuGet), .NET ZIP APIs |
| **Optional, app-local or system-installed** | Surfaces extra format families or safer writeback paths when present, never required. Provenance shown in About + `--system-info`. | Ghostscript (PDF/EPS/PS/AI previews), jpegtran (exact JPEG crop/rotation writeback), c2patool (Content Credentials inspection) |
| **Not supported** | Requested, not in scope today. The viewer's unsupported-format hint points at the right tool. | video, audio, native design-suite docs |

## What ships in the bundle

- **WIC**: handles common Windows codecs. No version pinning needed; tracks the OS.
- **Magick.NET-Q16-AnyCPU + Magick.NET.Core**: pinned in [`Images.csproj`](../src/Images/Images.csproj). Native codec pack updates with the NuGet release. CVEs are checked through local release readiness with `dotnet list package --vulnerable --include-transitive` plus manual upstream advisory review for native runtime changes.
- **Archive books**: ZIP/CBZ use `System.IO.Compression`; RAR/CBR and 7z/CB7 use `SharpCompress` pinned in [`Images.csproj`](../src/Images/Images.csproj). Archive support is read-only, never extracts entries to disk, skips nested archives and document-preview entries, rejects unsafe paths, and caps each buffered page.

The current open extension count and writable export count are reported live by About → Capability matrix and `Images.exe --codec-report`.

## Magick.NET security policy gate

Images applies an app-level Magick.NET gate before the GUI or CLI diagnostics touch ImageMagick:

- Resource limits are pinned at startup/CLI report time: 2 GiB memory cache, 4 GiB disk cache, 512 MiB max memory request, 64 MiB max profile, 32768 x 32768 decode dimensions, 30000 px render edge, 1,000,000,000 px area, 10,000 image-list entries, 120 seconds, and 1 worker thread.
- PDF / EPS / PS / AI previews are routed only through a configured Ghostscript runtime. Without Ghostscript, these formats stay visible as supported preview formats but fail with an explicit setup message.
- Thumbnails, preloads, duplicate scans and the indexers leave documents, archives and a few risky decoders alone until someone opens the file. The decoders are FITS, HDR, VICAR, PICT and SVG/SVGZ, because ImageMagick 7.1.2-37 (the build in Magick.NET 15.1.2) can loop forever or allocate without limit on crafted files of those kinds. The check reads the first bytes as well as the name, since ImageMagick picks its decoder from the bytes. The hold comes off once a Magick.NET release ships ImageMagick 7.1.2-38 or newer.
- PDF, PDF/A, EPS, SVG/SVGZ, MVG/MSVG/MSL, PS/AI, and URL-style write targets are blocked for Save a copy and batch export. If a user requests one of those extensions, the writer falls back to PNG instead of invoking a high-risk Magick delegate.
- About â†’ Runtime provenance, `Images.exe --system-info`, `Images.exe --codec-report`, and the local release diagnostics gate report the active policy and fail release readiness if the policy is not enforced.

## Decoders inside Magick.NET

Magick.NET carries its own copies of the image libraries, so a Windows update doesn't patch them. `--system-info` reads the version each one reports at runtime and flags any that fall below these floors. Magick.NET's release notes only name the libraries a release changed, so the floors are what Magick.NET 15.1.2 loads. Raise a floor whenever an update moves a library.

| Library | Floor | Formats |
|---|---|---|
| libheif | 1.23.7 (the first without GHSA-35mc-3887-rr37) | HEIC, HEIF, AVIF; it also reaches libde265 |
| libwebp | 1.6.0 | WebP |
| libjxl | 0.13.0 | JPEG XL |
| libjpeg-turbo | 3.2.1 | JPEG |
| libpng | 1.6.59 | PNG, APNG |
| libtiff | 4.7.2 | TIFF |
| OpenJPEG | 2.5.4 | JPEG 2000 |
| LibRaw | 0.22.3 | Camera RAW |
| OpenEXR | 3.5.5 | EXR |

## C2PA export handoff

Images currently treats C2PA writing as an explicit handoff decision, not an implicit metadata copy:

- Export preview and Save a copy compute a `C2paExportHandoff` for the source file and resolved output format.
- Unsupported C2PA output formats, missing source files, unsupported source formats, unavailable `c2patool`, source files with no manifest, C2PA inspection errors, and missing or unapproved C2PA writers are all reported as "not written" or "omitted" states.
- Re-encoded Magick.NET exports do not copy stale source Content Credentials into edited pixels. A future C2PA writer must pass the optional-runtime gate below before the UI can report "C2PA will be written".
- The reader removes every `C2PATOOL_*` trust and settings variable from c2patool's environment, so a value left in the user's environment can't point it at a URL. Remote manifest and OCSP fetches are off, so inspection makes no network request.
- c2patool older than 0.27.6 (CVE-2026-48387) is reported as too old and isn't run.
- The badge reads the specification's status code tables (C2PA 2.2, Tables 2 to 4) and `validation_state`. Any failure code shows Invalid, a revoked certificate shows Revoked, and a valid signature from a certificate on no known list shows "Signed, signer not on a trust list". Trusted appears only when c2patool checked the signer against a list shipped in `Codecs\C2paTrust`: `C2PA-TRUST-LIST.pem` first, then the interim list (`interim-anchors.pem`, `interim-allowed.pem`), which was frozen on 2026-01-01 and is named as such. c2patool reads a path with a drive letter as a URL, so the lists are passed by name with that folder as the working directory.

## What can be opt-in

**Ghostscript** — optional runtime for PDF / EPS / PS / AI document previews. Three discovery paths:

1. App-local: `Codecs/Ghostscript/` (or `Codecs/Ghostscript/bin/`) inside the app directory.
2. Environment override: `IMAGES_GHOSTSCRIPT_DIR` pointing at a directory holding `gsdll64.dll`.
3. System install: `%ProgramFiles%\gs\gs*` is auto-discovered.

A copy older than 10.08.1 is never loaded, wherever it was found: the search skips it and moves to the next path, and the codec report names the copy it passed over. Installed copies are tried newest first.

The active source is shown in About → Runtime provenance (path, version, SHA-256 of `gsdll64.dll`). See [`codec-bundling.md`](codec-bundling.md) for the bundling layout and the SHA-256 drift check.

Official release artifacts bundle the approved Ghostscript 10.08.1 runtime with AGPL license/source provenance. Development builds may still rely on a user's installed copy or `IMAGES_GHOSTSCRIPT_DIR`.

## OpenSlide Lab Pack (whole-slide images)

A prototype, off by default: Settings > Advanced > "Open whole-slide images (Lab Pack)". Nothing is bundled; `scripts/Prepare-OpenSlideBundle.ps1` stages it under `Codecs\OpenSlide` (gitignored), and with the setting off nothing behaves differently.

- **Artifact:** `openslide-bin-4.0.1.2-windows-x64.zip`, SHA-256 `841bef094e1504a831caaaf767a969be436e30d84bc16a33f4d941953409c150` (the same as the digest GitHub lists for the release asset). The script also pins `libopenslide-1.dll`, SHA-256 `dc8e35ad0ce001c4e878f2bebc23e87fb85d2bdebec5a542af2ecec3cb5cd635`. It is OpenSlide 4.0.1 with every dependency linked into the one DLL: cairo 1.18.4, glib 2.88.1, libdicom 1.3.0, libjpeg-turbo 3.1.4.1, libpng 1.6.58, libtiff 4.7.1, libxml2 2.15.3, OpenJPEG 2.5.4, pixman 0.46.4, SQLite 3.53.2, zlib-ng 2.3.3 and Zstandard 1.5.7 (`versions.json`). Debug symbols, headers and `slidetool.exe` are left out.
- **Size added:** 8,876,621 bytes in the publish folder (the DLL is 8,704,019; the licence texts, `versions.json` and a README are the rest), 6.7% on top of a 132 MB framework-dependent publish. No NuGet package is added.
- **Licence:** OpenSlide is LGPL-2.1 (`licenses\OpenSlide\COPYING.LESSER`). Bundled libraries: cairo (LGPL-2.1 or MPL-1.1), glib and proxy-libintl (LGPL-2.1+), libdicom, libffi, libxml2 and pixman (MIT), libjpeg-turbo (IJG and BSD-3-Clause), libpng, libtiff, OpenJPEG (BSD-2-Clause), uthash (BSD), zlib-ng (zlib), Zstandard (BSD) and SQLite (public domain). Every text ships in `licenses\`. The DLL is loaded by path and can be swapped for the user's own build, as the LGPL asks. A release that carries it must link the matching source archive, `openslide-bin-4.0.1.2.tar.gz` (SHA-256 `83c9a4a598f3a5fe1dea83e123745e48b94ce7eab99833f04902bdf4fa0af1db`, same release), in its notes, the way Ghostscript's source is linked.
- **Process boundary:** the decode host, not a new host. `Images.DecodeHost.exe` already runs in a job object (3 GB cap, no child processes, ended with the viewer), drops to low integrity before reading, has a deadline, is replaced after a crash, and is published beside Images.exe. Slides reuse all of it through two new requests, "describe" and "read region", so there is no new executable, project or lock file. OpenSlideNET isn't used: the host binds the 11 functions it needs by address from the staged file, so no DLL search order is involved, and the viewer process never loads OpenSlide.
- **How a slide opens:** with the setting on and the bundle staged, `.svs`, `.ndpi`, `.vms`, `.vmu`, `.scn`, `.mrxs`, `.svslide` and `.bif` are listed in folders and always go to OpenSlide. A `.tif` or `.tiff` is offered to OpenSlide only when it would otherwise be a tile pyramid (50 MP or 256 MB and up) or when ImageMagick turns it away for an edge past 32,768 px; if OpenSlide doesn't recognize it, it opens as before. A `.dcm` or `.dicom` file goes to OpenSlide only when its header names the whole-slide storage class (VL Whole Slide Microscopy Image Storage), which the viewer reads from the first 2 KB without decoding anything. A DICOM slide is a series, one file per zoom level plus label and overview pictures, and OpenSlide opens the whole series from any one of those files, so the folder lists each series once, by its first file, and opening any other file of the series shows the same slide. The series number is read from the first 64 KB of an explicit little-endian file; a file it can't be read from is listed on its own. Every other DICOM file, and a series OpenSlide turns away, opens through ImageMagick as before. The viewer gets the stored levels, builds the usual tile pyramid with no files on disk, and asks the host for each visible tile. The host reads it from the stored level at or just finer than the zoom, resizes only between stored levels, and composites onto white. One tile may need at most 4,096 x 4,096 pixels from a stored level, so the pyramid starts at the coarsest zoom the slide's smallest level can serve. The host keeps the last two slides open and closes them after 2 s, so the viewer can rename or delete the file. A tile the host can't deliver, including when the host is killed, is drawn as an error tile in the theme's error colours, and the next tile starts a new host.
- **Color and associated images:** with color management on, the viewer names a target profile with every tile request (the monitor's profile on a legacy SDR monitor, sRGB otherwise) and the host converts the tile from the slide's ICC profile, so the profile is parsed only in the low-integrity host. A slide without a profile is read as sRGB. A profile ImageMagick can't use is ignored, and the slide shows its stored colors. The label, macro and thumbnail images (and any other associated image the slide carries) appear under "Slide images" in the Details panel, read by the host at up to 640 pixels and converted the same way.
- **Formats proven** (every test skips when the bundle or its file is missing): generic tiled TIFF with three stored levels, where every tile at a stored level matches the stored pixels exactly, and a synthetic Aperio SVS layout that OpenSlide opens as `aperio`. Both are generated by the tests. Real scans come from the OpenSlide test data through `scripts/Get-SlideFixtures.ps1`, pinned by SHA-256 and git-ignored, along with OpenSlide's own `slidetool.exe`. On the Aperio SVS (CMU-1-Small-Region), the Hamamatsu NDPI (CMU-1) and the MIRAX scan (CMU-1-Saved-1_16), a full-resolution tile matches slidetool's read of the same region within 2 per channel. A fluorescence Leica SCN doesn't open in OpenSlide 4.0.1 ("Can't find main image"), and the viewer names the file and gives that reason. Brightfield SCN, VMS and BIF have tests waiting on their files: openslide.cs.cmu.edu didn't answer on 2026-12-24, and the Internet Archive has no copy of them. Philips TIFF and SVSLIDE are untested; they aren't in the test data index. DICOM WSI is proven on a series the tests generate (uncompressed RGB, two levels, every tile stored), where the whole slide read back matches the stored pixels exactly from either file. No scanner's DICOM export, and no JPEG or JPEG 2000 series, has been tried.
- **Speed** (XRAY-PC, min of 3 runs, CPU at 96% and about 1 GB free from other sessions, a 16,384 x 16,384 px slide stored at 1, 1/4 and 1/16): describing the slide took 2.2 s with a cold host and 109 ms with a running one; a full-resolution tile 1.6 ms, a tile at a stored level 1.1 ms, a tile between stored levels 13 ms (resized by ImageMagick in the host); the 64 tiles of a 1920 x 1080 fit view 0.93 s through one host. One full-resolution tile read 82 KB of the 47.5 MB file, and the host peaked at a 39 MB working set; decoded whole, the slide would be 805 MB. Tiles are now shrunk between stored levels by an area average in the host instead of ImageMagick's resize, and read through hosts of their own (half the logical processors, two to four), so thumbnails don't wait behind them. On this PC, with the tests held to 4 cores (two tile hosts), the 64 tiles of a 2,048 px view of a 16,384 px slide stored at 1, 1/4 and 1/16, each shrunk by half, took 807 ms through one host with the old resize and 230 ms now. Each host peaked under an eighth of its 3 GB cap.
- **Limits of the prototype:** a gap of more than 16 times between two stored levels leaves error tiles at some zooms; tiles aren't kept on disk, so a slide opened again is read again.
- **Recommendation: keep, as an opt-in download, not in the installer.** The read path holds up: tiles arrive in milliseconds, memory stays flat and a crash costs one tile. But the pack adds 6.7% to every install for a small audience, and shipping it brings an LGPL source obligation. Before it is offered to users: real scanner files from the remaining vendors.

## Microscopy files (Bio-Formats)

Zeiss CZI, Leica LIF and LEI, Nikon ND2, Olympus OIB, OIF and VSI, Zeiss ZVI and LSM, and Imaris IMS files are listed in folders. They open only after Settings > Advanced > Microscopy files names a bftools folder and a Java runtime the user installed. Images never downloads either one. Each file is converted once to an OME-TIFF by Bio-Formats in a separate Java process with time and memory limits, and that copy opens like any multi-page TIFF. Without the tools, opening one says what's missing and nothing runs. Any OME-TIFF or ImageJ hyperstack, converted or opened directly, gets Z slice and time point sliders, channel switches and a darkest/brightest range in the side panel, and the switched-on channels blend in false color. A TIFF without either description keeps its plain page list. The review, timings and bundling recommendation are in `docs/integration-policy.md` under *Integration Review: Bio-Formats (bftools)*.

## OpenImageIO sidecar (oiiotool, idiff)

A spike, off by default: Settings > Advanced > "Open DPX, Cineon and multi-part EXR with OpenImageIO". Nothing is bundled. `scripts/Prepare-OiioBundle.ps1` stages the tools under `Codecs\OpenImageIO` (gitignored). Builds copy them, but publishing doesn't, so a release can't carry them by accident; `-Destination` stages them into an installed copy. With the bundle missing or the setting off nothing behaves differently.

- **Artifact:** the official OpenImageIO 3.2.3.0 wheel from PyPI, `openimageio-3.2.3.0-cp312-cp312-win_amd64.whl` (9,888,934 bytes, SHA-256 `8668c99b3c3905de5f204c386d3eb01d5e537f21f24517f567d6a16f4f200ea2`, the digest PyPI lists). 3.2.3.0 was the newest release on 2026-12-24. The wheel's `OpenImageIO\bin` folder carries `oiiotool.exe`, `idiff.exe` and every DLL they load. Neither tool imports Python, so no Python install is needed. They do need the Visual C++ 2015-2022 runtime, which the script copies in beside them. `PROVENANCE.txt` lists every staged file with its hash.
- **Licence:** Apache-2.0, with the bundled libraries (OpenEXR, libtiff, libjpeg-turbo, OpenJPEG, libjxl, OpenColorIO 2.5.1 and others) in `licenses\THIRD-PARTY.md`.
- **Process boundary:** a child process per conversion, header listing or comparison, in a job object with a 2 GB memory cap and a 1 minute limit (10 s for a header listing). Nothing loads into the viewer.
- **How a file opens:** with the setting on and the bundle staged, `.dpx` and `.cin` always go to oiiotool, and `.exr` goes to it only when the header's multi-part or deep flag is set. Single-part EXR stays with Magick.NET. oiiotool writes every part as a page of a 16-bit TIFF in `%LOCALAPPDATA%\Images\oiio`, and that copy opens like any multi-page TIFF. Untagged EXR is read as linear Rec.709 and shown in sRGB, the way the viewer already shows EXR, because OpenColorIO's default config would otherwise treat it as ACEScg. Deep EXR is flattened first. DPX and Cineon keep their stored values, so a log-encoded scan looks flat, as it does in most viewers without a LUT. A DPX or Cineon file also gets oiiotool's full `--info -v` listing in the side panel.
- **Compare:** the Compare menu gets "Measure pixel difference with...", which runs idiff with its default thresholds (any pixel off by more than 1e-6 fails) and reports a match, or the largest difference and where it is.
- **What it adds over Magick.NET:** every part of a multi-part EXR (Magick.NET shows the first part only, which the tests check), deep EXR, and a pixel-accurate difference report. The rest of oiiotool's readers (DPX, Cineon, DDS, FITS, HDR, IFF, PSD, RLA, SGI, Softimage PIC, Targa and so on) mostly overlap with what Magick.NET reads already. Ptex isn't in this build.
- **Size:** 22 MiB staged (the two tools, 18 DLLs and the Visual C++ runtime), against a 9.4 MiB download.
- **Speed** (this PC, outside the test runner's CPU cap, 3 runs): a 4096 x 2160 two-part half-float EXR (67 MB) converted in 0.39 to 0.40 s, a 4096 x 2160 10-bit DPX (35 MB) in 0.35 to 0.44 s, and idiff compared that DPX with itself in 0.36 s. oiiotool starts in about 0.13 s.
- **Formats proven** (tests generate the files with oiiotool and skip when the bundle isn't staged): a 10-bit DPX, a two-part half EXR (RGB beauty plus a one-channel depth part) that opens as two pages, and an idiff pass and fail with the expected largest error. Cineon, deep EXR and camera DPX samples are untested.
- **Recommendation: drop it from the installer and keep the opt-in staging.** It earns its place for VFX work (multi-part EXR and idiff), but most users never meet those files, and 22 MiB is a lot to add to every download for them. If multi-part EXR requests come in, offer it as a separate download like the OpenSlide Lab Pack. It's the owner's call.

## Paranoid Mode: WebP in a WebAssembly sandbox

A prototype, off by default: Settings > Advanced > "Decode WebP in a WebAssembly sandbox (Paranoid Mode)". With it on, still WebP files are decoded by libwebp compiled to WebAssembly and run by Wasmtime inside the viewer. Animated WebP and every other format take their usual path.

- **The module:** `scripts/Build-WebpWasm.ps1` builds `webp.wasm` from libwebp 1.6.0 (source tarball SHA-256 `93a852c2b3efafee3723efd4636de855b46f9fe1efddd607e1f42f60fc8f2136`) with wasi-sdk 35 (`wasi-sdk-35.0-x86_64-windows.tar.gz`, SHA-256 `1b7b1a913800d15a033e70ec0d2ea5809023e683e08d0d57fd88c752545935ab`), using the decoder-only file lists from libwebp's own makefiles, `-O2`, no SIMD and no threads. `native/webp-wasm/webp_wasm.c` exports allocate, free, describe and decode-to-BGRA. The module is 129,233 bytes and imports nothing at all, not even WASI, so it has no files, network, clock or host calls to misuse. Images refuses a module that imports anything. No published WASI build of a decoder existed on 2026-12-24, so the module is built locally and stays out of git and out of releases.
- **The sandbox:** every decode gets a fresh instance with a 1 GB cap on its linear memory and a 20 s limit (epoch interruption). A decoder memory bug can only damage that instance's memory, and the instance is thrown away after each file. The host copies the file in and the pixels out, and checks the size the module reports before reading.
- **Speed on 20 fixtures** (`tests/Images.Benchmarks webp-prepare` and `webp`: plasma-fractal pictures from 256 x 192 to 4000 x 3000, lossy, lossless and with alpha; fastest of 3 after a warm-up; this PC at below-normal priority on 4 cores): Magick.NET took 1,278 ms in all, the WebAssembly sandbox 1,272 ms (0.99x) and the decode host from V140-41 1,352 ms (1.06x). The sandbox was faster on lossless files (0.37x to 0.76x of Magick.NET), roughly even below 1 MP lossy, and 1.05x to 1.23x slower on large lossy files, where native libwebp uses SIMD. That's well inside the 1.3x the cited research reported.
- **Pixels:** identical to Magick.NET's decode on all 20 fixtures (largest channel difference 0, transparent pixels compared on alpha only).
- **Against the decode host (V140-41):** the decode host already puts every format, not just WebP, in a separate low-integrity process with a 3 GB job cap, at a similar cost. The sandbox is tighter (no system calls at all, a fresh instance per file) but covers one format, and it runs inside the viewer process, so a Wasmtime bug would be in-process.
- **Size:** Wasmtime 51.0.2 adds a 21 MB native `wasmtime.dll` for win-x64. The publish step leaves it out until this is decided, so releases don't grow.
- **Not covered:** ICC profiles and EXIF orientation inside WebP aren't applied on this path yet, and libheif with libde265 (the higher-risk decoder) would be the next module.
- **Recommendation: don't ship it yet.** The numbers are good, but one WebP module doesn't justify 21 MB in every download while the decode host already isolates all formats. Revisit when a HEIC module (libheif and libde265) is built, since that's where the decoder risk is highest. Whether a locally built module may ship is the owner's call, tracked in `Roadmap_Blocked.md`.

## Color Pipeline

What the viewer does with colour today, the OpenColorIO view prototype for scene-linear files, and the steps still to come. Measured on XRAY-PC on 2026-12-24.

### What is managed today

- **SDR files, with Settings > "Color management" on** (`viewer.color-management`, off by default): ImageMagick converts the embedded ICC profile to sRGB, or to the monitor's ICC profile when the monitor has a non-sRGB profile and Windows reports Advanced Color off (`DisplayColorService`, `DisplayColorState.UseLegacyMonitorProfile`). An untagged file is read as sRGB. The status bar says `color-managed -> <target>`, and says when a wide-gamut source was clipped to sRGB (`ImageLoader.TransformForDisplayIfProfiled`). With the setting off, pixels go to the screen as sRGB without a conversion.
- **The Advanced Color fallback:** when Windows reports Advanced Color on (HDR, or Auto Color Management), or can't say, the viewer renders to sRGB and leaves the conversion to the desktop compositor, so the monitor profile is never applied twice. HDR output itself isn't built: `HdrDisplayCapabilityProbe` only reads the DXGI output's colour space and luminance, and the status bar notes when an HDR desktop is showing a picture tone-mapped to SDR.
- **The scene-linear path:** EXR, HDR (Radiance), PFM, camera raw and any file deeper than 8 bits are tone-mapped before the 8-bit hand-off (`ToneMapService`). The operator is a global curve, Reinhard by default, or Hable, or an ACES filmic approximation (Settings > General), with the white point taken from the image's maximum. The curve works on Rec.709 primaries. ImageMagick doesn't read an EXR's `chromaticities` header attribute and labels every EXR Rec.709, so `MagickSafeReader` reads the attribute itself (`SceneChromaticities.ReadExr`; a file without it is Rec.709 with a D65 white, as OpenEXR defines) and an EXR in other primaries, such as ACES AP0 or AP1, P3 or Rec.2020, is moved to linear Rec.709 with a Bradford-adapted matrix before the curve. Radiance HDR and PFM files are still taken as Rec.709. The status bar ends in `<operator> tonemapped to SDR`.

### The OpenColorIO view prototype (V80-26)

- **Setting:** Settings > General > "OpenColorIO view for EXR, HDR and PFM" (`viewer.hdr-ocio-view`), off by default. With it off, the tone-map path, its pixels and its status text are exactly as before (`OcioViewTransformTests.SettingOff_LeavesTheToneMapPathAndItsStatusUnchanged`). With it on and no bundle staged, Settings shows a warning and files keep the curve.
- **Nothing from OpenColorIO runs in the app.** `scripts/Prepare-OcioLuts.ps1` bakes the view at build time into `Codecs\Ocio` (gitignored; README.txt is the only tracked file): a 3D LUT for each display, `ocio-view.json` (config, display, view, cube size, each LUT's SHA-256, the SHA-256 of the text cube it was packed from, and a scene-to-input matrix for each scene space listed below) and OpenColorIO's licence. `ociobakelut` writes a text `.cube` (60.1 MB at 129 points), which stays in the script's work folder. What is staged is that cube packed as 16-bit floats in a `.lut3d` file (12.9 MB): `IMGLUT3D`, a version, the cube size, then three values per entry in the cube's order. The app checks the LUT's SHA-256 against the manifest before it reads it, and still reads a text `.cube` from a bundle staged before the packed form. A 16-bit float keeps 11 bits below 1.0, so packing moves no output by more than 1/4096, a sixteenth of one 8-bit level, and the `ocioconvert` checks below pass on the packed tables.
- **Pinned tools:** OpenColorIO 2.6.0, BSD-3-Clause, from `opencolorio-2.6.0-cp312-cp312-win_amd64.whl` on PyPI, SHA-256 `89fd094448a0cacc8998fcc8e3631f3721548c106c592aad90bd8cbaf1165d5d`. The wheel is opened as a zip and never installed; the script takes `ociobakelut.exe` (SHA-256 `5f14483e68056a53cf88202750cc45bd2f7bd0938a90fef204a0ea9e015a3e66`) and `OpenColorIO_2_6.dll` (SHA-256 `67efbf135b3bb8eff388a9810e685829e366ca9b666df2b271ee6e712a1c0e4d`) out of it and checks both.
- **Config choice:** the built-in `ocio://studio-config-v4.0.0_aces-v2.0_ocio-v2.5`, the ACES studio config 4.0.0 with the ACES 2.0 output transforms. It is compiled into OpenColorIO, so there is no config file to vendor or keep in step, and the pinned DLL fixes its contents. Its scene-linear role is ACEScg.
- **ACES 2.0 views:** the script bakes two views, display "sRGB - Display" with view "ACES 2.0 - SDR 100 nits (Rec.709)", the config's default, and "Display P3 - Display" with "ACES 2.0 - SDR 100 nits (P3 D65)". The manifest lists both under `views`; its top level still describes the sRGB one, so an older build reads the bundle as before. Settings > General > "OpenColorIO display" picks between them. Automatic, the default, takes Display P3 when the monitor's ICC profile has P3 primaries (each colorant within 0.02 in x and y of Display P3's, D50 adapted, `IccMatrixProfile.HasPrimaries`) and Windows reports Advanced Color off, so the app itself targets that profile; otherwise it takes sRGB, which Windows' own conversion expects when Advanced Color is on. Moving the window to another monitor redraws the picture under Automatic, even with color management off. The Display P3 result is tagged with a Display P3 ICC profile the app builds itself (`IccMatrixProfile.DisplayP3`, ICC v2, P3 primaries adapted to D50 by Bradford, the sRGB curve), because neither Windows nor Magick.NET ships one. With color management on it then goes to the monitor profile like any tagged file, or to sRGB with wider colors clipped when the destination is sRGB. With it off the P3 values reach the screen as they are, which is right on a P3 monitor. A bundle without the P3 view keeps using its sRGB one. The same config also offers, among others: "Gamma 2.2 Rec.709 - Display" and "Rec.1886 Rec.709 - Display" with the Rec.709 SDR view; "Rec.2100-PQ - Display" with HDR views at 500, 1000, 2000 and 4000 nits in P3 D65 or Rec.2020; "Rec.2100-HLG - Display" with "ACES 2.0 - HDR 1000 nits (P3 D65)"; and "Un-tone-mapped", "Video (colorimetric)" and "Raw" on every display (`ociocheck --iconfig`).
- **How a pixel is mapped:** the scene-linear pixel is multiplied by a 3 x 3 matrix to ACEScg, picked by the EXR's chromaticities. The manifest holds the config's own matrix for "Linear Rec.709 (sRGB)", "ACES2065-1", "ACEScg", "Linear P3-D65", "Linear Rec.2020" and "Linear AdobeRGB", each read by baking a two-point cube and stored with the primaries that name it; a file whose primaries match one within 0.001 gets that matrix, and any other primaries get one worked out with Bradford adaptation, which matches the config's own to 4 decimal places for P3-D65, Rec.2020 and AP0 (`OcioViewTransformTests.ExrChromaticities_PickTheViewsMatrixForTheirSpace_AndMoveToRec709BeforeTheCurve`). HDR and PFM files and EXRs without the attribute use the Rec.709 matrix, and a manifest from before the per-space matrices still loads. The pixel is then encoded as ACEScct, so the cube's 0 to 1 domain covers linear values from about -0.007 to 222, and looked up with tetrahedral interpolation in a 129-point cube baked from ACEScct to the display view. Values past the domain, NaN and infinity are clamped. The result is sRGB display code values, quantized to 8 bits, and the usual sRGB-to-monitor step follows when colour management is on.
- **Accuracy:** `OcioViewTransformTests.AcesView_MatchesOcioconvertFromTheSameConfig_WithinOneLevelPerChannel` runs `ocioconvert` with the same config and view on two EXRs, a grey and tinted ramp from 2^-12 to 2^8 and 1,152 colours (36 hues, 8 saturations, 4 exposures), and compares 8-bit values. It runs when `IMAGES_OCIO_TOOLS` names the folder holding `ocioconvert.exe` and skips otherwise. `AcesView_OfAnExrInAcesPrimaries_MatchesOcioconvertFromThatSpace_WithinOneLevelPerChannel` writes the same two pictures as EXRs that carry only an AP0 or an AP1 `chromaticities` attribute and compares them with `ocioconvert` from "ACES2065-1" or "ACEScg". A 65-point cube missed by up to 2/255 on bright saturated Rec.709 blues. A 97-point cube held the Rec.709 files within 1/255 but missed the AP0 ramp by 3/255 and the AP1 colours by 2/255, because those inputs reach further into the curved edge of the ACES 2.0 gamut mapping. The 129-point cube stays within 1/255 on every pixel of all six files, so 129 is the default. `DisplayP3View_MatchesOcioconvertsP3View_WithinOneLevelPerChannel` checks the P3 view against `ocioconvert` the same way, also within 1/255, and `DisplayP3_IsPickedForAP3Monitor_AndItsOutputIsTaggedWithARealDisplayP3Profile` converts sRGB red through the built profile and gets 234, 51, 35, the Display P3 value CSS Color 4 gives. Each cube is 60.1 MB as text, against 24.4 MB for 97 points, and only the one in use is read, and the first view test took 692 ms rather than 415 ms with it, most of that the one-time parse.
- **Speed** (min of 3 runs, CPU at 100% and about 1 GB free from other sessions, 14 logical CPUs): parsing the 97-point cube as text, once per session on the first EXR, 374 ms; mapping a 12 MP picture, 209 ms through the view against 3,035 ms through the Reinhard curve. Packed, the 129-point view loads in 16 ms, hash check included (best of 5 on 4 cores at below-normal priority, 2026-12-24; `OcioViewTransformTests.StagedView_IsAPackedTableThatLoadsInUnder50Milliseconds`).
- **Status bar:** with the setting on, the decoder text says which transform ran, `<decoder> · ACES 2.0 - SDR 100 nits (Rec.709) view (OpenColorIO) tonemapped to SDR` or `<decoder> · <operator> tonemapped to SDR`, and a chip beside it in the Details panel says "Color managed" (green, from the theme's success brushes) or "Not color managed" (yellow, the warning brushes) when the curve ran instead: no bundle, or a file that isn't EXR, HDR or PFM, such as a 16-bit TIFF or a camera raw. Each chip has a tooltip saying why. The chip and the HDR desktop note read `LoadResult.ToneMapping` (none, curve or view), set by the decoder, so neither depends on the status text's words in any language (`OcioViewTransformTests.TheHdrNote_FollowsTheDecodersFlag_NotItsWords_UnderThePseudoLocale`). With the setting off, no chip shows.
- **Tile pyramids:** a picture too large to open whole is cut into a cached tile pyramid, and its `pyramid.json` records how it was tone-mapped (`TilePyramidInfo.ToneMapKey`: the curve's operator, or the view's display, name and cube size). Opening it again after the operator, the view setting or the OpenColorIO display changed builds it again; with the same settings the cache serves, and a source that needed no mapping, such as an 8-bit TIFF, is reused under any setting.

### Soft-proof plan

Not built. A soft proof shows on screen how the picture will look in a chosen output, such as a print profile or a CMYK press profile. Settings would take one output-intent ICC profile from a local file, with a rendering intent (perceptual or relative colorimetric, with black point compensation). The view would convert the decoded picture to that profile and back to the display through ImageMagick's LittleCMS, the same engine the SDR path uses, and an optional gamut warning would paint pixels the profile can't reach in a theme colour. For scene-linear files the proof applies after the OpenColorIO view, to its display-referred result. A toolbar toggle would show proofed or unproofed, and the status bar would name the profile.

### Order relative to V100-06 (HDR output)

This SDR view comes first: it is useful on every desktop and needs no swap chain. V100-06 then adds HDR output. Its first step, turning HDR on for the virtual display only (DISPLAY5) and recording here whether `HdrDisplayCapabilityProbe` reports an HDR10 colour space, has not been done yet; it needs the display's mode changed and a window on it, which V80-26 did not do. Once an FP16 (scRGB) swap chain exists, the same baked-LUT design can feed it from the config's HDR views, with a cube whose output is linear rather than display-encoded. The 1/255 check then has to compare in floating point, because 8-bit values no longer describe the output.

### Remaining steps

Each is proposed as a roadmap item:

1. **The view outside the viewer:** gallery thumbnails and batch export don't tone-map scene-linear files at all, so they get neither the curve nor the view.
2. **Soft proof,** as planned above.
3. **HDR views on an HDR output,** after V100-06.
4. **A shipping decision:** bundle the two baked views in the installer (25.8 MB packed) or offer them as an opt-in download, like the OpenSlide Lab Pack.

## Adding a new optional decoder

Required before any new optional decoder/runtime lands (per ROADMAP X-03):

1. **License review** — redistribution rights documented; license type recorded.
2. **CVE tracking** — public advisory feed identified (e.g. Ghostscript CVE list).
3. **Update cadence** — minimum supported version pinned, with a process for raising the floor on advisories.
4. **Binary provenance** — SHA-256 (or signed digest) of the shipped binaries recorded in the release notes; same hash must be reachable through About / `--system-info`.
5. **Process isolation decision** — in-process is acceptable only for libraries with a strong security record. Larger surfaces (Ghostscript, archive readers, Bio-Formats) get a sidecar/process-isolation plan written before bundling.

This applies to: Ghostscript, native 7-Zip / UnRAR sidecars, OpenSlide, Bio-Formats, OCR engines, AI models, plugin hosts.

Lossless JPEG writeback is covered by the same gate. The `V30-02` policy in [`lossless-jpeg-transform-policy.md`](lossless-jpeg-transform-policy.md) documents the approved libjpeg-turbo 3.2.2 `jpegtran.exe` artifact plus required `jpeg62.dll`, tracked license/provenance files, guarded crop/rotation shell-out path, and release diagnostics smoke. Runtime binaries remain ignored by git and are staged only for release build/publish output.

## Dropping a decoder

A bundled decoder is dropped when:

- License changes to a form Images cannot redistribute, **or**
- A live CVE has no scheduled fix from upstream, **or**
- The format is no longer represented in the supported corpus.

A removal lands in CHANGELOG with the version, the affected formats, and the recommended migration (export to a still-supported format before upgrading).

## Where to look

- About → Codec capability + Capability matrix + Runtime provenance
- `Images.exe --codec-report` — full per-family matrix and extension list
- `Images.exe --system-info` — runtime/OS/decoder snapshot for support tickets
- [`codec-bundling.md`](codec-bundling.md) — bundling layout for release builders
