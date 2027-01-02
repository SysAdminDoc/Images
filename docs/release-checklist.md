# Release Checklist

Use this checklist before publishing a stable Images release. The automated gate is `scripts\Test-ReleaseReadiness.ps1`; the human audit items below explain what must be reconciled before that gate is allowed to pass into packaging.

## Current-State Audit

Before bumping or publishing a release:

1. Compare `README.md`, `CHANGELOG.md`, `ROADMAP.md`, and `Roadmap_Blocked.md`.
2. Check `git log --oneline` since the last release tag and confirm shipped user-facing work is represented in `CHANGELOG.md`.
3. Confirm the "Current verified state" and "Important gaps" sections do not repeat stale claims from the historical roadmap appendix.
4. Confirm any known local-only or ignored working files are intentionally excluded from the release commit.
5. Move `global.json` to the newest stable .NET 10 SDK and regenerate the lock files with `dotnet restore Images.sln --force-evaluate`. The package ships the runtime that SDK knows, so an old pin means an old runtime.
6. Before tagging, re-read `docs\distribution-trust.md`, `docs\release-support-policy.md`, `docs\privacy-policy.md` and the README's install and "A local app by design" sections against the assets you are about to upload and what the app does now: the file list, what ships in each package, the privacy reset and every stored file. Fix any sentence that no longer matches in the release commit.

## Shipped-Roadmap Closure Pass

For each shipped roadmap item:

1. Delete the completed roadmap row from `ROADMAP.md` (git history is the record).
2. Move blocked items to `Roadmap_Blocked.md` with a short blocker and unblock criterion.
3. If a roadmap item was only partially completed, narrow the remaining acceptance gate in the row.
4. Record evidence in the commit message or CHANGELOG entry: commit hash, release tag, local verification command, or external source URL.

## Version/Date Consistency Check

Before publishing a release:

1. Ensure `src/Images/Images.csproj`, `src/Images/app.manifest`, `installer/Images.iss`, and `README.md` agree on the release version.
2. Ensure every `CHANGELOG.md` release heading uses an actual `YYYY-MM-DD` date that is not in the future.
3. Ensure the target version has a changelog section or a populated `Unreleased` section that will be promoted before publish.
4. Run:

```powershell
powershell -NoProfile -File scripts\Test-ReleaseReadiness.ps1 -Version X.Y.Z -PortableDir publish -ReleaseAssetsDir artifacts\release\vX.Y.Z
```

That single local gate runs version sync, restore, Release build, tests, the WPF smoke tests in the background lane (off-screen and never activated, with the count printed and zero treated as a failure), vulnerable-package scan, localization parity, diagnostics against the portable output, the export encoder check, checksum generation from release assets, and Scoop manifest validation. Given `-PortableDir`, `-InstalledDir` or `-ReleaseAssetsDir`, it fails when any pinned export encoder or quality score is missing (step 2c); `-AllowMissingEncoders` turns that off for a private build and never belongs in a release run.

## Runtime And Artifact Checks

1. Run the vulnerable package gate. It only sees managed advisories, so also read the [Magick.NET release notes](https://github.com/dlemstra/Magick.NET/releases), the [Artifex CVE page](https://ghostscript.com/releases/cve/) and the [SharpCompress advisories](https://github.com/adamhathcock/sharpcompress/security/advisories) for anything newer than the pinned versions.
2. Run `scripts\Prepare-JpegTranBundle.ps1 -Force` or confirm the approved libjpeg-turbo artifact from `src\Images\Codecs\JpegTran\PROVENANCE.md` is staged locally, including `jpegtran.exe` and adjacent `jpeg62.dll`.
2a. Run `scripts\Prepare-C2paToolBundle.ps1 -Force` so `c2patool.exe` (pinned in `src\Images\Codecs\C2paTool\PROVENANCE.txt`) ships beside the C2PA trust lists; `--system-info` on the published build should list it with that hash.
2b. Run `scripts\Prepare-NaturalEarthBundle.ps1 -Force` so the photo map ships its three Natural Earth shape files (public domain, about 1.6 MB). They are gitignored, so a clean checkout has none. The readiness gate checks them in `src\Images\Codecs\NaturalEarth` and in each output against the script's pinned SHA-256s and fails if one is missing or different, and the diagnostics gate needs `--system-info` to list each one by that hash.
2c. Run `scripts\Prepare-EncoderBundle.ps1 -Force` before publishing, so the release carries every export encoder and quality score pinned in `src\Images\Codecs\Encoders\encoders.json` (oxipng, cwebp, avifenc, cjxl, ssimulacra2 and butteraugli_main) with their licence files. The release notes offer the encoder-backed exports, and best-of export needs ssimulacra2. The readiness gate checks each one in `src\Images\Codecs\Encoders` and in each output against its pinned SHA-256 and fails when one is missing or different, and the SBOM and provenance file it writes list each one with that SHA-256.
3. Confirm optional runtime provenance for Ghostscript and any staged `jpegtran.exe` artifact.
4. When the release ships Ghostscript, download the source archive pinned in `docs\codec-bundling.md` (today `ghostscript-10.08.1.tar.xz`) into the release-assets folder and upload it with the ZIP and installer. `scripts\Test-GhostscriptSourceArchive.ps1`, which the readiness gate runs, fails a release that ships Ghostscript without it or with another hash.
5. Run `scripts\Test-ReleaseReadiness.ps1` against the portable output and release-assets directory; it calls `scripts\Test-ReleaseDiagnostics.ps1` and writes diagnostics under `artifacts\release-readiness\diagnostics`.
6. Confirm the installer, portable zip, and checksum file names match the release tag.
6a. Build the installer with Inno Setup 6.7.4 or newer. `installer\Images.iss` stops an older compiler, since 6.7.0 to 6.7.3 hand Setup's redirection guard to the app it launches at the end. 6.7.4 fixed that only for a Setup that asks for elevation itself. Started from an elevated prompt, Setup still passes the guard on, so that first Images run can refuse a junction until it's restarted. Inno Setup 7.2.0 closes that case, and V140-392 in `Roadmap_Blocked.md` moves the build to it once it's a stable release. The script was last compiled with 6.7.4.
6b. Build the ZIP from the publish folder as it is. It carries `portable.txt`, which makes the ZIP keep its data in a `Data` folder beside `Images.exe`, and the installer leaves that file out. If a `Data` folder appears in publish, delete it before zipping. Copy the publish folder to one named `Images-vX.Y.Z-win-x64` and zip that with `ZipFile.CreateFromDirectory(folder, zip, Optimal, includeBaseDirectory: true)`, so everything unpacks into one folder. The Scoop manifest's `extract_dir` names that folder, and `scripts\Test-PackageContents.ps1` fails a ZIP whose files sit at its top.
7. Do not mutate assets attached to an already-published version; publish a patch release instead.
8. Keep the GitHub release notes under about 55 KB and link to `CHANGELOG.md` for the rest. Copies up to v0.2.33 refuse an update answer over 64 KB, and the answer carries the whole release body, so longer notes leave every one of those copies unable to see the release for as long as they're installed. After publishing, check that `https://api.github.com/repos/SysAdminDoc/Images/releases/latest` is under 65,536 bytes, and run the update check against the live feed with nothing mocked.

## Startup Baseline

The win-x64 Release publish is ReadyToRun (`PublishReadyToRun` in `src\Images\Images.csproj`), so `Images.dll` is about 13.6 MB rather than 7.2 MB and the publish takes a few minutes longer. `Images.runtimeconfig.json` in the publish folder should keep `System.GC.Server` false and `System.GC.Concurrent` true; a test checks both.

Baseline taken 2026-12-27 on the development PC (NVMe SSD, 15.5 GB RAM) with the v0.2.33 code plus ReadyToRun. Each run started the published `Images.exe --uia-background <34 KB JPEG>` and read the `Startup timing` lines in the app log, which count from process start. Warm is the best of 5 launches in each of two interleaved rounds. Cold is the best of 3 launches of a copy made with `robocopy /J`, whose files were therefore not in the file cache.

| Publish | Window painted (`main-window-content-rendered`), warm / cold | First image (`first-image-displayed`), warm / cold |
| --- | --- | --- |
| JIT only | 825 / 1157 ms | 904 / 1245 ms |
| ReadyToRun | 663 / 1036 ms | 727 / 1095 ms |

Target: 500 ms from process start to the first image, warm and cold. A user named that bar for opening an image. ReadyToRun leaves the warm start about 230 ms short and the cold start about 600 ms short. In the warm ReadyToRun runs, App startup began at about 125 ms and `main-window-created` came at about 495 ms, so building the main window is the largest share. `--uia-background` skips the Explorer sort lookup and the catalog scan, so a normal launch does a little more work. Measure the same way before a release that changes startup, and update this table.

Measured again on 2026-12-31 with the same method on a PC with an Intel Core Ultra 9 285 and 32 GB RAM, with the publish folder on a SATA SSD and other work running. The table above came from different conditions, so compare these figures only with each other. Older commits were published the same way from a worktree after `dotnet restore Images.sln`.

| Build | Window painted, warm / cold | First image, warm / cold |
| --- | --- | --- |
| Before the December drain (9cbd478) | 651 / 868 ms | 738 / 973 ms |
| 134e25f | 641 / 870 ms | 820 / 1125 ms |
| Header sent in binary (3de05bf) | 699 / 966 ms | 809 / 1170 ms |
| Decoder started before the window is built (9574198) | 699 / 907 ms | 745 / 966 ms |

The time from the window painting to the first image went from about 85 ms to about 175 ms with 48d41c9, which had the decode host send a picture's header and EXIF facts back as JSON. System.Text.Json's first use cost each new child about 30 ms and the viewer about as much again, even with a source-generated serializer. The header now goes back in binary. The decoder also starts while the main window is built, so the first picture finds a child waiting. Paint to first image is now about 50 ms warm and 60 ms cold. What keeps the first image over the 500 ms target is building and painting the window, about 700 ms here. In 3 of 114 launches of the last build the first image came 0.5 to 2.3 s after the paint with no extra child started, all within 15 minutes on a busy PC. A build with extra timing marks didn't repeat it in 42 launches, so watch for it when measuring.

Measured on 2027-01-02 on the same PC, with each launch held to 4 logical CPUs at below-normal priority in a 2 GB job because other work was running, and the 37 KB `car.jpg` from the test fixtures as the picture. The two builds took turns launch by launch, so compare these rows only with each other.

| Build | Window painted, warm / cold | First image, warm / cold |
| --- | --- | --- |
| Before the side panel change (3adb9f4) | 814 / 1044 ms | 869 / 1125 ms |
| Side panel built after the first image | 771 / 993 ms | 827 / 1055 ms |

The details panel on the right now waits in a template until the first picture is up. Building the window (App startup to `main-window-created`) dropped from about 480 to 445 ms. What's left is about 150 ms before App startup, 445 ms to build the window, 165 ms from Show to shown and 55 ms from paint to the first image. Moving one hidden section at a time into a template has saved 25 to 45 ms each, so getting to 500 ms takes a different kind of launch, not more trimming.

## Installer Check On A Real PC

The tests read the installer script; they don't run it. Before publishing, install on a PC or virtual machine that can be thrown away:

1. Tick the "Open with" task on a clean PC, then make Images the default for one file of each type in Settings > Default Apps. Explorer's Type column should name each format, and each should have its own icon: JPEG, PNG, GIF, WebP, HEIC, AVIF, JPEG XL, TIFF, RAW, Photoshop, SVG, comic archives and documents.
2. Install v0.2.32 with the same task ticked, make Images the default for `.jpg` and `.png`, then upgrade. Both files should still open in Images without Windows asking, and "Open with" should list Images once. They keep the plain "Image" type until the user picks Images as the default again, because Windows stores the choice as `Images.File` and setup can't rewrite it.
3. Upgrade from v0.2.32 again and cancel at the "programs in use" page with Images open. The old version should still start.
4. Run the silent upgrade from the last release while Explorer's thumbnail helper holds the handler. A published release can't be fixed afterwards, and v0.2.34 shipped a setup that rolled back here. Download the last release's setup with `gh release download v<last> -R SysAdminDoc/Images -p '*setup*'`, then run `pwsh -NoProfile -File scripts\Test-InstallerUpgrade.ps1 -OldSetup <last setup> -NewSetup <new setup> -NewProvider <publish folder>\Images.ThumbnailProvider.dll`. It must end with `RESULT PASS`. It puts the new build back on the PC at the end, Explorer thumbnails set as they were.
5. Uninstall and confirm the keys are gone. These should all print nothing:

```powershell
Get-ChildItem HKLM:\Software\Classes -Name | Where-Object { $_ -like 'Images.*' }
Test-Path HKLM:\Software\Classes\Applications\Images.exe, HKLM:\Software\Images | Where-Object { $_ }
(Get-Item HKLM:\Software\RegisteredApplications).Property | Where-Object { $_ -eq 'Images' }
Get-Item HKLM:\Software\Classes\.*\OpenWithProgids | Where-Object { $_.Property -like 'Images.*' }
```
