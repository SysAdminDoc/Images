# Optional Runtime And Integration Policy

Status: closes roadmap `X-03`  
Date: 2026-05-05  
Scope: any optional runtime, model, decoder, extractor, plugin host, CLI tool, or native library used by Images.

## Policy

Images can study external projects and reuse permissively licensed libraries, but it must not copy code from incompatible projects or quietly bundle risky runtimes. Every optional integration needs a written review before code or binaries are added.

This policy applies to:

- Ghostscript bundles.
- Archive tooling such as 7-Zip, UnRAR, libarchive, or SharpCompress.
- OpenSlide, Bio-Formats, OpenImageIO, libvips, OCIO, and other pro/scientific backends.
- OCR engines beyond Windows.Media.Ocr.
- AI models and ONNX runtimes.
- ExifTool, C2PA tooling, and metadata writers.
- Plugin hosts and scripting runtimes.

## Required Review Fields

| Field | Required answer |
| --- | --- |
| Name and version | Exact package, binary, model, or tool version. |
| Source URL | Canonical upstream URL and release URL. |
| License | SPDX identifier where possible, plus model/data license if separate from code. |
| Redistribution permission | Whether the exact artifact may be bundled in Images releases. |
| Source-use boundary | Whether code can be linked, referenced, shell-called, or only used as design inspiration. |
| Update cadence | How releases are monitored and who owns upgrades. |
| CVE/advisory tracking | Advisory feeds, GitHub advisories, upstream security page, or vendor notices. |
| Binary provenance | Download source, checksum, signing status, build reproducibility if known. |
| Process boundary | In-process, child process, sandboxed child process, or unsupported. |
| File access boundary | Which user files, temp files, cache folders, or network resources the runtime can access. |
| Network behavior | Whether the runtime can contact the network and how Images prevents silent egress. |
| Failure mode | User-facing error copy and diagnostics when the runtime is missing or fails. |
| Test corpus | Generated or checked-in fixtures required to validate the integration. |
| Release impact | Added size, startup cost, install complexity, and package-manager consequences. |

## Default Decisions

- Prefer in-box Windows APIs when they meet the user need.
- Prefer permissive NuGet libraries over native binaries.
- Prefer child-process boundaries for GPL/AGPL, fragile, high-CVE, or untrusted-file parsers.
- Prefer generated test fixtures over checked-in binary corpora unless a format requires exact bytes.
- Prefer app-local storage under `%LOCALAPPDATA%\Images` for disposable caches and extracted temp files.
- Reject integrations that require silent network access.
- Reject original-file writes until the workflow has confirmation, rollback, and regression coverage.

## Integration Review: SkiaSharp WPF

- Version: `SkiaSharp.Views.WPF` 4.159.0, with NuGet-resolved SkiaSharp/native and OpenTK dependencies pinned in `packages.lock.json`.
- Source: [mono/SkiaSharp](https://github.com/mono/SkiaSharp); [official NuGet package](https://www.nuget.org/packages/SkiaSharp.Views.WPF/4.159.0).
- Release artifact: the NuGet package graph from nuget.org, including `SkiaSharp.NativeAssets.Win32`; no separately downloaded binary.
- License: MIT for SkiaSharp; transitive licenses remain subject to the release inventory/audit gate.
- Redistribution permission: MIT permits bundling; published builds redistribute the lockfile-resolved Windows native assets inside the app package.
- Source-use boundary: in-process package reference; no copied upstream source.
- Update cadence: reviewed with dependency servicing and before release; upgrades are explicit package/lockfile changes.
- CVE/advisory tracking: `dotnet list package --vulnerable --include-transitive` plus upstream GitHub/NuGet advisory review.
- Binary provenance: nuget.org package hashes are pinned by the three solution lockfiles and validated by locked restore.
- Process boundary: in-process software `SKElement`; the initial static-image slice does not activate the OpenGL WPF surface.
- File access boundary: none; it receives a premultiplied pixel copy from the existing bounded decoder and does not open user files.
- Network behavior: none at runtime.
- Failure mode: allocation/conversion failure falls back to the existing WPF `Image` presenter without changing source or export data.
- Test corpus: generated BGRA/PBGRA control fixtures, animation/tile fallback tests, then golden-render fixtures and the non-activating background smoke lane as migration slices land.
- Release impact: adds SkiaSharp Windows native assets and WPF view dependencies; no installer, service, account, or startup-network requirement.

## Integration Review: Windows ML

- Version: `Microsoft.Windows.AI.MachineLearning` 2.6.93, including its pinned ONNX Runtime and DirectML payload.
- Source: [official NuGet package](https://www.nuget.org/packages/Microsoft.Windows.AI.MachineLearning/2.6.93); [Windows ML documentation](https://learn.microsoft.com/en-us/windows/ai/new-windows-ml/overview).
- Release artifact: nuget.org package graph restored into the app's self-contained Windows publish output.
- License: Microsoft Windows ML Runtime terms plus the package's third-party notices; the terms explicitly permit redistribution of NuGet-binplaced files with an application, subject to their distribution requirements.
- Redistribution permission: accepted for unchanged app-local runtime files; license and third-party notices remain in the package/release inventory.
- Source-use boundary: in-process binary package reference; no copied Microsoft or provider source.
- Update cadence: explicit dependency review per servicing release; package and solution lockfiles move together.
- CVE/advisory tracking: NuGet vulnerability scan plus Windows ML, ONNX Runtime, DirectML, and ready provider advisory review.
- Binary provenance: NuGet content hashes are pinned in all solution lockfiles; locked restore is a release gate.
- Process boundary: in-process managed/WinRT runtime. Only providers already `Certified` and `Ready` are registered; DirectML and CPU stay available as bundled fallbacks. DirectML itself is in maintenance mode (security and compliance fixes only, still shipped with Windows), so it stays a fallback behind Windows ML's own providers and never becomes the main path.
- File access boundary: imported, SHA-256-approved ONNX models and in-memory image tensors; the runtime router does not discover arbitrary models or folders.
- Network behavior: Images never invokes `EnsureReadyAsync` or another provider-acquisition API, and disables ONNX Runtime telemetry. Windows servicing of already-installed system/provider packages remains governed by Windows settings.
- Failure mode: session creation retries the ordered NPU, GPU, DirectML, and CPU candidates per model; failure leaves the source image untouched and surfaces the model/runtime error.
- Test corpus: ONNX upstream `test_add` model, 129 bytes, SHA-256 `93CF0438706CDDABF683ADC8B13C8A17C4B8B12D8BCCB1B041268E1F4DFF0A2D`, sourced from `onnx/backend/test/data/node/test_add/model.onnx`; tests require 60 exact Add outputs through every detected path.
- Release impact: about 41-48 MB of self-contained Windows ML/ONNX/DirectML runtime files, replacing the previous standalone ONNX Runtime DirectML package rather than adding a second ORT copy.

## Integration Review: C2PA trust lists

- Version: three PEM certificate lists in `src/Images/Codecs/C2paTrust/`, each pinned to the last upstream commit that changed it. Fetched 2026-12-24 from `raw.githubusercontent.com` at those commits.
- Source and pins:

| Shipped as | Upstream repository, path | Commit (date) | Bytes | SHA-256 |
| --- | --- | --- | --- | --- |
| `C2PA-TRUST-LIST.pem` | `c2pa-org/conformance-public`, `trust-list/C2PA-TRUST-LIST.pem` | `0b7dcb2b5cfaa8e45a15eaab5dc7328ad2c13bf0` (2026-12-21) | 48,995 | `95df1be27ad4a45f498855baadd2050de1e3e0aa04ed2a23fc3ff79c60fa4ca3` |
| `interim-anchors.pem` | `contentauth/verify-site`, `static/trust/anchors.pem` | `c2bf16d559ea4a70cb20d44cd1caee6c3bac9ec0` (2026-01-08) | 44,078 | `db57e50b9bd4e4c786cbb91f38fd85e2af6a9d5412438a8cddcc42688df07ae5` |
| `interim-allowed.pem` | `contentauth/verify-site`, `static/trust/allowed.pem` | `83b2e30684086a62e132f5d4c148abd0151e9486` (2026-04-21) | 241,866 | `dfe328032e56f98b83f27f48a3642314124568b9f71ff471dffabf9b307c65d5` |

- Content: public X.509 certificates only (38, 27 and 115 `CERTIFICATE` blocks) with plain-text labels between them; no key material. The files are byte-identical to upstream; the interim lists are renamed only.
- License: `conformance-public` states CC-BY-4.0 for the repository. `verify-site` states Apache-2.0 (`LICENSE-APACHE`) and has no NOTICE file. Attribution ships beside the lists in `Codecs\C2paTrust\NOTICE`, with that `LICENSE-APACHE` copied unchanged as `LICENSE-APACHE-2.0.txt` (11,335 bytes, SHA-256 `86bdd5dafab77451044b6fd6d2efab23e3410ce658eb097f04c04f4f54aed62f`, from commit `83b2e30`).
- Redistribution permission: both licences allow redistribution with attribution. `Images.csproj` copies the folder unchanged to the build and publish output.
- Status: the header of both interim lists says they were frozen once the C2PA list was published, so a signer found only there shows "Trusted (interim list)".
- Process boundary: data read by the c2patool child process (`trust --trust_anchors`, `--allowed_list`). The lists are named relative to the working directory, because c2patool reads a path that starts with a drive letter as a URL.
- Network behavior: none. The lists are local files, and the no-network settings file turns off remote manifest and OCSP fetches.
- Update cadence: upstream syncs the C2PA list every few weeks. At each release, fetch the newest commit of each path, check it holds certificates only, and update this table and the pins in `C2paTrustListTests` together.
- Failure mode: a missing list is skipped, so no signer can show Trusted against it; the badge falls back to "Signed" or "Signed, signer not on a trust list".
- Test corpus: `C2paTrustListTests` pins each list's length and SHA-256, checks that the folder holds only these three PEM files and only certificates, that they reach the build output, and that inspection names them relative to the working directory.

## Integration Review: c2patool

- Version: c2patool 0.29.1 for Windows x64 (2026-12-11). Since 0.28 the releases come from the tool's own repository, `contentauth/c2patool`, and no longer from `contentauth/c2pa-rs`. Staged by `scripts/Prepare-C2paToolBundle.ps1` into `src/Images/Codecs/C2paTool/`, where `C2paToolRuntime` looks first.
- Source and pins: `https://github.com/contentauth/c2patool/releases/download/v0.29.1/v0.29.1-x86_64-pc-windows-msvc.zip`, SHA-256 `3cbcdd94b351df5024b6a36c9569624ce7d45ea730f7fbb024f4ea0f7ff1d93e` (the digest GitHub lists for the asset); `c2patool.exe` SHA-256 `83977351b9fb8c2ff662efca60e316bf7e69ffd547a721103c0c252cd69a6b51`. The script refuses anything else.
- License: MIT or Apache-2.0. `Codecs\C2paTool\PROVENANCE.txt` ships beside the exe with the source, pins and license.
- Signing: upstream doesn't Authenticode-sign the exe, so the pinned hash is the integrity check.
- Why a child process: Content Authenticity publishes C2PA libraries for Rust, C/C++, Python, Node/JS, Swift and Android, and none for .NET, so the CLI is the supported route, and it isolates parser crashes too.
- Process boundary: a child process per inspection, in its own AppContainer (`Images.Sandbox.C2pa`, no capabilities) reading a copy of the picture, with a 10 second timeout, a 4 MiB output cap, the `C2PATOOL_*` variables removed and the no-network settings file. A crash or hang in the parser can't take the viewer down.
- Network behavior: none. Remote manifest and OCSP fetches are off, and the firewall gives a new exe no network anyway.
- Update cadence: at each release, check `contentauth/c2patool` for a newer release with a Windows asset, then update the script's pins, `PROVENANCE.txt` and this section together.
- Failure mode: without the staged exe or an `IMAGES_C2PATOOL_EXE` override, the Content Credentials badge reports c2patool unavailable and nothing else changes.
- Test corpus: `C2paToolRuntimeTests` runs the staged exe, when present, on the c2patool sample `C.jpg` (an unknown signer, so untrusted) and on a copy with one changed byte (invalid).

## Integration Review: Bio-Formats (bftools)

- Version: Bio-Formats 9.0.0 (`bioformats_package.jar`, built 2026-12-14 from commit `8683f316a394f145f567bf7078de9f5c6309c894`), checked on 2026-12-25 with the CZI samples below and JDK 21.0.13. 9.x needs Java 11 or later. Images doesn't stage or ship it. The user names the bftools folder and a Java runtime in Settings > Advanced > Microscopy files.
- Version floor: 8.5.0. Bio-Formats up to 8.4.0 resolves XML external entities while it reads metadata (CVE-2026-22186, GHSA-x9vc-qh97-8gjp, published 2026-03-18), so a crafted file could make it read local files or reach the network. Images reads `Implementation-Version` from the jar's manifest and won't run an older jar, or one whose manifest doesn't say. Settings names the version it found and the one to get. The 8.0.0 build checked on 2026-12-24 is below the floor.
- Source and pins: OME's GitHub release `ome/bioformats` v9.0.0. `bioformats_package.jar` is 52,385,751 bytes, SHA-256 `3bcb9913d433d1afe7c5b4954ab709d2f323f2f605982d30987d017e73a6e4fb`, and `bftools.zip` is 50,015,019 bytes, SHA-256 `a4341264d958c3255a538bde5e670e2c75ceda1c43da972adbce9cf3eccd1f7a` (the digests GitHub lists, and the jar's matched on download). `bftools.zip` puts the jar at the top of the folder. The bioconda package puts it in `bin`, and the bridge looks in both places.
- License: GPL-2.0 or later. That's why it runs as a separate Java process and never loads into the viewer.
- Signing: none. The jar is unsigned, and the Java runtime is whatever the user installed.
- Process boundary: one `java -cp bioformats_package.jar loci.formats.tools.ImageConverter -no-upgrade` child per file, inside a job object with a 2 GB memory cap, a 1.5 GB Java heap, a 3 minute limit and a 4 MiB output cap. It writes an OME-TIFF to `%LOCALAPPDATA%\Images\bioformats`, and the viewer opens that copy through its normal TIFF path. Only one conversion runs at a time. Copies older than 7 days are pruned and a privacy reset clears the rest.
- Network behavior: `-no-upgrade` turns off Bio-Formats' own update check. Images never looks on PATH for Java or the jar and never downloads either one.
- Measured on this PC (JDK 21.0.13, outside the test runner's CPU cap): starting the JVM for `-version` took 0.8 s. A one-plane CZI (`s_1_t_1_c_1_z_1.czi`, 1,000,800 bytes) converted in 2.7 s to a 1,303,268-byte OME-TIFF. A 30-plane CZI (`CD_s_1_t_3_c_2_z_5.czi`, 3,017,120 bytes, 3 time points by 2 channels by 5 slices) converted in 3.8 s to 15,291,101 bytes. Converted copies are cached, so only the first open pays this.
- Update cadence: nothing ships, so there's nothing to bump. At each release, check `ome/bioformats` for a new release or advisory, update this section, and raise the version floor in `BioFormatsBridge.MinimumVersion` when an advisory names a fixed build.
- Failure mode: with either path unset or wrong, opening a microscopy file says Bio-Formats tools are needed and nothing starts. A jar below the version floor gets the same treatment with its own message, in Settings and when a file is opened. A conversion that fails or runs past the limit is stopped and reported in the status bar, and no partial file is kept. DeltaVision `.dv` and `.r3d` aren't listed, because DV video and RED camera footage use the same names.
- Test corpus: `BioFormatsBridgeTests` checks the no-tools message, the time limit and the version floor (8.0.0, 8.4.0 and a jar with no version refused, 8.5.0 and 9.0.0 accepted). Its CZI test runs when `IMAGES_TEST_BFTOOLS`, `IMAGES_TEST_JAVA` and `IMAGES_TEST_CZI` point at a bftools folder, `java.exe` and a sample. The two samples above come from the aicspylibczi test resources (`bioio-devs/aicspylibczi` on GitHub).
- Bundling: not bundled. The jar alone is about 44 MB, it needs a Java runtime that would add far more, and GPL code inside the installer would change what the download has to carry. Whether to bundle is the owner's decision, tracked in `Roadmap_Blocked.md`.

## Process Isolation Rules

| Risk level | Examples | Required boundary |
| --- | --- | --- |
| Low | Small permissive managed library, no native parser, no network. | In-process allowed after review. |
| Medium | Native codec, metadata parser, archive reader, large model runtime. | In-process only with CVE tracking and corpus tests; otherwise child process. |
| High | GPL/AGPL tool, JVM sidecar, untrusted document parser, experimental decoder. | Child process or sandboxed process; no in-process loading. |
| Rejected | Unknown license, unverifiable binary, silent network, no redistribution rights. | Do not integrate. |

## Review Template

Copy this block into a new design or decision document before adding the integration:

```markdown
## Integration Review: <name>

- Version:
- Source:
- Release artifact:
- License:
- Redistribution permission:
- Source-use boundary:
- Update cadence:
- CVE/advisory tracking:
- Binary provenance:
- Process boundary:
- File access boundary:
- Network behavior:
- Failure mode:
- Test corpus:
- Release impact:
- Decision:
- Owner:
```

## Current Reviewed Integrations

| Integration | Review status | Notes |
| --- | --- | --- |
| Magick.NET 15.1.2 | Accepted | Existing NuGet dependency. The vulnerable-package gate covers managed advisories only, so the bundled ImageMagick and libheif are checked by hand at each release. Upgraded from 14.15.0 for ImageMagick 7.1.2-37 and libheif 1.23.7, which fix three critical HEIC memory-corruption advisories on the untrusted-file decode path and the 1.23.6 grid-tile use-after-free (GHSA-35mc-3887-rr37). `--system-info` reports the loaded decoder versions against their floors. |
| Ghostscript 10.08.1 | Conditionally accepted | Optional app-local/system runtime; bundling requires exact approved artifact and SHA-256 continuity. See `docs/codec-bundling.md`. |
| SharpCompress 0.51.0 | Accepted | Managed MIT NuGet dependency for read-only ZIP/CBZ, RAR/CBR and 7z/CB7 archive books. 0.51.0 (2026-12-31) clears GHSA-9wqh-c734-p5x8 and ten more advisories; 0.50.12 (2026-12-24) fixed a ZIP header loop that hung the reader. Upgraded earlier from 0.49.1 for the LZMA/RAR decode allocation reductions and Zip64 non-seekable-stream / entry-metadata-corruption fixes; the 0.50.0 Tar auto-decompress and Detection API breaking changes do not affect the `ArchiveFactory.OpenArchive` + `IArchive.Entries` path Images uses. See `docs/archive-runtime-review.md`. |
| Microsoft.ML.Tokenizers 3.0.0 | Accepted | Managed MIT NuGet package that reads SigLIP 2's SentencePiece `tokenizer.model` for semantic text search. It runs in process, reads only the imported model file and makes no network calls. |
| Microsoft.Data.Sqlite 10.0.16 + SQLitePCLRaw.bundle_e_sqlite3 3.0.5 + SourceGear.sqlite3 3.55.0 | Accepted | App-local catalog, settings, and semantic index storage use managed ADO.NET over the bundled SQLitePCLRaw e_sqlite3 runtime; release readiness keeps package and vulnerability gates local. |
| Microsoft.Windows.AI.MachineLearning 2.6.93 | Accepted for self-contained Windows-only inference | NuGet-binplaced Windows ML, ONNX Runtime, and DirectML files are redistributable under the included Microsoft Windows ML Runtime terms. Images disables ORT telemetry, never calls provider acquisition, registers only already-ready certified catalog providers, and falls back to bundled DirectML/CPU. The pinned ONNX Add fixture validates every detected path. |
| Windows.Media.Ocr | Accepted | In-box Windows API; no bundled runtime. |
| C2PA trust lists | Accepted | `C2PA-TRUST-LIST.pem` (CC-BY-4.0) and the frozen interim `anchors.pem` / `allowed.pem` (Apache-2.0) ship unchanged in `Codecs\C2paTrust`, pinned by commit, length and SHA-256. See *Integration Review: C2PA trust lists* above. |
| 7-Zip/UnRAR native archive readers | Not reviewed | Native sidecars remain unapproved; ZIP/CBZ use .NET built-in APIs and RAR/7z use the reviewed managed SharpCompress path. |
| jpegtran.exe | Accepted for release staging through reviewed libjpeg-turbo 3.2.2 artifact | Lossless JPEG crop/rotation planning, runtime diagnostics, exact MCU-aligned writeback, right-angle rotation writeback, confirmed-trim UI, exact artifact URL, license files, `jpegtran.exe` plus `jpeg62.dll` SHA-256 provenance, staging script, and release diagnostics smoke are documented in `docs/lossless-jpeg-transform-policy.md` and `src/Images/Codecs/JpegTran/PROVENANCE.md`. Runtime binaries remain ignored by git and are staged only for build/publish output. |
| LaMa inpainting ONNX | Removed 2026-12-24 | Content-aware repair was never reachable from a window or command, so the repair code and both LaMa model entries were deleted. See `docs/inpaint-runtime-decision.md`. |
| OpenCV YuNet and SFace ONNX | Accepted, opt-in models not bundled | Official OpenCV Zoo YuNet (MIT) and SFace (Apache-2.0) artifacts are pinned by repository revision, byte length, and SHA-256. Images only accepts manual imports and routes inference through the shared Windows ML / DirectML / CPU runtime. Embedding vectors stay private and are discarded before workbench state is built; regions reach XMP only after every detection is explicitly accepted/rejected and every accepted region is named. |
| Face-aware culling heuristics | Accepted, review-only local metrics | Face crops are normalized to 128x128 before Laplacian-variance sharpness measurement. Possible-closed-eyes uses only the horizontal-to-vertical texture ratio in two bounded patches centered on YuNet eye landmarks, and is withheld when the face is already locally blurred. Thresholds are visible constants with synthetic directional/blur tests. These signals never write Pick/Reject state or metadata and are not presented as biometric or medical conclusions. |
| OpenCV YOLOX-S ONNX | Accepted, opt-in model not bundled | The official OpenCV Zoo Apache-2.0 COCO detector is pinned by repository revision, byte length, and SHA-256. Object labels are local review suggestions; Images does not automatically modify source metadata. |
| ExifTool | Not used | Metadata and sidecar writes run in-process through Magick.NET and the app's own XMP writer, behind the writeback guard. Review it first if a feature ever needs ExifTool. |
| Other ONNX models | Not reviewed | Required before additional AI tagging or classification workflows. |
| OpenImageIO 3.2.4.0 (oiiotool, idiff) | Spike, opt-in staging only | Apache-2.0 tools from the official PyPI wheel, pinned by SHA-256 and staged by `scripts/Prepare-OiioBundle.ps1`. Each run is a job-capped child process in the offline AppContainer, working on a copy of the picture. The pinned wheel carries OpenEXR 3.5.5, so multi-part and deep EXR go to oiiotool when it's staged. An older bundle leaves them with Magick.NET, which shows a multi-part file's first part and can't read a deep one. Not in the installer. See `docs/codec-support-policy.md`. |
| Wasmtime 51.0.2 + locally built `webp.wasm` | Prototype, off by default, not in releases | Apache-2.0 WebAssembly runtime from NuGet; the publish step drops its native DLL and the module (libwebp 1.6.0 built with wasi-sdk 35) isn't committed or shipped. See *Paranoid Mode* in `docs/codec-support-policy.md`. |
| NTwain 3.7.6 (TWAIN) | Accepted for scanning | MIT managed wrapper by soukoku (https://github.com/soukoku/ntwain) around the user\'s own TWAIN data source manager (`TWAINDSM.dll`, LGPL-2.1, installed by the scanner driver, never shipped). Each scan opens and closes its own session on NTwain\'s internal message loop; with no DSM installed the Scan window says so. Tested against the TWAIN Working Group sample data source from twain-samples v2.5.0. |
| PSFilterHost 1.4.0 (8BF filters) | Accepted for user-installed filters, off until a folder is chosen | MS-PL host by Nicholas Hayes (https://github.com/0xC0000054/PSFilterHost), with parts from Paint.NET and CoreFX under MIT; licence texts in `NOTICE`. It runs only inside `Images.FilterHost.exe` (.NET Framework 4.8, x64) under a 4 GB job object; the viewer passes a PNG and reads a PNG back, and the result becomes a `filter` step on the edit stack that points at a copy in the app data folder. 32-bit filters are listed as not supported. Tested with a 64-bit invert filter built from `tests/Images.Tests/Fixtures/filters/source`. |
| G'MIC 4.1.1 (CLI) | Accepted as a user-installed tool, not bundled | CeCILL command-line build the user downloads from gmic.eu and picks in the G'MIC filters window. Images never searches PATH for it or downloads it. The first run copies `gmic.exe` and the DLLs beside it into `%LOCALAPPDATA%\Images\gmic\<hash>` and runs only that copy, offline in an AppContainer of its own (`Images.Sandbox.Gmic`) with `network -1` as well, under a 4 GB job object. A curated set of nine filters passes numbers only, each as its own argument. Previews run on a copy shrunk to 1,024 pixels and the result becomes a `filter` step, like an 8BF filter's. Tested with the 4.1.1 Windows CLI zip. |
| Hugin 2026.0.0 | Accepted as a user-installed tool, not bundled | GPL panorama tools the user installs from hugin.sourceforge.io. Images looks in the folder Settings names, else `%ProgramFiles%\Hugin\bin`, and never downloads it. Stitch panorama runs pto_gen, cpfind, cpclean, autooptimiser, pano_modify, nona and enblend one at a time, each in its own job object (6 GB, 15 minutes), on numbered copies of the photos in a run folder. hugin_executor isn't used since it starts the other tools itself. Merge exposures runs align_image_stack (handheld sets are lined up and cropped) and enfuse, writing a 16-bit TIFF; RAW and other formats Hugin can't read are developed to 16-bit TIFFs first. Tested with the 2026.0.0 64-bit installer. |
| OpenSlide | Not reviewed | Required before lab/scientific image packs. |
| Bio-Formats (bftools) 8.0.0 | Accepted as a user-installed tool, not bundled | GPL-2.0+ Java tools the user points Settings at. Each microscopy file is converted once to an OME-TIFF in a job-capped child process. See *Integration Review: Bio-Formats (bftools)* above. |
| Plugin host | Accepted for external export actions, off by default | Separate programs the user installs and turns on, pinned by SHA-256 and run in a job object with time and memory limits, inside an AppContainer with no network access. See Plugin Boundary below. |
| Microsoft.CodeAnalysis.CSharp.Scripting 5.13.0 | Accepted for C# script actions, off by default | Roslyn (MIT). Loaded only by `Images.ScriptHost.exe`, never by the viewer, and adds about 10.1 MiB to the publish folder (`Microsoft.CodeAnalysis.dll`, `Microsoft.CodeAnalysis.CSharp.dll` and the two scripting assemblies). Scripts run in an AppContainer with no network access and no reach into the user's files beyond the run folder. See Script actions under Plugin Boundary below. |

## Plugin Boundary

Status: design for roadmap `X-01`; one extension point, the external export action, is hosted.  
Date: 2026-12-24

Images loads no plugin code into its own process. Every extension point is a separate program that Images starts, feeds through files and arguments, and ends. The process boundary keeps a plugin that hangs, crashes, floods its output or runs out of memory from taking the viewer with it, and the AppContainer it runs in keeps it off the network and out of the user's files. Trust still comes from the user, who installs and turns on each plugin, and from a hash pin, which stops a plugin from changing after that.

### Trust model

- **Off by default.** With no plugin turned on, no plugin code runs and the Export actions menu is hidden.
- **Installed only from a local folder.** A plugin is a folder the user copies into `%LOCALAPPDATA%\Images\plugins\<id>\`. Images never downloads, updates or lists plugins from anywhere else: there is no marketplace, no update check, and no URL in the manifest.
- **Turned on per plugin, in Settings.** Settings, Advanced, Plugins lists each folder with its name, version, description and state. Turning one on records in `settings.db` one SHA-256 over the sorted lines `<file SHA-256>  <relative path>` of every file in its folder. Plugin state is not part of the portable settings export.
- **Turned off again by any change.** The Settings list and every run hash the folder again. A changed, added or removed file, or a link inside the folder, turns the plugin off, and Settings says why. Putting the old files back doesn't turn it on; only the user does. A run holds every file of the plugin open against writes, renames and deletes from the hash check until the program ends, so the program that runs is the one that was hashed.
- **Out of process, in a job object.** Each run is one process in its own job object (`ChildProcessJob`, shared with the decode host): a memory cap (manifest, 64 to 4,096 MB, default 1,024), no further processes, ended when the job closes, and no Windows error dialog on a crash. `BoundedProcessRunner` enforces the time limit (manifest, 1 to 600 s, default 60) and keeps at most 64 KB of each output stream; the program is ended at either limit. Because a plugin can't start another process, a one-file bundle that restarts itself as a child (PyInstaller `--onefile`, for example) fails; ship a one-folder build instead. The run happens on a worker thread, so the viewer stays responsive.
- **Limits on the folder.** At most 256 files and 256 MB, no junction or symbolic link anywhere inside it, and the program must be an `.exe` inside the folder.
- **No network: enforced.** `ChildProcessJob` creates the program inside an AppContainer of its own, `Images.Plugin.<id>` (`OfflineSandbox.ForPlugin`; an id too long for Windows' 64-character limit is replaced by a hash of it), with no capabilities. Without `internetClient` or `privateNetworkClientServer`, Windows refuses every connection it tries, loopback included. The container is a per-user profile that `CreateAppContainerProfile` makes on first use, so no administrator rights are needed and nothing is signed.
- **Files: its own folder and the run folder.** An AppContainer reaches only objects whose access list names it or all application packages. Windows and Program Files do; the user's files don't. Before a run Images adds one inherited entry for the container to the plugins folder (read and run) and to that run's own folder under `plugin-runs` (change), and the program gets the same access to its window station and desktop, which every program needs to start. Every plugin has a container of its own, and so do scripts and the other sandboxed tools (V140-301), so none of them can reach a folder opened to another, finished or not. Runs share their plugin's container, so they take turns and one can never see another's folder. What the program makes is copied beside the picture rather than moved, so the copy takes the destination folder's access list and the container can't reach it afterwards. Only pictures Images opens, `.xmp`, `.json`, `.txt` and `.csv` files are copied, at most 32 files and 1 GB in all; anything else, such as a `.lnk`, `.url` or `.exe`, stays behind and is named in the result. A plugin that needs anything else on the PC, a runtime installed under the user's profile for example, fails to start.
- **Same token otherwise.** The program runs as the user at an AppContainer's low integrity and is created inside its job with only its own three pipe ends, so it can't start another program even in its first moments.
- **No signing.** Images neither asks for nor checks code signatures (project policy). The user's choice and the hash pin are the trust anchors.

### Other programs in the container

Plugins and scripts aren't the only programs Images starts. Each of the others runs in the same container when it can do its work from a folder Images fills for it.

- **oiiotool and idiff** (the optional OpenImageIO bundle) run in it. Each run gets its own folder under `%LOCALAPPDATA%\Images\oiio` with a copy of the picture, and that folder is the only place the tool can write.
- **ssimulacra2 and butteraugli** (the export preview's scores) run in it. They read two PPM files Images writes itself.
- **c2patool** (Content Credentials) runs in a container of its own, `Images.Sandbox.C2pa`. Each read gets a folder under `%LOCALAPPDATA%\Images\c2patool\runs` with a copy of the picture and of the no-network settings file, and the tool reads its own folder and the trust lists beside Images, nothing else of the user's.
- **jpegtran** (lossless turns and crops) runs in a container of its own, `Images.Sandbox.JpegTran`. It works on a copy with a plain name in a folder under `%TEMP%\Images`, the only place it can read or write besides its own folder, and Images copies the finished file back beside the photo.
- **G'MIC** (the filters window) runs in it from Images' own copy of the gmic.exe the user picked, never from the user's folder. Each run gets a folder under `%LOCALAPPDATA%\Images\gmic-runs` with a copy of the picture. G'MIC builds its resource folder from the drive root down, which the container can't see, so `GMIC_PATH` is set to `.`, the run folder.
- **Bio-Formats** stays outside. Many microscopy formats are a set of files that point at each other, so the converter has to read the whole folder the file sits in, and the Java runtime it needs can be installed anywhere. Opening both to the container would mean changing the access list of the user's own folders. It keeps its job object, memory cap and time limit.
- **Hugin** runs in a container of its own, `Images.Sandbox.Hugin`, when it's installed where every container can already read it, which is `%ProgramFiles%\Hugin` where its installer puts it. The tools work on copies in their own run folder, the only place they can write. Hugin installed anywhere else runs outside, since it reads its own data beside its tools and the container would need a folder the user owns opened to it. Either way each tool keeps a job object, a memory cap and a time limit.
- **The 8BF filter host** (`Images.FilterHost.exe`) stays outside. Filters keep their settings and licences in the registry and in their own folders, which a container can't write, and each one opens its own dialog over the Images window from inside the host. Moving it would break filters that work today. It keeps its job object and memory cap.

### Manifest

`plugin.json` in the plugin's folder, at most 64 KB:

| Field | Required | Meaning |
| --- | --- | --- |
| `id` | yes | Letters, digits, `.`, `_` and `-`, up to 64 characters, equal to the folder name. |
| `name` | yes | Shown in Settings and the menu, up to 80 characters. |
| `kind` | yes | One of the extension points below. This version runs only `export-action`. |
| `executable` | yes | Relative path of an `.exe` inside the folder. |
| `version`, `description` | no | Shown in Settings. |
| `timeoutSeconds` | no | 1 to 600, default 60. |
| `memoryLimitMegabytes` | no | 64 to 4,096, default 1,024. |

### Extension points

Every point follows the same process and trust rules. The first argument names the point, so one program can serve several.

| Point | Status | Contract |
| --- | --- | --- |
| Export action (`export-action`) | Hosted | `<exe> export --input <copy> --output <folder>`. `<copy>` is a copy of the picture under its own file name, in a fresh folder under `%LOCALAPPDATA%\Images\plugin-runs\`; the program is never told where the original is. `TEMP` and `TMP` point into the run folder. Exit code 0 is success: up to 32 files the program wrote at the top of `<folder>` are moved beside the original, never over an existing file (`name (2).ext`), and the last line of its output is shown. Any other exit code is a failure, shown with the last line of its error output. The run folder is deleted afterwards. Started from Output, Export actions. |
| Batch action (`batch-action`) | Designed | The export action's contract, run once per selected file by the batch window, each run with its own limits; outputs go to the batch's output folder. V70-01's script actions use this point through a host that ships with Images. |
| Reader (`reader`) | Designed | `<exe> read --input <copy> --frame <n> --max-edge <px>`, answering on standard output in the decode host's framing (`DecodeHostProtocol`): width, height and BGRA pixels within the requested edge. Tried only for the extensions it lists, after the built-in decoders. |
| Metadata extractor (`metadata-extractor`) | Designed | `<exe> extract --input <copy>`, printing one JSON object of at most 64 KB of string names and values, shown read-only under More details and never written into the file. |
| Library panel (`library-panel`) | Designed | `<exe> panel --selection <list>`, where the list file names copies of the selected pictures, printing JSON (`title`, and `rows` of `label` and `value`) that Images draws with its own controls. No plugin UI code is loaded into the viewer. |

Settings lists a plugin of a designed kind as one this version can't run.

### Script actions

A script action is one C# script, `%LOCALAPPDATA%\Images\scripts\<name>.csx`: a letter or digit, then up to 95 letters, digits, spaces, `.`, `_`, `(`, `)` or `-`, and at most 256 KB. A C# script step in a macro or in a Batch processor preset runs it on each picture, through `Images.ScriptHost.exe`, which ships with Images and carries the Roslyn scripting compiler (Microsoft.CodeAnalysis.CSharp.Scripting 5.13.0, MIT). **Add samples** in Settings copies the scripts in `ScriptSamples\` beside `Images.exe` into the folder, off, and never over a file already there.

- **Off by default, pinned by hash.** Settings, Advanced, Scripts lists each file. Turning one on records its SHA-256 in `settings.db`. A script whose file changes turns off, and only the user turns it on again. Script state is not part of the portable settings export.
- **One host per script per run.** Each script a macro run or a batch run uses gets its own host, started when the run first needs it, which compiles the script once (60 s limit) and runs it on each picture with a 30 s limit. Each host runs in a `ChildProcessJob`: a 2 GiB memory cap, no further processes, and ended when the job closes. The .NET heap inside it is told a lower hard limit, so a script that asks for too much memory gets `OutOfMemoryException` and the run says so. `TEMP` and `TMP` point into the run folder.
- **What a script sees.** `Image` (`IImageContext`): the file name without its folder, a temporary copy of the file, the width, height and BGRA pixels (at most 100 million pixels), the metadata Images read (read-only), a new name for the file, and a log. The host parses no picture files: the viewer decodes the picture, hands the host raw pixels and reads raw pixels back. New pixels are saved as a copy, never over the original, and a rename never replaces another file and can be undone.
- **In the Batch processor.** A script step sits anywhere in the preset's list and gets the picture as the steps above it left it, so a resize before it means fewer pixels to work on. Its new pixels go on to the steps below, and a name it sets names the copy the preset writes. Pictures are worked on several at a time, but a script's host takes them one after another, so the 30 s and 2 GiB limits apply to each picture as they do in a macro. Preview and a dry run list the step and never start a host.
- **Offline, in an AppContainer of its own.** The host starts inside `Images.Sandbox.Scripts`, which no plugin or other tool shares (V140-301), so a script can't open a network connection, loopback included, and of the user's files it reaches only the host's own folder (read and run) and `script-runs` (change). Before the host starts, Images opens its own files in the host's folder (those its `.deps.json` lists and the folders it ships) to every application package, never a portable copy's Data folder, another file beside them or a junction (an installed copy under Program Files already is open to them, and an entry naming one container would close those files to the low-integrity slide decoder that runs from the folder), and adds an entry for the container to `script-runs`. Like a plugin, the host is created inside its job.

### Files

- `%LOCALAPPDATA%\Images\plugins\` holds the plugin folders. The user manages it: Images never writes into a plugin's folder, and the privacy reset leaves it alone.
- `%LOCALAPPDATA%\Images\plugin-runs\` holds a run's copy of the picture while the program runs. A run folder that couldn't be deleted is removed a day later, and the privacy reset clears the folder.
- `%LOCALAPPDATA%\Packages\images.sandbox.scripts\` and its registry mapping are the AppContainer profile Windows keeps for `Images.Sandbox.Scripts`. The other tools' containers (`Images.Sandbox.OpenImageIO`, `Images.Sandbox.Gmic`, `Images.Sandbox.Scores`, `Images.Sandbox.DecodeHost`, `Images.Sandbox.C2pa`, `Images.Sandbox.JpegTran`, `Images.Sandbox.Hugin` and one `Images.Plugin.<id>` per plugin run) have profiles beside it, and `images.offlinesandbox` is the profile of the one container older versions shared, which nothing starts in now. Images keeps nothing in them. `Images.exe --remove-sandboxes` deletes them all for the current user and takes their entries off the folders Images opened to them. The installer's uninstall and Scoop's `pre_uninstall` run it.
- `%LOCALAPPDATA%\Images\scripts\` holds the script files. The user manages it: Images writes there only when the user adds the samples, and the privacy reset leaves it alone.
- `%LOCALAPPDATA%\Images\script-runs\` holds a macro or batch run's picture copies and the pixels passed to and from the host. The folder is deleted when the run ends, a leftover is removed a day later, and the privacy reset clears it.

## Release Gate

A release that includes a new optional runtime must include:

- The completed integration review.
- A changelog entry naming the runtime and version.
- A diagnostics surface showing runtime availability and provenance.
- At least one automated test or smoke command that exercises the runtime when present.
- A fallback path when the runtime is absent.
- Updated user documentation explaining install, privacy, and recovery behavior.
