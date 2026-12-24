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

## Adding a new optional decoder

Required before any new optional decoder/runtime lands (per ROADMAP X-03):

1. **License review** — redistribution rights documented; license type recorded.
2. **CVE tracking** — public advisory feed identified (e.g. Ghostscript CVE list).
3. **Update cadence** — minimum supported version pinned, with a process for raising the floor on advisories.
4. **Binary provenance** — SHA-256 (or signed digest) of the shipped binaries recorded in the release notes; same hash must be reachable through About / `--system-info`.
5. **Process isolation decision** — in-process is acceptable only for libraries with a strong security record. Larger surfaces (Ghostscript, archive readers, Bio-Formats) get a sidecar/process-isolation plan written before bundling.

This applies to: Ghostscript, native 7-Zip / UnRAR sidecars, OpenSlide, Bio-Formats, OCR engines, AI models, plugin hosts.

Lossless JPEG writeback is covered by the same gate. The `V30-02` policy in [`lossless-jpeg-transform-policy.md`](lossless-jpeg-transform-policy.md) documents the approved libjpeg-turbo 3.1.4.1 `jpegtran.exe` artifact plus required `jpeg62.dll`, tracked license/provenance files, guarded crop/rotation shell-out path, and release diagnostics smoke. Runtime binaries remain ignored by git and are staged only for release build/publish output.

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
