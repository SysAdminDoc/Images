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
- **How a slide opens:** with the setting on and the bundle staged, `.svs`, `.ndpi`, `.vms`, `.vmu`, `.scn`, `.mrxs`, `.svslide` and `.bif` are listed in folders and always go to OpenSlide. A `.tif` or `.tiff` is offered to OpenSlide only when it would otherwise be a tile pyramid (50 MP or 256 MB and up) or when ImageMagick turns it away for an edge past 32,768 px; if OpenSlide doesn't recognize it, it opens as before. The viewer gets the stored levels, builds the usual tile pyramid with no files on disk, and asks the host for each visible tile. The host reads it from the stored level at or just finer than the zoom, resizes only between stored levels, and composites onto white. One tile may need at most 4,096 x 4,096 pixels from a stored level, so the pyramid starts at the coarsest zoom the slide's smallest level can serve. The host keeps the last two slides open and closes them after 2 s, so the viewer can rename or delete the file. A tile the host can't deliver, including when the host is killed, is drawn as an error tile in the theme's error colours, and the next tile starts a new host.
- **Formats proven** (tests generate the files; they skip when the bundle isn't staged): generic tiled TIFF with three stored levels, where every tile at a stored level matches the stored pixels exactly; and the Aperio SVS layout, a tiled TIFF with an Aperio description, which OpenSlide opens as `aperio`. That SVS is synthetic: a scanner's SVS sample couldn't be fetched because openslide.cs.cmu.edu refused the connection on 2026-12-24. NDPI, VMS, SCN, MIRAX, Philips TIFF, SVSLIDE, BIF and DICOM WSI are untested. DICOM WSI isn't wired at all: OpenSlide opens it from a folder of `.dcm` files, and `.dcm` stays with ImageMagick.
- **Speed** (XRAY-PC, min of 3 runs, CPU at 96% and about 1 GB free from other sessions, a 16,384 x 16,384 px slide stored at 1, 1/4 and 1/16): describing the slide took 2.2 s with a cold host and 109 ms with a running one; a full-resolution tile 1.6 ms, a tile at a stored level 1.1 ms, a tile between stored levels 13 ms (resized by ImageMagick in the host); the 64 tiles of a 1920 x 1080 fit view 0.93 s through one host. One full-resolution tile read 82 KB of the 47.5 MB file, and the host peaked at a 39 MB working set; decoded whole, the slide would be 805 MB.
- **Limits of the prototype:** tiles are read one at a time through the decode pool's two hosts, which thumbnails share; a gap of more than 16 times between two stored levels leaves error tiles at some zooms; the slide's ICC profile isn't applied; label, macro and thumbnail images aren't shown; gallery and filmstrip thumbnails of slide files still go to ImageMagick, which refuses an edge past 32,768 px; tiles aren't kept on disk, so a slide opened again is read again.
- **Recommendation: keep, as an opt-in download, not in the installer.** The read path holds up: tiles arrive in milliseconds, memory stays flat and a crash costs one tile. But the pack adds 6.7% to every install for a small audience, and shipping it brings an LGPL source obligation. Before it is offered to users: real scanner files from each vendor, the slide's ICC profile, the label and macro images, and tile reads spread over more than one host.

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
