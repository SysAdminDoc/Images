# Codec bundling

Images ships WIC and Magick.NET support with the app. Official release artifacts also ship Ghostscript app-local so PDF, EPS, PS, and AI previews work on clean machines. Lossless JPEG writeback uses an approved app-local libjpeg-turbo `jpegtran.exe` sidecar when release packaging stages it. The runtime binaries are not committed to git; `scripts\Prepare-JpegTranBundle.ps1` downloads the reviewed artifact, verifies SHA-256, extracts `jpegtran.exe` plus `jpeg62.dll`, and stages them before publish.

## App-local layout

Place the approved Ghostscript runtime under:

```text
src/Images/Codecs/Ghostscript/
```

Typical 64-bit layout:

```text
src/Images/Codecs/Ghostscript/bin/gsdll64.dll
src/Images/Codecs/Ghostscript/bin/gswin64c.exe
```

`gsdll64.dll` is the required file for Magick.NET. `gswin64c.exe` is optional and only used for displaying the Ghostscript version in About.

Place the approved jpegtran runtime under:

```text
src/Images/Codecs/JpegTran/jpegtran.exe
src/Images/Codecs/JpegTran/jpeg62.dll
src/Images/Codecs/JpegTran/LICENSE.md
src/Images/Codecs/JpegTran/README.ijg
```

`jpegtran.exe` is resolved only from this app-local folder or the explicit `IMAGES_JPEGTRAN_EXE` developer override. Images does not search PATH and does not auto-download codec runtimes. When available, the current crop path uses a same-folder temp output and atomic replacement for exact MCU-aligned JPEG crops only; other crop writes use the normal raster overwrite path.

## Prepare a release bundle

Official releases currently bundle Ghostscript 10.08.1 from Artifex's `gs10081` release.

Approved upstream artifacts:

- Runtime: `gs10081w64.exe`
- Runtime SHA-256: `e661bfbbbbbd3935a5b6f26dd5e5856e3b1434288178a1132be1cdd5fc28adb8`
- Source: `ghostscript-10.08.1.tar.xz`
- Source SHA-256: `d0fd005b1c4bdefdc7f4810c944854475579cd0d64dfdb4aca45203d8744eca8`

- Staged `bin\gsdll64.dll` SHA-256: `5e9c29df83628ed199a8fd9d69baeb89eed8cc793c6d0eababb89b8b2dfd1e52`

Attach the source archive above to the GitHub release that ships this runtime. That covers the AGPL corresponding-source duty. `scripts\Test-GhostscriptSourceArchive.ps1` (run by the release readiness gate) fails a release folder whose ZIP or portable output holds `Codecs\Ghostscript` when this archive is missing or its SHA-256 differs.

Extract the runtime installer without installing it globally, then stage the extracted runtime. `-Force` removes the previously staged runtime first:

```powershell
gh release download gs10081 --repo ArtifexSoftware/ghostpdl-downloads --pattern gs10081w64.exe --pattern ghostscript-10.08.1.tar.xz --dir .tmp-ghostscript-bundle
& "C:\Program Files\7-Zip\7z.exe" x .tmp-ghostscript-bundle\gs10081w64.exe -o.tmp-ghostscript-bundle\extracted -y
powershell -NoProfile -File scripts/Prepare-GhostscriptBundle.ps1 -Source ".tmp-ghostscript-bundle\extracted" -Force
dotnet publish src/Images -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -o publish
```

From a machine with an already-approved Ghostscript runtime available:

```powershell
powershell -NoProfile -File scripts/Prepare-GhostscriptBundle.ps1 -Source "C:\Program Files\gs\gs10.08.1" -Force
dotnet publish src/Images -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -o publish
```

If `-Source` is omitted, the script checks `IMAGES_GHOSTSCRIPT_DIR` and standard `%ProgramFiles%\gs\gs*` installs.

Official releases stage jpegtran from libjpeg-turbo 3.2.2:

- Runtime artifact: `libjpeg-turbo-3.2.2-vc-x64.exe`
- Runtime artifact URL: `https://github.com/libjpeg-turbo/libjpeg-turbo/releases/download/3.2.2/libjpeg-turbo-3.2.2-vc-x64.exe`
- Runtime artifact SHA-256: `840e57bcadd672694fdd7e5c1dee92b46a388a5c07d86cdd7189353ed1f4d702`
- Extracted executable: `bin\jpegtran.exe`
- Extracted runtime dependency: `bin\jpeg62.dll`
- Extracted executable SHA-256: `2e096e7606b0d66f5ca520e20e136d778f747e17bcdddedf6518ac44a59d2eca`
- Source archive: `https://github.com/libjpeg-turbo/libjpeg-turbo/releases/download/3.2.2/libjpeg-turbo-3.2.2.tar.gz`
- Source archive SHA-256: `6d47c2b56790451c118a7a5d6a905c7a0f0ca51ba7adeaf5321f576d95ed385a`

Stage jpegtran:

```powershell
powershell -NoProfile -File scripts/Prepare-JpegTranBundle.ps1 -Force
dotnet publish src/Images -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -o publish
```

Stage c2patool:

```powershell
powershell -NoProfile -File scripts/Prepare-C2paToolBundle.ps1 -Force
```

The project copies `src/Images/Codecs/Ghostscript/**`, `src/Images/Codecs/JpegTran/**` and `src/Images/Codecs/C2paTool/**` into build and publish output. The installer packages the self-contained published output, so app-local runtimes are included automatically once present during publish. Run the staging scripts locally before `dotnet publish`; for Ghostscript, unpack an approved runtime zip locally, locate `gsdll64.dll` or `gsdll32.dll`, and pass that folder to `Prepare-GhostscriptBundle.ps1`.

## Source-control policy

Runtime binaries are intentionally ignored by `.gitignore`; only placeholder/provenance/license files are tracked. Release artifacts may include runtimes after license review, but do not commit Ghostscript or jpegtran runtime binaries to git.

Ghostscript is available under the GNU AGPL or a commercial Artifex license. If the AGPL distribution is bundled, keep `Codecs\Ghostscript\doc\COPYING` in the app output and attach or link the matching source archive in the GitHub release.

libjpeg-turbo is BSD-style licensed. If jpegtran is bundled, keep the libjpeg-turbo license/readme files in `Codecs\JpegTran`, record the exact upstream release URL plus staged `jpegtran.exe` and `jpeg62.dll` SHA-256 values in release notes, and confirm the staged files match `src\Images\Codecs\JpegTran\PROVENANCE.md` before publishing.

## Verifying provenance at runtime

The shipped app reports the active decoder runtime through three matching surfaces:

- About → **Runtime provenance** card. Shows Magick.NET version + assembly path, Ghostscript availability, source label (`bundled`/`IMAGES_GHOSTSCRIPT_DIR`/`installed`), Ghostscript version (when `gswin*c.exe` is present), absolute DLL path, and the SHA-256 of the loaded `gsdll64.dll` / `gsdll32.dll`. It also shows jpegtran availability, source label (`app-local Codecs\JpegTran` or `IMAGES_JPEGTRAN_EXE`), executable path, version, and SHA-256 when present.
- About → **Codec report** button. Copies the same data to the clipboard alongside the per-format capability matrix.
- `Images.exe --system-info` and `Images.exe --codec-report`. Print the same content to stdout for support tickets, local release smoke tests, and offline diagnostics.

Compare the reported SHA-256 against the hashes recorded for the approved Ghostscript redistributable and jpegtran artifact in your release notes. A drift means the bundled runtime is not the package that was reviewed — investigate before shipping.
