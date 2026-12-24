# Release Checklist

Use this checklist before publishing a stable Images release. The automated gate is `scripts\Test-ReleaseReadiness.ps1`; the human audit items below explain what must be reconciled before that gate is allowed to pass into packaging.

## Current-State Audit

Before bumping or publishing a release:

1. Compare `README.md`, `CHANGELOG.md`, `ROADMAP.md`, and `Roadmap_Blocked.md`.
2. Check `git log --oneline` since the last release tag and confirm shipped user-facing work is represented in `CHANGELOG.md`.
3. Confirm the "Current verified state" and "Important gaps" sections do not repeat stale claims from the historical roadmap appendix.
4. Confirm any known local-only or ignored working files are intentionally excluded from the release commit.
5. Move `global.json` to the newest stable .NET 10 SDK and regenerate the lock files with `dotnet restore Images.sln --force-evaluate`. The package ships the runtime that SDK knows, so an old pin means an old runtime.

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

That single local gate runs version sync, restore, Release build, tests, the WPF smoke tests in the background lane (off-screen and never activated, with the count printed and zero treated as a failure), vulnerable-package scan, localization parity, diagnostics against the portable output, checksum generation from release assets, and WinGet/Scoop manifest validation.

## Runtime And Artifact Checks

1. Run the vulnerable package gate. It only sees managed advisories, so also read the [Magick.NET release notes](https://github.com/dlemstra/Magick.NET/releases), the [Artifex CVE page](https://ghostscript.com/releases/cve/) and the [SharpCompress advisories](https://github.com/adamhathcock/sharpcompress/security/advisories) for anything newer than the pinned versions.
2. Run `scripts\Prepare-JpegTranBundle.ps1 -Force` or confirm the approved libjpeg-turbo artifact from `src\Images\Codecs\JpegTran\PROVENANCE.md` is staged locally, including `jpegtran.exe` and adjacent `jpeg62.dll`.
3. Confirm optional runtime provenance for Ghostscript and any staged `jpegtran.exe` artifact.
4. Run `scripts\Test-ReleaseReadiness.ps1` against the portable output and release-assets directory; it calls `scripts\Test-ReleaseDiagnostics.ps1` and writes diagnostics under `artifacts\release-readiness\diagnostics`.
5. Confirm the installer, portable zip, and checksum file names match the release tag.
6. Do not mutate assets attached to an already-published version; publish a patch release instead.
