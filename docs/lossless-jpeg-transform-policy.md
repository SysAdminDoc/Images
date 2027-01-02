# Lossless JPEG transform policy

Status: runtime resolver/provenance, exact aligned crop writeback, exact aligned rotation writeback, interactive trim confirmation, approved artifact provenance, license files, staging script, and release diagnostics smoke shipped.
Date: 2026-05-17

## Decision

Images may support lossless JPEG rotate and crop only through an app-local `jpegtran.exe` sidecar after the exact runtime files pass the optional-runtime review gate in `docs/integration-policy.md`.

No runtime binary is committed to source control. The shipped code contains deterministic MCU-alignment planning, an optional runtime resolver that recognizes only `Codecs\JpegTran\jpegtran.exe` with its adjacent `jpeg62.dll` or the explicit `IMAGES_JPEGTRAN_EXE` developer override, guarded writeback paths for a single exact or confirmed-trim JPEG crop/right-angle rotation, and an interactive choice between trimmed lossless writeback and exact raster re-encode. About, `--system-info`, and `--codec-report` report path, source, version, and SHA-256 when a runtime is present. Official release packaging stages the reviewed libjpeg-turbo artifact with `scripts\Prepare-JpegTranBundle.ps1` before publish.

## User contract

- Lossless JPEG writeback is opt-in and JPEG-only.
- The app must not overwrite the source file without an explicit confirmation path and rollback/recovery coverage.
- Crop writeback preserves the user's requested rectangle when it is MCU-aligned. Rotation writeback preserves the whole image when the dimensions are aligned for the requested right-angle rotation. The current runtime path attempts this only for a single enabled crop or rotate operation with no EXIF orientation transform and falls back to normal raster overwrite otherwise.
- When a crop or rotation would require edge trimming, Images shows the exact pixel trim and runs trimmed `jpegtran` output only after the user chooses the lossless trimmed path. Choosing exact output uses the normal raster re-encode path instead.
- If the selected crop cannot contain at least one aligned MCU block, Images must direct the user to normal export/re-encode instead of silently changing the image.
- Metadata preservation must be explicit: XMP sidecars remain authoritative for app edits, and a crop or rotation keeps the photo's EXIF, XMP, IPTC, color profile and comment. The recorded pixel size is updated, a rotation resets the orientation tag, and every embedded copy of the old picture is removed, because a leftover thumbnail would show what was cropped away. Any future original-file metadata write path needs the same confirmation and backup rules as ExifTool.

## Runtime contract

Required before enabling the feature:

| Field | Required answer |
| --- | --- |
| Name and version | Exact `jpegtran.exe` build from libjpeg-turbo. |
| Source URL | Canonical upstream release URL and source tag. |
| License | BSD-style libjpeg-turbo license, with bundled license text. |
| Redistribution permission | Confirmed for the exact Windows artifact. |
| Binary provenance | SHA-256 recorded in release notes and shown in diagnostics. |
| Process boundary | Child process through `CreateProcess`; no in-process native loading. |
| Network behavior | No network access; process runs only against app temp/input/output files. |
| Failure mode | Calm status explaining missing runtime, failed transform, or canceled trim. |
| Test corpus | Generated JPEGs covering 4:2:0 and 4:4:4 MCU sizes, odd dimensions, EXIF orientation, and metadata sidecars. |

## Integration review: libjpeg-turbo jpegtran

- Version: libjpeg-turbo 3.2.2.
- Source: https://github.com/libjpeg-turbo/libjpeg-turbo
- Release artifact: `libjpeg-turbo-3.2.2-vc-x64.exe` from https://github.com/libjpeg-turbo/libjpeg-turbo/releases/tag/3.2.2
- Release artifact SHA-256: `840e57bcadd672694fdd7e5c1dee92b46a388a5c07d86cdd7189353ed1f4d702`.
- Extracted `jpegtran.exe` SHA-256: `2e096e7606b0d66f5ca520e20e136d778f747e17bcdddedf6518ac44a59d2eca`.
- Extracted `jpeg62.dll` SHA-256: `4babc77702147038a39d0538581aa1b86052a938e6c05e1308750feae3fc9b37`.
- Source archive: `libjpeg-turbo-3.2.2.tar.gz`, SHA-256 `6d47c2b56790451c118a7a5d6a905c7a0f0ca51ba7adeaf5321f576d95ed385a`.
- Official binaries documentation: https://libjpeg-turbo.org/Documentation/OfficialBinaries
- License: BSD-style libjpeg-turbo license, with license text from https://github.com/libjpeg-turbo/libjpeg-turbo/blob/main/LICENSE.md.
- Redistribution permission: approved for release staging under the tracked `LICENSE.md` and `README.ijg` files in `Codecs\JpegTran`.
- Source-use boundary: child-process shell-out only; no in-process native linking and no source copied into Images.
- Update cadence: monitor libjpeg-turbo GitHub releases and security advisories before each Images release that bundles jpegtran.
- CVE/advisory tracking: GitHub security advisories for `libjpeg-turbo/libjpeg-turbo`.
- Binary provenance: `src\Images\Codecs\JpegTran\PROVENANCE.md` records artifact URL, artifact SHA-256, source archive SHA-256, extracted executable/dependency paths, and extracted executable/dependency SHA-256 values. Release diagnostics must show the same executable hash.
- Process boundary: child process through `CreateProcess` / `ProcessStartInfo.ArgumentList`.
- File access boundary: source JPEG plus same-volume temp output and rollback files only.
- Network behavior: no network access; Images never downloads the runtime automatically.
- Failure mode: disabled or explanatory UI when unavailable; calm transform-failed status on non-zero exit, invalid output, missing output, or timeout.
- Test corpus: generated JPEGs for MCU planning plus future shell-out tests using a fake process seam and at least one present-runtime smoke case.
- Release impact: app-local sidecar size only when bundled; no startup cost beyond diagnostics probing.
- Decision: accepted for release staging through `scripts\Prepare-JpegTranBundle.ps1`; runtime binary remains ignored by git and is added only to build/publish output.
- Owner: Images release maintainer.

## Shell-out rules

- Resolve only app-local `Codecs\JpegTran\jpegtran.exe` with adjacent `jpeg62.dll`, or an explicit developer override. Do not auto-download.
- If `IMAGES_JPEGTRAN_EXE` is set but invalid, report the override as unavailable instead of silently falling back to an app-local binary.
- Use a temp output file in the same volume as the target when replacing originals.
- Pass arguments through `ProcessStartInfo.ArgumentList`; never build a shell string.
- Every call names what to do with partial edge blocks. Current crop command shape is `jpegtran -copy all -perfect -crop WxH+X+Y -outfile <temp.jpg> <source.jpg>`. Confirmed trimmed crops use the inward-aligned `WxH+X+Y` shown to the user. Current exact-rotation command shape is `jpegtran -copy all -perfect -rotate 90|180|270 -outfile <temp.jpg> <source.jpg>`, and confirmed trimmed rotations pass `-trim` instead of `-perfect`. libjpeg-turbo documents `-copy all` as preserving embedded thumbnails as-is, so `JpegMetadataSegments` rewrites the temporary file's metadata before it replaces the original. It keeps the JFIF, EXIF, XMP, ICC, Photoshop, Adobe and comment segments, updates the pixel size, and removes thumbnails and previews wherever they sit (EXIF, maker notes, XMP, Photoshop resources). Other segments are dropped, since they describe pictures that jpegtran leaves behind or signatures the edit invalidates. See libjpeg-turbo `doc/usage.txt`: https://raw.githubusercontent.com/libjpeg-turbo/libjpeg-turbo/main/doc/usage.txt.
- Time out and kill the process tree if the transform stalls.
- Treat non-zero exit codes, missing output, empty output, invalid JPEG output, or dimension mismatches as failures.
- Replace originals atomically only after the output validates as JPEG and rollback data exists.

## MCU planning

`LosslessJpegTransformPolicy` deliberately trims inward when a requested crop does not align to the JPEG MCU grid. This avoids writing pixels outside the user's selected area and gives the UI exact copy for a confirmation dialog.

The MCU size comes from the sampling factors in the photo's frame header (`JpegMetadataSegments.ReadMcuSize`), and 16x16 is only the fallback for a file that can't be read. A 90 degree rotation trims only the bottom edge, 270 degrees only the right edge and 180 degrees both, the same edges `jpegtran -trim` cuts.

## Completion criteria for `V30-02`

- Approved and bundled `jpegtran.exe` artifact plus required `jpeg62.dll` with license and SHA-256 provenance. Shipped 2026-05-17 through release staging script and tracked provenance/license files.
- Diagnostics surface for runtime path, version, and hash. Shipped 2026-05-14 for app-local/override detection.
- Exact MCU-aligned JPEG crop shell-out, output validation, same-volume atomic replacement, rollback cleanup, and fake-process tests. Shipped 2026-05-14.
- UI command for right-angle rotation writeback with exact aligned JPEG shell-out, output validation, same-volume atomic replacement, rollback cleanup, and fake-process tests. Shipped 2026-05-14.
- Confirmation dialog for any MCU trim, including the exact edge pixel counts. Shipped 2026-05-14.
- Release diagnostics smoke for staged runtime in portable and installed outputs. Shipped 2026-05-17 through `scripts\Test-ReleaseDiagnostics.ps1` and now run through local release readiness.

## HEIF turns

HEIC, HEIF and AVIF files don't need a helper program. A quarter or half turn rewrites the rotation property (`irot`) of the primary picture, and the coded picture isn't touched (`HeifRotationEditor`). The thumbnail and the auxiliary images tied to the primary (alpha, depth, Apple's gain map) get the same turn. A rotation already in the file is combined with the new one, and an EXIF orientation is reset to 1, since HEIF readers take the turn from the boxes. When the meta box grows, every `iloc` offset past it moves by the same amount.

The file is re-encoded as before when the edit is a flip or anything other than one turn, when it's an image sequence or holds an ISO gain map (`tmap`) item, when Magick.NET reports an EXIF turn on the picture, or when the boxes are laid out in a way the editor doesn't handle. Flips stay on the re-encode because readers and the two HEIF editions don't agree on which way `imir` axis 0 mirrors.

The bundled Magick.NET can read HEIC but has no HEVC encoder, so `CanOverwrite` is false for HEIC names and every other in-place edit stays blocked for them. A plain turn still goes through (`CanTurnInPlace`, which also lets Apply rotation to file light up), and anything that would need the re-encode fails with `ExportHeifTurnOnly` and leaves the file alone. AVIF has an encoder, so it keeps the re-encode fallback.
