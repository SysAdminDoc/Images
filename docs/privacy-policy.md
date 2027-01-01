# Privacy policy

Images is a Windows-only, local-first image viewer. This document lists every network call, every persistent file, and every behavior that could affect your privacy. If something is not documented here, the app does not do it.

## Network behavior

Images makes one kind of outbound network call, the update check. The only other network code is a listener on your own PC, and it stays off unless you start Images with `--listen`.

### Update check (P-04)

- **Endpoint**: `https://api.github.com/repos/SysAdminDoc/Images/releases/latest`
- **Why**: detects whether a newer release is available.
- **When**: never by default. If you enable automatic checks in Settings, Images checks once at startup and throttles to one call per 24 hours (last-checked timestamp persisted to `update-check.json`). Manual "Check updates" in About bypasses the throttle.
- **What is sent**: a `User-Agent` of the form `Images/<version> (+https://github.com/SysAdminDoc/Images)`, plus the standard HTTP headers GitHub requires. **No** account, telemetry, or analytics token. **No** identifying client ID. **No** image, file, or folder metadata leaves the machine.
- **What is logged locally**: every call writes its URL, response status, byte count, and duration to the structured log so you can audit it. Logs land at `%LOCALAPPDATA%\Images\Logs\images-<yyyy-MM-dd>.log`.
- **How to control it**: Settings → Privacy → "Check for updates automatically". The default is off. With the box cleared, `IsDueForBackgroundCheck` short-circuits and the network call is never made.

### Local listener (`--listen`)

- **When**: only while Images runs with `--listen <port>` (or `-l <port>`). No setting turns it on, and it stops when Images closes.
- **Address**: TCP on `127.0.0.1`, so other computers can't reach it. Images holds the port exclusively.
- **Token**: every start makes a new random 24-byte token, shown in the tooltip of the port chip on the toolbar. A client has to send it as its first line within 10 seconds or the connection is closed. The log keeps only its first 8 characters.
- **Limits**: 20 new connections a second, 8 at once, lines of up to 32,768 characters, and 5 minutes idle once a client has sent the token. It accepts only full paths to local files that exist. Network (UNC) paths are refused, so a request can't make Images connect to another machine.
- **What is logged locally**: each received path and each rejected client adds an inbound entry to `network-egress.jsonl` with the port, the reason, the byte count and the time. The entry never holds the path. The structured log names the file it opens.

That's the whole network surface. Opening images, decoding RAW files, finding codecs and renaming files never contact the network. The place name shown under a photo's GPS position comes from a table of towns bundled with the app (GeoNames, CC BY 4.0), so naming it doesn't either. The photo map doesn't either: see "Photo map" below.

### Plugins you turn on

An export action is a program you copied into `%LOCALAPPDATA%\Images\plugins\` yourself, and it stays off until you turn it on in Settings. Once on, it runs in a Windows AppContainer that has no network access, loopback included. Of your files it can reach only its own folder and the copy of the picture Images hands it, and Images sends nothing on its behalf. Turning it on records the SHA-256 of its files, and a change to any of them turns it off again. See "Plugin Boundary" in `docs/integration-policy.md`.

### Scripts you turn on

A script action is a C# file (`.csx`) in `%LOCALAPPDATA%\Images\scripts\`, copied in by you or by **Add samples** in Settings, and it stays off until you turn it on there. It runs as a step of a macro or of a Batch processor preset, in `Images.ScriptHost.exe`, a separate program that ships with Images. Once on, a script runs in a Windows AppContainer of its own, which no export action or other tool shares: it has no network access, loopback included, and of your files it reaches only the copy of the picture and the pixels Images hands it. Images saves what a script makes as a copy and never over the original, and sends nothing on its behalf. Turning it on records the SHA-256 of the file, and a change to the file turns it off again. See "Script actions" under "Plugin Boundary" in `docs/integration-policy.md`.

### Map link beside a photo's coordinates

- **What it does**: "Open in OpenStreetMap" hands `https://www.openstreetmap.org/?mlat=<lat>&mlon=<lon>#map=15/<lat>/<lon>` to your default browser.
- **When**: only when you click it. Showing the coordinates, copying them and stripping them never open anything.
- **What is sent**: your browser loads the page, so openstreetmap.org sees that place and whatever your browser normally sends. Images itself makes no request and adds nothing to `network-egress.jsonl`.

### Photo map

- **What it does**: **Photo map** (in the Organize menu) puts every photo the library has indexed with a GPS position on a map. Pins merge into counted groups as you zoom out, and picking a group shows its photos in the gallery.
- **Where the map comes from**: the pins come from `catalog.db`. The land, coastlines and borders are Natural Earth's 1:50m shapes (public domain; "All versions of Natural Earth raster + vector map data found on this website are in the public domain.", https://www.naturalearthdata.com/about/terms-of-use/, read 2026-12-24 and again 2026-12-27), staged beside the app under `Codecs\NaturalEarth` by `scripts/Prepare-NaturalEarthBundle.ps1`. Without them the map shows the pins on a plain background.
- **What is sent**: nothing. The map reads only those files and the catalog, loads no online tiles, uses no web view and adds nothing to `network-egress.jsonl`. It writes no file of its own.

### Installer OCR task

The installer has one optional task that uses the internet: **Download Windows OCR language data from Windows Update**. It's unticked, so a default install makes no network request. When you tick it, setup asks Windows (`Add-WindowsCapability`) for the OCR languages matching your display language and your regional format, plus US English. A language that is already installed is checked on this PC only, with no request to Windows Update; Windows downloads the others from Windows Update. A silent install runs the step only when you pass `/TASKS` or `/MERGETASKS` naming `windowsocr`, and an upgrade never ticks the box for you. Setup stops waiting after 15 minutes. If the download fails or runs out of time, setup still finishes, and the reason goes in `Images-OCR-capability.log` in the install folder. Uninstalling removes that log.

## Files written to disk

All paths below are under `%LOCALAPPDATA%\Images\` (with a fallback to `%TEMP%\Images\` when LocalAppData is unwritable). The portable ZIP puts them under `Data\Images\` beside `Images.exe` instead, unless that folder can't be written or the copy already kept its data in LocalAppData. About shows which folder is in use. Settings uses the same `LocalDataStoreRegistry` as `--system-info`, support bundles, and the privacy reset. “Rebuildable” stores can be deleted safely; preserved stores contain preferences, user-authored data, imported models, originals, drafts, or safety copies.

| Path | Class | Contains / clear behavior |
|---|---|---|
| `settings.db` | Preserved preferences/history | Window state, recent paths, archive progress, shortcuts, preferences, and the photos you picked as gallery stack covers (up to 2,000). The privacy reset keeps the file but removes the stack covers. A damaged file set aside as `settings.db.corrupt-*` counts toward its size |
| `catalog.db` | Rebuildable derived data | Folder catalog, extracted image metadata and, once you turn on "Make text in photos searchable", the words Windows OCR read in your photos. The copy made before a schema upgrade (`catalog.db.bak.v*`, only the newest is kept) and a damaged catalog set aside as `catalog.db.set-aside-*` count toward its size, and a privacy reset clears them with it |
| `semantic-index.db` | Rebuildable derived data | Local CLIP or SigLIP 2 embeddings and indexed source paths; cleared by privacy reset |
| `tag-graph.json` | Preserved user content | Tag aliases and parent tags you entered; the privacy reset leaves them |
| `smart-collections.json` | Preserved user content | User-authored saved collection rules |
| `keyword-sets.json` | Preserved user content | User-authored reusable keyword sets |
| `metadata-templates.json` | Preserved user content | Creator, copyright, credit and contact templates you saved in the details panel; the privacy reset leaves them |
| `update-check.json` | Rebuildable service metadata | Last-check timestamp, latest known release, and the last check's error and answer size (shown in `--system-info` and the support bundle); cleared by privacy reset |
| `watch-folders-ledger.txt` | Rebuildable service metadata | Paths, sizes and times of files the watch folders already handled, so a restart doesn't redo them; cleared by privacy reset |
| `network-egress.jsonl` | Local diagnostics | Audit records for update-check requests and `--listen` connections; cleared by privacy reset |
| `crash.log` | Local diagnostics | Plain-text fatal exception details; cleared by privacy reset |
| `thumbs/` | Rebuildable derived data | Resized thumbnails; cleared by privacy reset |
| `tiles/` | Rebuildable derived data | Large-image tile pyramids; cleared by privacy reset |
| `oiio/` | Rebuildable derived data | TIFF copies of DPX, Cineon and multi-part EXR files, made only when the OpenImageIO tools are staged and turned on; files older than 7 days are pruned and a privacy reset clears the rest. While a tool runs, a `run-` folder here holds a copy of the picture it is reading, deleted when the run ends |
| `bioformats/` | Rebuildable derived data | OME-TIFF copies of microscopy files, made only when you've set up Bio-Formats tools; files older than 7 days are pruned and a privacy reset clears the rest |
| `models/` | Preserved local models | Models explicitly imported through Model Manager plus `model-manifest.json`; never downloaded or cleared automatically |
| `plugins/` | Preserved, user-managed | Plugin folders you copied in yourself; each stays off until you turn it on in Settings, and the privacy reset leaves them |
| `plugin-runs/` | Rebuildable temporary media | The copy of a picture an export action works on, deleted when the action ends; cleared by privacy reset |
| `filter-results/` | Derived image data | The pictures 8BF and G'MIC filters made. Edit histories point at them, so a privacy reset keeps them; deleting one drops that filter step from its picture |
| `gmic/` | Rebuildable program copy | A copy of the gmic.exe you picked and the DLLs beside it, the only copy the filters run; made again on the next run and cleared by privacy reset |
| `hugin-runs/` | Rebuildable temporary media | Copies of the photos Hugin stitches or merges and the files it makes along the way, deleted when the job ends; cleared by privacy reset |
| `gmic-runs/` | Rebuildable temporary media | The copy of a picture a G'MIC filter works on, deleted when the run ends; cleared by privacy reset |
| `scripts/` | Preserved, user-managed | C# script files you copied in or added as samples; each stays off until you turn it on in Settings, and the privacy reset leaves them |
| `script-runs/` | Rebuildable temporary media | A copy of each picture a script works on and the pixels passed to and from the script host, deleted when the macro ends; cleared by privacy reset |
| `diagnostics/` | User-requested diagnostics | `images-support-*.zip` bundles; textual paths are replaced with `%PATH%`; cleared by privacy reset |
| `Logs/` | Local diagnostics | Rolling `images-*.log` files and `crash-*.dmp` minidumps; cleared by privacy reset |
| `recovery/` | Local operation history | `recovery-log.jsonl`; cleared by privacy reset |
| `wallpaper/` | Preserved user content | Stable image copy selected for Windows wallpaper |
| `email-drafts/` | Preserved user content | User-requested unsent MIME drafts with image attachments |
| `writeback-backups/` | Preserved safety copies | Backups made before metadata writeback |
| `quarantine/` | Preserved originals | Files moved by duplicate cleanup or health repair, kept until you delete them. A privacy reset's own folder here is deleted 7 days after the reset |
| `clipboard/` | Rebuildable temporary media | Images materialized from the clipboard; cleared by privacy reset |
| `animation-frames/` | Rebuildable temporary media | User-requested temporary frame exports; cleared by privacy reset |
| `motion-video/` | Rebuildable temporary media | Extracted embedded motion-photo video; cleared by privacy reset |
| `share/` | Rebuildable temporary media | Copies of photos with the location taken out, handed to the Windows share sheet; folders older than 7 days are pruned and a privacy reset clears the rest |
| `c2patool/` | Rebuildable service metadata | Generated no-network settings for the optional C2PA tool; cleared by privacy reset |

A rotate, crop, repack or export works on a copy of the photo in its own folder under `%TEMP%\Images\` and deletes it when the edit ends. If Images closes in the middle of one, the next start deletes those folders once they're an hour old (a day for a G'MIC or 8BF filter, whose dialog can stay open). The privacy reset in Settings doesn't wait the hour: it deletes a rotate, crop, repack or export folder that hasn't been touched for a minute, and these copies aren't kept for Undo. Saves write a temporary file beside the photo and swap it in. When a save is cut short, opening the folder again deletes temporary files over an hour old, and a backup of the original that a replace left behind shows up in the Recovery Center to restore or discard.

The thumbnails Images shows are decoded by `Images.DecodeHost.exe`, a helper that runs in a Windows AppContainer with no network access, loopback included. A picture you open is read by the same helper whenever ImageMagick or Ghostscript decodes it. The helper can't open your files itself: the viewer opens each picture and hands it a read-only handle to that one file. Of everything else it can read only Images' own files in its program folder, and it can write only to `%LOCALAPPDATA%Low\Images\DecodeHostOffline\` and the temp folder Windows gives the AppContainer (`%LOCALAPPDATA%\Packages\images.sandbox.decodehost\AC\Temp\`). Whole-slide images still run that helper outside the AppContainer, at low integrity, writing only to `%LOCALAPPDATA%Low\Images\DecodeHost\`, because the slide library opens a slide by name together with the files beside it. Formats Windows decodes itself are read in the viewer. Those folders hold the decoders' temporary files. Leftovers older than a day are deleted the next time the helper starts.

When Explorer thumbnails are turned on, Explorer hands the thumbnail handler each file it wants a picture for. The handler copies it to `%LOCALAPPDATA%Low\Images\ThumbnailTemp\`, hands the same sandboxed helper a read-only handle to that copy, and deletes the copy as soon as the thumbnail is back. A copy left behind when Explorer stops mid-thumbnail is deleted after an hour. Nothing leaves the PC.

The privacy reset (Settings > Clear derived data) acts at once. It moves every registry entry marked for reset into a dated folder under `quarantine\`, and Undo puts it all back. The folder stays for 7 days, so you can still copy something back by hand, and the first start of Images after that deletes it. It also removes the photos you picked as gallery stack covers from `settings.db`, and Undo puts those back too. The reset preserves the rest of settings, imported models, plugins, scripts, smart collections, keyword sets, metadata templates, tag aliases and parent tags, wallpaper, email drafts, writeback backups, and quarantined originals. Original image files outside app data are not removed by this action.

## Keeping windows out of screenshots and Recall

Settings > Advanced has a switch, **Keep Images out of screenshots and Recall**, that's off unless you turn it on. With it on, every Images window asks Windows to leave it out of captures (`WDA_EXCLUDEFROMCAPTURE`, the flag Microsoft documents for keeping a window out of Recall). The window then shows blank in Recall snapshots, screen sharing and screenshots, the ones you take yourself included, and some screen readers and magnifiers may not see it either. Turning it off makes the windows capturable again at once. Windows older than Windows 10 version 2004 doesn't support the flag, and there the windows stay capturable.

## Uninstalling

Uninstalling removes the program and its **Open with** entries. It leaves `%LOCALAPPDATA%\Images\` where it is, because that folder can hold the only copy of files that duplicate cleanup quarantined, your unsent email drafts and the backups made before a metadata writeback. Once you've checked `quarantine\`, `email-drafts\` and `writeback-backups\` for anything you want to keep, you can delete the folder yourself. The portable build uses the same folder.

## What does **not** happen

- No telemetry, no analytics, no crash reporter that phones home. Crash dumps stay on your machine until you choose to attach them to a GitHub issue. The crash dialog's Open GitHub issue button puts only the app version, the .NET runtime, the Windows version and the error's type in the link. It copies the full details to your clipboard, so you decide what to paste.
- No cloud sync, no account, no login.
- No background downloads from a synced folder. In OneDrive, Dropbox or any other folder Windows syncs, a file marked online only stays that way while Images preloads neighbors, draws thumbnails, scans the library, looks for duplicates, checks file health, fills the Import Inbox or builds the search, text and face indexes. Each scan says how many files it left in the cloud. Opening one of those pictures yourself downloads it, the same as in Explorer. Deleting one sends it to your cloud provider's recycle bin, and Images says so instead of offering an Undo it can't keep.
- No image is uploaded, indexed remotely, or fingerprinted off-device.
- No EXIF/GPS data is transmitted.
- No file paths or filenames are transmitted.
- OCR, semantic search, face/object tools, and other local analysis run only after an explicit user action. Reading the text in every catalogued photo is off until you turn it on in Settings, runs on this PC with Windows OCR, and can be paused or turned off at any time. Semantic search uses a model that the user imports through Model Manager; Images does not download models automatically, and local model inference does not contact a network service.
- Safety classification is additionally default-off: it runs only through an explicit `--safety-classify` command, exports its scores only to that command's stdout, and does not store results in source metadata, the catalog, labels, files, or application logs.
- No advertising SDKs, tracking pixels, or third-party JavaScript.
- No browser-style file-association telemetry. The optional installer's "Open with" registration writes `Software\RegisteredApplications` keys, which are local-only and removed cleanly on uninstall.

## How to verify

You can audit the network behavior end-to-end:

1. Open **Settings** → Privacy → "Check for updates automatically" and leave it unchecked. Every silent call stops. The About window has the same setting.
2. Watch `%LOCALAPPDATA%\Images\Logs\images-<date>.log`. Every update-check call writes a line there, and so does every `--listen` connection. There are no other network call sites in the codebase.
3. Run `Images.exe --system-info` to see the local files Images uses.
4. Search the source: `grep -r "HttpClient\|WebClient\|HttpRequestMessage" src/Images/` should return only `Services/UpdateCheckService.cs`, and `grep -r "TcpListener\|Socket" src/Images/` only `Services/ListenService.cs`.

## Reporting concerns

If you find a network call or persisted file not documented here, that's a bug. Please open an issue at <https://github.com/SysAdminDoc/Images/issues>. Security-sensitive findings can go in a private vulnerability report instead.

## Changes to this policy

This policy is versioned with the rest of the repository. Any change that adds a network call site, persists a new file, or expands what is logged must update this document in the same change as the code, and call it out in CHANGELOG.
