# Release support policy

How long any given Images release is supported, what "supported" means in practice, and how breaking-change windows are signalled.

## What is supported

For any version published to [Releases](https://github.com/SysAdminDoc/Images/releases):

- **Latest minor** — receives bug fixes, security fixes, and feature work. The current `0.2.x` line is on this footing.
- **Previous minor** — receives security fixes only, until the next minor lands.
- **All older versions** — best-effort; no fixes back-ported, no compatibility guarantees.

There is no LTS line yet; one will be considered when Images reaches `1.0`.

## Servicing surface

- **NuGet packages**: checked locally by `scripts\Test-ReleaseReadiness.ps1` with `dotnet list package --vulnerable --include-transitive`. High or critical advisories block the next release until reviewed and fixed.
- **Bundled native runtimes** (the Magick.NET native pack, and Ghostscript, which the official ZIP and installer both include for PDF, EPS and PostScript previews): tracked by version + SHA-256 in the runtime provenance surface. The SHA-256 of `gsdll64.dll` is shown in About → Runtime provenance and `Images.exe --system-info`. Replacement only after a license + CVE review.
- **.NET runtime**: pinned to `net10.0-windows`. Move to a newer version will be staged behind a roadmap decision record.

## Breaking change policy

- Settings and catalog schema migrations are **forward-only and hop-by-hop**: a file several versions behind is upgraded one version at a time, never in one jump. Before each catalog step, `CatalogService` checks the database's integrity and keeps a copy; it checks again after the step and puts the copy back if the step fails. `settings.db` is still on its first schema version (`SettingsService`).
- Local caches (`thumbs/`, `Logs/`, `update-check.json`) are **disposable**. Any release may rebuild them; deleting them is always a safe recovery.
- File formats produced by export are not silently changed. Quality/encoding regressions are documented in CHANGELOG.

## Reporting

- Bugs / feature requests: <https://github.com/SysAdminDoc/Images/issues>
- Security advisories: open a private vulnerability report through GitHub. Please do not file public issues for live security defects.

## Distribution channels

The official release surface is [GitHub Releases](https://github.com/SysAdminDoc/Images/releases). Both the portable ZIP and the Inno Setup installer are uploaded to the same release, built from the same publish folder. The ZIP adds `portable.txt`, which keeps its data in a `Data` folder beside `Images.exe`; otherwise the two hold the same files. Distributions outside that surface (mirrors, package-manager-of-the-week) are unsupported until they appear in this list.

Scoop publication is scoped in [Distribution trust plan](distribution-trust.md). Images has no WinGet package. Until an accepted Scoop manifest exists, package-manager installs are not an official support surface.
