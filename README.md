![Images, a focused Windows image workspace](assets/marketing/hero.png)

[![Version](https://img.shields.io/badge/version-0.2.33-4f8cff?style=flat-square)](https://github.com/SysAdminDoc/Images/releases/latest)
[![License](https://img.shields.io/badge/license-MIT-22c55e?style=flat-square)](LICENSE)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-22d3ee?style=flat-square)](#requirements)
[![.NET](https://img.shields.io/badge/.NET-10.0-a855f7?style=flat-square)](https://dotnet.microsoft.com/)

<p align="center">
  <a href="https://ko-fi.com/X8K126YVER">
    <img height="42" src="https://storage.ko-fi.com/cdn/kofi2.png?v=3" alt="Buy me a coffee on Ko-fi" />
  </a>
</p>

<p align="center">
  <sub><em>If this project helps you, a coffee helps me keep working on it.</em></sub>
</p>

# Images

Images is a fast Windows viewer for people who work through real folders. Open a photo, rename it beside the preview, compare nearby files, inspect metadata, and export a clean copy without bouncing between apps.

Your pictures stay on your computer. There is no account, no telemetry, and no automatic upload. Update checks are off until you enable them.

Browsing never writes into your photo folders, since thumbnails, the catalog, settings and safety copies live in `%LOCALAPPDATA%\Images` (or a `Data` folder beside the portable exe). Ratings, labels, picks and edit history go in a standard `.xmp` sidecar next to the photo, which Lightroom and digiKam read too. Anything that changes the photo itself, like a caption typed into a JPEG or a stripped location, happens only when you ask and keeps a backup you can restore from Recovery Center.

[**Download the Windows installer**](https://github.com/SysAdminDoc/Images/releases/latest/download/Images-v0.2.33-setup-win-x64.exe) · [Portable ZIP](https://github.com/SysAdminDoc/Images/releases/latest/download/Images-v0.2.33-win-x64.zip) · [All releases](https://github.com/SysAdminDoc/Images/releases)

## Why Images

Windows makes it awkward to rename a picture while you are looking at it. Images keeps the filename in the Details panel. Type a better name and it saves after a short pause. Conflicts get a clear preview, and recent renames can be undone.

The rest of the app follows the same idea. The image stays central while folder navigation, color details, edits, and recovery tools remain close enough to use.

## See it work

### A viewer built around the image

![Images viewer with a folder filmstrip and inline filename editor](assets/screenshots/viewer.png)

### Preview edits before they join the history

| Tone and color | Sharpen, clean up, and focus |
| --- | --- |
| ![Levels, curve, and HSL adjustments](assets/screenshots/adjustments.png) | ![Sharpen, noise reduction, and vignette effects](assets/screenshots/effects.png) |

## What you can do

- **Rename while viewing.** Edit the stem without exposing the extension, see collision-safe names before they commit, and undo recent changes. Organize > Rename from pattern renames the whole folder or your gallery picks from tokens like `{date}_{counter}`, shows every new name first and keeps RAW+JPEG pairs and sidecars together. One Undo puts the whole batch back.
- **Move through folders quickly.** Use the filmstrip or gallery, switch sorting, compare two images, and inspect animations frame by frame. A picture opened from File Explorer steps through the folder in the order that window shows. Settings can send every picture you open to the window that's already up, and make the mouse wheel change pictures (Ctrl and the wheel still zooms).
- **See more file types.** Open everyday photos, camera RAW files, layered artwork, HDR media, scientific formats, documents, and comic archives.
- **Inspect the details that matter.** Read EXIF, ICC and HDR status, dimensions, alpha, histograms, pixel values, and available Content Credentials.
- **Edit with a way back.** Add resize, levels, HSL, effects, annotations, dodge and burn, red-eye, or clone and heal operations to an XMP-backed history. Run G'MIC filters through your own gmic.exe. Save a copy when you are ready, or let the export preview try JPEG, WebP, AVIF and JPEG XL and keep the smallest file that still scores high enough.
- **Clean up a library.** Find exact or similar duplicates, spot broken files and bad extensions, stage imports, manage tags, and restore supported file operations from Recovery Center. Save searches by folder, rating, tag, file type, camera, lens, ISO, map area, color label, or face count as smart collections. Screenshots, receipts and photographed documents sort themselves into albums of their own, and you can find a photo by painting its rough colors on a small grid.
- **Handle the small jobs too.** Print one picture or a whole set several to a page, scan, paste a picture from the clipboard, share it, or make it your wallpaper. The command palette finds any action by name. The loupe magnifies what's under the cursor, and the reference board pins pictures side by side. Macros and plugins take care of repeat work. Privacy cleaning strips the location and camera details before you send a file. A second monitor can show the picture full screen while you work in the main window, and listen mode lets another program on your PC send pictures to open.

## The workspace

| Area | Built for |
| --- | --- |
| Viewer | Smooth zoom and pan, deep zoom for huge files, color-managed display, animated media, focus peaking, and clipping overlays |
| Folder flow | Natural sorting, filmstrip, virtualized gallery, quick filters, file reveal, compare mode, a Light Table for bursts, and multi-path sessions |
| Editing | Crop, resize, adjustments, effects, annotations, local exposure, red-eye correction, retouching, edit history, batch copies, watch folders that convert new arrivals, contact sheets as one picture or printable PDF pages, panoramas and exposure blends made with your own Hugin, and slideshows saved as one .exe anyone can play |
| Library tools | Local SQLite catalog, duplicate cleanup, file health checks, Import Inbox, tags, star ratings, color labels, pick and reject, smart collections, events, trips, and near-duplicate stacks |
| Inspection | EXIF with offline place names for GPS photos, ICC profiles, soft proofing against a print or press profile, HDR gain maps, histograms, pixel sampling, archive pages, document previews, and C2PA inspection |
| Optional local analysis | OCR plus user-imported models for semantic search, faces, objects, orientation, scenes, and aesthetic review |

## Formats

Images uses Windows Imaging Component first and falls back to a locked-down Magick.NET decoder set.

| Group | Examples |
| --- | --- |
| Everyday | JPEG, PNG, APNG, GIF, BMP, TIFF, WebP, HEIC, AVIF, and JPEG XL |
| Camera and production | DNG, NEF, CR2, CR3, ARW, RW2, RAF, ORF, PEF, PSD, PSB, TGA, DDS, QOI, EXR, HDR, and DPX |
| Vector and documents | SVG, WMF, EMF, PDF, EPS, PS, and AI |
| Scientific and specialist | DICOM, FITS, JPEG 2000, XCF, ORA, DCX, and portable bitmap families |
| Books and archives | ZIP, CBZ, RAR, CBR, 7z, and CB7 with page, spread, or continuous reading, rolling on into the next volume in the folder |

PDF, EPS, PS, and AI previews use the Ghostscript runtime included in official builds. These files are only rendered when you open them, so their thumbnails show the file type until then. Some formats are preview-only because writing them back safely needs a different toolchain.

## Download

### Installer

[Download `Images-v0.2.33-setup-win-x64.exe`](https://github.com/SysAdminDoc/Images/releases/latest/download/Images-v0.2.33-setup-win-x64.exe), run it, then choose whether to add a desktop icon or an **Open with** entry. It installs under Program Files and removes older Images installations during an upgrade.

A third box, unticked by default, downloads Windows OCR language data from Windows Update. Leave it off and setup makes no network request. For a silent install that includes it, run the setup with `/VERYSILENT /MERGETASKS="windowsocr"`. If Windows Update can't be reached, setup still finishes and Images works without OCR.

Another unticked box, **Show Images thumbnails in Explorer**, gives Explorer thumbnails for PSD files, plus RAW, JPEG XL, AVIF and HEIC photos when Windows has no codec for them on that PC. Formats that Windows or another app already previews are left alone. Nothing is decoded inside Explorer. Each thumbnail comes from the same sandboxed decoder Images uses, which has no network access and can read only the file it's given, and a file it can't read just keeps its generic icon. Untick the box on a later install, or uninstall, and every key it added goes away.

The last unticked box adds **Convert or resize with Images** to the right-click menu of photo files. Select up to 100 photos in Explorer, pick it, and they all land in one batch window, where copies keep their metadata unless you add a strip step.

Uninstalling keeps your data in `%LOCALAPPDATA%\Images`, since it can hold quarantined originals, unsent email drafts and writeback backups. The [privacy policy](docs/privacy-policy.md#uninstalling) says what's in there and when it's safe to delete.

### Portable

[Download `Images-v0.2.33-win-x64.zip`](https://github.com/SysAdminDoc/Images/releases/latest/download/Images-v0.2.33-win-x64.zip), extract it anywhere, and run `Images.exe`. The portable build does not register file associations or write an installer record. To get the Explorer thumbnails anyway, run `regsvr32 Images.ThumbnailProvider.dll` in that folder (it registers for your account only, no administrator needed), and `regsvr32 /u Images.ThumbnailProvider.dll` to take them back. Thumbnails start once you've opened a picture in that copy of Images, which lets its sandboxed decoder read the program's own files.

The ZIP keeps its settings, library and caches in a `Data` folder beside `Images.exe`, so the whole folder can go on a USB drive. The `portable.txt` file next to the exe is what does that. Delete it and the data goes to `%LOCALAPPDATA%\Images`, the same place the installer uses. A copy that already kept its data there (an older ZIP, or the installed app) carries on there, and About shows which folder is in use. To start fresh beside the exe instead, make a `Data` folder next to it and put any file in it. An empty `Data` folder doesn't count, since Scoop makes one before the first start. Temporary files still go to Windows' temp folders.

The ZIP unpacks into one `Images-vX.Y.Z-win-x64` folder. To move to a newer ZIP, close Images and move the old folder's `Data` folder next to the new `Images.exe`. If you unpack a new copy inside an old one, About names the old copy's `Data` folder so you can move it across.

Images runs its decoders and tools in Windows sandboxes (AppContainers), and Windows keeps a small profile for each one. Uninstalling removes them, and so does `scoop uninstall images`. Before deleting a portable copy for good, run `Images.exe --remove-sandboxes` once to remove them too.

Official packages are self-contained. They include the .NET Desktop runtime, Magick.NET, Ghostscript, SharpCompress, the Roslyn C# scripting compiler for script actions, the approved `jpegtran` sidecar, and a table of town names from [GeoNames](https://www.geonames.org/) (CC BY 4.0).

Images is not code signed, by design. Windows SmartScreen may ask you to confirm the first launch (More info, then Run anyway). Smart App Control is stricter. If it's on, Windows stops the installer or `Images.exe` from starting and Windows Security says Smart App Control blocked it, with no Run anyway button. There's no way to make an exception for one app. You can turn Smart App Control off under App & browser control in Windows Security, and recent Windows updates let you turn it back on later without reinstalling. Every release includes SHA-256 checksums, a software bill of materials, and provenance notes so you can verify what you downloaded.

### Requirements

- Windows 11. On Windows 10, .NET 10 supports only the Enterprise and IoT editions, so Home and Pro (64-bit, version 1809 and newer) are best effort
- Windows 10 version 1903 or newer for the optional local analysis models (semantic search, faces, objects and the rest). Windows ML doesn't support anything older, so on 1809 those features say so and stay off
- About 550 MB of free space for the installed build and bundled codecs
- No separate .NET or Ghostscript installation

## A local app by design

- Image bytes are never sent to a service by the app.
- OCR uses installed Windows language packs and runs locally.
- Search and analysis models are optional. You download and import them yourself, and Images checks their pinned hashes before use.
- The local-data inventory in Settings explains every cache, index, log, model, backup, and draft.
- A privacy reset (Settings > Clear derived data) acts at once, with no question first. It moves the caches, the catalog, logs, the Recovery Center history and other rebuildable or diagnostic stores into a quarantine folder, and removes the photos picked as gallery stack covers. Undo puts it all back. It keeps your settings, imported models, plugins and scripts, the tags, keyword sets, collections and templates you made, filter results, the wallpaper copy, email drafts, writeback backups and quarantined originals. What it clears waits in the quarantine folder for 7 days, so you can still copy something back by hand, and the next start after that deletes it.

See the [privacy policy](docs/privacy-policy.md) for exact paths and a verification recipe.

## Build from source

You need the .NET 10 SDK selected by `global.json`. Publishing also builds the native Explorer thumbnail handler, which needs Visual Studio 2022 or its Build Tools with the C++ x64 tools. Without them a test build just warns and skips the handler's tests.

```powershell
git clone https://github.com/SysAdminDoc/Images.git
cd Images
dotnet restore --locked-mode
dotnet build -c Release
dotnet test Images.sln -c Release
dotnet run --project src/Images
```

The application is WPF on .NET 10. Tests cover file operations, decoders, metadata, theme and accessibility contracts, local databases, optional model boundaries, and background app smoke checks.

## Packaging

Release builds are produced locally. The repository includes scripts for staging Ghostscript and `jpegtran`, generating checksums and an SBOM, publishing the self-contained app, building the Inno Setup installer, and assembling the portable archive.

The release publish is self-contained and precompiled with ReadyToRun, so the first window doesn't wait for the JIT. It takes a few minutes longer than a plain build:

```powershell
dotnet publish src/Images -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -o publish
```

Start with the [release checklist](docs/release-checklist.md). Codec and runtime decisions are documented in the [codec support policy](docs/codec-support-policy.md) and [integration policy](docs/integration-policy.md).

## More documentation

- [Release support policy](docs/release-support-policy.md)
- [Privacy policy](docs/privacy-policy.md)
- [Distribution trust plan](docs/distribution-trust.md)
- [Archive runtime review](docs/archive-runtime-review.md)
- [Peek mode](docs/peek-mode.md)
- [Roadmap](ROADMAP.md)
- [Changelog](CHANGELOG.md)

## Credits

The layout and workflow research drew useful lessons from [ImageGlass](https://github.com/d2phap/ImageGlass) and [nomacs](https://github.com/nomacs/nomacs). No code was copied from either project.

## License

[MIT](LICENSE) © SysAdminDoc
