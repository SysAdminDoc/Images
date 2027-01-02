# Changelog

All notable changes to **Images** are documented here.

## Unreleased

- The Windows codec safety check now knows Windows 10 LTSC 2021, Windows Server 2022 and Windows Server 2025. A PC or server without the December 2026 update used to get no warning and kept decoding pictures through Windows. Server 2025 shares its build number with Windows 11 24H2 but has its own update numbers, so it always looked current. The warning now names all five December fixes (CVE-2026-126515, CVE-2026-125499, CVE-2026-122573, CVE-2026-122205 and CVE-2026-125497). (V140-378)
- On Windows Server 2022, JPEG photos open through Windows' own decoder again. Images treated every Server 2022 install as missing the August 2025 JPEG fix, which never applied to it, and always sent JPEGs to the slower sandboxed decoder. (V140-393)
- A photo keeps its catalog rating, tags, sidecar location and sidecar date when its `.xmp` sidecar can't be read for a moment, say because Lightroom or darktable has it open mid-write. The catalog used to store "no rating, no tags" until a later scan, so searches and smart collections lost the photo in the meantime. The next scan reads the sidecar again. (V140-380)
- A rating, keyword or location that Lightroom, darktable or digiKam writes into a photo's `.xmp` sidecar while Images is open now reaches the catalog within a second. Before, it waited for the next launch. Images' own sidecar writes no longer start a rescan of the whole library either. (V140-381)
- Searching the text Images read in your photos now finds a Chinese or Japanese word anywhere in a line, so 東京 finds 東京タワーの写真. Before, only the whole line matched. Text already in the catalog is updated the first time the new version opens it. (V140-382)
- You can search by the day a photo was taken. Type `taken:2019`, `taken:2019-06`, `taken:2019-06-14` or a span like `taken:2019..2021` in the gallery filter or in `--catalog-search`. The day is the one on the camera's clock, so a photo shot at 11 PM on a trip still counts for that day when the PC is in another time zone. A photo whose only date is its modified time doesn't match. (V140-383)
- Release tooling: `scripts/Test-InstallerUpgrade.ps1` runs the silent upgrade from the last release while Explorer's thumbnail helper holds the old handler. It checks the setup exit code, the installed handler's hash, the pending restart list and a fresh thumbnail, then puts the new build back on the PC. (V140-384)
- Docs: the installer comment and the release checklist now say what Inno Setup 6.7.4 left open. A Setup started from an elevated prompt still hands its redirection guard to the first Images run. (V140-390)
- A catalog that was found damaged is now opened with the same hardened SQLite settings as every other store, defensive mode included, while Images reads back the folders it watched. Those folders now come back even when the damage took out the page holding their index, since Images reads them from the table itself. Every store Images opens now runs in SQLite's defensive mode. (V140-389)
- Content Credentials signed with an algorithm the bundled checker doesn't know yet, like the ML-DSA signatures C2PA 2.5 allows, show "Can't check yet" instead of Invalid, the badge a tampered file gets. (V140-388)
- With the optional OpenImageIO tools staged, multi-part and deep EXR files open through them, every part of a multi-part EXR as its own page. A deep EXR, which the built-in decoder can't read at all, opens flattened. The staging script now fetches OpenImageIO 3.2.4.0, whose OpenEXR 3.5.5 has the fixes Images was waiting for, and clears out an earlier bundle first so an old DLL can't keep EXR on the built-in decoder. (V140-386)
- View > Hide title bar takes the caption off a normal window. It still resizes from its edges and snaps to the screen sides, dragging the picture moves it when you aren't zoomed in, and minimize, maximize and close are in the right-click menu (Alt+Space opens the window menu too). Full screen and peek mode work as before, and the choice is kept for next time. (V140-385)
- A HEIC photo can now be turned in place. Images had no HEIC encoder, so Apply rotation to file was greyed out for them. It now rewrites the file's rotation setting instead, and the same goes for HEIF and AVIF, which used to be re-encoded. The picture keeps every byte, and its thumbnail and any depth or gain map images turn with it. A turn on top of an earlier one is combined into one, and the EXIF orientation is set back to normal. Flips, crops and files laid out in ways it can't edit safely are still re-encoded for AVIF, and a HEIC file says it can only be turned. (V140-387)
- The details panel on the right is built just after the first picture shows, where it used to be built with the window, so the window and the first picture come up about 40 ms sooner (50 to 70 ms on a cold start) on the test PC. The panel fills in a moment after the picture. (V140-244)
- The Show HDR gain map button under More details can be clicked as soon as it appears. It used to show greyed out until the mouse moved over the window. (V140-379)
- Release tooling: `scripts/Test-ReleaseDiagnostics.ps1` lists every missing line in one run instead of stopping at the first, so a package without its map shapes no longer hides a missing encoder behind them. (V140-379)
- Tests: the full suite and the background smoke lane pass again. The smoke lane starts the app from the build that has its decode host beside it, the way it ships. The installer test checks what the surrogate cleanup does before the files-in-use page, and the details panel's rename status dot animates its own copy of a template transform, which had stopped a rename before its Undo toast since V140-244. (V140-379)
- Docs: the README's viewer, Adjustments and Effects screenshots were retaken from the current build at 125% scaling. The old ones dated from September and missed the current toolbar and details panel. (V02-04)

## v0.2.35 - 2027-01-01

- Upgrading with Explorer thumbnails turned on works again. The v0.2.34 installer stopped and rolled back (a silent install) or asked you to close COM Surrogate, which you couldn't, because Explorer's thumbnail helper had the old handler open. Setup now ends that helper first, so the new handler goes in right away, Krita files get thumbnails, and nothing waits for a restart.

## v0.2.34 - 2027-01-01

- Images now lists and reads pages from comic books and other archives in the sandboxed picture decoder. If the decoder crashes, the viewer stays open. (V140-332)
- When you browse a folder, Images now reads photo dates, dimensions and colors in the sandboxed picture decoder. This keeps a damaged RAW file from crashing the viewer. (V140-333)
- The sandbox that decodes pictures and runs scripts can now read only Images' own files in the folder it runs from. A portable copy unpacked straight into Downloads used to open every file there, and every folder but `Data`, to all sandboxed apps on the PC. Those entries are taken back the next time Images starts a decoder or a script, and a junction inside the folder is no longer followed. (V140-336)
- If the picture decoder is missing or Windows can't start it safely, Images tells you why and leaves the picture closed. Pictures Windows can decode still open. (V140-331)
- The update check works again. It gave up on any answer over 64 KB, and since v0.2.33's long release notes the answer has been about 86 KB, so every check failed. (V140-328)
- Saving over a photo can no longer leave it missing. When Windows stopped a replace halfway, after moving the original aside, the original was left under a temporary name. It's now put back. This covers rotate and flip, metadata edits, lossless repack and sidecar writes. (V140-329)
- The picture decoder's cleanup of its old work files no longer follows a junction. A program running at low integrity could swap the work folder, or the folder above it, for one, and the cleanup then deleted day-old files wherever it pointed.
- A name typed while a RAW still shows its camera preview now renames that RAW and keeps its extension. Before, the box still held the previous photo's name, so `B.cr3` could be renamed to `x.jpg`. A name typed then also survives the full decode finishing. (V140-330)
- Removing location or other metadata from a JPEG whose list of extra pictures is damaged now leaves the file as it was and says why. It used to fall back to re-encoding the whole photo, which lost the gain map, any second view and some quality. (V140-341)
- Pressing Next again before a password-protected comic asked for its password no longer pops that prompt over the next picture, and a password typed there is no longer tried on every later archive. (V140-344)
- Sorting by Date no longer checks every undated file's dates again on each pass while photo details load, which slowed big folders such as a share full of screenshots. (V140-345)
- Saved edits that arrive with a photo can no longer make Images build a huge picture. Every step that grows the picture (a turn, a perspective fix, a resize) is held to the 64-megapixel limit, a stack replays at most 256 turned-on steps, and a number such as NaN in a step is refused. (V140-342)
- Saving an edit or exporting tags for a photo whose details live in its own `photo.xmp` (the Lightroom and darktable style) now writes into that file. Before, it made a new `photo.jpg.xmp`, and from then on the photo's rating, keywords, place and faces in `photo.xmp` no longer showed in Images. (V140-339)
- Turning or cropping a photo now moves the face regions in its own `photo.xmp` as well as those in `photo.jpg.xmp`, so names stay on the right faces. The copy kept before the edit includes that file, and undoing from the Recovery Center puts it back. (V140-340)
- The portable ZIP now unpacks into one `Images-vX.Y.Z-win-x64` folder instead of scattering its files wherever it's extracted. When a new copy is unpacked inside an older one, About says where the older copy's settings and library are so you can move them across. (V140-373)
- Updating Images through Scoop no longer starts over with empty settings and library. The manifest now keeps the portable `Data` folder between versions and copies it from the previous version the first time. A copy whose data lived in `%LOCALAPPDATA%\Images` keeps using it, since an empty `Data` folder no longer counts as data. (V140-335)
- Burst stacks in the gallery now stay folded when a photo is renamed, deleted or added, or the folder is sorted again, instead of opening every stack until they were worked out again. Under Date taken they no longer open and close while dates load, which moved the scroll position. (V140-343)
- A c2patool that doesn't say which version it is is no longer run on photos. Only a version Images knows to be 0.28.0 or newer reads Content Credentials now. (V140-353)
- A save, metadata edit or lossless rotate no longer reports a failure when only setting the file's modified date afterwards fails, for example while antivirus holds the new file. The change was already saved. (V140-348)
- A lossless repack now keeps each file's modified date when "Keep the original modified date" is on, as every other in-place save does. (V140-346)
- Settings search now matches the language of the labels, so "image" finds the Image settings under a Turkish regional format, and accents don't have to be typed. (V140-359)
- On Windows 10 versions older than 1903, the local analysis models now say they need 1903 or later instead of starting a Windows ML runtime that doesn't support that Windows. The README names 1903 for them too. (V140-364)
- Undoing a rotate, crop or metadata write in the Recovery Center no longer throws away a rating or keyword added to the photo's sidecar since. The photo goes back, and a sidecar changed after the edit is left as it is, with a note saying so. (V140-347)
- Removing the location from a JPEG now clears it from every XMP block in the file. A photo whose editor added a second block kept its GPS position there. (V140-349)
- A photo picked to stand for its gallery stack stays the cover after it's renamed, in place, with its RAW, in a batch rename or by an Undo. (V140-361)
- Sorting by Date taken now goes by the camera's capture date only. Screenshots and app exports with a date in their name now sit with the other undated files, where Explorer puts them, instead of among the camera photos. The Date sort still uses the date in the name. (V140-360)
- After a Redact, a small PNG preview of the photo kept inside its metadata, such as a Content Credentials thumbnail, is now blanked as JPEG previews already were. (V140-357)
- A photo deleted after a rotate or crop no longer comes back on the next start. If that edit had left its backup behind, the startup tidy used to put the old copy back under the photo's name. It now does that only when the edit itself was cut short, and otherwise lists the backup in the Recovery Center to restore or discard. (V140-351)
- c2patool, which reads a picture's Content Credentials each time one is shown, now runs offline in a sandbox of its own and reads a copy of the picture. It can't open your other files or reach the network. (V140-334)
- jpegtran, which does lossless JPEG turns and crops, now runs offline in a sandbox of its own too. It only sees the temporary copy it works on. (V140-355)
- A script action now reaches only its own run's folder. Before, it could read or change the copies other script runs had left in the shared runs folder. (V140-352)
- The folder access older versions gave their shared sandbox is now taken back from folders at every depth. It used to stop at the top two levels. Nothing has run in that sandbox since each tool got its own. (V140-325)
- Uninstalling now removes the sandbox profiles Windows kept for each tool Images ran in one, and so does `scoop uninstall images`. A portable copy can do the same with `Images.exe --remove-sandboxes` before it's deleted. (V140-323)
- The decoder, scripts, plugins and outside tools Images runs can no longer read or change the clipboard, reach other programs' windows, change system-wide settings or read the screen. The 8BF filter host still opens its dialog over the Images window. (V140-356)
- The help shown when a file won't open is up to date and translated. A PDF that won't preview no longer says to install Ghostscript, since Images ships with it. It says the bundled copy may be missing or damaged and where to check. HEIC and AVIF hints no longer point at a Get button that isn't on that card. (V140-368)
- Explorer thumbnails now come from the same offline sandbox Images decodes in. The decoder they start has no network access, can't read any file but the one it's given, and can't touch the clipboard or other programs' windows. A portable copy shows them once it has opened a picture. (V140-322)
- The Content Credentials panel lists actions in plain words ("Created", "Cropped", "Turned or flipped") instead of labels like `c2pa.edited`, including the ones C2PA 2.5 added. An action it doesn't know shows as written. (V140-369)
- `--catalog-search` can leave a word out. `sky -clouds` lists photos that mention sky but not clouds. A lone `-` or a word starting with `--` is still searched as written. (V140-371)
- `--system-info` and the support bundle now show when the last update check ran, whether it worked (with the error when it didn't) and how many bytes the answer was. A check that keeps failing used to show up nowhere. (V140-375)
- With the OpenSlide Lab Pack installed, a .tif the sandboxed decoder finds damaged, or that crashes it, is no longer passed on to the slide reader, which runs with fewer limits. Only a TIFF too big for the decoder goes there now. (V140-354)
- A Ghostscript set with `IMAGES_GHOSTSCRIPT_DIR` outside the Images folder and Program Files works for PDF and PostScript previews again. The sandboxed decoder is now let into that one folder. (V140-324)
- On a PC that hasn't installed Windows' December 2026 fix for its picture codecs, Images now opens PNG, GIF, BMP, TIFF and the other formats Windows decodes in its sandboxed decoder instead, as it already did for JPEG on PCs missing the 2025 fix. JPEG XR still opens through Windows. The toast now says what's missing and why. (V140-372)
- Krita `.kra` files open now, at their canvas size, from the flattened picture Krita saves inside each one. A file saved without that picture says so and suggests saving it again from Krita. (V140-365)
- When Lightroom, Bridge or digiKam rewrites the sidecars of a big folder, the gallery stays responsive. It looks up each changed sidecar's photos instead of checking every tile for each one, and the changes reach it as one batch behind your clicks and keys. (V140-363)
- With bursts folded into stacks, a gallery filter that matches every photo now puts every photo on the contact sheet, print layout and slideshow export, the same as no filter. Before, only the stack covers went, and the status counted tiles ("8 of 40") instead of photos. (V140-362)
- Removing a motion photo's location now cleans the location out of its video and keeps it. If Images can't do that safely, or you remove other details too, the video goes and the status line says why. (V140-337)
- Lossless JPEG turns and crops now keep the motion video and turn or crop the HDR gain map with the picture. When Images can't keep one, or has to re-encode the photo, it tells you, and the photo no longer claims to hold the missing part. (V140-338)
- With "Don't enlarge small pictures" on, a small picture at its fitted size no longer counts as zoomed. Swipes change photos again, Up and Down don't pan it off center, the projector and light table show it at 100%, and zoom lock opens the next big photo at fit instead of at a fraction of it. In a big window, zooming out from that size no longer jumps in to a tenth of the window. (V140-358)
- After a crash, Images now tidies every kind of temporary file a save leaves beside your photos, where it used to clean up only after a rotate. A backup of the original that may be the only copy goes to the Recovery Center instead of being deleted. The copies a rotate, crop, repack or export makes under `%TEMP%\Images` are deleted at the next start once they're an hour old, and the privacy reset in Settings deletes them right away. (V140-350)
- Focus peaking now says "Possibly out of focus" when even the sharpest part of a photo is soft, so landscapes, products and pets get the hint that faces already had. A sharp subject in front of a blurred background isn't flagged. (V140-370)
- Hugin's stitching and exposure-merge tools now run offline in a sandbox of their own when Hugin is installed in Program Files, the way G'MIC and OpenImageIO already do, so a photo crafted to attack Hugin can't reach your files or the network. (V140-374)
- Opening Images no longer works out format, text-recognition and document support for a first-run panel that was never shown, which took time while the main window was being built. (V140-244)
- Counted messages now follow the plural rules of the language they're shown in, using the rules built into Windows. A Polish or Russian translation can say "2 pliki" and "5 plików" instead of falling back to the English one-or-many split, and the localization check tells a translator which forms their language still needs. (V140-326)
- SharpCompress is now 0.51.0, which fixes GHSA-9wqh-c734-p5x8 and ten more advisories in the archive reader behind comic books. A ZIP comic cut short still shows the damaged-archive message, and a 7z comic listing more than 10,000 files, or with a file list over 32 MB, is now turned away before that list is unpacked. (V140-327)
- The gallery keyboard test no longer fails when run after the tile-size test, which now puts the tile size back. (V140-321)
- Annotations now stay on the same part of the photo when the edits before them resize, crop or turn it. (V140-319)
- Annotations and Redact boxes also stay on the content they were placed on through a perspective fix or a straighten, so the Annotations window no longer needs to warn about those. The edit preview now lines Redact boxes up with a turned JPEG's blocks the way the saved copy does, and a privacy reset that leaves a store in use still says it removed the gallery stack covers. (V140-367)
- The Annotations window now shows the picture with your crop, turn, straighten and other edits applied, so you draw on what the saved copy will look like. Annotations are still kept on the unedited photo and move with the edits. (V140-376)
- Some text that was hard to read is clearer now. Gold buttons such as Restore in the Recovery Center and Accept in Face Review had light labels on the gold, and now use the button's own text color. A selected row in the Recovery Center, Model Manager, Duplicate cleanup, File health scan and Import inbox was tinted twice, which left its date and status lines faint. The grey of the gallery's "1 / 6" labels and the file path in Details has more contrast in Dark and Latte, and so does the red warning text in Latte. The notes at the bottom of the Recovery Center and Model Manager wrap now instead of running off the window. (V140-366)
- A Canon CR3 that Images' RAW reader can't open, such as one from a camera newer than the reader, now shows the camera's own preview instead of an error. A camera preview smaller than the window is also no longer enlarged while it's read, which saved nothing and took more memory. (V140-295)
- Redact on a photo that the camera saved turned on its side now lines up with the saved file's compression blocks, so no sliver of the hidden area survives at its edges. (V140-318)
- Place search now finds names that contain letters such as ø, ł or ß when you type plain letters, so "tromso" finds Tromsø and "lodz" finds Łódź. (V140-320)
- Clearing local data in Settings now shows the gallery's default stack covers straight away, and Undo brings back the covers you picked. The confirmation message now says that the chosen covers were cleared too. (V140-317)
- Face review, tag relationships, the edit stack, batch processing, duplicate cleanup, macros and the retouch, red-eye and local exposure brushes now show their messages in the chosen language. Merge results in face review now say "region" and "regions" instead of "region(s)". (V140-292)
- Nearly every message Images builds in code can now be translated, where before only the text in its windows could be. That covers errors and statuses from opening, decoding and exporting pictures, metadata edits, imports and renaming, search and the AI models, the Model Manager, file health scans, settings import and export, the update check and the helper tools Images runs. A few counted messages now use the singular, so applying a keyword set with one keyword says "1 keyword". The command-line reports and the logs stay in English, since they go into bug reports. (V140-292)
- Switching the language in Settings now changes the batch presets, the default macro's name and the Resize dialog's filter and size options straight away. They used to stay in the old language until Images was restarted.
- Messages that count things now use real singular and plural wording instead of adding an English "s", so translations can read naturally. A few labels in Settings, the Model Manager and the main window gesture guide can now be translated. (V140-281)
- Scripts, plugins and the other sandboxed tools no longer share one sandbox, so a script can't read files that were opened only for another tool. (V140-301)
- Pictures are now decoded inside a Windows sandbox with no network access that can read only the picture being opened, so a malformed picture can't reach your other files or the internet. Running a script in the portable version no longer stops pictures and Explorer thumbnails from opening. (V140-273)
- In Settings, pressing Tab after a search now goes straight to the first setting found instead of stopping on the page name first. (V140-316)
- Library search now finds photos by place whatever accents or capitals you type, so "zurich" finds Zürich and "Sao Paulo" finds São Paulo. (V140-315)
- A redaction box drawn after cropping, turning or resizing a JPEG now hides whole blocks of the original photo, so no partly covered block can leak what is under the box. (V140-312)
- The distribution, support and privacy docs and the README now match the v0.2.33 release files and how the privacy reset behaves. The release checklist now asks for these docs to be re-read before tagging. (V140-282)
- A cover picked for a gallery stack now stays after reopening the folder or restarting Images, as long as that photo is still in the stack. The privacy reset clears these choices, and Undo brings them back. (V140-314)
- When another program rewrites a photo or its XMP sidecar, the gallery tile's marks update without reopening the folder. A burst of writes causes one re-read per tile, and nothing is read while marks are off. (V140-313)
- Following an Explorer window sorted by Date taken now pages photos with no capture date, such as screenshots, where Explorer puts them (first going up, last going down). A new Date sort (newest or oldest first) matches Explorer's Date column, which dates those files by when they were made. (V140-304)
- Settings now has a search box. Typing shows only the matching settings on every page, and clearing it brings every page back. (V140-287)
- Face review can now accept and name every face in a group at once, and suggests names of people already in your library as you type. You can rename a person across your reviewed photos in one step, or merge two names into one, with Undo. Two faces in one photo given the same name are flagged. (V140-261)
- Opening a JPEG XL file that has no room for content credentials now says so in the info panel, instead of showing nothing. (V140-311)
- When a RAW photo and its JPEG twin share one sidecar, the RAW's saved edits no longer show up on the JPEG. (V140-310)
- Library search now finds photos by the town, region or country they were taken in. A new "Fill in city and country" button in Edit details fills in the place from the photo's GPS position, with Undo, without going online. (V140-284)
- The thumbnail provider's registration test no longer fails on the association change counter Windows itself keeps. (V140-307)
- When an interrupted rotate or crop leaves a backup that doesn't say which photo it holds, the Recovery Center now shows it once as a kept backup. You can restore it under a name you choose, or send it to the Recycle Bin with Undo. (V140-308)
- A photo whose saved edits hold an absurd number of retouch strokes, red-eye fixes or annotations now opens unedited with a short message, instead of keeping the app busy for minutes. (V140-309)
- Removing all metadata from an HDR photo now keeps the small marker that tells other apps the photo has HDR brightness data, so it still shows in HDR elsewhere. (V140-296)
- The gallery now folds bursts of near-identical photos into one tile with a count, and clicking the count opens or folds the stack. Any photo in a stack can stand in for it, with Undo, and a Settings switch turns stacking off. (V140-269)
- Gallery tiles now show a photo's star rating, its color label and a reject mark, with the label's name written beside its color so it reads in every theme. A new Settings switch turns these marks off. (V140-268)
- Copies left by a privacy reset in an older version of Images are now deleted after 7 days too, and originals kept by duplicate cleanup are never touched. (V140-298)
- Annotations have a new Redact tool that covers an area with solid black, grown to the picture's compression blocks so nothing shows at the edges. Redacting a lossy WebP shows a warning that hidden detail may still be recoverable, and a redacted picture is saved as PNG by default. (V140-267)
- Removing a watch folder, a program from Open with, or a tag category set now offers Undo, which puts it back where it was. Clear logs now says how many log files it couldn't delete, such as the one Images is still writing. (V140-285)
- Images now requires SQLite 3.55.0 or newer, the same version its release check asks for, and Diagnostics flags an older copy. (V140-299)
- If the separate picture decoder refuses to start, Images now stops, says so and suggests reinstalling. It used to read the picture inside the viewer without telling you. (V140-300)
- When a search finds nothing, the window now says whether you still need to build an index or no photo matched your words, and suggests describing the picture differently. (V140-286)
- Narrator now reads rename results as they happen, small labels drawn in code are at least 13 pt, and preview pictures and buttons labelled at run time have spoken names. (V140-280)
- Face review, the zoom selection box, the loupe ring and the transparency checkerboard now use the current theme's colours and update at once when you switch themes. (V140-278)
- Reduce motion now covers every fade, pulse, spin and menu animation, and until you change it, it follows the Animation effects switch in Windows. (V140-279)
- A new setting, "Don't enlarge small pictures", opens a picture smaller than the window at its own size in the middle instead of stretching it. Larger pictures still shrink to fit. (V140-262)
- A slideshow step taken while a slow picture is loading now shows the picture it moved to. (V140-306)
- Page turns keep working while a slow page loads, so pressing next page twice lands two pages later. Saving and other running work still hold page turns back. (V140-305)
- A JPEG XL file saved without the container now says it can't hold content credentials, instead of saying none were found. (V140-303)
- A region that a phone saves over the whole picture, such as Lumia's "LumiaOriginalROI", is no longer offered as a face to name. Named regions on real faces still are. (V140-302)
- When a RAW photo and a JPEG with the same name share one sidecar, the catalog now shows its rating, keywords and faces on the RAW photo only, matching the viewer. (V140-297)
- A picture whose saved edits ask for far too much work, such as more than 10,000 brush strokes or a resize past 64 megapixels, now opens unedited with a message instead of freezing the app. (V140-270)
- Saving edits, exports and metadata changes no longer resets a file's creation date, its permissions or the mark Windows keeps on files downloaded from the internet. (V140-258)
- Lossless re-pack now keeps a picture's color profile, even when removing metadata. It leaves a file untouched, with a note, when re-packing would lose its color profile, camera details or extra pictures stored after the main one. (V140-275)
- If the app closes in the middle of a lossless rotate or crop, the temporary files it left are cleaned up the next time you open that folder, and a photo left under a temporary name is put back. Each cleanup is listed in the Recovery Center. (V140-288)
- Lossless rotate and crop now work on JPEGs in folders whose names use letters outside your system's older code page, such as Greek or Japanese folder names. (V140-276)
- Next and previous keep working while a large picture loads, and each press skips past the picture that was still loading. (V140-263)
- Paging past a microscopy file no longer starts a Bio-Formats conversion in the background. Opening the file still converts it. (V140-290)
- With RAW pairing on, a RAW file now pairs with a HEIC, HEIF or HIF file too, and shows a RAW+HEIF badge. Delete, move and rename act on both files. (V140-283)
- Images now follows an Explorer window sorted by Date or Date taken. A file with no capture date sorts by the earlier of its created and modified dates, as Explorer does. (V140-265)
- Scans, the library and the next-folder step now skip the thumbnail, recycle and snapshot folders that Synology and QNAP keep on shares. (V140-264)
- Content credentials are now read from JPEG XL and DNG files, and each recorded action says whether the picture came from a camera or was generated by AI. (V140-291)
- Names added in Windows Photo Gallery now line up with the right faces on photos taken sideways. (V140-260)
- Canon CR3 photos now open with their full-size built-in preview instead of a smaller one. (V140-295)
- Logs no longer record the map location you searched near. (V140-289)
- Scripts in the portable version can no longer read your settings, library or catalog. (V140-274)
- The protected decoder now refuses to work if it can't drop its permissions, and Images refuses a decoder from a different build. A decoder that sends back garbage is shut down instead of being used again. (V140-272)
- With several Images windows open, a picture dropped into a watched folder is now converted only once, and another window takes over the watch when the first one closes. A watched folder that can't start no longer stops the others, and Settings shows why it isn't being watched. (V140-253)
- Watch folders now skip documents, archives and formats Images holds back, even when they're renamed to look like pictures, and say so in a notification. The other pictures are read by the protected decoder. (V140-252)
- Explorer thumbnails no longer open documents or PostScript files that are renamed to look like pictures. The thumbnail helper can no longer start any other program. (V140-251)
- The software bill of materials published with each release now lists every native library and tool in the package with its checksum, including the SQLite version that actually ships. Releases now need SQLite 3.55.0 or newer. (V140-257)
- Every release now has to include the bundled export encoders and quality tools, so the bundled PNG, WebP, AVIF and JPEG XL export and best-of export work right after a download. (V140-247)
- The optional whole-slide image pack is no longer in the ZIP or the installer while an OpenSlide security flaw is unfixed. You can still add it to an installed copy by hand. (V140-248)
- The ZIP and the installer now include the Images licence, the notices, and a full list of the third-party software in the release with the licence texts it needs. The About window opens each of them. (V140-246)
- A privacy reset now keeps what it cleared for 7 days so you can undo it, and the first start after that deletes it for good. Location-free copies made for the Windows share sheet now appear in the local data list and are cleared by a privacy reset. (V140-256)
- Two Images windows changing files at the same time no longer damage each other's undo history. (V140-277)
- Clearing the recovery log can now be undone, and it keeps the changes you can still undo. No backup file is ever deleted by clearing the log. (V140-255)
- Checking Content Credentials on many photos is faster, because the credentials tool is checked once per session instead of before every photo. The tool now runs with a memory limit and cannot start other programs. (V140-271)
- A photo with valid Content Credentials no longer shows as Invalid just because the creator's identity couldn't be checked. It shows as signed by an untrusted signer, with a line saying the creator's identity couldn't be verified. (V140-254)
- With "Keep the original modified date" on, adding keywords or other details to a JPEG, or removing its metadata, keeps the file's date, so a folder sorted by date no longer reorders during a culling session. (V140-266)
- Rating, labeling, face tagging, removing location or importing Google Takeout details for a JPEG shot alongside a RAW file no longer changes the RAW's sidecar. The JPEG gets a sidecar of its own. If Strip location changes the photo but cannot change its sidecar, Undo still puts the photo back. (V140-250)
- Adding keywords or other details to an Ultra HDR or multi-picture JPEG keeps its picture index correct, so other apps still find the main picture and the gain map. (V140-259)
- Removing metadata from a JPEG no longer re-encodes the picture, so quality is untouched and an Ultra HDR photo keeps its gain map. A photo turned by its orientation tag keeps that tag when everything else is removed. (V140-249)
- The viewer starts a little faster because it no longer builds the hidden tools panel at launch, about 500 controls that were never shown (about 25 ms on the development PC). (V140-244)
- The first picture shows sooner once the window is up. The picture decoder now starts while the main window is being built, where it used to start after the window was shown, so the first picture no longer waits for a decoder of its own. On a test PC the picture followed the window by about 50 ms instead of 87 ms. (V140-244)
- Strip location on a JPEG that keeps its coordinates in its own EXIF or XMP data now also removes the photo's pin from the catalog map, and Undo puts the pin back. (V140-245)
- A JPEG whose location is kept only in its XMP data or in a sidecar file now shows the location row. Strip location removes those coordinates everywhere they are kept, and one Undo puts them all back. (V140-243)
- An open photo map now moves or removes a pin when that photo's location is written, stripped or restored from the Recovery Center. It keeps its zoom and position, and you no longer have to reopen the window. (V140-242)
- The release publish is now precompiled with ReadyToRun. On the development PC the first image appears about 180 ms sooner from a warm start (727 ms instead of 904 ms) and 150 ms sooner from a cold one (1095 ms instead of 1245 ms). The viewer's workstation, background garbage collection is now set explicitly, and the app logs when the main window first renders. The release checklist records the startup baseline and the 500 ms target. (V130-06)
- Release builds now check the photo map's Natural Earth shapes. The release checklist stages them, the readiness gate fails if one is missing or differs from its pinned SHA-256, and `--system-info` and `--codec-report` list each shape file with its version and hash. Before this, a release built from a clean checkout showed its map pins on a plain background. (V140-241)
- Restoring a location change from the Recovery Center now moves the photo back to its old place on the catalog map right away.
- PNG and RAW photos whose location is saved only in a sidecar file now show it in the details panel, with the map link. Strip location removes it, and Undo brings it back.
- After you strip a photo's location, the message now offers Undo, which puts the original coordinates back exactly as they were.
- A new Photo map in the Organize menu shows every photo with a location on a world map, grouped into clusters that split apart as you zoom in. Picking a place shows its photos in the gallery, and the map works fully offline.
- The export encoders and jpegtran now run with a memory cap and end when Images ends, like the other helper programs, so a runaway encode can't use up the PC's memory or keep running after a crash.
- The Batch processor can re-pack PNG, JPEG, lossless WebP and GIF files in place without changing a pixel. Each file is decoded and compared before it is replaced, a file that wouldn't get smaller is left alone, metadata stays unless you choose Remove metadata, JPEG files can be made progressive, the run log lists the bytes saved per file and in total, and one Undo puts every file back.

## v0.2.33 - 2026-12-25

- A locked restore of the solution no longer fails after a release publish. The slideshow player now lists the same win-x64 runtime its lock file records.
- The release check takes the .NET SDK feature band from global.json, so it no longer rejects the pinned 10.0.405 SDK.
- Screen readers read the Smart Collections rule choices and Duplicate Cleanup's keep choices by their names. They used to hear the internal record text, like "SmartRuleChoice { Value = 5, Label = Five stars }".
- After recycling files in Import Inbox or Duplicate Cleanup, or after a Macro actions or Batch processor run, the finished message no longer flips back to a progress count like "2 of 2" a moment later. In Import Inbox that late count also took the Undo button away.
- The Open image and Paste buttons on the empty window now show their full tooltip, like "Open image (Ctrl+O)", where they used to show only the shortcut. Recognized text boxes on a photo say "OCR text:" or "Select and copy:" before the words.
- Screen readers now hear the labels on the viewer's chips and status areas, like the folder position, Color managed and Slideshow, along with the side panel's tool groups and the empty-state headings in several windows. Those labels were always set but never reached Narrator or other UI Automation tools.
- Printing one wide photo now starts the print dialog on a landscape page. Tall and square photos still start on portrait, and you can switch either one in the dialog.
- Semantic search can use SigLIP 2 base instead of CLIP. Import its three files in Model Manager (an int8 text model, an fp16 vision model and the tokenizer, about 474 MB together), then pick SigLIP 2 from the Model list in the Semantic Search window. Switching rebuilds the index with the new model, and vectors from the two models are never mixed. On a 20-photo labelled test set it put the right photo first for all 20 captions, where CLIP got 19. The int8 vision model was tried first and only managed 18, which is why the fp16 one is used.
- Model Manager downloads the CLIP files from a fixed revision on Hugging Face instead of the latest one, so a change upstream can't make a download fail its hash check. The notes beside those files no longer call them unvalidated.
- Merge exposures blends a bracketed set into one photo with detail in both the shadows and the highlights, through Hugin's enfuse. Select the shots in the gallery and pick Merge exposures from the workflow tools. Handheld brackets are lined up first, RAW files are developed before merging, and the result is a 16-bit TIFF saved beside the first photo that opens when it's done.
- Stitch panorama puts overlapping photos together into one wide picture through Hugin, if you have it installed. Select the photos in the gallery and pick Stitch panorama from the workflow tools. Hugin finds where they overlap, lines them up and blends the seams, with each step shown as it runs and Cancel to stop. The result is saved as a TIFF beside the first photo and opens right away. Without Hugin the window says where to get it.
- G'MIC filters work through your own copy of G'MIC. Download the command-line zip from gmic.eu, open G'MIC filters from the picture's right-click menu and pick gmic.exe once. Nine filters are ready to use, including denoise, local contrast, cartoon and pencil sketch. Each has sliders and a quick preview on a smaller copy, then Apply runs it on the full picture and puts the result on the edit stack. G'MIC runs offline in its own sandbox, and Cancel stops it.
- The export preview can find the smallest file for you. Type the lowest SSIMULACRA2 score you'll accept and click Try encoders. It tries JPEG, WebP, AVIF and JPEG XL at a few qualities each, lists every try with its size and score, then sets the format and quality to the smallest one that kept the score. It shows when the SSIMULACRA2 tool is bundled.
- File > Print several photos puts the photos you're looking at on paper several to a page. Pick a grid from one to 20 a page, or a print size (8 x 10, 5 x 7, 4 x 6, 3.5 x 5 or wallet) that fits as many as the paper holds and turns photos to fill each print. Choose the paper, orientation and margins, line photos up at the top, middle or bottom of their cell or fill each cell, and add captions, a header and a footer. The preview is built by the same code as the printed page, so what you see is what comes out. Print still sends just the open picture the way it always has.
- The size lists in the contact sheet and slideshow player windows show their names when closed instead of internal text.
- Contact sheets can be saved as PDF pages for printing. Pick Letter, Legal, Tabloid, A4 or A3, portrait or landscape, the margins and how many rows go on each page. A header and footer fill in the folder, the date and the page number. Captions are real text you can select and search, and can show the file name, size and date taken. Each photo is scaled to its spot at 300 dpi without its metadata, so a GPS position never ends up inside the PDF. The one-picture sheet works as before and can now show the date taken too.
- Watch folders run a saved batch preset on new pictures as they arrive. Add a folder, a preset and an output folder under Settings > Advanced > Watch folders and turn it on. Each file waits until it has finished copying, gets handled once (a restart doesn't redo it) and lands as a copy in the output folder, so the original stays where it was. A file that fails shows a toast and the watch keeps going. The output folder can't sit inside the watched one, and a rule with a missing folder or a broken preset says why it's off.
- Soft proofing shows how a picture will look in print. Pick a printer or press ICC profile under Settings > General > Soft proof, choose relative colorimetric or perceptual with black point compensation, then turn the proof on from the new toolbar button or the View menu. It stays on as you move between pictures, and a chip in the Details panel names the profile. The gamut warning, when you tick it, paints the colors that output can't reach in the theme's mauve.
- PNGs labelled with the newer `cICP` color tag now show the right colors. HDR ones (PQ or HLG) are mapped to SDR from their real brightness instead of looking washed out, and Display P3 or BT.2020 ones look the same as a copy tagged with an ICC profile. The Details pane names the label, and an HDR file's mastering display and light levels.
- Content Credentials show a manifest's AI disclosure (the model, its type and link, how much a person steered it, and its subject areas). Areas the credentials say were changed, such as a spot AI filled in, are outlined on the picture, and a box in the panel turns the outlines off. The IPTC AI prompt writer now shows with the other AI fields.
- AVIF and HEIC photos with an ISO gain map, and JPEG XL photos with one, now show it in the metadata panel, and exporting them warns that the copy won't keep it. The boost range comes from the ISO numbers when a photo has them, for JPEGs too.
- Ultra HDR photos that store their boost range per color channel (as libultrahdr and Lightroom do) show that range in the metadata panel again instead of leaving it blank.
- Import Google Takeout in the Import Inbox reads the .json details Google Photos puts beside each photo, even when the export came in several parts. You see the date taken, place, description and people for each photo first, then Import writes them to .xmp sidecars and Undo takes them back out. The photos themselves never change, a value a sidecar already has is kept, details files with no photo are listed, and old scanned prints keep their dates. The catalog now files a photo with no date of its own under its sidecar's date.
- People tagged in Windows Live Photo Gallery now show up. Face review fills in the name a file already gives a face, and a catalog search for a name finds the photos where Live Photo Gallery, Lightroom, digiKam or face review tagged that person. The photo isn't changed. Photos already in the catalog pick up the names the next time they change or the catalog is rebuilt.
- In Annotate, clicking a placed item selects it. Drag it to move it, and color, size and text changes apply to it before you press Apply. The new Placed items list reaches each item with Tab and the arrow keys, Delete removes the selected one, and Undo now steps back through moves, restyles and deletes as well as adds.
- The folder sort adds date taken (newest or oldest first), width, height, megapixels and random. Capture dates and sizes are read in the background, so a big folder never holds up the window, and each photo sorts by its file date until its own is read. Online-only files are never downloaded for sorting. Random keeps its order while the folder is open, and picking it again reshuffles.
- A new unticked installer box adds Convert or resize with Images to Explorer's right-click menu for photo files. Up to 100 selected photos open together in one batch window, and copies keep their metadata unless you add a strip step. Unticking it on a later install, or uninstalling, removes the entry. `Images.exe --batch <files>` does the same from a script.
- Shift capture time (File actions and the command palette) moves the date taken of a selection or folder by the same amount, to fix a camera clock that was off or to line up two cameras. It lists every photo's time now and after the shift first, moves the digitized dates along with it, skips photos with no date, refuses a result before 1826 or in the future, and one Undo puts every file back.
- View has Show on another monitor. Pick a display and the picture fills it on its own, with no controls, while you keep working in the main window. It follows the next and previous picture, zoom and pan, keeps that screen awake, and closes from the same menu or with Escape.
- Share... opens the Windows share sheet (Nearby Share, Phone Link, Mail and other apps) with the photo on screen or the photos picked in the gallery. Photos that carry a location are shared as copies without it, the same as email drafts, and those copies are cleared after a week.
- File actions has an Open with menu. Add the programs you use (an editor, say) and send the photo on screen, or up to 25 photos picked in the gallery, to one of them in a single launch. Programs can be removed from the same menu, and one that's been uninstalled gives a message instead of doing nothing.
- The update check, the batch window's list of operations, and messages from moving and copying files, Picasa import, renaming, Recovery Center, archive books, wallpaper and email drafts can now be translated like the rest of the app.
- A plugin can now only leave pictures, sidecars and text files beside a photo, up to 32 files and 1 GB. Shortcuts, programs and other files it makes are left out and named in the result. Plugin runs also take turns, so one run can't read another's work folder.
- Export and batch processing can keep each file under a size you type, like 1 MB or 500 KB, for upload forms with a cap. They use the highest quality that fits up to the one you picked and only make the picture smaller once quality reaches 40. The status line says which quality and size were used. If a picture can't get under the limit, nothing is written and you're told why.
- Drag a filmstrip or gallery thumbnail, or a whole gallery selection, onto Explorer, an email or another app to drop a copy of the files. Light Table tiles drag from their name. The originals are never moved.
- New built-in collection, "On this day". It lists photos taken on today's date in earlier years, the latest year first, and February 29 photos show up on February 28 in other years. It never opens or notifies by itself.
- After you recalibrate the monitor or switch its color profile in Windows, the viewer uses the new profile as soon as you return to the window, without needing to move it.
- With more than one monitor, Set as desktop wallpaper can fill a single display and leave the others as they are. The existing layouts still change every monitor.
- Set as wallpaper uses the picture as you see it. RAW, PSD, SVG and other files Windows can't draw, plus turned or edited pictures, are handed over as a PNG instead of a copy that could leave the desktop black. It also no longer holds up the window while it works.
- The window opens again on the monitor it was closed on, instead of always the main one. If that monitor has been unplugged, it opens fully visible on the main monitor.
- Typing a filter, clearing it or changing the sort in a gallery of tens of thousands of photos no longer stalls the window.
- New setting, "Keep the original modified date". Saving over the original, a lossless turn or crop, and applying edits to a selection leave the file's modified date as it was, so old scans don't jump to today in a date sort. Thumbnails and the library still pick up the change. It's off by default.
- With zoom lock on, the next picture keeps the spot you were looking at as well as the zoom, so a burst can be compared detail by detail. A picture of another size keeps the same relative spot, kept inside its edges.
- A zoomed picture pans sideways with a two-finger sideways swipe on a touchpad or a tilt of the mouse wheel, no Shift needed.
- Photos whose EXIF date was stripped (WhatsApp, screenshots) get the date from their file name, such as `IMG-20240131-WA0007.jpg`, in the library and the Details pane, which notes where the date came from. Impossible or future dates in a name are ignored, and the file isn't changed.
- AI features try a graphics card's DirectML path before the generic WebGPU one that newer Windows ML builds offer first. A vendor's own NPU or GPU provider still comes first, and the CPU stays the last fallback.
- The gallery filter finds photos that are missing something: `tag:none`, `location:none` and `date:none` list photos with no keywords, no GPS position or no capture date, and smart collections have the same three switches.
- The Explorer thumbnail handler no longer starts its decoder without the memory cap when Windows won't set one up, and it always deletes its temporary copy of the file, even when a decode runs out of memory.
- A new privacy switch, Keep Images out of screenshots and Recall, asks Windows to leave every Images window out of Recall snapshots, screen sharing and screenshots. It's off unless you turn it on, and the setting says it also hides the window from your own screenshots and possibly from magnifiers.
- Sakura `.svslide` slides stay closed with the current OpenSlide Lab Pack, whose bundled SQLite is older than the release that fixed flaws a crafted slide could reach. The viewer names the file and says a newer pack opens it. Other slide formats open as before.
- A motion photo video that fails to save partway no longer leaves a partial video beside the photo, and batch and macro previews no longer create an empty output folder (they now work beside photos in a read-only folder too).
- Paths in the `\??\` form, such as one pointing at a network share, are refused by listen mode, the command line and Recovery Center restores, the same as the `\\?\` and `\\.\` forms already were, before anything touches the disk.
- Importing a settings file that switches off backups before writing, or the prompt before the first write to an original, now names that setting beside Undo. A number given for a setting that takes a name is refused as invalid.
- Metadata templates no longer replace a template file that couldn't be read. It's kept under a dated name before the first save, a damaged entry is passed over, and a template change that can't be written to disk says so.
- Batch rename goes around a sidecar left behind at a new name, adding the next free number, instead of failing and rolling every rename back.
- Moving photos to another drive with Move to or an import that moves the originals no longer reports a move when Windows left the original behind. The original stays put and the move is reported as failed.
- A GPX track point with a bad latitude or longitude no longer takes the next good point down with it when matching photos to a track.
- Library folders that moved or got renamed can be pointed at their new place with Locate folder in Search by meaning. Ratings, keywords, faces, text read from photos and search data stay attached with no rescan, and a folder holding different photos is refused with nothing changed. `--catalog-root-relink <old folder> <new folder>` does the same from the command line and exits 2 on a refusal.
- The crop tool has a Straighten slider for leveling a horizon by up to 15 degrees either way. The picture turns inside its frame with a grid over it, the crop only ever keeps picture (never blank corners), and the slider settles on zero near level. It works from the arrow keys, Reset puts it back, and Apply saves the turn and the crop together.
- PDF, PostScript, EPS and Illustrator pages stay sharp when you zoom in. Once the zoom settles, the page is drawn again from the document at that size (up to 8,192 pixels on its long side), the way SVG drawings already were, so text and line art no longer go soft past 100%.
- A solid 7z or RAR book with a huge, highly compressed file ahead of its first page is now refused like an oversized page. Reaching that page meant unpacking the whole file first, with no limit, and the neighbor preload could do it just because the archive sat beside the photo you were viewing.
- Comic books and archives saved by 7-Zip at its Ultra setting open again. Images refused any whose pictures add up to more than 64 MB with a "dictionary history" error, because the archive library's memory limit sat below the dictionary Ultra writes.
- Canceling an upgrade at the "programs in use" page no longer leaves you with no Images at all. The installer used to remove the old version before that page and before it copied anything. It now installs over the old version, and Explorer's thumbnail handler is no longer at risk of being deleted at the next restart after an upgrade.
- Clicking a filmstrip thumbnail, dropping or pasting a file, opening one from Explorer or a search result, or opening a recent folder no longer freezes the window while a big photo decodes. The picture loads in the background the way the arrow keys already did. Opening a long list of files, like a folder tree or a collection, also checks the files in the background.
- A RAW file Images can't decode, like a Nikon HE or HE* file or one whose sensor data is cut off, now shows the camera's own preview from inside the file with a "Camera preview" label instead of an error card. The quick first look at a RAW also uses the largest preview the camera stored, so Canon CR3 files get one at all, and other RAWs no longer start from a tiny thumbnail.
- A first library scan of a big folder saves as it goes. Closing Images partway used to throw the whole scan away so the next start began again, and now it carries on from where it stopped. Photos saved into the folder during a scan no longer restart it either. The scan finishes, then one more picks up the new files.
- When the network share or drive of the folder you're viewing drops, the picture and the folder's list stay up with a note, and Images reconnects on its own once the folder answers again. The picture used to vanish as if every photo had been deleted, and the folder stopped updating until you opened it again.
- Turning a picture a quarter turn fits the turned picture in the window. A landscape photo turned upright used to keep its landscape size and lose its top and bottom, and Fit, Fit width, Fit height and Fill all measured the sides it had before the turn.
- 1:1 shows one picture pixel per screen pixel on a display scaled to 125%, 150% or 200%. It used to count in Windows' scaled units, so at 150% each picture pixel covered one and a half screen pixels and photos looked soft just when you were checking sharpness. Moving the window to a monitor with other scaling keeps 1:1.
- With Reuse window on, opening a large RAW, TIFF or PSD from Explorer no longer starts a second window. The open window now says yes as soon as it has checked the file, then loads it, where it used to answer only after the picture was decoded, by which time the new launch had given up and opened its own.
- Canceling a macro or a batch export partway now lists the files it already did. A canceled macro used to show only "canceled" while its renames and strips were real, and Undo renames now puts back exactly the files it renamed before you stopped it.
- Removing duplicates and recycling from the Import Inbox send files to the Recycle Bin a hundred at a time, off the window's thread. A few thousand files used to go one by one with the window frozen, which could take hours once the bin was large. The window now shows how far it has got, and duplicate cleanup can be canceled between batches.
- Email drafts leave out where the photo was taken. The attachment is a copy without its GPS position, as the web gallery already does, and a Make with location button on the notice attaches the original instead. A draft that fails partway no longer leaves a half-written file behind.
- The portable ZIP now keeps its settings, library and caches in a Data folder beside Images.exe, so the whole folder can travel on a USB drive. A copy that already kept its data in the usual place carries on there, a read-only folder falls back to it, and About shows which folder is in use.
- The installer is built with Inno Setup 6.7.4 or newer. Older 6.7 builds handed Setup's redirection guard on to Images when the installer started it at the end, so that first run could fail to open some folders.
- Animated GIF, WebP and PNG files play at the speed the file sets. Each frame used to wait for the previous one to finish drawing, so fast animations ran about half again as long as they should. A slow draw now skips a frame instead of stretching the whole animation.
- Photos a camera saved in its Adobe RGB mode without an embedded profile now show their real colors, in the viewer and in thumbnails. They used to be read as sRGB and looked pale.
- Scans and exports that carry only the digitized date now get that date in the library, the Details pane and GPX matching, as rename patterns already did. Photos already in the library without a date pick it up on the next scan.
- Photos shot above ISO 65535 show their real ISO in the Details pane and in smart collections. The standard EXIF field tops out at 65535, so the real value now comes from the camera's 32-bit field.
- Images won't run a Bio-Formats build older than 8.5.0, since those have a security flaw in how they read file metadata (CVE-2026-22186). Settings says which version it found and what to get instead.
- Catalog backups made by upgrades and catalogs set aside after damage now count in the local-data list and are cleared by a privacy reset. After an upgrade only the newest backup is kept, where every upgrade step used to leave a full copy.
- The recent-folder list no longer waits on a network share that's asleep. The window opens straight away, and a folder that doesn't answer stays in the list marked as not available instead of disappearing.
- The library no longer rescans every folder every 30 seconds. It checks which folders are connected and scans only when one comes back or goes away, so a big library or a NAS gets to rest and its drives can sleep.
- Open folder now lists the tree in the order the Sort menu shows. Name order counts numbers the way Explorer does, so IMG_2 comes before IMG_10, and each folder's photos stay together. Picking the sort the menu already shows now sorts a set of dropped files too.
- A scanner driver that fails no longer closes Images. The Scan window says no scanners were found, or that the scan failed, and stays open.
- Folder walks skip the Recycle Bin, System Volume Information and the `._` files macOS leaves on cards and shares. Opening a drive used to fill the gallery with broken tiles, File Health flagged them as damaged, and a duplicate scan could pair a photo with its own deleted copy.
- If another program deletes the open photo while Images is busy with an export or a batch, the name no longer jumps to the next file while the old picture is still on screen. The next photo loads when the work ends.
- A full disk or a settings file held by another program at startup no longer resets your settings. Images leaves the file alone and runs on defaults for that session. Only a file that is really damaged is set aside.
- One oversized XMP sidecar no longer stops the library from updating. A sidecar over 16 MB used to end every scan without a message, and new photos stopped appearing until the file was removed.
- A folder that can't be read for a moment, such as a dropped network share or one that answers access denied, keeps its place in the library. Its photos used to be treated as deleted and everything worked out for them was thrown away.
- Paste no longer closes Images when another program is holding the clipboard, which happens with remote desktop sessions and clipboard managers. It says the clipboard is busy and you can paste again.
- Building the search index while a library drive is unplugged no longer removes that folder from the library. The folder and everything known about its photos used to be dropped, and didn't come back when the drive did.
- Rebuilding the search index reads only the photos that changed since last time. A photo the model can't read keeps the entry it had and is counted as failed, and canceling keeps the work already done. Every rebuild used to start from nothing.
- Photos whose GPS position is stored as signed numbers show up on the map. Some phones write latitude and longitude that way, and those photos had no location in the Details pane, the catalog, town names or trips. Matching a GPX track now sees that they already have one, and removing the location removes it.
- A slideshow keeps the screen on. Windows used to blank the display on its idle timer partway through, in the app and in an exported slideshow. The request ends when the slideshow pauses, stops or closes, and an exported slideshow drops it once the last picture is up.
- Library scans, Open folder with subfolders, batch sources, duplicate cleanup, the file health scan and the Import Inbox now find photos in OneDrive and other synced folders. They used to skip every folder Windows marks as a reparse point, and every folder a sync provider manages is one, so a Pictures folder kept in OneDrive could come up empty with no message. Symbolic links, junctions and mount points still aren't followed.
- Online-only files in OneDrive and other synced folders stay in the cloud. Opening one picture used to let preloading and thumbnails download its neighbors, and a library scan could pull down a whole folder. Background work now leaves them alone and each scan says how many it skipped. The filmstrip shows a cloud mark on them, with the provider's own thumbnail when Windows already has one. Deleting one tells you to restore it from your cloud provider's recycle bin, since Undo can't bring it back.
- The optional OpenImageIO tools now run offline, in the same container as plugins, on a copy of the picture. A hostile DPX or EXR that got control of the tool could have reached your files and the network. Multi-part and deep EXR stay on the built-in decoder while the bundle's OpenEXR is older than 3.5.5, and Settings says so. A file with the wrong extension is no longer handed to another decoder in the bundle. The export preview's score tools run in that container too.
- About and the system report check the Windows codec extensions against Microsoft's fixes through December 2026. HEIF, HEVC and WebP extensions with known flaws used to pass as fine, and an up-to-date Windows 10 PC got a Raw Image Extension warning it could never clear. They also say when Windows itself is missing its newest codec fixes, and name the month.
- Content Credentials are checked with c2patool 0.29.1. It catches a kind of file that was changed after signing and still read as trusted with the older tool. A c2patool older than 0.28.0 is now reported as too old.
- A Picasa import can be undone. Undo in the Import Inbox puts every sidecar it changed back the way it was and removes the ones it created, and the import shows up in the Recovery Center. It also keeps the face regions digiKam, Lightroom or face review already wrote and adds Picasa's beside them. It used to replace them. A sidecar that stored its rating as an element no longer ends up with two ratings.
- Five inputs that could close the app now give a message and leave the window open: a damaged .svgz in a batch, macro or rename preview, a huge number in the GPX camera offset box, a contacts.xml over 16 MB during a Picasa import, a JPEG whose list of extra pictures points near 4 GB, and a hand-edited web gallery list.
- Web gallery thumbnails of Display P3 and Adobe RGB photos keep their color. They came out duller than the large copy beside them.
- Web gallery export leaves other files alone. A folder that already has its own index.html, or pictures under the names the gallery would use, gets the gallery in a new "gallery" folder inside it, and the result says so. It used to replace that index.html. A hand-edited gallery list can no longer point the cleanup at a picture outside the gallery's own two folders.
- Undo after a metadata template, a GPX match, a macro or an import now puts back every file, however many there were. The undo copies of a run over several files are kept until the next one starts. They used to be trimmed to the size limit while the run was still going, so its first files could lose theirs. When one run's copies are larger than the limit, the result says how much space they take.
- A sidecar or embedded XMP packet with thousands of elements nested inside each other is refused as damaged. Reading one could close the viewer without a message.
- Gallery and filmstrip thumbnails of EXR, HDR and PFM pictures are tone mapped the way the viewer shows them, with the chosen curve or with the OpenColorIO view when that's on. So are batch copies of them to JPEG, PNG and other display formats. Before, anything brighter than white was clipped. Those thumbnails are made again once.
- DICOM whole-slide images open through the OpenSlide Lab Pack. Opening any file of a slide's series shows the whole slide with all its zoom levels, and a folder lists each slide once. Other DICOM files open the way they always did.
- Gallery and filmstrip thumbnails show a picture's saved edits and RAW develop settings. The thumbnail changes as soon as an edit is saved and goes back to the plain one when the edit is removed. Edited pictures you haven't opened yet get one too, such as a folder that arrives with edit sidecars from another PC or after the thumbnail cache is cleared. A picture whose edits include a filter plug-in, or a camera raw, shows its plain thumbnail until you open it. Pictures without edits keep the thumbnails they already had.
- The Batch processor can run a C# script as a step. Pick "C# script" in the operation list and name a script you've turned on in Settings. It gets the picture as the steps above it left it and hands its result to the steps below, with the same time and memory limits and the same offline sandbox as in a macro. Preview and dry runs never run it.
- A fax page that stores different resolutions across and down (a standard fax is 204 x 98 DPI) now shows at the paper's proportions at every zoom instead of squashed to half height. Multi-page fax TIFFs and DCX files do too. The loupe, pixel readout, selection and crop still work on the file's own pixels. It used to change shape as zoom crossed fit, with the loupe and overlays off the picture past fit.
- A very large picture shown from zoom tiles takes the mouse over the whole picture. On a wide panorama the wheel and drag used to work only in a square in the middle, which also swallowed clicks above and below the picture.
- Pictures that open through ImageMagick or Ghostscript (PSD, HEIC, PDF pages, animated GIFs and the rest that Windows can't decode itself) are now read by the same low-integrity helper as thumbnails, not inside the viewer. If a damaged file crashes the decoder or makes it hang, that one picture shows an error and Images keeps running. Opening a 24 MP photo takes the same time as before. The zoom tiles of a very large picture are cut in that helper too, and so are the quick reads of a file's size, orientation and page count. If the helper stops while it cuts the tiles, the picture still shows at a smaller size with a note saying so.
- Copy to folder copies a RAW+JPEG pair as one photo, the way move, rename and delete already treat it. Both files and their sidecars land in the destination under a name that's free for both.
- Switching a RAW+JPEG pair between its RAW and its JPEG no longer reloads every thumbnail in the folder strip. Only that one tile changes.
- High Contrast now has one control, the Theme list. The separate "Prefer high-contrast surfaces" switch is gone, so picking another theme always takes effect. If you had it ticked, your theme becomes High Contrast. While Windows High Contrast is on, the Theme list says that Windows decides.
- Undo after a duplicate cleanup or another grouped change now names any file it couldn't bring back because it had already been emptied from the Recycle Bin or quarantine.
- Export slideshow as a player (Workflow tools menu and the command palette) saves the pictures you're looking at as one .exe that plays them full screen on any Windows 10 or 11 PC, with your timing and start-over choice. Nothing gets installed, the player never goes online, and location and camera details stay out of the pictures.
- A reference board group can be resized without dragging its corner grip. Pick the group, press Resize, then click where its bottom-right corner should go.
- Tool window dividers can be moved without dragging. Right-click one for Move divider left and Move divider right, or focus it and use the arrow keys.
- Zoom tiles of a very large TIFF or other picture that needs no tone mapping are reused when it's opened again. Before, an 8-bit TIFF's tiles were rebuilt on every open.
- Zoom tiles of a very large HDR picture are rebuilt after the tone-map operator, the OpenColorIO view or its display changes, instead of keeping the old look until the cache was cleared.
- With the OpenColorIO view on, the Details panel shows a "Color managed" or "Not color managed" chip beside the decoder, in place of the words at the end of the status text. The HDR desktop note no longer depends on the English status text, so it keeps working in other languages.
- The OpenColorIO view now has a Display P3 version. It's picked automatically when the monitor's color profile is Display P3 and Windows' Advanced Color is off, and a new "OpenColorIO display" setting can pin it to sRGB or Display P3.
- EXR files saved in ACES (AP0 or AP1), P3, Rec.2020 or other primaries now show their own colors. The file's chromaticities are read from its header, and the picture is converted with the matching matrix, both through the OpenColorIO view and before the usual tone-map curve.
- A new setting, "Build huge TIFF tiles a band at a time" under Settings > Advanced, builds the zoom tiles of a very large TIFF from a band of rows at a time, so a 30,000 x 30,000 scan needs about 100 MB instead of several gigabytes. It's off by default.
- JPEG thumbnails decode at a reduced scale before they're shrunk, which takes less than half the CPU time and memory they used to.
- Whole-slide images fill the screen about three times faster. Tiles between stored levels are shrunk with a cheaper area average, and they're read by several decode hosts at once, apart from the thumbnails.
- Whole-slide images are color managed from the slide's own ICC profile when color management is on, and the Details panel shows the slide's label, macro and thumbnail images.
- A whole-slide scan the OpenSlide Lab Pack can't read, such as a fluorescence Leica SCN, now says which file failed and why, instead of a raw decoder error.
- Whole-slide images get gallery and filmstrip thumbnails, read from the slide's smallest stored level, so a slide wider than 32,768 pixels no longer shows a failed tile. A huge tiled TIFF the picture decoder can't read falls back to the same path.
- The RAW develop panel has a tone curve. Darks, Midtones and Lights raise or lower the quarter, half and three-quarter tones in linear light, keep the color and leave detail above white alone, and the preview and the export match. Develop steps saved before still open the same.
- Plugins and C# scripts now run offline. Their programs start in a Windows AppContainer with no network access, loopback included, and can reach only their own folder and the run folder, so a plugin or script can't send your pictures anywhere or touch your other files. No administrator rights are needed.
- Translations now reach the codec and runtime summaries in About, the main viewer's status and progress lines, Recovery Center descriptions and restore results, and the zoom toast's mode name. A translated failure toast still shows in the error color.
- A folder where many thumbnails fail no longer refreshes the gallery once for every failed tile, so moving through it with the arrow keys keeps its place.
- Explorer can show thumbnails for PSD files, and for RAW, JPEG XL, AVIF and HEIC photos when Windows has no codec for them. Tick "Show Images thumbnails in Explorer" in setup, or run `regsvr32 Images.ThumbnailProvider.dll` from the portable folder. Formats that Windows or another app already previews are left alone. Every picture is decoded by the low-integrity helper Images already uses, never inside Explorer. A file it can't read keeps the generic icon, and turning the option off removes every key it added.
- Photoshop-compatible 8BF filters can be run. Point Edit > 8BF filters... at the folder that holds them, pick one and its own dialog opens over the window. Each filter runs in a separate 64-bit helper, so one that crashes or hangs never takes the viewer down, and Cancel ends it. The result goes on the edit stack, where you can turn it off again. 32-bit filters are listed as not supported. Filters are hosted through PSFilterHost by Nicholas Hayes (MS-PL).
- Scan a page from a TWAIN scanner with Scan... in the viewer menu or the command palette. Pick the scanner, use its own settings dialog or skip it, and the page is saved as a PNG in Pictures\Scans (or a folder you choose) and opens right away. Without scanner software installed, the window says so. Scanning goes through soukoku's NTwain (MIT).
- "Sync view with other windows" in the viewer's View menu keeps zoom and pan in step between Images windows on one PC, say one per monitor. Windows of different sizes show the same part of the photo, and turning sync off in one window turns it off in all of them. The windows talk over a pipe only your account can open, never a network port.
- Export a set of photos as a web gallery from the batch window: one `index.html` with a lightbox (click, arrow keys or swipe) plus thumbnail and large copies. It opens straight from a folder with no network access, captions come from each title or file name, GPS is stripped from the copies, and exporting to the same folder again only replaces its own files.
- Export preview shows SSIMULACRA2 and Butteraugli scores beside the quality slider when the libjxl score tools are staged, so a quality number reads as what it actually costs. Changing the quality rescores on its own, and big photos are scored on a full-size center crop to keep it quick.
- Match to GPX track places photos from a camera without GPS on a phone, watch or logger track. Set the camera clock offset and the max gap, check the list of times, positions and distances to the nearest track point, then write them all with one Undo. Photos outside the track, in a long gap or already located are listed and left alone.
- The batch processor opens again. Its quality slider reported a change while the window was still loading, before the controls it updates existed, and the window failed to open.
- Right-to-left languages now mirror every window (menus, panels, tabs and the nav rail) while the photo, its overlays and thumbnails stay the right way round. Arabic and Hebrew file names open, page and rename normally.
- A Paranoid Mode prototype, off by default, can decode still WebP pictures with libwebp compiled to WebAssembly, which can't reach files, the network or anything else on the PC. It needs a locally built module and isn't part of the download yet.
- DPX, Cineon, and EXR files with several parts or deep samples can open through OpenImageIO once its tools are staged and the setting is on. Every EXR part becomes a page, DPX and Cineon files show OpenImageIO's full header listing, and the Compare menu can measure the pixel difference to another file.
- OME-TIFF and ImageJ hyperstacks get Z slice and time point sliders, a switch per channel and a darkest/brightest range in the side panel. The channels you leave on blend in false color, so a 3-channel, 20-slice stack no longer reads as 60 unrelated pages. Other multi-page TIFFs keep their page list.
- Microscopy files (Zeiss CZI, Leica LIF, Nikon ND2, Olympus OIB/OIF/VSI, Imaris and others) open once you point Settings at a Bio-Formats tools folder and Java. Each file is converted once to an OME-TIFF in a separate process with time and memory limits, then opens with all its pages. Without the tools, opening one says what's missing.
- Model Manager now says which models only the command line uses so far (object detection, orientation, aesthetic, scene and safety) and names the switch for each, so importing one no longer looks like it should change something in the app.
- The release diagnostics check with the jpegtran requirement no longer fails a correct build. It expected an older jpegtran than the one the bundle script stages.
- A photo's coordinates now have a copy button, an Open in OpenStreetMap link that opens your browser only when you click it, and Strip location beside them, in the details panel and the HUD. Stripping the location of a JPEG whose camera data held nothing else now really removes it.
- Type a photo's coordinates, like 45.5, -122.6, in the details panel. JPEGs get them in their own GPS data with the picture untouched, other files get a sidecar, the catalog's map follows, and Undo puts back the old place or none.
- Edit a photo's title, description, keywords, creator, copyright, city, state, country and capture date right in the details panel. Changes save a moment after you stop typing, Lightroom and digiKam read them, and each save can be undone.
- EXR, HDR and PFM images can now be shown through the ACES 2.0 film look from OpenColorIO, turned on in Settings under General. The status bar says whether a picture used that look or the simple tone curve.
- WebP files written through the optional cwebp encoder now keep the picture's color profile, EXIF and XMP. When an optional encoder can't start because the Microsoft Visual C++ runtime is missing, export now names that runtime. The encoder bundle now carries the license text of every library each encoder contains, and the codec report lists every encoder.
- A single click in crop mode no longer leaves a tiny live crop that Enter would save over the file. A press only becomes a crop or selection once the pointer reaches another pixel.
- Everything you used to drag now has a way to do it with clicks. Crops and pixel selections take typed left, top, width and height values, and get Largest crop and Whole picture buttons. Measure with two clicks sits in the inspector, and a zoomed picture shows pan buttons. Annotation shapes and perspective corners go down with a click to start and a click to finish. The reference board has a Move button, and export preview's Widen original and Widen preview buttons move the comparison split.
- Perspective correction opens again. It failed before the window appeared whenever the picture loaded.
- Whole-slide images (Aperio, Hamamatsu, Leica, MIRAX, Philips, Sakura, Ventana) can be opened as an opt-in Lab Pack. Turn on Settings, Advanced, Open whole-slide images, and stage OpenSlide with scripts/Prepare-OpenSlideBundle.ps1. Slides are read tile by tile in the thumbnail decoder's separate process, so a bad slide can't take the viewer down.
- Creator, copyright, credit and contact details can be saved once as a metadata template in the details panel, then written to the open photo or the whole folder in one step. JPEGs get the values in their own XMP and IPTC data with everything else copied byte for byte. Other files get an XMP sidecar. Each file is backed up first, the whole apply is one Undo in the Recovery Center, and values a photo already has stay unless the template says to replace them.
- `{date}` in macro and batch rename patterns now means the day the photo was taken (from EXIF), falling back to the file's modified date when there's none.
- Organize > Rename from pattern renames the folder, or the pictures picked in the gallery, from a pattern built out of tokens (capture date and time, camera, a counter with its own start and digits, the old name). Every new name shows before anything moves, a name that's already taken gets a number, RAW+JPEG pairs and sidecars move with their photo, and one Undo reverts the whole batch. Two files trading names go through a temporary name, and a failure partway puts everything back.
- RAW thumbnails come from the preview the camera stored in the file whenever it covers the tile, instead of a full decode. 100 thumbnails from Canon, Nikon and Sony files went from 294 seconds to 12 on the same PC. Files without a large enough preview are decoded as before.
- A damaged photo library no longer switches the library off without a word. Images keeps the unreadable catalog under a dated name, starts a new one that watches the same folders when they can still be read, and says so in a toast. A catalog another program has open is left alone and tried again, and the search window's status bar says it's in use until it opens.
- After Apply in Adjustments (including RAW develop), Effects, Annotations, Perspective, Resize, Auto enhance, the exposure brush, red-eye or retouch, the open picture shows the change at once instead of after it is opened again. The compare view shows a RAW developed by its develop step.
- Text in photos can be searched. Turn on "Make text in photos searchable" in Settings and Images reads the words in your catalogued photos with Windows OCR in the background, with a Pause button and progress in Settings. Then "Find text in photos" in the search window finds a screenshot, receipt or sign by a phrase. Photos that haven't changed aren't read again, the text stays in the local catalog, and a privacy reset clears it.
- "Find similar photos" in the image menu and the command palette lists the indexed photos that look like the one on screen, and "More like this" does the same from any search result. An indexed photo reuses its stored match data, and a photo outside the index is read once and kept.
- The thumbnail decoder, export plugins and the script host are now created inside their job object, so they are under its memory cap and can't start another program even in their first moments, and they inherit only their own three pipes.
- A new setting makes the mouse wheel step to the next or previous picture, with Ctrl and the wheel zooming. Both new settings are off by default.
- Settings can now open pictures in the window that's already open instead of starting a new one each time. A second launch hands its file over, brings the window forward and exits. Peek, the command-line tools and a stuck window still start normally.
- The privacy and integration policies now describe C# script actions: the scripts and script-runs folders, the Roslyn compiler that runs them, and that a script runs with your rights, at normal integrity, and can use the network.
- Camera RAW photos can now be developed in Adjustments. Pick as-shot or auto white balance and set temperature, tint, exposure, highlights and shadows. The RAW file itself never changes, the photo opens developed, and Save a copy exports it in full quality from the RAW data.
- You can write small C# scripts and run them on many pictures as a step in Macro actions, with samples that invert colours, add a border or rename photos by the date they were taken. Each script stays off until you turn it on in Settings, runs in its own process with time and memory limits, and shows the line of any mistake.
- You can add your own export programs in a plugins folder and turn each one on in Settings. Each one runs on a copy of the picture with a time limit, and turns itself off if its files change.
- A picture opened from File Explorer now steps through its folder in the order that Explorer window shows: by date modified, size, name in either direction, or grouped by type. If Explorer doesn't answer within 200 ms, your saved sort applies, and picking a sort in Images still takes over. Settings has a switch for it. The Explorer-like name order also follows the Windows policy that turns off numeric name sorting.
- Animated PNG (APNG) files now play, with every frame, delay and loop count, whether they end in .png or .apng. Before, only the first frame showed. Export also warns that an APNG's animation won't carry over.
- Pop-up messages, the gallery item count, filmstrip positions, Settings clean-up messages, macro results and the status lines in several windows can now be translated, and counts read correctly for one item or many.
- Deleting, clearing caches or the reference board, resetting local data and importing settings now happen right away, with an Undo button in place of a question first. Deleting a RAW+JPEG pair works the same way, and one Undo brings back both files and their sidecars. Rotating or cropping a JPEG that needs edge trimming re-encodes it at once and offers Undo or "Trim instead", and the app remembers your choice.
- Export Workbench now saves from the original file with its edits instead of the 8-bit picture on screen, so a 16-bit TIFF keeps its bit depth, color profile and EXIF. A new checkbox drops EXIF, IPTC and XMP when you'd rather not share them. Workbench, Save a copy, batch and macros also warn before writing when a photo's HDR gain map won't make it into the copy.
- The interim Content Credentials trust lists now ship with the full Apache-2.0 license text that their license asks for.
- A file changing in a big open folder no longer freezes the window. The folder is read in the background now, and the thumbnail strip takes the new list in one step instead of one tile at a time. Crop and rotate save on a background thread too, and the status chip shows a Cancel button until the new file replaces the old one.
- Export can use bundled encoders for PNG, WebP, AVIF and JPEG XL, which often make smaller files, with settings for each format such as effort, speed and lossless mode. Without the encoders, export works exactly as before.
- Face and object regions saved in a photo (by Lightroom, digiKam, Picasa, Windows Photo Gallery or Images itself) now move with the picture when you rotate, flip or crop it, whether the edit is lossless or not. A region cropped away is dropped, the photo's own .xmp sidecar gets the same change, and undoing the edit from Recovery Center puts the old regions back.
- Content Credentials can now be checked without installing anything. Release builds carry the official c2patool (pinned by hash) next to the C2PA trust lists, so a signed photo shows whether its signer is trusted.
- A folder no longer shows every thumbnail as failed when the thumbnail helper beside the app is incomplete. Without all of its files, thumbnails decode inside the viewer as before.
- A new setting, off by default, shows a RAW file and a JPEG with the same name as one photo, with a RAW+JPEG badge and a button to switch between them. Deleting, moving or renaming that photo acts on both files and their sidecars, and one undo brings them all back.
- Images now ships the C2PA trust lists, so once the Content Credentials reader is installed it can tell a known signer from an unknown one without going online.
- A window test that fails or hangs now ends after a time limit and no longer holds up the tests after it.
- Zooming in past the fitted view shows the photo's real pixels again, so a large photo is sharp at 100% and above instead of showing an enlarged copy of the fitted view.
- Wheel zoom, dragging, double-click and the middle-button magnifier work on still photos again. The empty bands around a photo still leave the pointer to the window behind it.
- Pictures can be found by sketching their colors. Open Semantic Search, paint a few colors on a 4 by 4 grid under "Search by color layout" (a blue sky over green grass, say) and the catalog lists pictures whose colors sit in those places, closest first.
- Still WebP pictures now go straight to the Windows WebP decoder, which Windows Update keeps patched, instead of first being read by the WebP library bundled inside ImageMagick. Animated WebP files still play, and a file Windows can't decode still opens through ImageMagick.
- Screenshots, receipts and documents now sort themselves into built-in Screenshots, Receipts and Documents smart collections when the catalog scans a folder. Screenshots go by their file name or a screen-sized PNG, and paperwork goes by how much text Windows OCR finds on a paper-colored picture. A new Kind rule lets your own collections use the same sorting, and "Not a screenshot, receipt or document" in the viewer's right-click menu or the command palette takes a wrong guess out for good.
- Thumbnails are now made by a separate, locked-down helper process, so a damaged or hostile picture in a folder can no longer freeze the viewer or take it over. If the helper fails on a file, only that thumbnail is missing and the rest of the folder still loads.
- The test suite now passes in a fresh copy of the code on any drive, and tests that need an optional tool now say how to add it when they skip.
- The release check now refuses a release that includes the Ghostscript runtime without the matching Ghostscript source archive, so each such download comes with the source code its AGPL license requires. The software bill of materials and provenance file name that archive.
- Photos with a GPS position now show the town they were taken in, with its region and country (for example 'Venice, Florida, United States'), under the coordinates in the metadata panel. The names come from a GeoNames table that ships with the app, so nothing is looked up online. About and --system-info list the table and its CC BY 4.0 credit.
- Smart collections can now require a camera, a lens, an ISO range, a map area (south, west, north and east edges, which may cross the date line), a color label and a range of face counts. Faces are the regions saved in a photo's XMP sidecar. Collections saved by earlier builds load and match the same photos.
- Holding Next or Previous now scrubs through a folder. After the key has been down for a moment, the viewer steps through the folder thumbnails, faster the longer you hold, and decodes the full picture only when you let go. A single press works as before.
- Reading a comic series no longer stops at the end of each volume. Next on the last page of a CBZ, CBR or other archive book opens the next one in the folder at its first page, and Previous on the first page goes back to the end of the one before. Right-to-left and continuous reading roll over the same way, and a folder with a single book behaves as before.
- Smart collections no longer carry a hidden search-text rule. It could only be added by editing the file by hand and never narrowed the results. Collection files that have one still load and match the same photos.
- Model Manager now lists the files in its folder that no current model uses, such as the two retired LaMa repair models (up to 300 MB), with their size and a Delete button for each.
- Setup's optional OCR download no longer starts by itself on an upgrade. A silent install runs it only when /TASKS or /MERGETASKS names windowsocr, and the box starts unticked every time. A language that is already installed is checked on the PC without asking Windows Update, setup stops waiting after 15 minutes, and the privacy policy now names the regional-format language it can ask for.
- Photos with an HDR gain map get a Show HDR gain map button under More details in the side panel, next to the decoder. It reads Hide HDR gain map while the overlay is on.
- A rename can be undone again. The rename toast now has an Undo button. The list of recent renames that held the only Undo had been hidden since the viewer's July redesign.
- A new Show HDR gain map toggle (viewer menu and command palette) lays the gain map of an Ultra HDR, Apple or ISO 21496-1 JPEG over the photo in grayscale, so you can see where an HDR screen adds brightness. It's off for photos without one and turns off when you move to the next photo.
- The migration guide now lists exactly which sidecar fields the library reads (rating, keywords, color label and pick flag), and the docs no longer describe the removed photo repair feature as shipped.
- Rate a photo 0 to 5 stars, give it a color label, or mark it as a pick or a reject, from the viewer's right-click menu, the command palette or any Light Table tile. The marks go into the photo's XMP sidecar the way Lightroom, Bridge, darktable and digiKam read them, and the catalog shows the change right away. Rotating one linked Light Table tile now rotates the others too.
- Contact sheets and smart collections open from the menu. A contact sheet lays out the photos you are looking at, and a smart collection saves a search and opens its matches in the gallery.
- Model Manager no longer offers the two large photo repair models, which no part of the app could use.
- The Tab key moves through the main window in a set order, and the arrow keys move between thumbnails. The filmstrip stays on the open photo in long folders, and the command palette, shortcut sheet and messages no longer open behind the gallery.
- Screen readers say each thumbnail's file name, its place in the folder and which photo is open. Rows in the batch, import, search, recovery and similar lists are read by their own text.
- Animated AVIF files play, each frame for its own time.
- SVG icons and diagrams are redrawn at the size they are shown, so they stay sharp when you zoom in.
- Settings lets you choose how many photos a semantic search compares, from 10,000 to 500,000. The default stays at 50,000.
- The details panel shows the prompt, negative prompt, model, seed, steps and sampler that Stable Diffusion WebUI and ComfyUI store in an image, each with a copy button, along with the IPTC fields that declare generated media. Text over 256 KB is cut with a notice. The panel shows what the file declares and gives no verdict on how the image was made.
- Duplicate cleanup has keep rules. An ordered list that is saved with your settings decides which copy stays, by reference folder, file size, resolution, capture date or format. A review shows how many files each rule would remove before anything moves. The kept file takes over the highest rating and every keyword of the copies it replaces, a copy holding metadata or a color profile the kept file lacks is never selected on its own, and one Undo puts a whole quarantined cleanup back. The default rules keep the same file as before.
- JPEG, PNG, GIF, WebP, HEIC, AVIF, JPEG XL, TIFF, RAW, Photoshop, SVG, comic archives and documents each get their own icon and type name in Explorer when Images is the default app. If Images was already your default it stays that way, and the new icons appear once you pick it as the default again. Uninstalling now removes every registry entry setup wrote.
- Screen readers announce status changes in the Light Table.
- The bundled jpegtran moves to libjpeg-turbo 3.2.2, which fixes a buffer overrun and an endless loop in its crop and trim code. Lossless rotate and crop results are unchanged. All 371 test outputs decode to the same pixels as before.
- High Contrast is now a choice under Settings > Theme. In High Contrast an error shows a larger dot with an exclamation mark, so it can be told apart from a selected row without relying on color. The last 10 and 11 pixel labels and icons are now 12 pixels.
- Screen readers announce the open photo by the alt text stored in it, or its title, or its file name, followed by its pixel size. A stored extended description is read as the help text.
- Undo and Recovery Center now check that the file at the recorded place is still the one they recorded, by size and modified time, and refuse with a message when another program has put a different file there. Recovery records that were restored or are more than a year old are dropped from the log. The files they name are left alone.
- `--system-info`, the codec report and About now list the Windows build and the installed versions of the Raw Image, HEIF, HEVC, AV1, WebP and JPEG XL extensions. A Raw Image Extension older than 2.5.35.0 is flagged with a note to update it from the Microsoft Store. The versions are read from Windows itself, with no network request.
- Importing a model in Model Manager now checks the new file before it touches the one you have. A wrong pick leaves your working model in place and shows the expected and actual SHA-256. The copy runs in the background with a progress readout, so large models no longer freeze the window, and the Import button turns into Cancel while it runs.
- The position counter no longer shows the wrong number for a moment when another program adds, deletes or renames files in the open folder. If a big copy overflows the folder watcher, or a network folder drops and comes back, the list now rescans and keeps watching instead of going stale until you reopen the folder.
- The installer's Windows OCR download is now an unticked option, so a default install makes no network request. If Windows Update can't be reached, setup still finishes, says so on the last page and writes the reason to a log that uninstalling removes. Silent installs opt in with `/MERGETASKS="windowsocr"`.
- Starting with `--listen` on a port another program already uses now shows a message naming the port and opens your files as usual, instead of crashing. If antivirus removes the image codec library, Images says which file is missing instead of closing without a word, and a crash is logged and dumped once instead of twice.
- The new Light Table opens the current photo and the ones after it (up to eight) side by side, from the Compare menu or the command palette. Zoom and pan move together until you unlink them, and you can add the next photo or take one off the table as you narrow down a burst.
- With color management on, a photo without an embedded profile is now read as sRGB and converted for a calibrated monitor like any other. The decoder line in the status bar says when a photo was untagged, and when a wide-gamut photo (Display P3, Adobe RGB, ProPhoto and the like) had colors clipped to fit sRGB.
- `--system-info` lists the versions of the image libraries built into Magick.NET (libheif, libwebp, libjxl, libjpeg-turbo, libpng, libtiff, OpenJPEG, LibRaw and OpenEXR) and flags any that fall below the reviewed minimum.
- Macro renames work like renaming by hand now. Each one shows up in Recovery Center, a new Undo renames button puts a whole run back in one step, and when a photo's XMP sidecar can't be moved the photo keeps its old name instead of getting separated from its edits.
- The installer and portable download are a lot smaller. They no longer carry third-party debug symbols (libSkiaSharp.pdb alone was 89 MB) or Ghostscript's 23 MB of manuals. Ghostscript's license file still ships with it.
- Precision mouse wheels and touchpads zoom, pan and scroll smoothly now. Each scroll step moves in proportion to how far you actually scrolled, instead of counting every tiny step as a full notch. That covers the viewer, Shift+wheel panning, the gallery and the reference board's Ctrl+wheel zoom.
- The Content Credentials badge says Invalid when a photo was changed after signing or its signature is broken, Revoked when the signing certificate was revoked, and "Signed, signer not on a trust list" when nobody vouches for the signer. It used to say Signed for all three. Inspection also works with c2patool 0.29, which refused the settings file earlier builds wrote, and a c2patool older than 0.27.6 isn't run.
- HEIC, HEIF and AVIF photos open and get thumbnails through the Windows codec when it's installed, so an ordinary photo is no longer decoded twice. The bundled decoder steps in for 10-bit and 12-bit files and for anything Windows can't read.
- Grouping faces in a folder of crowd photos no longer stalls. Images groups the first 2,000 faces it finds and logs how many it left out.
- Images no longer loads an installed Ghostscript older than 10.08.1 to preview PDF, EPS, PS and AI files. With several versions installed it now picks the newest. It used to pick 9.56 over 10.08. The codec report and `--system-info` name any copy that was passed over and why.
- Thumbnails of PNG and WebP images with soft transparency no longer show a black background, jagged edges or white streaks in the gallery and filmstrip. Thumbnails cached by earlier versions are rebuilt once.
- Support bundles now remove folder and file names that contain spaces, which used to leave part of the path behind. The crash dialog's Open GitHub issue button no longer puts your log path, Windows user name or error text in the web address. It copies the details to your clipboard so you can choose what to paste.
- Renaming a photo to a name Windows keeps for a device, such as NUL, CON or COM1, is refused with a reason. On Windows 10 a rename like that made the photo vanish with nothing to undo. Macro renames and batch output names get the same check.
- Thumbnails, previews and the catalog no longer decode FITS, HDR, VICAR, PICT or SVG files on their own, including ones renamed to look like a photo. Crafted files of those kinds can hang the bundled decoder. They still open when you click them, and their thumbnails come back once a decoder update with the fix ships.
- Renaming, moving or importing a JPEG shot alongside a RAW photo leaves the shared .xmp with the RAW file unless the sidecar says it belongs to the JPEG. Import with Move original takes both kinds of sidecar along.
- Images keeps a copy of a file before rotating, cropping, repairing or removing metadata, macros included, and Recovery Center can put the original back. It's on unless you turned it off. Settings lets you keep the copies in app data or next to the file, and caps the space they take by deleting the oldest first.
- Remove all metadata now removes all of it, including the author, copyright, camera maker notes, embedded thumbnail, comments and PNG text. The color profile stays, and a sideways photo is turned upright first.
- Animated GIFs and WebPs with more than 127 frames play in full. One too large for memory shows its first frame and says how many frames it has.
- A damaged or half-synced edit file is kept as a .bak copy before Images starts a new one, and one that another program has open isn't touched. Both used to lose the edit history.
- A privacy reset keeps the tag aliases and parent tags you typed in, since Images can't rebuild them, and asks separately before deleting them. Email drafts no longer show the photo's folder path, which gave away your Windows user name.
- Comic book archives (CBZ, CBR, CB7) built to hang the reader or make it ask for gigabytes of memory now stop with an error right away. SQLite, SkiaSharp, Windows ML and the archive library are on their current releases.
- Updated the bundled .NET runtime from 10.0.9 to 10.0.16, which brings the fixes from seven servicing releases.
- Face names you save on a photo the camera stored sideways land on the right spot in other programs.
- TIFF and JPEG 2000 files keep their camera, date, location and other tags when you rotate, crop or export them. They used to lose nearly all of it. Copies exported from a camera RAW photo carry the camera's tags too.
- Files that hold more than their pictures, such as map TIFFs, AVIF files with several stills or TIFFs in formats an edit would flatten, can't be edited in place anymore, because saving would have thrown that part away. The menu says so, and Save a copy still works.
- Lossless rotate and crop finish on JPEGs that have small faults the tool only warns about. A PNG that was named .jpg is edited as a PNG instead of failing.
- When you move or delete a JPEG that sits beside a RAW photo of the same name, the RAW photo keeps its .xmp file.
- GIF frames with no delay of their own keep the timing they had after an edit, and the first frame keeps its full size.
- The library lists the camera, date and location of WebP photos, and portrait photos have their width and height the right way around.
- Photos that a camera or phone stored sideways are upright everywhere: in the viewer, the filmstrip, the gallery, Compare, batch output and exports. Rotating or cropping one saves it upright, so other programs show it the same way, and a crop cuts exactly the part you selected. Text recognition reads them the right way up. Edits you saved earlier still line up with the picture.
- Lossless rotation works on photos whose size doesn't fit JPEG's block grid. Agreeing to trim the edge used to end in "rotation failed" for most of them, 4000 x 3000 and 1920 x 1080 included. Images now reads the real block size, trims only the edge that needs it, and asks less often.
- PNG files keep their captions, keywords, ratings and color profile when you crop, rotate, clean or export them. They used to lose all of it whenever the picture carried an sRGB profile, and other programs couldn't read the rating even when it was kept. Location data that a program stored compressed in a PNG is now found and removed, in batch runs too.
- A cropped photo no longer carries a small copy of the uncropped one. Thumbnails and previews of the old picture are removed from EXIF, camera maker notes, XMP and Photoshop data on every crop, rotation and export, and the recorded pixel size matches the new picture.
- Lossless JPEG rotate and crop keep the photo's capture date, location, camera data, captions, keywords and ratings. They used to keep only the color profile.
- The Compare and Rotate buttons have the right icons. Compare looked like Crop, Rotate right looked like a list, and Rotate left showed the clockwise arrow.
- Rotating, cropping or removing metadata no longer throws away the rest of an animated GIF or WebP or a multi-page TIFF. Every frame and page stays, with its timing, and TIFF pages keep their compression. When an edit can't be saved without losing something, it's turned off and the menu tells you why.
- Removing location data works on TIFF, JPEG 2000, animated WebP and GIF files, where it used to report that there was nothing to remove. It also clears the copies it used to miss, in long XMP data, in Photoshop's own block and in PNG text, and the map position of a GeoTIFF counts as a location too. Import checks every file it copies, camera RAW included. If a file has a location that can't be removed, it's left out and you're told why.
- Transparent GIFs whose frames are smaller than the picture show clear edges instead of a solid color.
- Save a copy and the edit history export the page you're looking at instead of always the first one. Cropped GIF, PNG and TIFF files no longer carry their old canvas size, which made other programs show them off-center.
- Files and folders with a percent sign in the name can be saved, exported and cleaned. Names like "100%d" used to fail or end up under a different name.
- Closed a way for a crafted SVG to show another file from your PC by pairing an embedded picture with a second link.
- Duplicate and File Health scans, semantic indexing and the previews in their lists no longer render PDF and PostScript files. Neither does the preload of a comic archive with a document hidden behind a picture name.
- JPT is gone from the export types, because the codec behind it can't write that format and every attempt failed.
- RAW, PSB, AI and CUR files are no longer reported as having the wrong extension, so File Health stops offering to rename a healthy .nef or .dng to .tif.
- Camera RAW files open at full size again. In the last release many Sony, Pentax and Olympus files were refused, and Nikon and Canon files could show only their small built-in preview.
- Icons, cursors, TGA, PICT, SIXEL, WBMP and fax images open again. The last release refused all of them.
- Deleting a photo on a network share or any drive without a Recycle Bin no longer erases it. Images moves it to its own quarantine, shows an Undo button on the message, and lists the file in Recovery Center. Moves between drives also check that the original is gone before they report success.
- The hint on the empty viewer wraps instead of losing its last word.
- PDF, PS, EPS, AI and WPG files and comic archives are no longer opened just because they sit next to a photo you're viewing. Their tiles show the file type until you open them, and the page you opened becomes the thumbnail. The library catalog lists documents without rendering them.
- SVG drawings can no longer pull in other files. Linked pictures on your PC, on a network share or on the web are skipped, and pictures stored inside the drawing still show.
- Tiles for files that can't be read now show a warning mark instead of looking like they're still loading, and Images stops retrying them until the file changes.
- Fixed the gallery showing the wrong picture in its first tile, dropping tiles after you scrolled away and back, and cutting off the line under each file name.
- Updated the image codecs (Magick.NET 15.1.2). This closes three critical flaws in HEIC decoding that a crafted photo could use to run code. Animated WebP files keep their original speed.
- Updated the bundled Ghostscript to 10.08.1. It fixes seven security flaws in PDF and PostScript handling, including one that let a crafted file run code.
- Picasa imports write their XMP fields under the same namespace as face review and object tags.

## v0.2.32 - 2026-09-13

- Replaced the generic picture-frame icon with the Focus Prism identity across the app, installer, and public project assets.
- Rebuilt the project page around a clear product promise, direct downloads, and genuine captures of the viewer and editing tools.
- Corrected the theme contract test so High Contrast verifies the operating system's paired highlight colors instead of rejecting a valid system palette because of a rounding boundary.
- Face review in the app analyzes a folder in batches and loads each model once. You can cancel the analysis from the workbench, and closing the window cancels it too, with no half-finished results saved.

## v0.2.31 - 2026-07-20

- Local ML batch commands now reuse a single inference session for the whole run. `--face-cluster`, `--object-detect`, and `--orientation-suggest` previously reloaded their ONNX model once per image (`--face-cluster` loaded both a detection and a recognition model per image); they now open one session per model per batch, matching the scene/aesthetic/safety commands.
- Long-running ML batch commands are now cancellable. `--scene-classify`, `--aesthetic-score`, `--safety-classify`, and `--face-cluster` respond to Ctrl+C by stopping between images and exiting with code 130 without modifying any files.
- ML classification commands now return a distinct exit code (3) when the approved model is imported but cannot be loaded, separating that from a missing import (2) and per-image decode failures (1).
- Semantic search is now bounded by a configurable candidate ceiling (default 50,000). The in-memory cosine scan stays exact and exhaustive below the ceiling and stops early with a logged notice above it, so a single query on a very large library can no longer run unbounded.
- Hardened the local face detector's non-maximum suppression with a survivor cap so a pathological detection grid cannot trigger worst-case quadratic work; normal results are unchanged.

## v0.2.30 - 2026-07-20

- Added catalog-backed event grouping. `--catalog-events [<maxGapHours>]` reads the newest effective timestamps directly from SQLite, clusters capture/file times by a configurable gap, emits deterministic JSON Lines event IDs and assets, and selects a rated/high-resolution key-photo path near the event midpoint without opening a window.
- Added catalog-backed trip detection. `--catalog-trips <homeLat> <homeLon> [<minDistanceKm> <maxGapDays>]` emits deterministic JSON Lines groups from GPS-tagged assets with real capture timestamps, excludes the configurable home radius, splits non-contiguous travel days, selects a rated/high-resolution cover, and reports antimeridian-safe centroids plus maximum distance from home without opening a window.
- Added catalog-backed near-duplicate stacks (catalog schema v4). Incremental scans compute one shared, endian-stable 64-bit average hash per asset and backfill migrated rows once; the grouping engine combines bounded hash distance with capture/file time, aspect ratio, and optional GPS distance, excludes exact SHA-256 copies, prevents transitive location/hash bridges, and chooses a deterministic rated/high-resolution cover. `--catalog-stacks [<maxHashDistance> <maxSeconds> <maxMeters>]` emits one JSON object per stack without opening a window, while Duplicate Cleanup now reuses the same hash implementation.
- Completed Category Sets in the Tag Graph editor. Named layouts now persist through the existing bounded keyword-set store, can replace their saved tags, and swap the editor between job-specific tag panels without writing image metadata; sidecar mutation remains behind the explicit Export action. The compact selector supports save/use/delete, localized and pseudo-localized copy, accessible names, and caps each set at 256 tags and the store at 100 sets.
- Added persistent watched library roots. Semantic Search and the new window-free `--catalog-root-add`, `--catalog-root-remove`, `--catalog-root-list`, and `--catalog-rescan` commands share the catalog registry; normal app startup scans registered roots, recursive file-system events debounce into delta rebuilds, and a periodic registry refresh discovers roots changed by another process. Multi-root rebuilds retain cached assets and last-scan metadata while a drive is offline, clearly report the offline state, and resume scanning after reconnection instead of treating an eject as deletion.
- Added a branch-aware WIC JPEG safety gate for CVE-2025-50165. Images now probes the numeric `WindowsCodecs.dll` file version against Microsoft’s August 2025 servicing floors and routes every JPEG variant through the hardened Magick.NET fallback when the codec branch is unknown or unpatched; main decode, large memory-mapped decode, previews, and quick dimensions all share the decision. The once-per-session toast recommends Windows Update without blocking the image, while the existing Magick.NET thumbnail cache remains unchanged because it never used WIC.
- Added a DPI-pinned Skia golden-render regression lane. A checked-in `tests/render` fixture is decoded through ImageSharp and compared against the offscreen Skia surface channel by channel in RGBA space with an explicit one-level tolerance, complementing the existing alpha-conversion and transparent-letterbox pixel contracts without launching WPF.
- Reworked the visual system against the image-generated `premium-viewer-v0.3.2-concept.png` target. All 23 WPF windows now inherit readable 15 px body type and 13 px minimum literal text, sentence-case section labels, compact 48 px tool headers, tighter workspaces, flatter status treatments, underline tabs, and unboxed content groups; outlines remain for input fields, focus, selection, transient overlays, and major workspace boundaries. The main viewer now gives more height to the image through a shorter context bar, filmstrip, and transport dock while retaining the 316 px aligned Details inspector. Settings copy is substantially shorter, Settings and About move their controls higher, and reduced section padding reaches every auxiliary workflow. Visual-system contracts protect the shared hierarchy, minimum readable text size, and mockup structure.
- Added face-aware culling signals to the face-review workbench without adding another model or automatic decisions. Every detected face gets a resolution-normalized local Laplacian-variance sharpness score; sufficiently sharp faces with low horizontal-to-vertical texture ratios around both YuNet eye landmarks get a conservative possible-closed-eyes hint. The UI exposes the raw local-sharpness value and labels both signals as fallible review hints. They never alter accept/reject review state, Pick/Reject labels, ratings, metadata, files, or sidecars.
- Added the face-region review workbench over the shipped YuNet/SFace pipeline. It can analyze the current image or an explicitly requested, 100-image-bounded folder batch, groups face crops by local SFace cluster without retaining vectors in UI state, and overlays amber/green/red detection bounds for pending/accepted/rejected review. XMP merge remains disabled until every region is accepted or rejected and every accepted region has a person name; the atomic writer then replaces only prior Images-owned MWG-rs entries while preserving third-party face regions and unrelated sidecar metadata. Detection and clustering remain read-only until that final explicit merge action.
- Completed the optional local safety-classification slice with a staged Apache-2.0 Marqo ViT-Tiny model, exact immutable checkpoint/config/license/hash provenance, and a byte-reproducible PyTorch-to-ONNX conversion whose logits match within `5.98e-7`. The classifier is default-off and runs only through explicit `--safety-classify <imagePath> [imagePath ...]`; it reuses one local inference session, exports the two NSFW/SFW probabilities only to stdout, imposes no moderation threshold, and never writes results to files, source metadata, catalog labels, or logs. The model card's benign pastry fixture validated as SFW at 0.938259 through DirectML; no explicit-content fixture is stored or fetched.
- Completed local scene classification with the official Places365 ResNet-18 checkpoint, reproducible PyTorch-to-ONNX conversion, aligned 365-category and indoor/outdoor labels, and explicit CC-BY model attribution alongside the MIT code notice. `--scene-classify <imagePath> [imagePath ...]` reuses one shared inference session, prints top-five probabilities plus a probability-weighted environment assessment, and emits conservative review-only `scene:`/`environment:` smart-album keywords without modifying files or metadata. The official food-court CAM fixture was validated through the converted graph before integration.
- Completed the local NIMA aesthetic-culling slice with a staged Apache-2.0 idealo MobileNet model, exact source-checkpoint/license/hash provenance, and a tracked TensorFlow-to-ONNX conversion script that verifies probability parity. `--aesthetic-score <imagePath> [imagePath ...]` reuses one shared Windows ML/DirectML/CPU session, validates each ten-bin opinion distribution, reports mean/uncertainty and relative batch rank, preserves partial results, and never writes Pick/Reject labels or metadata. Live DirectML validation ranked the six-image upstream panel with scores from 4.70 to 6.44.
- Added opt-in local document-orientation suggestions with a revision/size/SHA-256-pinned MIT ConvNeXtV2 INT8 ONNX model and shared Windows ML/DirectML/CPU routing. `--orientation-suggest` applies existing EXIF orientation, reports only a clockwise correction hint, withholds ambiguous results below 0.80 confidence or a 0.20 runner-up margin, and never rotates or writes a file. Four rotations of an external receipt fixture validated the reviewed class mapping at 0.9979–0.9987 confidence.
- Completed the local object-detection core with the revision/size/SHA-256-pinned Apache-2.0 OpenCV YOLOX-S model, official RGB/114 letterbox preprocessing, 8400x85 COCO decoding, class-aware non-maximum suppression, and shared Windows ML/DirectML/CPU routing. `--object-detect` emits boxes and deduplicated `object:` catalog-keyword suggestions; `--object-xmp` prints a reviewable `dc:subject` draft, and neither command writes files. Live DirectML validation detected the external dog fixture as `object:dog` at 0.8518 confidence.
- Completed the local face-analysis core with SFace similarity alignment, a 40 px minimum-face quality gate, unit-normalized 128-value private embeddings, and deterministic cosine clustering at the model card's published 0.363 threshold. `--face-cluster` reports only membership and rejection reasons, while `--face-xmp` prints a literal MWG-rs draft with unassigned regions; neither exposes vectors or modifies files. Live DirectML validation produced a normalized embedding and clustered two independent runs of the official sample portrait together.
- Added a window-free local YuNet face-detection consumer. `--face-detect <imagePath>` uses the verified Model Manager artifact and shared hardware router, preserves aspect ratio, decodes confidence/box/five-landmark outputs, applies non-maximum suppression, and prints pixel plus MWG-compatible normalized region JSON without modifying the image or sidecar. The pinned model was smoke-tested against OpenCV's sample portrait through DirectML.
- Added SHA-256-pinned, revision-pinned OpenCV YuNet and SFace artifacts to Model Manager for the face workflow. The exact official permissively licensed model bytes were downloaded and inspected locally (YuNet/MIT 232,589 bytes; SFace/Apache-2.0 38,696,353 bytes), their ONNX input/output contracts were verified, and optional-model SBOM provenance now includes both without bundling or automatic download.
- Completed the Windows ML inference foundation. The self-contained `Microsoft.Windows.AI.MachineLearning` 2.1.74 runtime now discovers and registers already-ready certified Windows ML providers on Windows 11 24H2+, explicitly prefers NPU then GPU devices, and falls back per model to bundled DirectML then CPU. Every AI consumer shares the same session router; diagnostics report the hardware actually selected as `NPU`, `GPU`, or `CPU` plus provider/vendor detail. ONNX telemetry is disabled, provider acquisition never runs silently, and a SHA-256-pinned 129-byte ONNX Add fixture executes through every detected path in tests.
- Replaced ordinary static-image presentation with a live software SkiaSharp WPF surface, including premultiplied-alpha, centered-uniform fit, inversion, and nearest-neighbor parity. Deterministic pixel fixtures cover alpha conversion and exact nearest-neighbor output; the existing transformed WPF layer remains the explicit fallback for animation and tile pyramids and continues to supply loupe, checkerboard, and analysis-overlay compatibility. The six-case non-activating app lane exercises the packaged native runtime offscreen.
- Added window-free catalog CLI consumers: `--catalog-search "<terms>"` prints assets matching every filename/format/codec/rating/palette/camera/lens/tag term, while `--catalog-near <lat> <lon> <radiusKm>` prints assets inside an exact great-circle radius. Catalog folder, term, and geo predicates now run in SQLite instead of materializing up to 50,000 records for LINQ filtering; focused tests cover multi-term metadata matching, radius exclusion, parsing, and process-friendly path output.
- Added a safe WPF background-smoke lane. `--uia-background` launches the real app offscreen with isolated mutable storage, no taskbar entry, `ShowActivated=false`, native `WS_EX_NOACTIVATE`, no startup focus/update check, and no persisted test geometry. Six FlaUI cases verify process lifecycle, fixture decode, title, canvas automation, navigation controls, and a two-item filmstrip without global keyboard/mouse input; `scripts/Test-WpfBackgroundSmoke.ps1` runs the lane locally and a Windows GitHub Actions job publishes its TRX result.
- Reframed the v1.0 milestone around reachable unsigned quality gates: GitHub Releases, checksum-pinned WinGet/Scoop manifests, and the non-activating WPF smoke lane. Code-signing and signing-dependent C2PA-write items are permanently retired by owner policy. The Skia canvas and remaining Windows ML/NPU runtime front-end are now scheduled as actionable keystone efforts instead of circular blocked chains.

## v0.2.29 - 2026-07-17

- The folder catalog now indexes geo/time/camera EXIF (catalog schema v3): GPS latitude/longitude (decimal degrees, paired and range-validated), capture time (`DateTimeOriginal` + offset, normalized to UTC), camera make/model, lens, ISO, focal length, aperture, and shutter. Existing catalogs migrate in place — the new columns are nullable and backfill on the next rescan — and a new `CatalogService.FindWithinBounds` geo bounding-box query (antimeridian-aware) backs future map, trip, and near-duplicate features. Extraction reuses the details panel's GPS/ISO logic via the new `CatalogExifExtractor`.
- Rewrote the privacy policy's stored-data table directly from the `LocalDataStoreRegistry` inventory (23 stores instead of a stale 8), listing each store's path, class, and clear-on-privacy-reset behavior, and corrected the analysis note to reflect that OCR and semantic search run only on explicit user action against locally imported models.

## v0.2.28 - 2026-07-16

- Re-importing a Picasa library after renaming an album or person no longer accumulates stale keywords: the importer prunes its own previously written `album:`/`person:`/`Picasa|Albums|`/`Picasa|People|` tags before writing the current set, while preserving user-authored keywords. `MainViewModel` now also disposes its continuous-archive decode gate.
- Listen mode now compares its loopback session token in constant time and counts a connection against the concurrency cap before the handler task is scheduled, closing a theoretical token-timing side channel and a transient cap overshoot under bursts.
- Semantic search now caches the model's normalized vectors in memory keyed by the index generation. Repeat queries on an unchanged index no longer re-read and re-deserialize the entire embedding table (up to ~100 MB of blob I/O) per search; a Rebuild or Clear invalidates the cache.
- The details panel now reports JPEG XL structure: bare codestream, ISOBMFF container, or a lossless JPEG-to-JXL transcode (`jbrd` reconstruction box) — a headline JXL trait no mainstream Windows viewer surfaces.
- Added an "Invert colours" view toggle (command palette, rebindable) that non-destructively inverts the displayed still image — an aid for reading negatives, low-contrast scans, and for accessibility. The source file and exports are untouched, and the toggle resets on navigation. Animated and tile-backed images keep their normal rendering.
- Tile-pyramid build locks are now ref-counted and released when the last waiter for a cache directory finishes, so browsing many huge images in one session no longer accumulates lock objects for the process lifetime. Concurrent builds of the same image still share one gate, preserving mutual exclusion.
- Upgraded SharpCompress 0.49.1 -> 0.50.0 for reduced LZMA/RAR decode allocation (comic-archive pages) and Zip64 non-seekable-stream / entry-metadata-corruption fixes. The 0.50.0 Tar auto-decompress and Detection API breaking changes do not touch the read-only `ArchiveFactory.OpenArchive` path Images uses; the CBZ/CBR/7z/CB7 regression suite passes unchanged.
- The details panel now surfaces HDR gain maps that Windows silently ignores: it detects Google Ultra HDR, Adobe/ISO `hdrgm` metadata, Apple HDR gain maps, and ISO 21496-1, and reports the flavor, version, and content-boost range (in stops). Read-only inspection — no HDR display or writeback.
- Animated multi-frame decode now routes through `MagickSafeReader.ReadCollection(bytes)`, which installs the native coder allowlist and resource limits before decoding. Previously the animated path constructed a `MagickImageCollection` directly, so a future caller reaching it before the main load preflight could decode untrusted bytes with the security policy uninitialized.
- Import Inbox rollback no longer strands a moved original at the destination when the source path is re-occupied mid-import: the original is restored to a unique `(recovered)` sibling of the source and the failure message reports where it landed, so a failed move is always recoverable.
- Catalog SQLite connections now open with a private cache under WAL, matching the semantic index. A background `Rebuild` write transaction can no longer raise shared-cache `SQLITE_LOCKED` on a concurrent UI read (which `GetByPath`/`GetAllAssets` would swallow into an empty catalog); readers observe the last committed snapshot instead.
- Took the July 2026 servicing bump: `Microsoft.Data.Sqlite` and `Microsoft.Extensions.Logging` 10.0.9 -> 10.0.10, aligning with the .NET 10.0.10 wave (17 CVEs, 3 critical RCE). Lockfile regenerated, vulnerable-package scan clean, runtime-provenance doc synchronized.

## v0.2.27 - 2026-07-14

- Archive books now offer a persisted continuous vertical-reading mode for webtoons and long strips; the virtualized reader lazily decodes nearby pages, recycles offscreen pixels, preserves per-book position, exposes calm retry states, and remains mutually exclusive with two-page spreads.
- Diagnostics, About provenance, and startup logs now report the loaded `MagickNET.Version`, native ImageMagick version, and `SELECT sqlite_version()` result; versions below ImageMagick 7.1.2-2 or SQLite 3.53.2 raise an explicit warning instead of letting native payload drift stay invisible.
- Archive pages now independently verify advertised ZIP/RAR/7z CRCs before returning decoded bytes; a corrupt-entry regression proves damaged page data fails as an archive error instead of silently reaching the image decoder.
- Focus peaking and exposure-clipping overlays now provide bounded, cancellable RAW/photo culling analysis directly on the transformed image surface; both are localized, persisted, rebindable, command-palette discoverable, and use a text legend alongside green/red/blue markers.
- Active-monitor DXGI diagnostics now report HDR/SDR color space and peak/full-frame luminance; when HDR-class content is tonemapped for the WPF SDR surface on an HDR desktop, the Details panel shows an explicit localized status badge.
- Exif 3.1 learning-use preferences, development provenance, and correction/noise-reduction state now appear as localized read-only metadata; strict TIFF parsing preserves the new UTF-8 fields, labels reserved values explicitly, and rejects legacy Samsung/GE tag collisions without modifying the image.
- Settings can now export and transactionally import a bounded, versioned JSON allowlist of portable preferences and custom shortcuts; previews report applied/ignored counts, while private paths, window placement, history, and update-check consent never leave the local database.
- Service-generated metadata, color analysis, diagnostics, OCR, content-credential, model-management, network-export, and asynchronous loading/error copy now follows the active UI culture; the pseudo-locale test covers real service outputs instead of XAML alone.
- Native SQLite is pinned to 3.53.3, every app-owned database disables and verifies trusted-schema execution on open, and release readiness rejects runtimes below the reviewed 3.53.2 security floor.
- Macro and batch folder collection now shares one reparse-aware traversal that skips nested junctions/symbolic links, inaccessible paths, unsupported files, and duplicate sources instead of walking outside the selected tree.
- User-selected macro and batch-preset JSON imports are now capped at 1 MiB and 128 operations, reject null action arrays cleanly, and read through replacement-friendly bounded streams. App-owned collection, tag, model-manifest, tile, and update-state JSON is likewise size-bounded so damaged local state cannot cause unbounded memory use.
- Background thumbnail, metadata, catalog, and paged-image decoders now open source images with delete sharing, so navigation-time reads no longer intermittently block Recycle Bin deletes or atomic replacements.

### Added

- **Refined viewer design target** - A new image-generated concept at `assets/mockups/premium-viewer-v0.3-concept.png` captures the intended hierarchy for the contextual file bar, inset image stage, progressive Details inspector, filmstrip, and transport dock.
- **Monitor-aware legacy ICC output** - The opt-in color-managed display path now resolves the active monitor profile with Windows ICM, verifies Advanced Color state, converts tagged images to a non-sRGB monitor profile only in legacy SDR mode, and safely falls back to sRGB otherwise. Moving the window between monitors invalidates preloads and re-decodes the current image; About diagnostics report the active destination and fallback reason.
- **Resource-bounded adversarial codec corpus** - A dedicated child-process probe now exercises corrupt/truncated PNG, JPEG, WebP, TIFF, GIF, and SVG inputs, declared-dimension bombs, and archive entry/compression floods under a 20-second wall timeout and 768 MiB Windows Job Object ceiling. Hash- and license-verified upstream fixtures prove AVIF, HEIC, JXL, DNG RAW, and PSD decoding without risking the xUnit host.
- **Screen-reader announcements for asynchronous status changes** - Every dynamic status surface across all 20 WPF windows now raises coalesced `LiveRegionChanged` events with polite semantics, including scans, imports, exports, recovery, model work, background activity, and errors. Static contracts cover every named status surface, while the opt-in rendered matrix now constructs every secondary window under Dark, Latte, High Contrast, and the pseudo-locale.
- **HDRI decode-time tonemapping** - EXR, Radiance HDR, RAW, AVIF/HEIC/JXL, and high-bit-depth PNG/TIFF content now retains floating-point highlights until Reinhard, Hable, or ACES maps them into the SDR display range. Reinhard is the default, Settings exposes the operator, and decoder provenance identifies when tonemapping was applied.
- **Authoritative local-data registry and privacy reset** - Settings, `--system-info`, and support bundles now share one inventory covering the real catalog and semantic-index files, caches, models, diagnostics, histories, drafts, backups, and temporary media. A confirmed reset clears registered rebuildable/diagnostic stores while preserving imported models and user-owned content.
- **Adjustable loupe magnification** - Appearance settings now offer a loupe magnification choice (2×, 3×, 4×, 6×) so the middle-button magnifier can zoom in further than the previous fixed 2×.
- **Keyboard-invocable loupe** - A new "Toggle loupe magnifier" command (default `L`, rebindable, in the command palette) shows a viewport-centered magnifier with no mouse needed; pan the image to move it beneath the lens. Holding the middle button still temporarily overrides the lens to follow the cursor.

### Fixed

- **Concurrent diagnostics and recovery logs are lossless** - Recovery Center instances now serialize append/compaction/read operations so overlapping destructive workflows cannot drop durable records, and deferred network-log collection mutations now honor the same lock used by snapshot readers.
- **XMP/XML imports are resource-bounded** - Sidecar, catalog, tag, edit-stack, inbox, and Picasa XML readers now reject documents over 16 MiB, prohibit DTD/entity expansion, and use replacement-friendly file sharing before parsing user-controlled metadata.
- **Atomic exports tolerate brief file locks** - Final temp-file swaps now retry a bounded number of times when an image reader, thumbnailer, or security scanner briefly locks the destination, preventing intermittent crop/writeback failures without hiding permanent permission errors.
- **Optional tools cannot exhaust memory through process output** - ExifTool, c2patool, jpegtran, and Ghostscript now share a concurrent bounded process runner: version probes retain at most 256 KiB per stream, operations retain at most 4 MiB, and exceeding either limit terminates the child process tree with a distinct failure from timeout or nonzero exit.
- **Secondary failures no longer expose exception internals** - Rename, delete, rotate, crop, copy, export, repair, wallpaper, Explorer, transfer, save, print, metadata, email, clipboard, and edit-stack failures now show stable localized recovery copy; full exception and service-result details remain in diagnostics logs.
- **ImageMagick now denies unadvertised native decoders** - Startup injects a deny-all-then-permit coder policy, disables filters and `@` path indirection, and default-denies delegates except the four Ghostscript raster-preview paths when that approved runtime is present. SVG/SVGZ use the in-process MSVG pipeline; hazardous MNG, TIM, MSL, and direct MVG inputs are no longer advertised.
- **Inline rename is transactional and restart-recoverable** - Image and XMP moves now succeed as one unit or roll back together, successful renames persist their complete sidecar map in Recovery Center, and an incomplete rollback creates an explicit partial-state record instead of silently orphaning metadata.
- **Support bundles remove all rooted paths** - Every textual ZIP entry now passes one sanitizer that replaces drive-rooted, UNC/device, file-URI, mixed-separator, quoted, and POSIX absolute paths with `%PATH%`, including exception text and bundle failure details.
- **Archive books enforce aggregate safety budgets** - Archive enumeration now stops at 10,000 entries, 4 MiB of entry-name metadata, 4 GiB of declared image data, or a known compression ratio above 1000:1, before page names are materialized or image data is decoded.
- **Malformed image dimensions now fail closed** - Raster loads classify dimension preflight as small, large, rejected, or unknown; rejected and inconclusive probes are refused before WPF or managed full-frame decode can allocate from untrusted headers.
- **Session restore no longer reopens a broken or peeked file** - A file that exists but fails to decode, or a transient `--peek` target, is no longer saved as the "last image", so opt-in session restore won't reopen a known-bad file or promote a peek into a full session.
- **Large archive spreads fail cleanly** - A two-page spread whose combined width overflowed a 32-bit integer produced an opaque render error; it now reports the same "too large to render" message as other decode paths.
- **Animated WebP/APNG frame delays can't overflow** - Very large per-frame delay fields (32-bit for WebP/APNG) no longer overflow into a negative value and silently reset to 100 ms; delays are computed in 64-bit and capped at 60 s.
- **Batch preview shows the real output names** - When several source files rename to the same stem, the batch preview now reports the distinct destinations the run will actually write instead of repeating one identical path.
- **No crash if a command faults during shutdown** - An async command that faulted after its view model was disposed could rethrow on a background continuation and terminate the app; the fault is now logged instead.
- **Calmer decode-failure message** - The "couldn't be displayed" card no longer appends raw decoder exception text; it shows a clear localized sentence and logs the technical detail for diagnostics.

### Changed

- **Viewer workspace has a clearer visual hierarchy** - The active file now gets a quiet breadcrumb/action bar and inset stage, the Details panel leads with four scannable facts and collapses duplicate metadata, the filmstrip prioritizes larger image previews, and navigation/view/file actions sit in three coherent transport groups that wrap intact on narrow windows. Peek and fullscreen modes remain edge-to-edge.
- **Deterministic image-runtime tests** - Test collection parallelism now has a fixed four-worker ceiling, WPF/settings tests that share process-wide theme and decoder state are serialized together, and async writeback assertions wait for operation completion before checking terminal state.
- **Reproducible local and release builds** - `global.json` pins the .NET 10.0.3xx feature band with patch-only roll-forward, app/test NuGet graphs are committed as lock files, and release readiness restores in locked mode. CycloneDX 6.2.0 is a repo-local tool restored explicitly before SBOM generation, removing dependence on machine-global tools.
- **Primary windows are fully localization-backed** - MainWindow menus, tooltips, empty/error states, gallery, inspector, controls, shortcuts help, and AboutWindow visible copy now resolve from resources. The localization gate rejects new literal visible text in either window and missing XAML resource keys; the pseudo-locale covers every addition.
- **Consistent microcopy** - "Auto enhance" menu casing, and the duplicate-cleanup buttons read "Quarantine extras"/"Recycle extras" instead of the awkward "extra(s)".

### Performance

- **Transient sidecar failures no longer re-hash unchanged images** - Incremental catalog scans retain the cached row and retry an inaccessible XMP metadata probe on the next scan, avoiding repeated SHA-256 work while still applying a real sidecar change once it becomes readable.
- **Navigation no longer waits on dispatcher-thread disk probes** - Edit-sidecar reads and file-size checks now run alongside decode, while neighbour preload size/dimension/staleness probes stay entirely on workers. RAW embedded previews update only the pixels, so folder thumbnails and metadata, color, and C2PA analysis start once for the final decode instead of being canceled and restarted.
- **Gallery workbench stays responsive on large folders** - Its wrapping tile grid now recycles only the visible rows plus a small scroll cache instead of constructing every thumbnail card and context menu at once.
- **Faster folder sort by date/size** - Sorting a large folder by modified/created/size now stats each file once instead of repeatedly inside the comparator, removing multi-second stalls on big or network folders.

## v0.2.26 - 2026-07-12

### Changed

- **Loupe and zoom-to-selection are documented** - The `?` keyboard-shortcuts overlay now lists the middle-button loupe and Ctrl+Shift+drag zoom-to-selection gestures so they are discoverable.
- **Serilog updated to 4.4.0** - Routine logging dependency refresh.

### Fixed

- **Save a copy tells you when it flattens frames** - Copying an animated GIF or multi-page source now notes "First frame only" in the confirmation so frame loss is not silent.
- **Color management signals when it can't apply** - Very large (memory-mapped) and tile-backed images that bypass the ICC transform now note "color management not applied" in the decoder status when the setting is on, instead of silently rendering uncorrected.
- **Color management applies immediately and safely** - Toggling color-managed display now re-decodes the current image and clears preloaded neighbors so the change is visible right away instead of only affecting the next opened file; the setting is also read safely across decode threads.
- **Loupe no longer conflicts with panning or sticks open** - The magnifier now captures the pointer (so a release anywhere hides it), is suppressed while a pan or zoom-to-selection gesture is active, and no longer freezes an in-progress pan; capture loss dismisses it cleanly.
- **Loupe and pixel readout skip gigapixel placeholders** - On very large tile-backed images the loupe no longer shows a solid block and the metadata HUD readout stays blank instead of reporting a placeholder pixel value for every position.
- **One pixel sample per mouse move** - Hover readout and inspector mode now share a single per-move pixel sample instead of sampling the image twice.
- **Session restore validates the persisted path** - Reopening the last image on launch now routes the stored path through the same guard as command-line arguments, rejecting device-namespace shapes and canonicalizing before opening, so a tampered settings value cannot reach the file-open path.
- **End-of-folder nudge no longer lingers after a jump** - The "stopped at end" flag is now cleared on first/last/jump/open navigation, so the nudge only appears on an actual stopped Prev/Next.

### Added

- **Stop at first/last image** - A new setting makes Prev/Next stop at the ends of the folder with a brief "End of folder" nudge instead of wrapping or switching folders; it takes precedence over sibling-folder auto-switch. Together with the existing wrap and sibling-folder options, all three end-of-list behaviors are now selectable.
- **Live pixel readout** - When the metadata HUD is open, hovering over the image now shows the pixel under the cursor (coordinate, hex, and RGB) in the HUD; it clears when the pointer leaves the image.
- **Loupe magnifier** - Hold the middle mouse button over the image to show a circular lens that magnifies the source pixels under the cursor (2x by default) without changing the base zoom; release or leave the image to dismiss it.
- **Color-managed display (opt-in)** - A new Appearance setting (off by default) honors an image's embedded ICC profile and converts wide-gamut colors (Adobe RGB, Display P3) to sRGB on decode, so tagged photos no longer render over-saturated. Applies to newly opened raster images via Magick.NET; untagged and huge/tiled images are unaffected.
- **Zoom to selection** - Hold Ctrl+Shift and drag a box over the image to zoom directly to that region; the marquee fills the viewport and re-centers. Escape or losing focus cancels the drag; click-sized boxes are ignored.
- **Reopen last image on launch** - A new General setting (off by default) makes Images reopen the last image you viewed when it starts with no file passed on the command line; if that file is gone, it opens to the empty state.
- **Zoom lock across image navigation** - A new toggle (command palette: "Toggle zoom lock") keeps the current zoom factor when moving to the next or previous image, re-anchoring the pan to center, so a series can be pixel-peeped at a fixed magnification. The choice persists.
- **Transparency checkerboard** - A new toggle (command palette: "Toggle transparency grid") draws a checkerboard behind images that carry an alpha channel so transparent regions read as transparent; the pattern scales with zoom and the choice persists.

### Fixed

- **Network egress log reads are lock-synchronized** - `TotalBytes` and the clipboard summary now snapshot the entry list under the same lock that guards recording, closing a narrow race reachable when dispatcher marshalling is bypassed (tests, startup/shutdown).
- **Super-resolution guards against dimension overflow** - The upscaled canvas size is now computed with 64-bit multiplication and clamped, so an extreme model scale factor cannot overflow and wrap to a bogus dimension.
- **Save a copy preserves image metadata** - Saving an unedited copy now reloads the source file through Magick.NET, so embedded EXIF, IPTC, XMP, and ICC color profiles survive the copy instead of being discarded by the in-memory pixel re-encode. Clipboard pastes and non-raster sources still use the pixel path.

### Security

- **Magick.NET upgraded to 14.15.0** - Bundles ImageMagick 7.1.2-27 and libheif >=1.22.0, addressing CVE-2026-32740 (heap write decoding crafted HEIF/AVIF grid tiles) and the 2026 ImageMagick heap/OOB-write CVEs on the untrusted-file fallback decode path Images uses for HEIF/AVIF/RAW/etc. Runtime-provenance docs and the vulnerable-package gate stay in sync.

### Changed

- **Theme selection is now available in Settings** - Appearance exposes Dark, Light, and Follow Windows choices that apply immediately, while the accessibility high-contrast override remains independent.
- **Shared chrome uses one premium visual language** - Dark and light surfaces now use neutral charcoal/cool-gray layering with a warm accent across buttons, tabs, selection, focus, and tool windows instead of mixing the new workspace with legacy purple and blue controls.
- **Keyboard focus no longer shifts layouts** - Shared buttons, tabs, checkboxes, text fields, expanders, and rail controls keep a stable one-pixel border while changing to the focus color, eliminating subtle size jitter during keyboard navigation.
- **Accessibility descriptions match current behavior** - Reduce Motion and high-contrast settings now describe their app-wide effects instead of older partial or future-tense behavior.

## v0.2.25 - 2026-07-09

### Changed

- **Viewer workspace reimagined around the image** - The main shell now uses a 52px navigation rail, neutral charcoal canvas, 300px contextual inspector, shorter filmstrip, warm focus/selection accents, and a compact navigation/fit/zoom command row with advanced actions removed from permanent chrome.
- **Inspector and empty states debloated** - Duplicate recent-folder/history sections, routine metadata warnings, advanced tool cards, marketing-style capability copy, and redundant settings/diagnostics actions no longer compete with the active image; deeper color analysis remains available under More details.
- **Gallery and settings hierarchy tightened** - Gallery now shares the viewer canvas, keeps search plus common sort modes visible, and uses warm tile selection; Settings uses a smaller title hierarchy and concise automatic-save status instead of a decorative header tile and feature inventory.
- **Premium viewer mockup captured** - The image-generated design target is preserved at `assets/mockups/premium-viewer-v0.2.25.png` for visual parity checks.

## 0.2.24

### Fixed

- **Motion photo state clears on load failure** - Load failures and empty-viewer transitions now clear motion-photo, companion-video, and motion-video-playback state so stale extract/play buttons from a previous file cannot appear on an error screen or empty viewer.
- **Annotation number baking matches overlay contrast** - The Magick.NET annotation baking path now picks black or white number text from the marker fill luminance, matching the WPF overlay that already did this, so saved images with light-colored number markers are readable.
- **Contact sheet colors are parameterized** - ContactSheetService no longer hardcodes Catppuccin Mocha hex values for text, placeholder, and watermark colors; callers can pass theme-appropriate colors via ContactSheetOptions.
- **Macro rename carries sidecar files** - MacroActionService rename-pattern steps now call SidecarCompanionFiles.TryMoveAlongside after File.Move, matching the sidecar-carry pattern in RenameService, DuplicateCleanupService, and FileHealthScanService.
- **Inpaint mode setter uses change guard** - IsInpaintMode and InpaintBrushRadius setters now use the standard Set(ref) change-detection pattern, eliminating redundant PropertyChanged notifications on same-value assignments.
- **Background removal clone is exception-safe** - BackgroundRemovalService.RunInference now guards the clone-then-composite sequence with try/catch so the cloned MagickImage is disposed if Composite throws.

## 0.2.23

### Fixed

- **Removed-file navigation updates immediately** - When the current image is deleted or removed from the navigator, the viewer now publishes the next path immediately while the async decode continues, so stale filenames do not linger in the shell.
- **Theme overlays load reliably from tests and secondary entry points** - Latte and high-contrast overlays now use assembly-qualified pack URIs, preventing resource lookup failures outside the main app startup path.
- **Catalog folder queries tolerate path normalization drift** - Folder queries now normalize both the requested folder and stored asset folders before comparison, so persisted relative or untrimmed paths still match.
- **Dialog owner lookup is dispatcher-safe** - Delete confirmations and secondary tool windows no longer read `Application.Current.MainWindow` from the wrong dispatcher thread.
- **Network egress entries survive dispatcher shutdown** - Network activity recorded after a WPF dispatcher is shutting down now falls back to direct insertion instead of disappearing behind a never-pumped dispatcher queue.
- **Store codec launch failures are honest** - If Windows cannot open the Microsoft Store codec extension link, Images now shows a failure toast instead of claiming the Store page opened.
- **Annotation marker labels stay readable** - Number annotations now choose black or white label text from the marker fill color, so white and yellow markers are no longer unreadable; annotation drags also recover cleanly from mouse-capture loss.
- **Canvas tools recover from mouse-capture loss** - Retouch, red-eye, exposure brush, crop, selection, and inspector drags now clear transient pointer state when WPF mouse capture is lost, preventing stale brush or drag state from leaking into the next pointer move.
- **Clipboard paste is not blocked by temp cleanup** - Clipboard image paste now continues if best-effort temp-image pruning cannot be queued, and paste feedback uses clearer status text.
- **Update-check network bytes are accurate** - Successful update checks now record the actual JSON bytes read when the server does not provide `Content-Length`, and oversized responses fail as a completed update-check error instead of an unexpected fault.
- **Session tray saves are collision-safe** - Saving a session tray now uses a unique sibling temp file instead of clobbering `*.tmp` files, and loading a session reports only entries that were actually added.

## 0.2.22

### Changed

- **Command palette taxonomy tightened** - Common viewer commands now rank first, heavyweight utilities appear under an Advanced tools category, task-oriented synonyms make advanced commands searchable, and Review-related queries no longer surface retired workflow entries.
- **Explorer-like folder sort fallback added** - Folder sorting now includes an explicit Explorer-like name order that uses a deterministic Shell-style fallback when Images cannot read a live Explorer window's private sort/grouping state.
- **Viewer shell debloated and premium-polished** - The default rail is now compact icon-only chrome, advanced Search/Batch/Export surfaces no longer occupy the primary rail, the right panel is renamed to Details, and advanced tool cards are removed from the default inspector surface.
- **Default viewer controls are quieter** - Compare, Export, Print, Save-copy, and GPS-strip actions no longer sit in the bottom viewer toolbar; those power tools remain available through the context menu and command palette.
- **Command palette mode noise reduced** - Legacy workflow-mode entries are no longer advertised in command search after the Review workflow removal.
- **Workflow modes collapsed to the default viewer** - Organize/Edit/Book/Diagnostics mode state is no longer restored or advertised; legacy stored values normalize back to Viewer.
- **Review documentation purged from live guidance** - Accessibility and product-planning docs no longer present the retired Review/rating workflow as current UI, and the manual screen-reader matrix now covers active viewer surfaces instead.
- **Runtime provenance docs are gated** - Release readiness now fails when current runtime/package documentation drifts from Magick.NET, SharpCompress, Ghostscript, jpegtran, or SQLite package provenance, and archive docs now match SharpCompress 0.49.1.
- **Manual dependency sweep completed** - `Microsoft.NET.Test.Sdk` moved to 18.7.0; NuGet vulnerable/deprecated scans are clean. Remaining outdated entries are transitive packages held by current ONNX DirectML and SQLitePCLRaw package graphs.

### Fixed

- **Recycle Bin dependency warning removed** - Delete-to-Recycle-Bin still uses the framework VisualBasic file-operation API, but the unnecessary `Microsoft.VisualBasic` NuGet package reference is gone and Release builds no longer emit `NU1510`.
- **Release readiness rejects placeholder package hashes** - The no-assets readiness path now validates committed package manifests for the current version, manifest generation rejects placeholder checksum entries, and SBOM generation works under Windows PowerShell 5.1.
- **Semantic Search Reveal selects files in Explorer** - Reveal now uses the Explorer selection helper instead of launching the result file's associated app, and missing results stay in-window with a warning.
- **External edit reload exceptions stay contained** - Exceptions thrown by the external-edit reload callback are now logged and surfaced through the existing toast path instead of escaping the dispatcher timer.
- **Sidecar writes are collision-safe** - XMP sidecar saves now use unique temp files and serialize final swaps so parallel tag/import/Picasa writes cannot collide on a shared temp path or leave stale temp files behind.
- **Import duplicate scans stay inside the destination tree** - Import Inbox destination hashing now skips reparse-point directories, matching the source scan guard so linked folders outside the library cannot be traversed for duplicate detection.
- **Import sidecar rollback is bounded** - Existing XMP sidecars larger than the rollback snapshot cap now fail the import before metadata edits, with copied/moved files rolled back and the oversized sidecar left untouched.

## 0.2.20

### Removed

- **Viewer Review workflow removed** — The Review rail button, side-panel rating/pick/reject card, assisted-culling scorer, Review workflow mode, Review command-palette entry, and Review hotkeys have been removed to keep the viewer lean.
- **XMP rating folder import removed from the main viewer** — The command-palette action that wrote imported sidecar ratings through the old Review path is gone; tag-sidecar import/export remains under Tag relationships.

## 0.2.19

### Fixed

- **Viewer top command bar removed** — The floating image command bar with Compare and Export actions no longer covers the top of the image viewport; the existing position/page/HUD chips now sit closer to the top edge.

## 0.2.18

### Fixed

- **XMP sidecars follow rename and quarantine moves** — Rename, undo, file-health rename/quarantine, and duplicate-cleanup quarantine now carry both `image.ext.xmp` and `stem.xmp` companion files without overwriting existing sidecars, and recovery records can restore moved sidecars with the image.
- **Case-only renames are real renames** — Renaming `photo.jpg` to `PHOTO.jpg` now performs the NTFS case-only move and updates the viewer instead of reporting a no-op.
- **Rename/navigation races no longer corrupt the folder list** — Rename and undo now update the navigator by captured source path instead of the current index, rename commits are busy-gated during in-flight loads, dead back-history entries are dropped, and external renames from supported to unsupported extensions refresh the folder list.
- **Semantic Search shutdown and CLIP inference are hardened** — Closing the window during indexing now cancels first and disposes ONNX sessions after the in-flight task finishes, CLIP inference is serialized against disposal, partial provider creation cleans up native sessions, text attention masks no longer truncate at token id `0`, and semantic/settings SQLite connections use private WAL cache mode.
- **C2PA inspection cannot fetch remote manifests** — c2patool reads now pass a no-network settings file, the child-process inspection is recorded in the network-egress log, system PATH is no longer searched for auto-run c2patool binaries, and only actual no-manifest output is classified as no-manifest.
- **Import Inbox keeps processing after malformed sidecars** — A corrupt pre-existing XMP sidecar now fails only that import request, rolls back any moved original, and preserves the rest of the batch result.
- **Review location clears remove stale XMP values** — Clearing a review location now removes the Photoshop City/State/Country and IPTC Location attributes instead of leaving old place metadata behind while reporting success.
- **Picasa face regions accept omitted leading zeros** — `rect64(...)` values with 1-15 hex digits are left-padded before parsing, so faces near the top or left edge are no longer dropped.
- **GPS-strip import fails closed on unreadable files** — Metadata preview read failures are now surfaced separately from "no GPS fields," so Import Inbox rolls back unreadable non-rewritable files when GPS stripping was requested.
- **Recursive scanners skip reparse-point directories** — Duplicate Cleanup, Import Inbox, and Catalog rebuild now avoid junction/symlink directories so cyclic folder links cannot trigger runaway traversal.
- **Tile cache eviction protects every active pyramid** — Eviction now skips all tile cache directories in active use or mid-build, so secondary huge-image previews cannot evict the main viewer's displayed pyramid.
- **Delete confirmations cannot remove the wrong file during slideshow** — Delete and lossless-JPEG trim confirmations now run under the operation-busy guard, and deletes remove the captured path instead of the current index if navigation changes while a modal dialog is open.
- **Crop Enter respects text entry focus** — Pressing Enter while a text box, password box, rich text box, or editable combo box has focus no longer applies an active crop selection.
- **Auto crop starts after busy-wrapped loads** — Freehand crop mode now starts after async/open-dialog/page-turn/slideshow loads clear their operation-busy status instead of only on synchronous open paths.
- **Loop-local stack buffers are hoisted** — Culling ranking and duplicate cleanup now allocate their 8x8 average-hash luminance buffer once per scan/rank operation instead of once per image, and the email header encoder reuses its UTF-8 rune buffer across header characters.
- **Dark-theme hover chrome is consistent on edge controls** — Archive book page-turn zones and annotation color swatches now use custom themed button templates instead of falling back to the default Aero2 hover paint.
- **Command palette results are announced by name** — The command palette list now has a localized automation name, and command items expose their display title instead of the view-model type name to assistive technologies.
- **Tool-window inputs have accessible labels** — Export preview, tag graph, reference board zoom, and crash details controls now expose localized automation names or `LabeledBy` associations.
- **Hint-tier text clears AA contrast** — `Text.Hint`, `SectionLabel`, and `MetaLabel` now use a dedicated per-theme `HintTextBrush` instead of decorative overlay colors.
- **Archive password prompts are themed** — The implicit `PasswordBox` style now mirrors the app's TextBox chrome, including dark surfaces, accent focus, caret, and selection brushes.
- **20 ms GIF frame delays stay fast** — Animated GIF playback now preserves valid 2-centisecond frame delays while still clamping shorter hostile delays.
- **Catalog rescans notice sidecar-only edits** — Incremental catalog rebuilds now compare cached sidecar path and modified time, so XMP rating/tag creation, edits, or removal refresh stale rows even when the image file itself is unchanged.
- **Import Inbox fails cleanly when tag sidecars cannot be written** — Tag export failures now fail the individual import, transfer rollbacks preserve any pre-existing destination sidecar, and in-place imports remove sidecars they created if a later post-import step fails.
- **Recovery restores are no longer limited to the newest 200 records** — Restore and reveal now look up the requested recovery id across the full log, while repeated status updates compact duplicate JSONL rows to the latest record state.
- **MicrosoftPhoto ratings map to the correct star value** — XMP imports, catalog sidecar reads, and review labels now interpret `MicrosoftPhoto:Rating` as the 0-99 Windows scale, and clearing a review rating removes stale element-form rating nodes too.
- **Wrong archive passwords reopen the password prompt** — SharpCompress cryptographic failures now map to `ArchivePasswordRequiredException` instead of escaping as generic archive read errors.
- **Catalog root stats are per-root again** — Multi-root catalog rebuilds now store each root's own indexed and failed counts instead of writing global totals into every `catalog_roots` row.
- **Model Manager no longer trusts stale same-length hashes** — Imported model manifests now store file modified time, and snapshot inspection rehashes modified files before reporting readiness.
- **Ghostscript version probing drains process output while waiting** — The version probe now reads stdout and stderr asynchronously before `WaitForExit`, avoiding pipe-buffer stalls from chatty `gs` builds.
- **Listen mode binds its socket exclusively** — The loopback TCP listener now sets `ExclusiveAddressUse` before binding so another same-user socket cannot reuse the listen port.
- **Network egress log rotation avoids per-entry full-file reads** — The JSONL writer now tracks persisted line count in memory and only reads/trims the log when the cached count exceeds the cap.
- **Support bundles redact more profile path forms** — Redaction now catches Windows short-name profile paths and `file:///C:/Users/...` URI forms in logs and manifest text.
- **Reveal in Explorer handles comma paths** — File selection now uses `SHParseDisplayName` plus `SHOpenFolderAndSelectItems` before falling back to Explorer's `/select,` command line.
- **Email draft cleanup on startup** — Local `.eml` share drafts are now pruned on app startup as well as draft creation, and the share status explains the seven-day local attachment-copy retention.
- **Magick write policy alignment** — Magick format writes now derive from the same high-risk delegate blocklist as extension checks, preventing future policy drift for PS/AI/SVGZ/MVG/MSL-style targets.
- **Background task diagnostics race fix** — Named background counters now serialize start/finish eviction, preventing same-name restarts from losing their running diagnostics entry.
- **Tile cache build-lock hardening** — Cache clears and eviction no longer drop per-directory build locks, preserving mutual exclusion for rebuilds that overlap cache deletion.
- **Collision-safe local JSON saves** — Smart collections and tag graph persistence now use GUID temp files with cleanup instead of fixed `.tmp` paths, avoiding cross-instance save collisions.
- **Thumbnail eviction resilience** — Cache eviction now skips vanished or inaccessible files during sizing instead of aborting the whole sweep.
- **OCR restart busy-state fix** — A stale canceled OCR extraction can no longer clear the busy panel while a newer extraction is still running.
- **External edit reload hardening** — Reload debounce work is now tied to the watched path and the watcher listens for filename changes so atomic rename-over saves trigger reloads without stale-file false toasts.
- **Slideshow state-machine hardening** — Empty or cleared image lists now stop slideshow state, single-image slideshows skip redundant reloads, and shuffle jumps within the current navigator list without folder re-enumeration.
- **Inpaint state guard** — Latent inpaint mask state now resets on navigation, load failure, and clear, and apply is gated by the same current-image capability check as entering inpaint mode.
- **Async command reentrancy guard** — Async commands now disable while their current execution is running, preventing duplicate motion-photo extraction or playback launches from racing to the same output.
- **Command predicate file-state cache** — Hot command and palette predicates now use cached current, compare, and culling-item availability instead of probing the file system on every WPF requery.
- **Main-view long operations yield to the busy panel** — Explicit file-list opens, external-edit reloads, delete advancement, and copy/move transfers now use async decode or worker-thread transfer paths so the dispatcher can render status before heavy work starts.
- **Secondary previews are capped and asynchronous** — Duplicate Cleanup, File Health Scan, Import Inbox, and Reference Board now load bounded preview images off the dispatcher instead of decoding full-size images during selection or card creation.
- **Tile and drag-over UI stalls reduced** — Huge-image tile bitmaps now decode on worker tasks before being attached to the canvas, and drag-over file verdicts are cached for the current file list instead of re-enumerating directories per mouse move.
- **Gallery refresh no longer blocks on smart filters** — Gallery navigation now reconciles thumbnails in place, and smart-filter indexing runs on a worker task with an indexing chip instead of synchronously rebuilding the collection on the dispatcher.
- **Unresolved visibility bindings collapse safely** — `BoolToVis` now treats `DependencyProperty.UnsetValue` like `null` while preserving the existing nonzero integer behavior used by count bindings.
- **Multi-file drops open the full supported set** — Dropping multiple image files now routes through the same file-list open path as multi-file argv instead of silently opening only the first dropped file.
- **Zoom survives layout changes** — `ZoomPanImage` now preserves user-modified zoom and pan through resize, fullscreen edge reveal, and gallery/filmstrip layout changes while untouched fit views still stay fitted.
- **Right-click double-clicks no longer reset zoom** — The viewer's double-click zoom toggle now only handles the left mouse button, leaving right-button context-menu gestures alone.
- **Annotation editing keeps text input and load errors intact** — Enter/Escape no longer apply or close the annotation window while text-entry controls have focus, and missing-file preview failures keep their error status instead of being overwritten by the empty-state message.
- **Batch Processor reports unexpected item faults** — Non-cancellation item failures now become failed run rows, partial result slots are compacted before summary/reporting, and the window shows a failed status instead of crashing on unexpected run exceptions.
- **Import Inbox destination changes wait for scans** — The destination chooser is now disabled during busy scans/import work, preventing overlapping reloads from re-enabling the window early.
- **Reference Board drag state recovers after capture loss** — Drag handles now clear stale state when mouse capture is lost, and mouse-up events are only handled for an active drag.
- **Export Preview cancels superseded encodes** — Preview rebuilds now cancel prior work, ignore stale completions, cancel on close, and suppress constructor-time setting events until the window has finished loading.
- **Main workspace shell feels more premium** — The viewer now has a persistent workflow rail, warmer accent hierarchy, and a denser inspector surface aligned with the generated premium mockup.
- **Filled-button contrast is theme-safe** — Primary and danger buttons now use a per-theme `OnAccentBrush`, Latte clears AA contrast, and high-contrast mode uses system highlight text.
- **Latte native caption matches the window body** — The DWM caption color now uses Latte Base instead of Mantle, and the dead non-adaptive focus elevation token was removed.
- **Open tool windows repaint on theme changes** — Status dots, status cards, reference-board cards, perspective handles, and the archive-password dialog now bind code-behind theme brushes through live resource references instead of stale brush snapshots.
- **Screen-reader names are localizable** — Remaining literal `AutomationProperties.Name` values in the main shell and secondary windows now resolve through localization resources, and the localization script fails on new hardcoded automation names.
- **Grid splitters have usable hit targets** — Tool-window splitters now use a shared 6px transparent hit area with a centered 1px themed hairline and visible keyboard focus styling.

## 0.2.17

Roadmap drain: resolves the remaining code-ready items from the v0.2.16 deep audit.

### Fixed

- **Email drafts encode non-ASCII correctly** — Subject headers use RFC 2047 encoded-words, the attachment name/filename parameters use the RFC 2231 extended syntax, and the quoted-printable-declared body is now actually QP-encoded with soft line breaks. Non-ASCII filenames and source paths previously garbled in mail clients; ASCII values are unchanged.
- **Super-resolution tiling uses the model's true scale** — The tiled upscale path sized its canvas and positioned composited tiles by the caller's assumed scale factor; a model whose real output ratio differed produced gaps or overlaps. The scale is now derived from the model's output/input dimension ratio. (Staged path; no live caller yet.)
- **Tile cache never evicts the active pyramid** — `EvictIfOverCap` could prune a single pyramid larger than the 1 GB cap out from under the viewer. The directory backing the current display is now tracked and skipped during eviction.

### Internal

- **Deterministic update-check tracker test** — Observes the per-name `update-check:manual` counter mid-run instead of the process-wide totals, removing a parallel-execution flake.

## 0.2.16

Deep audit release: 40+ correctness, security, privacy, and quality fixes across the viewer, editing pipeline, import/export, AI services, theming, and accessibility.

### Security & privacy

- **GPS strip now removes XMP and IPTC location** — The privacy strip only removed EXIF GPS tags, leaving `exif:GPS*` in the XMP packet and IPTC City/Country records intact while reporting success. It now scrubs XMP/IPTC location for the GPS category and drops the XMP/IPTC/8BIM profiles for the All category.
- **Import Inbox honors the GPS-strip contract for all formats** — The strip silently skipped non-JPEG/TIFF; it now covers PNG/WebP and fails the import when a format it cannot rewrite still carries location data instead of importing it.
- **Listen-mode UNC bypass closed** — Forward-slash UNC paths (`//host/share`) slipped past the block and triggered an outbound SMB connection; the check now runs on the canonicalized path. Added a 10-second pre-auth deadline and an 8-connection concurrency cap.
- **Support bundle redacts log paths** — Raw logs (which contain full image paths) are now streamed through `%USERPROFILE%` redaction, matching the bundle's own privacy claim.
- **Model integrity re-verified on drift** — `ModelManagerService` rehashes when the on-disk length differs from the manifest, so post-import corruption no longer reports "SHA-256 verified".

### Correctness

- **"Max dimensions" resize is shrink-only** — Every max-dimension resize path (export, export preview, batch, macro, non-destructive edit) upscaled images smaller than the bound; all now use `Greater = true`.
- **Q16 tensor scaling fixed** — The ONNX tensor converters divided saturated blue/green pixels by 255 instead of 65535 on the Q16 build, corrupting inpaint patches and CLIP embeddings. All four converters divide by `Quantum.Max`.
- **Encrypted zip/cbz password prompt** — Password-protected archives went through a reader that cannot detect encryption; routing through SharpCompress restores the prompt.
- **Preload cache leak and staleness** — Size/megapixel-skipped files leaked LRU entries that let the decoded cache exceed its cap; cached decodes are now invalidated when the source file changes on disk.
- **Reload bypasses the preload cache** — Reload could serve a stale pre-edit decode; it now forces a fresh decode.
- **Rename undo and cancel** — Undo "follow the file" compared the wrong path (dead code); a canceled extension edit was committed on the next navigation. Both fixed, and the external-edit watcher re-arms after rename/undo.
- **Recycle-bin cancel no longer reports success** — A canceled shell error dialog returned as "deleted" and removed a still-present file from the list with a phantom recovery record.
- **Explicit-list open matches by full path** — Opening a same-named file from another directory in a cross-directory list no longer silently shows the wrong image.
- **Motion-photo detection scans the whole trailer** — Only the last 256 KB was scanned, missing real 1–4 MB Samsung/Pixel videos; it now walks backward in 1 MB chunks up to 128 MB.
- **Picasa import** — Structural sections (`[Picasa]`, `[Contacts2]`, `[.album:*]`) are no longer reported as missing images; album IDs resolve to names; one unreadable sidecar no longer aborts the whole folder.
- **Import-into-source-folder** no longer duplicates/renames the original (dead `SamePath` guard).

### Crash prevention

- **PerspectiveCorrectionWindow** guards its preview decode (WIC-rejected but Magick-decodable images crashed on open).
- **NonDestructiveEditService** tolerates a malformed sidecar on the write path, matching the read path.
- **EditStackWindow** copy-summary handles a busy clipboard instead of crashing.
- **BatchProcessorWindow** cancels its run on window close.

### Reliability

- **ApplyInpaint hardened** — Now runs behind the operation-busy guard on `AsyncRelayCommand` with a writeback backup, recovery record, and preload reset.
- **Writeback backup failures abort the write** — A failed backup under a configured policy no longer lets the lossy in-place write proceed silently.
- **XMP sidecar writes are atomic** — Picasa, review-label, tag, and import-rating sidecars write via temp-then-swap so a crash can't truncate a merged sidecar.
- **File-health scan skips reparse points** — A junction cycle no longer grows the scan unbounded.
- **EML attachment** fills its buffer across short reads to avoid base64 corruption; **ExifTool** argfile sets `-charset filename=UTF8` for non-ANSI paths.
- **Slideshow** skips ticks while an operation is busy; **OCR** extraction is canceled when switching modes so it can't resurrect its overlay.
- **CLIP provider disposed** — Semantic Search disposes its ~600 MB of native ONNX sessions on window close.
- **Network-egress log** caps in-memory entries and serializes JSONL appends.

### Performance

- **Catalog uses its NOCASE index** — Hot lookups wrapped both sides in `lower()`, defeating the unique index and making rebuild O(n²); they now compare the collated column directly.
- **Gallery smart-filter uses a 64×64 decode hint** instead of decoding every folder image at full resolution just to derive a palette color — the dominant cost behind the gallery-open freeze.

### Accessibility & UX

- **Zoom-at-cursor honors rotation and flip** — Wheel/pinch zoom no longer lurches away from the cursor on rotated or flipped images.
- **Accessible names** added for unlabeled Batch Processor inputs, Import Inbox per-file checkboxes, and the archive password box.
- **High Contrast** refreshes on Windows scheme change, hands the caption to the system scheme, and remaps `CrustColor` to a surface color; editing-overlay tints are now per-theme tokens.
- **Microcopy** — localized the password-dialog "OK", `cancelled`→`canceled`, `directory`→`folder`, and title-cased the crash-dialog title.

## 0.2.15

### Internal

- **AsyncRelayCommand catches non-cancellation exceptions** — Exceptions from command methods now log + toast instead of propagating through `async void` to `DispatcherUnhandledException` and terminating the app. Static `CommandFaulted` event enables graceful error reporting.
- **ApplyRotationToFile and ApplyCropSelection converted to async** — Both now yield to the dispatcher after `BeginOperationStatus` so the operation status overlay renders before the heavy I/O begins. Previously the UI thread never yielded, causing a visible freeze with no feedback on large images.
- **BackgroundTaskTracker evicts idle per-name entries** — Completed task entries are removed from `_byName` when Running reaches 0, preventing unbounded dictionary growth during long sessions with many file operations.

### Theme

- **PerspectiveCorrectionWindow uses themed overlay brushes** — Handle strokes, polygon fills, and label backgrounds now use `AccentBrush`, `AccentSelectionBrush`, `TextBrush`, and `FloatingChromeBrush` instead of hardcoded Mocha hex values. Overlays now adapt correctly to Latte and HighContrast themes.

## 0.2.14

### Correctness

- **GoBack/GoForward no longer corrupt history on failed navigation** — Stack mutations now deferred until `Open` succeeds. Previously, navigating to a deleted file permanently lost the history entry and created a self-referencing forward-navigation loop.
- **OpenRecentArchiveCommand converted to AsyncRelayCommand** — Last remaining `RelayCommand(async ...)` pattern; any non-cancellation exception from archive open would crash the app.
- **SaveAsCopyAsync captures source path before yield** — `CurrentPath` was re-read after `YieldForOperationStatusAsync`, creating a TOCTOU race if a FileSystemWatcher event changed the current file during the dispatcher yield.
- **AnnotationsWindow.LoadPreview handles corrupt/unsupported files** — Added `UriKind.Absolute` (prevents fragment truncation on filenames containing `#`) and try-catch for graceful failure on bad image data.
- **MainWindow MotionVideoPlayer adds UriKind.Absolute** — Same fragment-truncation fix for motion photo video playback.
- **QuarantineExtrasButton_Click catches I/O exceptions** — Only async-void handler with no catch; disk errors during quarantine would crash the app.
- **Window_Drop removes dead async keyword** — No awaits, generated CS1998 warning.

### Theme

- **ViewerSurfaceBrush added to all three theme dictionaries** — Referenced by 4 tool windows (Annotations, Adjustments, Effects, PerspectiveCorrection) but never defined; DynamicResource silently resolved to null, making preview canvases transparent.
- **CrashDialog success state uses themed SuccessPanelBrush** — Was the only code path hardcoding Mocha green instead of using the theme resource.
- **ReferenceBoardWindow uses themed AccentPanelBrush and SurfacePanelBrush** — Group frame and header backgrounds now adapt to Latte and HighContrast themes.

### Internal

- **CancellationTokenSource disposed on window close** — DuplicateCleanupWindow, FileHealthScanWindow, ImportInboxWindow, and SemanticSearchWindow now dispose their CTS in the Closed handler instead of only cancelling it.
- **NetworkEgressService.LoadPersistedEntries dispatches to UI thread** — Called via `Task.Run` at startup; `_entries.Add` on the thread pool thread would throw `NotSupportedException` if the About panel was already bound.
- **RestartSlideshowTimer reuses existing DispatcherTimer** — Previously allocated a new timer on every restart without unsubscribing the old Tick handler, causing redundant allocations during slideshows.

## 0.2.13

### Theme

- **Runtime theme switching now updates all windows** — Converted 488 `StaticResource` brush references to `DynamicResource` across MainWindow and 27 secondary window/overlay XAML files so theme changes via Settings take effect immediately without restarting or re-opening windows.

### Internal

- **AsyncRelayCommand replaces async void command pattern** — 25 `RelayCommand(async () => await …)` usages in MainViewModel now use `AsyncRelayCommand` which accepts `Func<Task>`, catches `OperationCanceledException` (expected during navigation), and routes other exceptions through the dispatcher crash handler instead of terminating the process.
- **Preload eviction now cancels in-flight decodes** — PreloadService uses per-entry linked `CancellationTokenSource` so evicted cache entries cancel their background decode immediately instead of running to completion.
- **Navigation history uses O(1) bounded collection** — DirectoryNavigator back/forward stacks replaced with `LinkedList<string>` so push-past-cap drops the oldest entry in O(1) instead of O(n) stack-to-array-to-stack rebuild.
- **Monitor work area fallback returns physical pixels** — `GetCurrentMonitorWorkArea` fallback paths now convert `SystemParameters.WorkArea` from logical to physical pixels, matching the method's contract and preventing double-conversion by callers.

### UX

- **Premium main-viewer command polish** — Viewport context menus are now scroll-bounded, sectioned, and submenu-capable; first-run and side-panel launch actions use consistent ellipsis copy, icon semantics, and left-aligned compact tool buttons.
- **Shared premium tool-window shell** — Secondary workbenches now use consistent header, sidebar, workspace, status-bar, icon-tile, and empty-state treatments so batch export, cleanup, recovery, model, semantic search, and edit tools feel like one coherent product surface.

### Fixes

- **Viewport context menu is smoke-covered** — Right-clicks from the image viewport now open the existing context menu, and the smoke gate verifies the constrained-window menu stays bounded or scrollable, exposes grouped root commands, opens the Compare submenu, and reaches `Compare with…` by keyboard.
- **Secondary window resource crashes are covered** — shared path converters are now registered in the theme dictionary and About's background-jobs card no longer references Settings-only resources, preventing startup/About XAML crashes from missing `StaticResource` keys.
- **Semantic search fallback is explicit** — CLIP provider creation/preprocessing failures now log warning context, semantic status reports the active provider plus fallback reason, the search window shows deterministic fallback copy, and fixture tests pin deterministic query ranking.
- **Trust-path diagnostics no longer disappear silently** — C2PA runtime/manifest failures, contact-sheet degraded reads, listen-mode client errors, ExifTool cleanup failures, and performance-report storage failures now log contextual diagnostics; About diagnostics now shows C2PA runtime degraded/ready status.
- **C2PA trust environment setup no longer throws** — c2patool inspection now initializes empty trust-anchor/config variables only when absent, preventing missing environment keys from turning a valid no-manifest read into an inspection error.
- **Dispatcher fatal exceptions no longer resume the WPF app** — the dispatcher crash path now logs, writes the crash record/minidump, shows the crash dialog, flushes logs, and returns unhandled so WPF terminates instead of continuing in an undefined state.
- **ExifTool process output no longer risks pipe-buffer stalls** — the process runner now waits asynchronously while stdout and stderr drain, kills timed-out process trees, and preserves any completed output for diagnostics.
- **Tile pyramid cache builds are serialized per image** — concurrent requests for the same deep-zoom pyramid now reuse a per-cache-key build lock, re-check the completed manifest inside the lock, and publish `pyramid.json` atomically after tiles are written.
- **Import inbox GPS-strip failures are no longer silent** — when a requested GPS metadata strip fails after a copy or move, the import is reported as failed and the transferred file is rolled back where possible so a GPS-bearing file is not silently accepted into the destination.
- **APNG export capability correction** — Save/export no longer advertises APNG as a writable target when the runtime cannot encode it reliably. APNG files still open and inspect as before; `.apng` export targets resolve to PNG.
- **Viewport context menu hit target restored** — the image viewport is explicitly hit-testable, so right-click opens the bounded context menu even when the pointer lands on empty viewport space around the rendered image.

- **Parallel batch filename collision** — `RunAsync` now reserves output filenames via `ConcurrentDictionary` across parallel tasks, preventing TOCTOU races where two concurrent writes could silently overwrite the same output file. Also removed a pre-loop cancellation check that could leave null entries in the task array, causing `Task.WhenAll` to throw `ArgumentException` instead of `OperationCanceledException`.
- **ListenService path canonicalization** — incoming TCP paths are now canonicalized with `Path.GetFullPath` before the existence check, preventing `..` segment traversal.
- **Catalog LoadAllAssets missing palette** — `ReadAssetRecord` now reads the `palette` column, so `CatalogRebuildResult.Assets` returns palette data after a scan.
- **External-edit watcher re-armed after navigation** — `ExternalEditReloadController.Arm` is now called in `CompleteCurrentLoad`, so FileSystemWatcher detects external edits to the current file after arrow-key navigation, not just after initial open.
- **CurrentPath set before controller refreshes** — `CurrentPath` is now assigned before metadata/color/C2PA controller refreshes fire, closing a brief window where controllers could compare against the previous path.
- **Activity panel faulted count asymmetry** — Background activity running/faulted counts now derive from the same job set displayed in the panel, preventing the panel from hiding while faulted jobs are still in the visible list.
- **Slideshow timer crash resilience** — Slideshow timer tick is now wrapped in a top-level try-catch to prevent silent slideshow stops on unexpected decode errors.
- **ListenService broken state on port bind failure** — `Start()` no longer leaves the service permanently broken when the requested port is in use; a subsequent call with a different port can succeed.
- **Thumbnail cache quota tracking** — LRU eviction no longer decrements the tracked total before confirming the file delete succeeded, preventing cache growth past the configured cap when files are locked by other processes.
- **NonDestructiveEditService temp file collision** — Atomic sidecar writes now use GUID-based temp filenames to prevent concurrent saves of the same sidecar from clobbering each other.
- **Catalog rebuild crash on inaccessible directories** — Directory enumeration during catalog rebuild now uses `IgnoreInaccessible` to skip permission-denied subdirectories instead of aborting the entire scan.
- **Duplicate cleanup IndexOutOfRange guard** — Similar-image finding summaries and sort now safely handle findings with fewer than two candidates.
- **Tile cache lock memory leak** — Build lock entries are now removed when tile pyramid caches are cleared, preventing unbounded dictionary growth in long sessions.
- **Import inbox GPS strip ordering** — Post-import edits now write sidecar tags and ratings before stripping GPS metadata, so rollback on failure preserves the original file's GPS coordinates.
- **Atomic write TOCTOU race** — Export and batch processor atomic writes now use `File.Move(overwrite: true)` instead of `File.Exists` + `File.Replace/Move`, eliminating a race where a concurrent write could cause data loss.
- **MenuItem hardcoded checked-highlight color** — Replaced a Mocha-specific `#1A89B4FA` in the global MenuItem template trigger with the theme-aware `AccentPanelBrush`.
- **DarkTheme missing theme name marker** — Added `Images.Theme.Name` resource key to DarkTheme for consistency with Latte and HighContrast dictionaries.
- **Gallery focus trap** — Gallery ListBoxItem now sets `Focusable="False"` to delegate keyboard focus to child buttons, matching the filmstrip pattern.
- **Annotation swatch accessibility** — Color palette buttons now have `AutomationProperties.Name` and `ToolTip` so screen readers can identify each color.
- **Sibling folder settings localization** — The sibling folder auto-switch toggle in Settings now uses localized resource strings instead of hardcoded English.
- **RAW preview loading state** — `IsImageLoading` is now re-set to `true` after displaying the embedded JPEG preview, so the loading indicator stays visible while the full RAW decode runs.
- **ApplyInpaint busy guard** — `ApplyInpaintCommand.CanExecute` now checks `!IsOperationBusy`, preventing double-invoke of concurrent inpaint operations.
- **Slideshow flush pending rename** — `SlideshowTimer_Tick` now calls `FlushPendingRename()` before navigating, so a rename in progress is committed rather than silently discarded.
- **CatalogService SHA-256 file sharing** — `ComputeSha256` now opens files with `FileShare.ReadWrite | FileShare.Delete`, matching the rest of the codebase and preventing failures on files being edited by another application.
- **Theme-aware window captions** — `WindowChrome.ApplyDarkCaption` now checks `ThemeService.CurrentMode` and applies Catppuccin Latte light caption colors when the light theme is active, preventing a dark title bar clashing with a light window body.
- **Controller error logging** — `ExternalEditReloadController`, `PhotoMetadataController`, and `ColorAnalysisController` now log exceptions instead of silently swallowing them in catch blocks. `ExternalEditReloadController.Arm` now catches specific exception types instead of bare `catch`.
- **ListenService token truncation** — session token is now logged as the first 8 characters only, preventing full token exposure in log files or support bundles.
- **ImageLoader QuickDimensions reliability** — `BitmapCacheOption.OnLoad` ensures all metadata is read before the stream closes, preventing silent failures on codecs that defer dimension reading.
- **Fullscreen edge-hover panel bugs** — fixed two issues: (1) hiding logic no longer depends on the other panel's state, so each panel hides independently when the mouse leaves its edge zone, (2) `HideFullscreenPanels` now explicitly collapses the right side panel, preventing a WPF binding-cleared bug where the side panel would stay visible on the second fullscreen entry.
- **Stabilized STA supersession controller tests** — `PhotoMetadataControllerTests` and `ColorAnalysisControllerTests` supersession tests no longer intermittently fail during parallel full-suite runs. Root cause was thread pool starvation; fixed by releasing the blocked reader immediately after supersession, widening `PumpUntil` deadline to 5s, and extending the dispatcher drain interval.
- **Release-readiness script repaired** — removed stale `PROJECT_CONTEXT.md` requirement that blocked valid releases; script now validates the current `ROADMAP.md`/`Roadmap_Blocked.md` policy instead.
- **Stale version references corrected** — release support policy updated from `0.1.x`/`net9.0` to `0.2.x`/`net10.0`; release checklist updated to match current roadmap hygiene rules.
- **23 hardcoded XAML hex colors replaced with semantic theme tokens** — status chips, selected-item highlights, overlay dimmers, and subtle surface backgrounds across 8 windows now consume `DynamicResource` brushes from the theme dictionaries. New tokens: `OverlayDimmerBrush`, `SubtleSurfaceBrush`. Light/dark/high-contrast themes all updated.
- **Async void crash prevention (3 handlers)** — `EditStackWindow.ExportButton_Click`, `ImportInboxWindow.ImportButton_Click`, and `ImportInboxWindow.ImportPicasaButton_Click` now catch I/O exceptions instead of crashing the app on disk-full or file-locked errors.
- **FindResource → TryFindResource (14 call sites)** — Programmatic resource lookups in `ReferenceBoardWindow`, `AboutWindow`, `CrashDialog`, and `MainWindow` now use `TryFindResource` with fallbacks, preventing crashes on missing theme resources.
- **Cross-monitor DPI correction** — `MonitorService.MoveWindowToMonitor` now queries the target monitor's DPI via `GetDpiForMonitor` instead of using the source monitor's DPI, fixing incorrect window sizing when moving between monitors with different DPI scaling.
- **CancellationTokenSource disposal leaks (4 windows)** — `DuplicateCleanupWindow`, `FileHealthScanWindow`, `SemanticSearchWindow`, and `ImportInboxWindow` now dispose the old CTS before creating a new one on re-scan.
- **FolderPreviewController semaphore disposal race** — Removed premature `SemaphoreSlim.Dispose()` call that raced with in-flight thumbnail decode tasks during shutdown, causing misleading error log entries.
- **CurrentPath data race in SaveAsCopy and PlayMotionVideo** — `CurrentPath` is now captured into a local variable before `Task.Run` lambdas in `SaveAsCopyAsync` and `PlayMotionVideoAsync`, preventing a race where the rename debounce timer could change the path between the null-check and lambda execution.
- **ListenService shutdown hang** — Replaced synchronous `Dispatcher.Invoke` with `BeginInvoke` in the TCP listen callback to prevent hangs when the dispatcher message pump has stopped.
- **Loading indicator storyboard leak** — Added `StopStoryboard` exit action to the loading ellipse pulse animation so each load cycle does not accumulate orphaned composition-thread clocks.
- **STA test stability** — Added `MainViewModelStateTests` to the serialized `WpfSmoke` collection to prevent intermittent failures from STA thread pollution.

### Features

- **Local assisted culling lane** — Review mode can score the current folder with local-only sharpness, exposure clipping, similarity, and existing XMP rating/pick/reject signals, show reasons per ranked file, and apply keep/reject labels without network access.
- **C2PA export provenance handoff** — Export preview and Save a copy now report whether Content Credentials will be preserved, written through an approved C2PA writer, or omitted; current re-encoded exports explicitly omit credentials unless a future approved writer is configured.
- **Picasa metadata migration importer** — Import Inbox can parse folder-level `.picasa.ini` files plus optional `contacts.xml`, then write XMP sidecars for star ratings, album tags, and face regions without modifying source images.
- **Multi-path launch sessions** — `Images.exe a.jpg b.png c.webp` opens an explicit ad hoc set spanning different folders. Next/previous/Home/End navigate the argument list in order; single-path launch falls back to the existing folder scan. `DirectoryNavigator.OpenExplicitList` supports the feature with 3 new regression tests.
- **Redacted support bundle export** — About window now offers a one-click "Export support bundle" that writes a ZIP containing system info, codec report, network activity summary, diagnostics status, recent logs, crash log, recovery records, redacted settings, and cache health. No image bytes or private paths are included.
- **Local data management panel** — Settings Diagnostics now shows per-store sizes (thumbnails, logs, recovery, semantic index, models, network log, settings DB) and offers individual clear actions for thumbnails, logs, recovery log, and network activity with a refresh button.
- **UIA accessibility contract assertions** — FlaUI smoke tests now verify canvas automation name/help text pattern, window title with filename, navigation button names, toolbar button names, and folder position chip per the documented UIA tree.
- **XMP write-through for color labels, keywords, and location** — `ReviewLabelService` now writes `xmp:Label` (color labels) and IPTC/Photoshop location fields to sidecars. `XmpSidecarImportService.ApplyFolder` applies ratings, color labels, keywords, and location in one pass with per-field counts. 4 new regression tests.
- **CLIP pipeline validation with explicit fallback reasons** — Model Manager exposes a Validate button that runs step-by-step checks (file availability, tokenizer load, preprocessor config, ONNX session creation, text embedding smoke) and surfaces exact failure reasons. `SemanticSearchService.ClipFallbackReason` explains why the deterministic provider was used.
- **Start surface with recent folders, books, and import inbox** — the no-image launch panel now shows recent folders (clickable, bound to MRU), recent archive books with page progress, and an Import Inbox button alongside the existing Open/Paste/Settings/Diagnostics actions.
- **Background jobs center** — `BackgroundJobsService` tracks running and recent async tasks with name, state, duration, error, and affected count. The About window surfaces a Jobs panel with session summary and per-job details.
- **Workflow modes** — Viewer, Review, Organize, Edit, Book, and Diagnostics modes switch between chrome presets (filmstrip, metadata HUD, gallery, review labels). Modes are accessible via the command palette ("Mode: Review", etc.), persisted across sessions, and respect peek/fullscreen isolation.

- **Quick keyword sets** — `KeywordSetService` persists named keyword presets to `keyword-sets.json`, supports add/remove/rename/apply to image sidecars via `TagGraphService`, and exports/imports definitions as portable JSON. 7 regression tests.
- **Performance budget CLI** — `Images.exe --perf-report` measures process-to-CLI time, directory scan, thumbnail cache health, settings DB access, and memory working set against configurable thresholds with pass/warn status.
- **Incremental catalog rescan** — `CatalogService.Rebuild` now skips unchanged files (same size + modified time), removes stale paths, and reports reused/updated/removed counts. Repeat scans avoid re-hashing ~90% of files for large libraries. 2 regression tests.
- **Cross-folder session tray** — `SessionTrayService` manages an ordered, deduplicated list of image paths from any folder. Add, remove, reorder, save/load plain text file lists (with comment and blank line tolerance), and filter to valid entries. 7 regression tests.
- **Saved smart collections** — `SmartCollectionService` persists named filter collections (rating, tags, format, orientation, dimensions, date, duplicate status) to `smart-collections.json`. Collections can be added, removed, renamed, reordered, and applied against catalog/gallery items. 11 regression tests.
- **Contact sheet export** — `ContactSheetService` plans grid layouts from image lists and renders PNG contact sheets with Magick.NET, thumbnail fitting, filename captions, unreadable-file fallback, and optional watermark. 6 regression tests.

### Infrastructure

- **Pseudo-locale overflow gate** - `Strings.qps-ploc.resx` can be regenerated locally, localization validation now requires and checks the pseudo-locale by default, and WPF smoke coverage opens key secondary windows under expanded strings to catch critical control clipping.
- **Magick.NET security policy gate** - Codec runtime startup now applies and reports app-level Magick.NET resource limits, Ghostscript-gated document previews, huge-dimension rendering guards, and blocked PDF/EPS/SVG/MVG/MSL/URL-style write targets; release diagnostics now fail if the policy is not enforced.

- **Local release readiness parity restored** — `scripts\Test-ReleaseReadiness.ps1` now runs version sync, restore, Release build, tests, high/critical vulnerability blocking, localization parity, release diagnostics, checksum generation, and WinGet/Scoop manifest validation from one local command; release/trust docs now describe local-only gates instead of removed hosted workflows or Dependabot.
- **Secondary tool-window UIA smoke coverage** — Smoke-gate tests now open Settings, About/Diagnostics, Duplicate Cleanup, Semantic Search, Model Manager, and Import Inbox with app theme resources, then verify titles, named controls, keyboard focusability, and critical UIA help text hygiene.
- **Edge-hover contextual panels in fullscreen** — in fullscreen mode (F11), the bottom toolbar and right side panel auto-hide for zero-chrome image viewing. Moving the mouse to the bottom or right edge of the screen reveals the respective panel; panels auto-hide after 2 seconds when the mouse leaves the edge zone.
- **Draggable comparison divider in export preview** — the side-by-side export preview now has a draggable GridSplitter between original and encoded output. Drag the divider to adjust comparison proportions; the splitter hides in difference-view mode.
- **Color palette extraction in catalog** — catalog scans now extract the dominant color palette (red/orange/yellow/green/cyan/blue/purple/pink/dark/light/gray) from each image and persist it in the catalog DB. Gallery `palette:` filter tokens query catalog-backed palette data. Schema migrated v1→v2 with `ALTER TABLE ADD COLUMN palette`.
- **Embedded-JPEG-first RAW preview** — RAW files (DNG/NEF/CR2/CR3/ARW/RAF/ORF/PEF and 25+ formats) now show the embedded EXIF thumbnail immediately while the full demosaic decode runs in the background. The async load path extracts the preview via `MagickImage.Ping` + `ExifProfile.CreateThumbnail` without reading the full RAW data. `LoadResult.IsPreview` flag distinguishes preview from full decode.
- **Parallel batch processing** — `BatchProcessorService.RunAsync` processes files concurrently with `SemaphoreSlim`-bounded parallelism (default `ProcessorCount - 1`). The batch window now reports per-file progress during runs. Throughput scales with available cores on large batches. 3 new regression tests.
- **WCAG 2.5.7/2.5.8 accessibility audit** — fixed two undersized interactive chips (channel isolation and slideshow indicator) with `MinHeight="24"`. Documented drag-operation alternatives and known limitations in `docs/accessibility.md`.
- **Test coverage for 11 previously untested services** — 89 new regression tests covering BackgroundJobsService, SupportedImageFormats, WritebackGuardService, WorkflowModeService, DirectorySortMode, PerformanceBudgetService, MetadataEditService, CatalogQueryService, AppInfo, LaunchTiming, and SupportBundleService. Total test count: 708 passed.
- **CI runner pinned to `windows-2025`** — CI, release, and security workflows now use `windows-2025` instead of `windows-latest` to avoid breakage from the June 2026 runner-image migration to Windows Server 2025 + VS 2026.
- **WinGet and Scoop manifest validation** — the release workflow now validates generated Scoop JSON (version, URL, SHA-256 fields) and WinGet YAML (PackageIdentifier, version match) before uploading, with optional `wingetcreate validate` when available.

### Infrastructure

- **WPF smoke tests split into required gate and exploratory tiers** — `LaunchAndClose` and `OpenFixtureImage` now run as a required CI gate (`SmokeGate` category); keyboard-driven interactive tests remain `continue-on-error`.
- **Migrated xUnit v2.9.3 → v3.2.2** — dropped deprecated `Xunit.SkippableFact` in favor of native `Assert.Skip()`; updated test runner to v3.1.5.
- **Deprecated/outdated package CI reporting** — CI and daily security workflows now report deprecated and outdated NuGet packages alongside existing CVE gates, uploading maintenance reports as workflow artifacts.

### Features

- **Operation-chain batch workflow** — Batch Processor now exposes an ordered copy pipeline for resize, rotate, flip, metadata stripping, rename patterns, and export settings. Preview shows output names, dimensions, size deltas, warnings, dry-run remains default, and preview/run work can be canceled.
- **Export preview linked inspection** — Export Preview now uses synchronized pan/zoom canvases for original and encoded output, plus a toggleable difference view generated at encoded dimensions for lossy/export review before saving.
- **Command registry and shortcut rebinding** — `CommandShortcutService` centralizes command IDs, default shortcuts, and user overrides in the `hotkeys` SQLite table. Settings exposes a Hotkeys section with per-command rebinding, conflict detection, and reset-to-default. The command palette, keyboard dispatch, and settings summary now all consume the same registry.
- **Image loading state indicator** — the viewport now clears stale content and shows a pulsing loading indicator while decoding large images. `IsImageLoading` is set true in `PrepareCurrentLoad` and cleared in `CompleteCurrentLoad` (including early-return paths), preventing stale previews after navigation during decode.
- **Centralized ONNX Runtime provider** — one `OnnxRuntimeService` now owns DirectML/CPU probing, SessionOptions creation, and provider label reporting for all AI services (CLIP, background removal, LaMa inpaint, super resolution). Fixes broken provider-name detection.
- **Listen-mode hardening** — per-session cryptographic token authentication, 20/s connection rate limit, 32K char line length cap, inbound/outbound event labeling in the network activity panel, `ClearAll()` to delete persisted logs, and automatic 2000-entry JSONL rotation.
- **Tile-pyramid cache management** — 1 GB cap with LRU eviction for pyramids older than 30 days, `GetHealth()` reporting, `ClearAll()` cache clearing, and automatic post-build eviction.
- **Writeback backup policy** — optional same-folder or app-local backup before destructive crop, rotation, GPS strip, and metadata strip overwrites, configurable via settings.
- **Folder back/forward navigation** — DirectoryNavigator tracks a 50-entry history stack across folder changes, with GoBack()/GoForward() and CanGoBack/CanGoForward properties.
- **XMP sidecar folder import** — command palette action scans a folder for .xmp sidecars and applies ratings to matching images. Keywords reported in toast; write requires future ExifTool integration.
- **Catppuccin Latte light theme** — full Latte palette override with runtime switching. ThemeService supports Dark, Latte, High Contrast, and Follow System modes via the `appearance.theme` setting.
- **WPF smoke test scaffold** — FlaUI-based smoke tests for launch/close, fixture image open, navigation, and Escape exit. CI step runs with `RUN_SMOKE_TESTS=1` on windows-latest.
- **Read-only catalog query boundary** — `CatalogQueryService` wraps the catalog with ListIndexedFolders, QueryByFolder, multi-term Search, and optional path redaction for automation integrations.
- **Localization CI enhancements** — Strings.cs property parity check against resx keys, XAML hard-coded string scan with warnings, and orphaned-property detection.
- **Package-resolution validation** — release readiness script now runs dotnet restore, dotnet build, and a vulnerable-package scan before existing doc/version checks.

- **Command palette (V20-29)** — `Ctrl+Shift+P` opens a VS Code-style fuzzy-search overlay listing 55 commands across 8 categories (Navigate, View, Edit, File, Tools, Review, Compare, Help). Type to filter by name, category, or shortcut; Up/Down to select; Enter or double-click to execute; Escape or click the dimmer to dismiss. No other Windows image viewer ships a command palette.
- **Color-channel isolation (V20-28)** — view individual R, G, B, or A channels as grayscale. Cycle through modes via the command palette or click the channel chip in the bottom toolbar. Mode persists across image navigation. Tile-pyramid (DZI) images skip channel filtering gracefully.
- **Multi-monitor window placement (V20-27)** — window position is now remembered per-monitor so the viewer restores to the correct display across sessions. On multi-monitor setups, the command palette shows "Send to monitor N" commands to move the window between displays. Falls back to primary-monitor clamping when a saved monitor is disconnected.
- **Viewer sort-mode switching (V20-30)** — the main viewer now persists the folder sort order across sessions. Nine sort modes (Name A-Z/Z-A, Modified newest/oldest, Created newest/oldest, Size largest/smallest, Type) are available through the command palette. The selected mode applies to all folder navigation and survives app restarts.
- **Network-listen mode (V20-31)** — `Images.exe --listen <port>` opens the viewer in TCP listen mode on loopback (127.0.0.1). External tools send UTF-8 file paths to open/refresh images live. All received paths are logged in the network activity panel. A green status chip in the toolbar shows the active port.
- **Slideshow (V30-33)** — auto-advances through folder images with configurable 1-60 second interval (default 5s), loop, shuffle, and pause. Start/stop from the command palette; Escape stops; hover or click the green status chip to pause/resume. Manual navigation resets the timer without stopping playback.

### Security

- **Archive reader dependency** — upgraded SharpCompress from 0.47.4 to 0.48.1, clearing the GHSA-6c8g-7p36-r338 / CVE-2026-44788 NuGet vulnerability gate. Images still uses SharpCompress only for read-only archive page streams and does not call the affected `WriteToDirectory()` extraction API.
- **Magick.NET 14.13.0 → 14.14.0** — resolves 12 upstream advisories (2 high, 10 moderate severity) including GHSA-36wm-hprc-mcf5 and GHSA-7gg8-qqx7-92g5. Zero vulnerable NuGet packages remain.
- **Transitive dependency audit** — CI security and release workflows now log the full NuGet transitive dependency tree as an uploadable artifact alongside the vulnerable-package gate, with documented S-09 native decoder floor requirements for future bundled runtimes.
- **ONNX Runtime DirectML 1.24.4** — pinned to 1.24.4 (the latest available release); the previously claimed 1.26.0 version does not exist on NuGet.
- **.NET 10 LTS migration** — moved from .NET 9 STS (EOL November 2026) to .NET 10 LTS (supported through November 2028). All Microsoft.* NuGet packages updated to the 10.0.x track. CI, security, and release workflows updated.
- **Content-based format validation** — files are now probed by magic bytes on open, not just by extension. When the detected content format doesn't match the file extension, an informational toast alerts the user. The same signature detection logic is shared with the file health scanner, eliminating duplicated code.
- **Granular EXIF metadata removal** — the viewport context menu now offers a "Strip metadata" submenu with category choices: device info (make, model, serial numbers), timestamps, software and comments, or all metadata at once. Each category previews what will be removed and writes atomically. The existing GPS-only strip remains as a separate quick action. All strip operations are available through the command palette.
- **Archive password prompt** — password-protected ZIP/CBZ, RAR/CBR, and 7z/CB7 archives now prompt for a password instead of failing with a generic error. The password is cached for the current archive session and cleared when navigating to a non-archive file. SharpCompress handles decryption transparently.
- **Motion Photo / Live Photo detection** — JPEG and HEIC files containing embedded MP4 video segments (Samsung Motion Photos, Google Pixel) are detected by scanning for ftyp boxes near the end of the file. When detected, a context menu and command palette action lets users extract the embedded video to a separate file. Apple Live Photos (.mov companion files alongside JPEGs) are also detected and can be opened directly.
- **Batch metadata strip action** — the macro/batch processor now supports a `strip-metadata` action with a `categories` parameter accepting `gps`, `device`, `timestamps`, `software`, or `all` (comma-separated). Dry-run mode previews how many tags would be removed per file.

### Dependencies

- Microsoft.Data.Sqlite 9.0.0 → 10.0.9
- Microsoft.Extensions.Logging 9.0.0 → 10.0.9
- Microsoft.ML.OnnxRuntime.DirectML pinned at 1.24.4 (latest available)
- Serilog 4.2.0 → 4.3.1
- Serilog.Extensions.Logging 9.0.0 → 10.0.0
- Serilog.Sinks.File 6.0.0 → 7.0.0
- SharpCompress 0.48.1 → 0.49.1
- SQLitePCLRaw.bundle_e_sqlite3 pinned at 3.0.3 (clears GHSA-2m69-gcr7-jv3q High)
- coverlet.collector 6.0.2 → 10.0.1
- Microsoft.NET.Test.Sdk 17.12.0 → 18.6.0
- xunit 2.9.2 → 2.9.3
- Target framework net9.0 → net10.0

### Changed

- **Network activity trust polish** - persisted network activity now restores the newest retained entries first, skips malformed JSONL rows without blocking startup, and the About dialog's Clear log action deletes the local persisted history instead of only clearing the current view.
- **Listen-mode operator polish** - the toolbar chip now refreshes its label/tooltip when listen mode starts, the tooltip/toast/CLI help/README explain the required session-token first line, and the listen-mode path gate has focused tests for local-only file acceptance.
- **XMP import truthfulness** - folder import now matches both `photo.jpg.xmp` and `photo.xmp` sidecars to images, applies only ratings it can actually write, and reports applied, no-rating, unmatched, and failed sidecars separately.
- **Tile-cache cleanup hardening** - failed tile-pyramid builds now remove partial cache directories, and reused/built pyramids refresh their cache timestamp so eviction better reflects recently opened large images.
- **Theme semantic brush hardening** - Latte now overrides the semantic surface/chrome brushes used by shared controls, high-contrast mode now suppresses Latte overlays when active, and selected/accent/status overlays across the viewer resolve through theme tokens instead of dark-only hex values.

- **Settings and collection chrome polish** — shared WPF `DataGrid` and `ListBoxItem` styles now provide intentional row rhythm, hover, selected, focused, and disabled states instead of default Windows chrome. The Hotkeys settings editor now shows quieter shortcut summary copy, inline Default/Custom badges, clearer shortcut edit help text, and a localized live loading indicator in the viewer.
- **Premium desktop polish pass** — refreshed the shared WPF chrome with tighter 8 px radii, calmer elevation, solid accessible focus rings, consistent ComboBox/Tab styles, refined button states, and a tabbed Settings dialog that groups General, Appearance, Accessibility, Advanced, Text extraction, and Diagnostics into a cleaner resizable surface. The main viewer now uses a more forgiving startup size/work-area clamp and a viewport measure guard so large images do not push tool chrome off-screen.
- **Complete jpegtran sidecar staging** — libjpeg-turbo release staging now copies and verifies the required adjacent `jpeg62.dll` alongside `jpegtran.exe`, and the runtime resolver marks incomplete app-local jpegtran bundles unavailable before launching them. This prevents the Windows "jpeg62.dll was not found" loader dialog during diagnostics, startup probing, and release smoke tests.
- **High-contrast runtime theme** — the accessibility high-contrast preference now installs a `SystemColors`-backed theme dictionary immediately, Windows high-contrast mode is honored automatically at startup, and Windows preference/color changes refresh the active dictionary at runtime.
- **Localization foundation** — all user-visible strings across the entire app are now routed through `Strings.resx` resources: MainViewModel (300+ toast/status/error strings), Settings, About, Effects, Adjustments, Model Manager, Duplicate Cleanup, Recovery Center, Batch Processor, Export Preview, File Health Scan, Semantic Search, Tag Graph, Reference Board, Import Inbox, Macro Actions, and all overlays/dialogs. A runtime locale switcher in Settings persists the language preference and applies it on restart.
- **Network egress transparency (P-03)** — every outbound HTTP call now records URL, purpose, bytes, and duration through `NetworkEgressService`. The About window shows a scrollable "Network activity" panel with per-entry cards, copy-to-clipboard, and clear actions. History persists across sessions in a local JSONL file. No competitor ships this.
- **Decode pipeline observability (O-03)** — a custom `Images-Decode` EventSource exposes `images-decoded`, `decode-duration-ms`, `wic-decodes`, `magick-fallback-decodes`, `thumbnail-writes`, and `decode-failures` counters plus `DecodeStarted`/`DecodeCompleted`/`DecodeFailed` events for live `dotnet-counters` monitoring. Recipe in `docs/perf.md`.
- **Store codec extension detection (V20-18)** — when HEIC, AVIF, or JXL decode fails because the Windows Store extension is missing, the load-error panel now names the required extension and shows a one-click "Get" button that opens the Microsoft Store deep-link.
- **Scoop extras manifest (D-03)** — `packaging/scoop/images.json` provides a ready-to-submit Scoop manifest with `checkver` and `autoupdate` sections pointing at GitHub Releases.
- **Migration guide** — `docs/migration-guide.md` documents actionable import steps for digiKam, XnView MP, Apple Photos (via osxphotos), Lightroom Classic, and Picasa users.
- **Metadata capture dates** — EXIF `OffsetTimeOriginal` is now covered by regression tests and rendered with an explicit signed UTC offset when present, while offset-free EXIF dates continue to display without inventing one.
- **WinGet release publisher** — published GitHub releases now have a dedicated WinGet workflow wired to `vedantmgoyal9/winget-releaser@v2`, matching the setup installer asset and cleanly skipping until the required classic `WINGET_TOKEN` secret and `winget-pkgs` fork are configured.
- **Settings information architecture** — Settings now has first-class General, Appearance, Accessibility, Advanced, Hotkeys, Diagnostics, Text extraction, and Privacy sections. New persisted controls cover window-placement restore, reduced viewer motion, high-contrast preference, and archive-book defaults; reduced motion now disables the main viewer's edge-arrow fade animation.
- **Runtime dependency provenance dashboard** — About, `--system-info`, and `--codec-report` now share structured NuGet/runtime/model rows that show source URLs, version, path, SHA-256 where available, advisory status, and setup/release action copy for Magick.NET, SharpCompress, Ghostscript, jpegtran, Windows OCR, and future model runtimes.
- **Local model/runtime manager** — the app now has a Model manager surface and service for approved local model definitions, app-local grouped storage, manual import/delete/reveal actions, pinned SHA-256 validation for OpenCV/Carve LaMa and Qdrant CLIP ViT-B/32 model/tokenizer/preprocessor candidates, Windows ML versus ONNX Runtime DirectML readiness copy, and diagnostics provenance rows without automatic model downloads.
- **Approved jpegtran release staging** — release packaging now stages libjpeg-turbo 3.1.4.1 `jpegtran.exe` from the reviewed `vc-x64` artifact, verifies the installer and extracted executable SHA-256 values, carries the libjpeg-turbo license/readme files, and keeps the executable ignored by git while including it in build/publish output.
- **Release diagnostics smoke** — the release workflow now runs portable and installed `--system-info` / `--codec-report` smoke checks, validates Ghostscript, OCR, jpegtran, and dependency-provenance rows, and uploads the diagnostics logs as workflow artifacts.
- **Compare and overlay review mode** — the viewer can compare the current image with the next folder item, a chosen local file, or the selected duplicate-cleanup pair. Compare mode supports linked pan/zoom/rotate/flip in 2-up and opacity-overlay layouts, A/B swap, keyboard opacity controls, side-panel controls, and Escape exit behavior.
- **Export preview workbench** — `Ctrl+Alt+W` opens an A/B export workbench that encodes the displayed image in memory for JPEG, PNG, WebP, AVIF, and JXL presets, shows original versus encoded preview, estimated output size and byte delta, resize-aware save output, and metadata/transparency/lossy-format warnings before writing a copy.
- **Export capability warnings** — export preview, batch preview, and batch dry-run now share target-format warnings for alpha flattening, animation frame loss, page/layer flattening, EXIF/IPTC/XMP metadata loss, ICC profile risk, and lossy quality settings.
- **Color profile and histogram awareness** — the side panel now reports embedded ICC/profile status, decoded color space, luma and RGB channel stats, shadow/midtone/highlight histogram percentages, alpha transparency stats, and safe unmanaged-color warnings without transforming pixels.
- **Destructive-action recovery center** — the viewer now records move, file-health rename, duplicate/file-health quarantine, crop/rotation/GPS writeback, and Recycle Bin actions in an app-local recovery ledger. The Recovery Center can reveal related paths, restore moves/renames/quarantines with collision-safe targets and sidecar recovery, and explains retention plus non-restorable writeback/Recycling recovery rules.
- **Read-only metadata delete sharing** — photo metadata and color-analysis reads now open Magick.NET streams with delete-sharing so background panels do not briefly block move/delete workflows while they inspect the current file.
- **Catalog schema v1** — the app now has a rebuildable local `catalog.db` foundation that indexes source path, SHA-256 fingerprint, dimensions, file dates, size, codec/format metadata, XMP sidecar path/modified time, rating, tags, and scan timestamps without treating SQLite as the authoritative source of user metadata.
- **Catalog migration guardrails** — catalog schema startup now rejects newer databases instead of downgrading them, runs forward-only SQLite migration hops with integrity checks and WAL checkpointing, creates `catalog.db.bak.v<old>-<new>` backups for existing caches, restores the backup if a hop fails, and verifies a schema canary before the cache is used.
- **Semantic search foundation** — the app now has a local semantic search service and window that explicitly index selected folders, store derived vectors in app-local `semantic-index.db`, search with a deterministic offline metadata embedding provider, filter by folder, open/reveal results, cancel indexing, and delete local search data. Approved ONNX CLIP/SigLIP inference remains gated behind future runtime validation.
- **Culling review mode** — `L` toggles review mode for folder culling. While active, `1`-`5` rate, `0` clears the rating, `P` marks pick, `R` marks reject, and `U` restores the previous review sidecar state. The side panel exposes the same controls and writes local XMP sidecars without requiring a catalog.
- **Automatic freehand crop mode** — normal flat-raster image loads now enter free-aspect crop mode immediately, so dragging on the open image starts a crop without pressing `C`; `C` still toggles crop mode when pan-only canvas control is needed.
- **Crop apply affordances** — Enter now applies an active crop selection from the preview key path, and the crop rectangle shows an on-canvas Apply button anchored to its lower-right edge.
- **Immediate edit preview** — applied crop operations now refresh the displayed image immediately, and the main viewer renders enabled edit-stack operations when loading the current image.
- **Crop file overwrite** — applying a crop now writes the cropped pixels back to the source file, clears baked edit-stack operations, resets stale preload data, and notifies the Windows shell so Explorer thumbnails refresh.
- **Crop format gate** — crop mode now starts only for flat raster image files such as JPEG, PNG, WebP, TIFF, GIF, BMP, HEIC/AVIF/JXL, and similar bitmap formats; PSD/PSB, vector/document previews, archives, and RAW files remain view-only for crop.
- **Pixel selection tool** — `S` now toggles a rectangular on-canvas pixel selection mode with copy/clear controls on the selection edge, side-panel controls, and `Ctrl+C` extraction of the selected pixels to the clipboard.
- **jpegtran runtime provenance** — the app now resolves an optional app-local libjpeg-turbo `jpegtran.exe` sidecar or explicit `IMAGES_JPEGTRAN_EXE` override, then surfaces its path, version, and SHA-256 in About, `--system-info`, and `--codec-report` diagnostics.
- **Lossless JPEG crop writeback** — when an approved local `jpegtran.exe` runtime is available, a single exact MCU-aligned JPEG crop now shells out through a test seam, validates the output, replaces the source atomically with rollback data, and avoids copying stale embedded thumbnails. Missing runtimes, unaligned crops, oriented JPEGs, and multi-operation edit stacks continue through the existing raster overwrite path.
- **Lossless JPEG trim confirmation** — interactive JPEG crop and rotation overwrite now warns before any MCU edge trim, lets the user choose trimmed lossless `jpegtran` writeback or exact raster re-encode, and keeps unattended export/writeback paths exact by default.
- **Inpaint runtime decision** — content-aware repair is now scoped as a future opt-in local LaMa ONNX workflow, using Windows ML first and ONNX Runtime DirectML as fallback, with no bundled model or automatic download in the current viewer/editor.
- **Sharpen, noise reduction, and vignette effects** — `Ctrl+Alt+F` now opens a modeless effects workbench with live Magick.NET previews, Crisp/Clean/Focus presets, Enter-to-apply behavior, XMP edit-stack storage, and Save-a-copy rendering.
- **Rotation writeback** — an explicit Apply rotation to file command now bakes the current right-angle view rotation into flat raster sources, clears baked edit-stack operations, refreshes the displayed image and shell thumbnail, and uses `jpegtran -rotate` for exact aligned JPEGs when the optional runtime is present.
- **Annotations and redaction** — a modeless annotations workbench now supports arrows, boxes, circles, text labels, numbered callouts, freehand pen strokes, blur redaction, and pixelate redaction as non-destructive edit-stack operations rendered on Save a copy.
- **Perspective correction** — `Ctrl+Alt+P` opens a modeless four-corner perspective workbench with draggable handles, keystone nudges, XMP edit-stack storage, and Magick.NET perspective rendering on Save a copy.
- **WinGet and Scoop package manifests** — the release workflow now generates ready-to-submit WinGet multi-file manifests (`SysAdminDoc.Images`) and a Scoop portable manifest (`images.json`) from release checksums, uploads them as workflow artifacts, and prints submission steps. Signing status is documented in `docs/distribution-trust.md`.
- **Deep-zoom tile engine** — huge images (>256 MB or >50 megapixels) now load through a DZI-style WebP tile pyramid under `%LOCALAPPDATA%\Images\tiles\`. The viewer binds the pyramid into the WPF canvas, chooses tile levels from the current zoom, renders only visible cached tiles while panning, supports paged raster frame keys, and disables bitmap-only edit/copy/compare workflows while the display is tile-backed.
- **Background removal** — when an approved segmentation ONNX model (BiRefNet, U-2-Net, or similar) is imported through the Model Manager, background removal runs locally through ONNX Runtime DirectML, produces a transparency mask or a foreground-only RGBA result, and resizes the output back to the original dimensions. Mask-only mode lets users inspect or edit the segmentation before applying.
- **Super-resolution** — when an approved upscaling ONNX model (Real-ESRGAN or similar) is imported through the Model Manager, super-resolution runs locally through ONNX Runtime DirectML. Dynamic-input models can upscale the full image or tile large inputs with overlap; fixed-input models resize through the model dimensions and scale back. The default 4x scale factor is configurable.
- **LaMa ONNX content-aware repair** — when an approved LaMa ONNX model is imported through the Model Manager, a new AI repair mode lets users paint circular mask regions over image areas to fill. The LaMa inference pipeline runs locally through ONNX Runtime DirectML with GPU acceleration and CPU fallback, composites the repaired output back to the original resolution, and writes the result. The Carve LaMa FP32 (512x512 fixed input) and OpenCV LaMa 2025-Jan candidates are both supported.
- **CLIP semantic search MVP** — when approved Qdrant CLIP ViT-B/32 ONNX models are imported through the Model Manager, semantic search automatically upgrades from the deterministic metadata provider to a 512-dimensional CLIP embedding provider backed by ONNX Runtime DirectML. Image and text queries run through local BPE tokenization and CLIP preprocessing with no network calls. The search window, index rebuild, folder management, and cosine similarity ranking all work with the new provider without changes. ONNX Runtime DirectML version and assembly path now appear in About, `--system-info`, and `--codec-report` diagnostics.
- **C2PA content provenance inspection** — when an optional `c2patool` runtime is available (via app-local `Codecs\C2paTool`, system PATH, or `IMAGES_C2PATOOL_EXE`), the side panel shows a read-only Content Credentials section for JPEG, PNG, WebP, AVIF, HEIC, TIFF, and other supported formats. The panel displays the trust badge, claim generator, signature date, assertions, and ingredient provenance from C2PA manifests. Images explicitly communicates that content credentials show provenance (who created or edited a file), not authenticity (whether the content is truthful). Runtime status and SHA-256 appear in About, `--system-info`, and `--codec-report` diagnostics.
- **Auto Enhance** — `Ctrl+Alt+E` now adds a one-click balanced enhancement edit with automatic gamma, white balance, contrast curve, and mild sharpening during Save a copy/export rendering.
- **Copy/Move to folder** — the viewport context menu now copies or moves the current file to a chosen folder, preserves matching XMP sidecars, resolves destination name collisions safely, remembers recent transfer destinations, and refreshes the shell after moves/copies.
- **Wallpaper layout modes** — Set as desktop wallpaper now offers Fill, Fit, Span, and Tile modes and writes the matching Windows wallpaper style before applying the stable app-data wallpaper copy.
- **Send/print/copy actions** — the viewport context menu now supports no-dialog printing to the default printer, local `.eml` email drafts with the current file attached, Copy image, and Copy image and path clipboard payloads.
- **ExifTool safe invocation wrapper** — future metadata-write workflows now have a process-boundary helper that runs ExifTool without shell invocation, sends arguments and target paths through a UTF-8 `-@` argfile, rejects line-break and shell-metacharacter path channels, and cleans temporary argfiles after execution.
- **XMP sidecar import service (M-03, M-04)** — a new `XmpSidecarImportService` reads standard `.xmp` sidecar files and extracts `xmp:Rating` (1-5 or -1 reject), `xmp:Label` (color labels), `dc:subject` (flat keywords), `lr:hierarchicalSubject` (Lightroom/XnView pipe-separated paths), `digiKam:TagsList` (digiKam slash-separated paths), and IPTC/Photoshop location fields. Covers both digiKam "Write metadata to files" and XnView MP "Export to XMP" workflows without reading either app's native database.

### Accessibility

- **A-05 Published UIA tree documentation** — `docs/accessibility.md` documents the full UI Automation tree structure (image canvas, navigation, rename, rating/review, toolbars, editing overlays, dialogs) so screen reader users and accessibility testers know exactly what Narrator, NVDA, and JAWS will announce.
- **A-04 Magnifier caret tracking** — the rename stem TextBox now explicitly raises `TextPatternOnTextSelectionChanged` on every caret move so the Windows Magnifier follows the edit point when "Follow the text insertion point" is active. `AutomationId="StemEditor"` added for reliable UIA element identification.
- **A-06 Screen reader manual test matrix** — `docs/narrator-test-matrix.md` documents a pre-release test script for Narrator, NVDA, and JAWS covering 10 core scenarios (image load, navigation, rename, rating, pick/reject, delete confirmation, gallery, settings, about, toasts) and 5 supplementary checks (filmstrip, OCR overlay, cheatsheet, crop, compare) with expected announcements and per-reader result columns.

### Testing

- **Catalog v1 schema snapshot fixture** — `tests/Images.Tests/Fixtures/catalog.v1.db` is a checked-in SQLite v1 catalog with 3 seeded assets, 5 tags, 1 root, and a schema canary. `CatalogSchemaSnapshotTests` (43 tests) verify the fixture's table/column/index shape, seed data integrity, and that `CatalogService` opens the snapshot via forward migration without data loss. Every future schema bump adds a `catalog.vN.db` and must roll all prior snapshots forward in CI.

## v0.2.11 — 2026-05-05

Self-contained document-preview runtime release.

### Changed

- **Bundled Ghostscript runtime** — portable and installer artifacts now include app-local Ghostscript 10.07.0 so PDF, EPS, PS, and AI previews work on clean machines without requiring users to find and install Ghostscript separately.
- **Ghostscript license/provenance notes** — release documentation now identifies the bundled AGPL Ghostscript runtime, the installed license path, the official Artifex source package, and the SHA-256 values used to verify the runtime installer (`8af854e2d62f9a3a674331321b347118a83928a3726631e458194121cf3bbeec`), bundled `gsdll64.dll` (`1dce67538777ab2f312890f9a2f0ffcff6a4c58ef1149dc6a44f8bd97b31030d`), and source archive (`ddace4e1721f967a55039baff564840225e0baa1d4f5432247ca1ccd1473b7c1`).

## v0.2.10 — 2026-05-05

Performance, reliability, workflow, and product-polish release.

### Changed

- **Improvement tracking** — added a repo-local improvement plan that tracks the 15 engineering, UX, reliability, and CI follow-up items from the May 2026 quality review.
- **CI verification** — added a pull-request/push CI workflow for whitespace diff checks, version metadata sync, vulnerable-package scanning, Release build, tests, and CLI smoke commands.
- **Release metadata gate** — moved version-sync validation into a reusable PowerShell script shared by CI and the release workflow.
- **Shell and clipboard integration** — About, crash recovery, settings, and viewer actions now use shared helpers for opening files/folders/URLs and copying text, reducing duplicated process and clipboard handling.
- **Update-check testability** — update checks now have seams for HTTP, clock, retry-state recording, and state-file behavior, plus non-network tests for release parsing and transient failure policy.
- **Folder preview and sorting** — folder-preview thumbnail orchestration now lives in a focused controller, and the viewer exposes app-owned folder sort modes for natural name, reverse name, modified date, created date, size, and extension grouping.
- **Premium interaction polish** — folder-sort menus now show the active sort with checked menu states, settings changes provide tone-aware saved feedback, and OCR overlay styling now uses shared theme tokens.
- **Recycle Bin confirmation preference** — the delete confirmation now offers a "don't ask again" checkbox, and Settings can restore confirmation before future Recycle Bin deletes.
- **Clipboard import testability** — paste-from-clipboard handling now uses a focused import service with deterministic seams for file lists, image data, storage, naming, and clipboard-temp pruning.
- **Viewer state coverage** — `MainViewModel` now supports isolated settings, clipboard, delete, confirmation, and navigator dependencies for regression tests covering folder-preview sort state, filmstrip persistence, paste opening, and Recycle Bin confirmation preferences.
- **Recycle Bin delete extraction** — Recycle Bin confirmation, "don't ask again" persistence, missing-file handling, and send-failure reporting now live in a focused delete service with direct regression coverage.
- **Rename safety** — extension-unlocked renames now reject unsupported target extensions before touching disk, keeping the viewer and folder navigator in sync.
- **Metadata loading extraction** — photo metadata HUD loading now lives in a focused controller with cancellation, stale-result, timeout, and dispatcher-state coverage.
- **External-edit reload extraction** — external file-watch debounce and reload feedback now live in a focused controller with coverage for coalescing, canceled reloads, failed reload feedback, and watcher creation failures.
- **OCR workflow extraction** — OCR busy/overlay state, cancellation, stale-result guards, local extraction feedback, and overlay-line conversion now live in a focused controller with direct async coverage.
- **Update-check UI extraction** — latest-release state, manual/background update feedback, command invalidation, and release-page opening now live in a focused controller with direct coverage.
- **Folder-preview cancellation coverage** — thumbnail loading now has a deterministic test seam with regression coverage for clear and superseded-refresh cancellation paths.
- **ViewModel relay coverage** — `MainViewModel` now has an internal controller-injection seam with regression coverage for metadata, OCR, and update-check relay properties.
- **UI state hardening** — refresh remains available when the current file was removed externally, and regression tests now cover rename debounce, stale-folder recovery, and command enablement states.
- **Diagnostics status pane** — About now summarizes OCR, Ghostscript, Magick.NET, logs, storage, and update-check state in a compact status section with regression-tested status composition.
- **Diagnostics actions** — the About diagnostics section now lets users copy system info, copy the codec report, open logs, and open the app data folder directly from the status pane.
- **First-run guidance** — the empty viewer state now explains local privacy defaults, broad format support, OCR readiness, document-preview requirements, and Settings/Diagnostics recovery links before a file is opened.
- **Operation status feedback** — manual reload, Save a copy, and GPS metadata stripping now share a visible busy status, with mutating image commands disabled until the operation completes.
- **Update-check transparency** — manual and background update checks now expose busy status through the main UI, suppress duplicate manual checks, and show when GitHub Releases is being contacted.
- **Decode/navigation feedback** — file-open dialog decodes and multi-page page turns now use the shared operation-status surface before slower document or page loads begin.
- **Load/navigation responsiveness** — Open Image and next/previous navigation now decode cache misses off the UI thread, await any in-flight preload instead of duplicating work, and update same-folder preview selection in place instead of rebuilding thousands of thumbnail items on every arrow press.
- **Secondary empty/error states** — unsupported clipboard data, empty recent folders, and stale recent-folder paths now show persistent, actionable side-panel feedback instead of relying only on transient toasts.
- **Secondary recovery feedback** — thumbnail-generation failures and offline update checks now retain actionable status, including failed thumbnail placeholders and no-upload reassurance for network failures.
- **Background task ownership** — thumbnail generation, metadata reads, preload decodes, clipboard-temp pruning, and thumbnail-cache eviction now run through a shared tracker with diagnostics-visible running/completed/failed/canceled counts.
- **Update/cache observability** — manual and background update checks are now included in tracked background work, and diagnostics now shows thumbnail-cache size, file count, temp-file count, cap, and last eviction sweep.
- **Storage and cache test seams** — app storage roots, default settings construction, and default thumbnail-cache construction now have deterministic seams and tests for fallback/unavailable-storage behavior.
- **Thumbnail cache controls** — About diagnostics now lets users open the thumbnail cache folder or clear disposable cached thumbnails with confirmation, progress feedback, and automatic diagnostics refresh.
- **Settings persistence hardening** — settings corruption recovery now uses collision-resistant quarantine names, with tests for corruption reset, schema migration, unavailable storage, and primitive setting defaults.
- **Large-folder stress coverage** — navigation and folder-preview tests now cover thousands of files, volatile folder changes, enumeration failure recovery, and bounded thumbnail requests.
- **Generated codec corpus** — decode/export regression tests now generate PNG, JPEG, WebP, TIFF, GIF/APNG, and SVG samples at runtime, avoiding binary fixtures while protecting codec upgrades.
- **Product differentiator scopes** — added a design scope for local semantic search, duplicate cleanup, compare/overlay, archive/book navigation, peek launch mode, viewer-side adjustments, technical pixel tools, and metadata/culling workflows.
- **Distribution trust plan** — scoped WinGet and Scoop publishing, checksum continuity, code-signing options, SmartScreen expectations, and user verification copy for the next stable release.
- **Integration policy** — documented the no-code-copied optional-runtime gate for licenses, redistribution rights, CVE tracking, binary provenance, process isolation, network behavior, and release impact.
- **Archive/book foundation** — ZIP and CBZ files now open as read-only archive books using built-in .NET ZIP support, with natural page ordering, page-count controls, a page scrubber, unsafe-entry filtering, and recursive-archive guardrails.
- **Archive read position and history** — archive books now remember the last viewed page locally, continue there on reopen, and surface a side-panel book history with page progress.
- **Archive cover handling** — archive books now promote explicit cover/front/folder image entries before natural page order and report cover provenance in decoder details.
- **Archive reader controls** — active archive books now get a side-panel book-controls card, narrow edge page-turn click zones, and reader-mode arrow/Home/End key routing for page turns.
- **Archive runtime review** — documented the RAR/7z dependency policy and approved SharpCompress 0.47.4 as the managed MIT reader for read-only RAR/CBR and 7z/CB7 archive books.
- **RAR/7z archive expansion** — RAR/CBR and 7z/CB7 books now open through SharpCompress with the same unsafe-entry filtering, nested-archive skipping, document-entry skipping, per-entry byte cap, corrupt-archive recovery copy, diagnostics provenance, and generated 7z regression coverage as the ZIP/CBZ foundation.
- **Manga page turns** — archive books now have a persisted right-to-left page-turn mode that swaps physical edge zones and Left/Right Arrow routing without changing semantic next/previous controls.
- **Clean scan preview** — archive books now offer a persisted, preview-only high-contrast grayscale filter for yellowed or low-contrast scanned pages without modifying source archives.
- **Two-page archive spreads** — archive books now have a persisted spread mode that keeps explicit covers single, pairs natural pages, respects right-to-left composition, and advances by spread.
- **Gallery workbench** — the viewer now has a keyboard-first `G` gallery overlay for the current folder with multi-column thumbnails, quick filtering, sort shortcuts, per-thumbnail context actions, current-item selection, and Enter-to-open behavior.
- **Asset smart filters** — Gallery filtering now supports current-folder smart tokens for format, folder, sidecar rating/tag data, palette, orientation, dimensions, date, and exact duplicate status, with quick chips for common filters and a clear-filter affordance.
- **Tag relationships** — `Ctrl+Shift+T` now opens a private local tag graph for namespaces, aliases/siblings, parent-tag expansion, and current-image XMP sidecar import/export.
- **Import inbox** — `Ctrl+Shift+I` now opens a local staging inbox for new files, destination duplicate checks, tag/rating sidecars, GPS stripping on imported JPEG/TIFF copies, Recycle Bin cleanup, and copy/move import.
- **Macro actions** — `Ctrl+Shift+M` now opens an inspectable JSON action runner with dry-run support, load/save JSON, and first actions for GPS stripping, export/convert/resize copies, and rename patterns.
- **Batch processor** — `Ctrl+Shift+B` now opens a preset-based batch export surface with previewed output paths/dimensions, dry-run default, load/save preset JSON, and overwrite-safe resize/convert copies.
- **Non-destructive edit stack** — `Ctrl+Shift+E` now opens edit history with XMP-backed JSON operations, virtual copies, enable/disable controls, apply-on-export Save-a-copy support, and export provenance sidecars.
- **Non-destructive crop mode** — `C` now enables an on-canvas crop selection; dragging records pixel-accurate crop bounds, Enter or Apply adds a crop operation to the XMP edit stack, and Save a copy applies it without modifying the source image.
- **Crop composition controls** — crop mode now supports free, square, 3:2, 4:3, 16:9, and custom aspect ratios plus rule-of-thirds guides while dragging.
- **Lossless JPEG transform policy** — scoped the `jpegtran.exe` runtime gate and added tested MCU-alignment planning so future crop/rotate writeback can warn before any lossless trim.
- **Resize dialog** — `Ctrl+Alt+R` opens a non-destructive resize dialog with percent, pixel, long-edge, and short-edge modes, aspect lock, Lanczos-3/Mitchell/Bicubic filters, and live output-dimension preview.
- **Adjustment workbench** — `Ctrl+Alt+A` opens a modeless non-destructive levels, curve, and HSL workbench with live preview, reset, Enter-to-apply behavior, XMP edit-stack persistence, and Save-a-copy rendering.
- **Local exposure brush** — `Ctrl+Alt+D` toggles a no-modal dodge/burn brush with soft falloff, radius/strength/tone controls, drag-to-paint strokes, Enter-to-apply behavior, XMP edit-stack persistence, and Save-a-copy rendering.
- **Red-eye correction** — `Ctrl+Alt+Y` toggles a no-modal red-eye tool with on-canvas pupil marks, soft correction overlays, radius/strength/red-threshold controls, XMP edit-stack persistence, and Save-a-copy rendering.
- **Clone/heal retouch** — `Ctrl+Alt+H` toggles a no-modal clone stamp and healing brush with Alt-click source picking, soft source-to-target stroke overlays, radius/strength controls, XMP edit-stack persistence, and Save-a-copy rendering.
- **Reference board mode** — `Ctrl+B` now opens a non-modal local reference board seeded from the current image, with supported-file drag/drop, draggable image cards, editable notes, draggable/resizable group frames, always-on-top pinning, zoom/reset controls, clear confirmation, and PNG export bounded to visible board content.
- **Inspector tools** — the side panel now includes a pixel Inspector with live coordinates, HEX/RGB/HSV/alpha readouts, copy buttons, Shift-drag pixel measurements, and nearest-neighbor preview scaling for pixel art; reference-board image cards support Ctrl-hover sampling and Ctrl-click sample copy.
- **Animation frame workbench** — animated GIF/APNG/WebP playback now has a side-panel frame timeline, scrubber, play/pause, first/previous/next/last frame stepping, playback-speed control, current-frame copy, PNG export, and drag-out frame files.
- **Pinned overlay mode** — the current image can now be pinned above other windows with side-panel opacity controls, a visible overlay status banner, context-menu exit actions, and guarded click-through mode that only enables when the `Ctrl+Alt+O` global exit hotkey is available.
- **Duplicate cleanup center** — `Ctrl+Shift+D` now opens a local cleanup surface with exact SHA-256 duplicate groups, perceptual similarity matching, a threshold slider, reference-folder keep preference, side-by-side review, session-level false-positive dismissal, and non-destructive quarantine/Recycling actions for extra candidates.
- **File health scan** — `Ctrl+Shift+H` now opens a local scan surface for bad extensions, broken supported images, zero-byte files, and suspicious temp/partial artifacts, with preview, conflict-safe extension rename, reviewed dismissal, and app-local quarantine.
- **Peek mode hardening** — `--peek` startup now records local timing milestones and first-image timing, with parser regression tests and shell-helper documentation for chromeless preview integrations.
- **OCR workflow polish** — text extraction now has a persistent in-view busy/active status, a cancel-aware toolbar state, OCR readiness in Settings/About, and OCR language-pack status in diagnostics.
- **Open-source viewer research** — added a May 2026 research scan of ImageGlass, nomacs, PicView, NeeView, QuickLook, Geeqie, gThumb, qView, JPEGView, Tacent View, Minimal Image Viewer, and LightningView, then folded the findings into the improvement plan.
- **Trust copy** — README destructive-action wording now reflects the Recycle Bin confirmation flow.

## v0.2.9 — 2026-05-04

OCR overlay usability hotfix.

### Fixed

- **OCR overlay placement** — OCR regions now place their Canvas item containers at the recognized image coordinates instead of setting Canvas offsets inside the data template, fixing boxes that were stacked along the top edge.
- **Selectable OCR text** — OCR regions now render read-only selectable text boxes so recognized text can be highlighted and copied manually with Ctrl+C or the context menu.
- **OCR line bounds** — line overlays now use the union of all recognized word boxes instead of only the first and last word, improving placement on uneven lines.

## v0.2.8 — 2026-05-04

Installer hotfix for OCR readiness.

### Fixed

- **Installer OCR provisioning** — the Inno installer now runs an elevated Windows optional-capability provisioning step for the current UI language OCR pack plus `en-US` fallback, logging details to `Images-OCR-capability.log` in the install folder.
- **Upgrade cleanup** — the installer now removes existing Images installs before copying the new build, cleans stale per-user registry shadows that could point file opens at `%LOCALAPPDATA%`, and carries existing file-association registration forward.

## v0.2.7 — 2026-05-04

Hotfix for OCR extraction reliability and diagnostics.

### Fixed

- **OCR stream lifetime** — image streams copied for Windows.Media.Ocr now keep the WinRT write adapter alive until decoding completes, fixing `ObjectDisposedException` failures when pressing the OCR button.
- **OCR failure messaging** — true OCR extraction failures now surface as extraction failures instead of being collapsed into the misleading "no language packs installed" path.

## v0.2.6 — 2026-05-04

Sixth hardening pass for release integrity and packaging gates.

### Fixed

- **Release version integrity** — the release workflow now rejects malformed version inputs and refuses to publish unless `Images.csproj`, `app.manifest`, installer defaults, and README release commands are all synced to the dispatched version.
- **Solution build consistency** — release restore/build steps now target `Images.sln` explicitly so the artifact gate exercises the same project graph as local validation.

## v0.2.5 — 2026-05-04

Fifth hardening pass for OCR overlay coordinate correctness.

### Fixed

- **OCR overlay alignment** — OCR text boxes now share the viewer's image-pixel-to-viewport transform, keeping regions aligned across fit letterboxing, zoom, pan, rotation, and flip states instead of drawing raw pixels on the viewport.
- **Transform regression coverage** — added focused matrix tests for fit-centering, zoom/pan, rotation, and flip coordinate mapping.

## v0.2.4 — 2026-05-04

Fourth hardening pass for local state files, diagnostics exports, clipboard paste storage, and single-file runtime metadata.

### Fixed

- **Update-check state safety** — `update-check.json` now rejects oversized local state, logs read/write failures, writes through a temp file, and ignores future timestamps instead of suppressing checks indefinitely.
- **Diagnostics export safety** — About-window system-info exports now use a per-file GUID in the app diagnostics folder instead of a collision-prone timestamp in the shared temp root.
- **Clipboard paste hygiene** — pasted bitmap files now use collision-resistant names, `CreateNew` writes, and background pruning for old or excessive clipboard images.
- **Single-file metadata** — app version diagnostics now fall back to the process path when assembly location is empty in bundled deployments.

## v0.2.3 — 2026-05-04

Third hardening pass for runtime utilities, recent-folder persistence, workflow gates, wallpaper safety, and diagnostics wording.

### Fixed

- **Recent folders** — MRU entries are now normalized to full paths and only persisted when the folder still exists, avoiding duplicate relative/canonical entries.
- **Wallpaper safety** — Set-as-wallpaper now copies through a temporary file and atomically swaps the stable app-data wallpaper slot.
- **Workflow coverage** — release and security vulnerability gates now scan the whole solution, including test-project dependencies, instead of only the app project.
- **Diagnostics polish** — codec capability wording no longer claims vector editing is unavailable forever, and XCF fallback guidance correctly refers to GIMP.
- **Settings cleanup** — removed the unused telemetry settings key so the local settings surface matches the documented no-telemetry product behavior.

## v0.2.2 — 2026-05-04

Second production-hardening pass for thumbnail cancellation, export writes, metadata status, crash logs, and accessibility.

### Fixed

- **Thumbnail responsiveness** — folder-preview thumbnail generation now accepts cancellation tokens so rapid navigation stops updating superseded preview state earlier.
- **Preload cleanup** — preload cancellation sources rotate under a lock and dispose after in-flight tasks have had time to observe cancellation, reducing rare reset/dispose races.
- **Export safety** — save-a-copy paths are normalized and written through same-folder temp files before atomic replace/move so partial exports do not clobber an existing destination.
- **Crash diagnostics** — crash log appends now use `FileShare.ReadWrite`, allowing About-window diagnostics or external editors to read logs while a crash record is being written.
- **Metadata UX** — metadata reads time out with a visible status instead of leaving the HUD in a perpetual loading state.
- **OCR accessibility** — OCR regions now expose screen-reader names/help text and support keyboard copy with Enter/Space.
- **Settings clarity** — update-check copy now consistently says automatic checks are off by default.

## v0.2.1 — 2026-05-04

Production hardening release for OCR, file operations, release packaging, and privacy defaults.

### Fixed

- **OCR stability** — removed the leaked reflection-based 60 FPS overlay timer, made click-to-copy selection feedback observable, ignored empty OCR word lines, and cancel stale OCR runs when the overlay is hidden or the image changes.
- **Rename safety** — invalid filenames now surface a clear toast instead of silently no-oping, and rename/undo paths retry deterministic conflict targets when another process creates a competing filename mid-operation.
- **Folder navigation resilience** — directory refresh now clamps stale indexes after external file changes, and renamed paths are normalized and validated before the navigator follows them.
- **Metadata edit safety** — GPS-stripping writes use a short GUID sibling temp file to avoid long-path temp-name failures and keep cleanup reliable.
- **Decode guards** — Magick.NET bitmap conversion now rejects oversized dimensions before stride/pixel-buffer allocation.
- **Metadata sanitation** — embedded string metadata drops control characters and GPS display rejects malformed coordinates outside valid latitude/longitude ranges.
- **Update-check safety** — release JSON downloads are bounded to 64 KB before deserialization.
- **Settings reliability** — SQLite settings open with a busy timeout and WAL mode to reduce multi-process lock failures.

### Trust and release

- **Network quiet by default** — automatic update checks now default off; users can enable startup checks in Settings, and manual checks still work from About.
- **Release workflow hardening** — optional Ghostscript bundles require a matching SHA-256, the workflow avoids ExecutionPolicy Bypass, PDBs are stripped from portable packages, and release checksums are uploaded.
- **Version sync** — manifest, installer defaults, README badge, and assembly metadata now agree on v0.2.1.

## v0.2.0 — 2026-05-04

Text extraction (OCR) using Windows.Media.Ocr API. Local processing, privacy-first.

### Features

- **Text extraction (E key)** — press `E`, click the Extract Text toolbar button, or right-click and choose "Extract text" to overlay semi-transparent blue bounding boxes on detected text regions. Windows.Media.Ocr API provides local, offline text recognition through installed Windows OCR language capabilities. Overlay toggles on/off with the same `E` key. Toast notifications confirm extraction status (number of regions found, no text found, OCR unavailable).
- **Phase 1 implementation** — uses native Windows.Media.Ocr for feature parity with Windows Photos. No additional dependencies or deployment bloat. Accuracy: ~85-90% on clean printed documents, ~75-80% on complex layouts. Speed: ~1 second per image on CPU-only processing. Phase 2 (v0.3.0+) will add optional PaddleOCRSharp "Advanced Mode" with ~92-95% accuracy and GPU acceleration for power users.

### Technical

- **WinRT interop** — updated project to `net9.0-windows10.0.22621.0` TFM for WinRT API access. Added `Services/OcrService.cs` with `ExtractTextAsync(Stream)`, `GetAvailableLanguages()`, and `IsAvailable()` methods. Handles pixel format conversion (Bgra8/Gray8 requirement), caches `OcrEngine` instance for performance.
- **UI overlay** — new `Controls/OcrOverlay.xaml` Canvas-based control with click-to-copy functionality. Semi-transparent Catppuccin Blue (#89B4FA) at 30% opacity, 1px border. Integrated into MainWindow Viewport Grid with visibility binding to `IsOcrMode` property.
- **ViewModel integration** — `MainViewModel` now includes `IsOcrMode`, `OcrModeTooltip`, `OcrOverlayLines` properties, `ExtractTextCommand`, and `OcrTextLine` helper class. `ExtractTextAsync()` method orchestrates OCR workflow with comprehensive error handling and user feedback.

### Known Limitations (Phase 1)

- **Fixed overlay coordinates** — overlay boxes don't sync with viewport zoom/pan transform. Acceptable for v0.2.0 MVP (most users view at fit-to-window). Phase 2 will bind overlay transform to `ZoomPanImage` state.
- **Single-region copy only** — no multi-select, Ctrl+click, or Select All. Click one box → copies one line. Phase 2 will add multi-region selection and "Copy all text" button.
- **No in-app language picker** — users must install language packs via Windows Settings. Phase 2 will add Settings window OCR section with language enumeration and direct link to Windows language settings.

<details>
<summary>Pre-0.2 release history (v0.1.9 through v0.1.0)</summary>

## v0.1.9 — 2026-05-04

Settings window, GPS-location strip, and automatic external-edit reload. Three ROADMAP items closed.

### Features

- **Settings window (Ctrl+,)** — dedicated Settings window (Item 2) with Viewer and Privacy sections. Viewer: filmstrip-visible-at-startup and metadata-HUD-visible-at-startup toggles. Privacy: update-check opt-in/out. Accessible via `Ctrl+,`, the gear icon in the right-panel header, and "Settings…" in the context menu. Settings apply immediately (no OK/Apply step) and are persisted to `settings.db`. After the window closes, the main viewer reflects any changes to filmstrip and HUD state without requiring a restart.
- **Strip GPS location (P-01)** — "Strip GPS location" toolbar button and context-menu item removes all GPS EXIF values from the current file using Magick.NET and writes the result atomically (temp-file swap — crash-safe). Reports the number of GPS fields removed via toast. Returns "No GPS data found" when the file is clean. Reloads the image and metadata HUD after stripping so the overlay updates in place.
- **Auto-reload on external edit (Item 61)** — when an image is opened, a `FileSystemWatcher` monitors it for `LastWrite` / `Size` changes. Rapid writes are coalesced via an 800 ms debounce timer so incremental saves from Photoshop / Paint.NET / etc. produce a single reload. Toast: "Reloaded — file changed externally". Degrades silently on network drives or locked volumes. Preload cache is cleared before reload so stale decoded frames are not reused.

## v0.1.8 — 2026-04-25

UI surface release. Promotes the foundation work from v0.1.7 into user-visible features: clipboard paste, open-with-default-app, richer decode error messages, and the recent-folders side panel. Eight ROADMAP items closed or advanced.

### Features

- **Clipboard paste (Ctrl+V)** — `Paste from clipboard` context-menu item and `Ctrl+V` shortcut. Accepts a clipboard file-drop list (file copied in Explorer — opens the first supported image directly) or raw pixel data (screenshot, web image) saved to `%LOCALAPPDATA%\Images\clipboard\clipboard-<ts>.png` and loaded immediately. Toast confirms the paste. Ctrl+V added to the keyboard cheatsheet.
- **Open with default app** — `Open with default app` context-menu item opens the current image in whatever app Windows has registered as the default for that file type (`UseShellExecute = true`). Errors surface as a toast. Gated on `HasImage`.
- **Richer decode error messages (item 86 enhancement)** — `SetLoadError` now detects `FileNotFoundException` (file not found title + navigate-away hint), `UnauthorizedAccessException` (access-denied title + check-permissions hint), and `OutOfMemoryException` (image-too-large title + free-memory hint) before falling back to the generic path. New `SupportedImageFormats.SuggestionForDecodeFailure(ext)` returns format-specific hints for supported-but-failing types: HEIC/AVIF (Microsoft Store codec), JXL (Windows 11 24H2+), camera RAW (DNG Converter), PSD/PSB (32-bit export workaround), TIFF (re-save as standard), SVG/SVGZ (browser preview), XCF (flatten + export from GIMP), EXR (convert with ImageMagick), and PDF/PS/EPS/AI (Ghostscript). Generic fallback unchanged when no hint applies.

### Trust

- **Item 34 — Vulnerable-package CI gate**. New [`Security` workflow](.github/workflows/security.yml) runs `dotnet list package --vulnerable --include-transitive` on every push/PR that touches dependencies, daily on a 09:00 UTC cron, and on demand. Fails the job if any package in the resolved graph (direct or transitive) carries a known CVE. Same scan is wired into [`Release` workflow](.github/workflows/release.yml) as a pre-publish gate so a vulnerable release literally cannot be uploaded.
- **Item 33 first slice — Diagnostics export from About**. Two new ChromeButtons in About: **Save system info** writes the same content as `Images.exe --system-info` to `%TEMP%\images-system-info-<timestamp>.txt` and reveals it in Explorer (UTF-8 BOM so Notepad opens it cleanly). **Open data folder** opens `%LOCALAPPDATA%\Images\` so users can reach Logs, `crash.log`, `settings.db`, `update-check.json`, and `thumbs/` in one click. Replaces "open a terminal and pipe stdout to a file" as the bug-report attachment workflow.
- **Item 90 — Trust docs**. Three new policies in `docs/`:
  - [`release-support-policy.md`](docs/release-support-policy.md) — what gets servicing, how long; servicing surface (NuGet + native runtimes + .NET); breaking-change policy (forward-only hop-by-hop migrations; caches always disposable); reporting and distribution channels.
  - [`codec-support-policy.md`](docs/codec-support-policy.md) — bundled-vs-optional tiers; what ships in the bundle; opt-in Ghostscript discovery contract; the five-point checklist that gates any new optional decoder (license / CVE / cadence / provenance / process isolation); decoder-removal policy.
  - [`privacy-policy.md`](docs/privacy-policy.md) — every network call (one — update check), how to turn it off, every file persisted to disk, what does **not** happen (no telemetry, cloud sync, OCR, face/object detection, ad SDKs, file-path egress), and a four-step verification recipe (toggle off + log inspect + `--system-info` + `grep HttpClient`).

### Features (cont.)

- **V20-37 `--system-info` / `--codec-report` / `--version` / `--help` CLI** — new `Services/CliReport.cs` resolves a single-token CLI flag in `App.OnStartup` BEFORE the codec runtime is configured and BEFORE any window is shown, then exits with a normal process exit code. Output is sent to the parent terminal via `AttachConsole(ATTACH_PARENT_PROCESS)` so `Images.exe --system-info` actually prints into the launching shell instead of vanishing into a detached console. `--system-info` reports application version + binary path, .NET runtime + OS + process arch + 64-bit flag + processor count + working set, decoder runtime (Magick.NET version + assembly path; Ghostscript availability/source/version/DLL path/SHA-256), open + export extension counts, and every writable storage path Images uses (app data root, Logs, thumbs, wallpaper, crash log). `--codec-report` prints the per-format capability matrix and the full extension catalog. The CLI surface and the About dialog read from the same `CodecCapabilityService.BuildProvenance()` call so they cannot disagree about what's loaded.
- **X-02 capability matrix in About** — About dialog now surfaces a per-format-family matrix (Common images, Design and production, Portable and scientific, Vector previews, Document previews, Camera RAW) with open/export counts, ternary animation/multi-page/metadata flags, the active runtime label, and a notes line describing concrete limitations (PSD layer flatten, RAW read-only, document DPI, etc.). Replaces the single "Codecs" line with an auditable surface so "broad codec support" is verifiable instead of asserted.
- **Item 86 unsupported-format guidance** — `SupportedImageFormats.SuggestionForUnsupported(ext)` keys human-readable hints off file extension. Toasts on dropped/opened video, audio, archive/comic, document, presentation, spreadsheet, native design-suite, and HEIC/PDF cases now point at the right tool ("Open video files in VLC or mpv", "Archive mode is not built yet — extract first or wait for the next milestone", etc.). The decode-error card surfaces the same suggestion as `LoadErrorHelpText` when a recognized but failing extension lands in the load path.
- **V20-21 first slice — bottom folder filmstrip** — the cached folder preview rail now lives in the bottom viewer chrome, can be toggled with the toolbar or `T`, persists the preference in settings, and falls back to the side panel when hidden so thumbnail jumping remains available.
- **V20-21 follow-up — centered active thumbnail** — the current thumbnail now auto-centers in the bottom filmstrip or side-panel fallback after folder refreshes, navigation, and filmstrip toggles. Thumbnail buttons also expose their position to assistive tech and use the shared accent state for keyboard focus.
- **V20-21 follow-up — thumbnail actions** — right-clicking a thumbnail in the bottom filmstrip or side-panel fallback now offers Open, Reveal in Explorer, and Copy path without changing the current image unless Open is chosen.
- **V20-21 complete — virtualized full-folder rail** — the filmstrip and side fallback now enumerate the full current folder through recycling WPF virtualization instead of the previous nine-item window. Thumbnails still decode lazily for visible and near-current items so large folders remain responsive.
- **V20-22 first slice — photo metadata summary** — new `Services/ImageMetadataService.cs` reads EXIF via Magick.NET `Ping()` on a background task and fills the side-panel Details area with captured date (via `MetadataDate` / `DateTimeOffset`), camera, lens, shutter/aperture/ISO, focal length, and GPS coordinates when present. Empty and loading states are explicit, the read is local-only, and GPS remains text-only so no map/network egress is introduced.
- **V20-22 follow-up — viewport metadata HUD** — press `I`, use the viewport context menu, or click the toolbar info button to toggle a persisted floating EXIF HUD. It reuses the same local metadata rows as the side panel, carries loading/empty states, and can be dismissed in place without changing the current image.

### Trust + provenance

- **Runtime provenance card in About** — new "Runtime provenance" section lists app directory, process architecture, Magick.NET version + on-disk assembly path, Ghostscript availability, source label (bundled / `IMAGES_GHOSTSCRIPT_DIR` / installed), version (when `gswin*c.exe` is present), absolute DLL path, and SHA-256 of the loaded `gsdll64.dll` / `gsdll32.dll`. The hash gives release maintainers a one-shot integrity check against the redistributable approved at release time. Same data is mirrored in the `--system-info` CLI output and the **Copy codec report** clipboard payload.
- **`CodecRuntime` provenance helpers** — `GetMagickAssemblyVersion()` and `GetMagickAssemblyPath()` read `AssemblyInformationalVersionAttribute` so the shown Magick.NET version always tracks the actually-loaded NuGet package, not a hardcoded "14.13" string. `GetGhostscriptDllPath()` + `GetGhostscriptDllSha256()` resolve the loaded `gsdll*` and stream-hash it for the provenance surface.
- **`docs/codec-bundling.md` provenance section** — documents the three surfaces (About card, clipboard report, CLI) and the SHA-256 drift check that must pass before a release ships.

- **V20-32 `--peek <path>` CLI mode** — chromeless, topmost, maximized overlay for PowerToys-Peek-style invocation. Side panel + bottom toolbar hidden; image fills the whole window. Escape closes. Lets Images drop into any external workflow that expects a single-image preview tool (File Explorer add-ons, terminal previewers, editor integrations). Path resolved through the same canonicalizer the regular open path uses so device-namespace shapes are rejected before downstream consumption. Two-token contract enforced exactly (`args.Length == 2`) — trailing junk falls through to regular argv handling.
- **V20-15-Loop animation loop-count badge** — the existing animated-image chip now surfaces `AnimationSequence.LoopCount`. Reads `{N} frames · loops` for the GIF-spec infinite case (`LoopCount <= 0`) and `{N} frames · plays Mx` for finite loops. `IsAnimated` tightened to require `Frames.Count >= 2` so the chip can never disagree with `ZoomPanImage.OnAnimationChanged`'s gate.
- **RecentUI — recent-folders menu in side panel** — V20-02 SQLite recent-folders MRU (data layer shipped v0.1.7) is now a clickable list between Recent renames and Details. Each entry is a folder-icon + basename card with full-path tooltip + `AutomationProperties.Name` for screen readers. Click loads the first supported image in that folder via `DirectoryNavigator.SupportedExtensions`. Empty / unreachable folders surface a toast; never crashes. Whole section hides on a fresh-install empty MRU.

## v0.1.7 — 2026-04-24

Factory iter-3 foundations release. Lays the persistence + preload + thumbnail-cache + UIA-peer quartet that multiple v0.2.0 items were blocked on. Seven ROADMAP items closed. All foundational — no user-visible UI surfaces change yet (those ship in v0.1.8+), but every open-file feels quicker after the first arrow-press thanks to preload, window geometry survives restarts, and the update check now has a proper opt-out toggle.

### Foundations

- **V20-02 SQLite settings service** — new `Services/SettingsService.cs` on `Microsoft.Data.Sqlite` 9.0.0 at `%LOCALAPPDATA%\Images\settings.db`. Schema v1 seeds three tables (`settings` key/value, `recent_folders` MRU, `hotkeys` action/key/mods). Hop-only migrations via `PRAGMA user_version`. Corruption recovery quarantines `settings.db` → `settings.db.corrupt-<ts>` and starts fresh — per SCH-01 the cache is disposable, never authoritative. Strongly-typed `Keys` class so call-sites get compile-time checking. `ILogger<T>` routes errors through the Serilog rolling file.
- **Window-state persistence** — `MainWindow` saves `Left/Top/Width/Height/Maximized` on `Closing`, restores on construction. Restore clamps to current `SystemParameters.WorkArea` so a window from a now-disconnected second monitor doesn't vanish offscreen. Maximized state persists but the saved geometry is always the `RestoreBounds` — unmaximize lands where you'd expect.
- **Recent-folders MRU** — `SettingsService.TouchRecentFolder` runs on every `OpenFile`; one-statement INSERT-OR-REPLACE-then-DELETE keeps the list at 10 entries. Filters out folders that no longer exist on disk when queried. The UI surface (Recent menu in the side panel) lands v0.1.8.
- **Update-check opt-out** — `UpdateCheckService.OptedIn` backed by `Keys.UpdateCheckEnabled` (default on). New "Automatically check for updates" checkbox in the About dialog. `IsDueForBackgroundCheck` short-circuits on false — zero network egress when disabled, cleanly fulfilling the charter's "zero telemetry" line for users who want it.

### Performance

- **V20-03 preload N±1 ring** — new `Services/PreloadService.cs` decodes next + previous image on a background `Task` as soon as the current one lands. Bounded at 3 slots (N-1, N, N+1) with LRU eviction. Cancellation-friendly — nav to a different image cancels the outstanding decodes. Files over 40 megapixels skip preload (memory pressure guard — a 100 MP panorama × 3 slots would burn gigabytes of managed heap to speculatively decode images the user may never look at). `MainViewModel.LoadCurrent` now prefers a cache hit, falls through to direct load on miss; `EnqueueNeighbours` runs after every load with wrap-around matching the nav semantics.
- **V20-04 thumbnail cache disk layer** — new `Services/ThumbnailCache.cs` at `%LOCALAPPDATA%\Images\thumbs\<2-char>\<sha1>.webp`. Key = `SHA1(path.lower() + mtime_ticks + size_bytes)` so path rename / file edit / file resize all invalidate the cached thumb naturally. Git-like 2-char partition directory avoids directory explosion on large libraries. Magick.NET resize to 256-px longest edge, WebP quality 80, EXIF stripped, 512 MB disk cap with LRU eviction. No UI consumer this iter — V20-21 filmstrip will be the first; disk layer ships now so that code lands without re-architecting the cache shape.

### Accessibility

- **A-01 `ImageCanvasAutomationPeer`** — new `Controls/ImageCanvasAutomationPeer.cs` subclasses `FrameworkElementAutomationPeer`. Reports `AutomationControlType.Image`, `GetName` = "Image, W by H pixels" from the live source, `GetHelpText` = arrow/wheel/drag/double-click semantics so Narrator/NVDA/JAWS announce on focus. `ZoomPanImage.OnCreateAutomationPeer` returns it. No OSS Windows image viewer publishes this UIA tree — positioning win against ImageGlass / nomacs / qView / JPEGView.

### Research artifacts

- `docs/research/iter-3-state-of-repo.md` — Phase 0 recon, scale-gate, iter-2 delta consumed.
- `docs/research/iter-3-scored.md` — condensed Phase 2+3+5 (same-session delta; only 10 new items warranted; all NOW-tier; 7-check self-audit with explicit mitigations for SQLite CVE scan + window-clamp + preload memory guard + thumb hash collision + UIA peer fallback via `AutomationProperties.Name`).

### Deps

- Added: Microsoft.Data.Sqlite 9.0.0.

## v0.1.6 — 2026-04-24

Factory iter-2 polish + observability release. Eight tasks closed — promotes the ad-hoc text crash log into structured Serilog + minidump + user-actionable crash dialog, ships Print + Save-as-copy + four zoom modes, adds a read-only GitHub-Releases update check (the first network egress — documented + throttled + opt-out), and lays the `MetadataDate` scaffold for v0.2.x metadata display.

### File ops

- **Print current image (V15-10)** — new `Services/PrintService.Print` wraps `PrintDialog` on a single `FixedDocument` page. 0.5in margins, fit-to-page with a never-upscale-past-1:1 ceiling. Ctrl+P + context-menu entry + toolbar-menu integration. Prints the undecorated decoded first-frame; rotation + flip aren't baked in (same convention as Windows Photos).
- **Save-as-copy (E6)** — Ctrl+Shift+S + menu. `SaveFileDialog` with format filter; picks a `BitmapEncoder` per extension (`JpegBitmapEncoder` @ quality 92 / `PngBitmapEncoder` / `BmpBitmapEncoder` / `TiffBitmapEncoder` / `GifBitmapEncoder` / PNG default). Writes the first frame; file becomes the selected navigation entry.

### Viewer

- **Four zoom modes (V20-20 partial)** — new `ZoomPanImage.ZoomMode` enum exposes `Fit` / `OneToOne` / `FitWidth` / `FitHeight` / `Fill`. `SetZoomMode` computes against the current source pixel size + viewport, reuses the baseline `Stretch.Uniform` as the 1.0x reference. Ctrl+F cycles with toast readout of the active mode. Auto + Lock-to-% deferred to V20-02 so the choice can persist across sessions.

### Observability

- **Structured logging (V02-06 / O-01)** — new `Services/Log.cs` bridges Serilog 4.2 into `Microsoft.Extensions.Logging` 9.0 so call-sites take an abstract `ILogger<T>`; rolling file at `%LOCALAPPDATA%\Images\Logs\images-yyyyMMdd.log`, 14-day retention, ISO-ish timestamp with offset. `App.xaml.cs` logs version + runtime + OS on startup, and every fatal-exception handler now emits both a structured log entry AND the plain-text `CrashLog.Append` record — forensic surface + user-actionable surface share the same event.
- **Minidump + crash dialog (V02-07 / O-04)** — new `CrashLog.TryWriteMiniDump` P/Invokes `dbghelp.dll!MiniDumpWriteDump` with `DataSegs | UnloadedModules | ThreadInfo` flags; dumps land at `%LOCALAPPDATA%\Images\Logs\crash-<yyyyMMdd-HHmmss>.dmp`. New `CrashDialog.xaml` replaces the raw `MessageBox.Show` on `DispatcherUnhandledException` — Copy details (to clipboard) / Open log folder / Open GitHub issue (with the details pre-filled in the URL, truncated at 5500 chars to respect GitHub's issue-new endpoint cap) / Close. AppDomain + TaskScheduler handlers also write dumps on termination paths.

### Distribution

- **Update check (P-04)** — new `Services/UpdateCheckService` does a read-only GET against `https://api.github.com/repos/SysAdminDoc/Images/releases/latest` with a 24-h throttle for the silent startup check; manual "Check for updates" button in the About dialog bypasses the throttle. Every call logged with URL + byte count + duration (beachhead for P-03 network-egress log panel). Last-checked timestamp persisted to `%LOCALAPPDATA%\Images\update-check.json`. On finding a newer tag, toast + stored latest-tag + URL so the UI can surface the "get the update" CTA.

### i18n scaffolding

- **`MetadataDate` value type (NEXT-11 / I-04 precursor)** — new `Services/MetadataDate.cs` wraps `DateTimeOffset?` with an explicit `HasOffset` flag (mirrors EXIF 3.0 convention where `DateTimeOriginal` is local-no-TZ and `OffsetTimeOriginal` carries the offset). Parses EXIF strings + formats per `CultureInfo.CurrentCulture`. Beachhead so v0.2.x metadata overlay never bakes `DateTime` into a signature that'd need a compat break.

### Docs

- **DPI audit (NEXT-12)** — new `docs/dpi-audit.md` documents that 110 literal-size attributes across 4 XAML files are all DIU (device-independent units), not raw pixels. `permonitorv2` in app.manifest + WPF layout system means all are DPI-safe. Future fragility risk lives in code-behind that bypasses WPF layout (we have none today).

### Research artifacts

- `docs/research/iter-2-state-of-repo.md` / `iter-2-sources.md` (+7 delta entries) / `iter-2-harvest.md` (12 delta items) / `iter-2-scored.md` (6 NOW + 2 NEXT) / `iter-2-audit.md` (7-check self-audit with two explicit mitigations — Serilog dep scan after this lands, update-check egress transparency via logged URL/bytes/duration).

### Deps

- Added: Serilog 4.2.0, Serilog.Sinks.File 6.0.0, Serilog.Extensions.Logging 9.0.0, Microsoft.Extensions.Logging 9.0.0.

## v0.1.5 — 2026-04-24

Factory iter-1 polish release. Nine input + discovery affordances the charter expects but v0.1.x deliberately deferred. All additive — no decoder, persistence, or theme changes. Closes ten ROADMAP items (V15-01 through V15-09 + the context-menu absorbs V15-02's original scope plus three bonus items: Rotate 180° / Flip Horizontal / Flip Vertical / Set as wallpaper / Reload).

### Input affordances

- **Mouse XButton1 / XButton2 → previous / next** (V15-01). `MainWindow.Window_PreviewMouseDown` catches the 5-button-mouse back/forward before any element captures it. TextBox-focus short-circuit prevents hijacking an in-progress rename.
- **Right-click context menu on the viewport** (V15-02). 11 items across open / reveal / reload / rotate (CW / CCW / 180°) / flip (H / V) / set as wallpaper / delete. Attached to the viewport Grid, not descendants, so the rename TextBox keeps its own edit menu. `ViewportContextMenu` + `MenuItem` + `Separator` styles in `DarkTheme.xaml` match Mocha instead of rendering system white.
- **Set as desktop wallpaper** (V15-02 bonus). New `WallpaperService.SetFromFile` copies the current image to `%LOCALAPPDATA%\Images\wallpaper\current.<ext>` before calling `SystemParametersInfo(SPI_SETDESKWALLPAPER, SPIF_UPDATEINIFILE | SPIF_SENDWININICHANGE)` — a later rename or delete of the source doesn't break the desktop.
- **Flip horizontal / vertical** (V15-08). New `FlipHorizontal` / `FlipVertical` DPs on `ZoomPanImage`; the flip `ScaleTransform` sits BEFORE rotate in the transform stack so flip H flips in image frame (user intuition) rather than post-rotation frame. Pan + zoom state preserved across flip.
- **Rotate 180°** (V15-02 bonus). `Rotate180Command` — the missing neighbor of the CW / CCW pair.
- **Shift + scroll-wheel → horizontal pan** (V15-05). `ZoomPanImage.OnWheel` branches on `ModifierKeys.Shift`; translates X by ±80 px per notch. Plain wheel still zooms, drag still pans vertical.
- **Ctrl+Shift+R reload current image** (V15-04). `ReloadCommand` re-runs the decoder on the same path — useful after external edit in Photoshop / mspaint. Rotation + flip state preserved; nav index unchanged.

### Discovery + polish

- **`?` keyboard cheatsheet overlay** (V15-03). Full-width translucent card groups Navigate / View / File shortcuts including the new XButton and Shift+wheel bindings. Any key dismisses the overlay AND swallows the key so the shortcut doesn't double-fire.
- **F11 fullscreen toggle** (V15-07). `MainWindow.ToggleFullscreen` saves `WindowState` + `WindowStyle`, flips to `None` + `Maximized`, collapses the side panel via the `IsFullscreen` VM flag bound to column-1 `Border.Visibility`. Side panel `ColumnDefinition` switched to `Width="Auto"` so the column collapses with the hidden Border. `Escape` also exits fullscreen (convention).
- **About dialog** (V15-06). New `AboutWindow.xaml` + `AboutWindow.xaml.cs` + `AppInfo` service surface version + `ProductVersion` with commit SHA + .NET runtime description + OS description + decoder list + MIT copyright. GitHub + Crash-log-folder buttons. Dark native caption via existing `WindowChrome.ApplyDarkCaption` for caption consistency with the main window. Info-icon chip (`E946`) in the side-panel header opens it.

### Observability

- **Unified crash log** (V15-09). New `CrashLog` service at `%LOCALAPPDATA%\Images\crash.log` captures all three fatal-exception paths — `AppDomain.UnhandledException`, `Application.DispatcherUnhandledException`, `TaskScheduler.UnobservedTaskException` — with version + runtime + OS + full inner-exception chain per entry. Thread-safe `Append` method is reusable for non-fatal diagnostic events too. Replaces the ad-hoc inline `AppendAllText` that used to live in `App.xaml.cs`. Dispatcher dialog now points at the log path so users can attach it when reporting. Precursor to V02-07 (minidump + "Open GitHub Issue" dialog).

### Research artifacts

- `docs/research/iter-1-state-of-repo.md` — Phase 0 recon (scale gate, phase rotation, charter).
- `docs/research/iter-1-sources.md` — Phase 1 landscape scan, 60 sources across 9 classes (OSS competitors, commercial, adjacent, awesome-lists, community signal, standards, academic, dep changelogs, security advisories).
- `docs/research/iter-1-harvest.md` — Phase 2 raw candidates (115 items across 6 buckets — delta from v0.1.3/v0.1.4 ship, competitive gap, infra concretizations, cross-cutting, net-new, research spikes). Auto-extended by the Gemini probe with per-competitor feature breakdowns.
- `docs/research/iter-1-scored.md` — Phase 3 scoring on six dimensions (Fit / Impact / Effort / Risk / Dependencies / Novelty), bucketed into Now / Next / Later / Under-Consideration / Rejected.
- `docs/research/iter-1-audit.md` — Phase 5 self-audit across 7 dimensions (source traceability, tier placement, category coverage, internal consistency, adversarial review, charter alignment, file-on-disk).

## v0.1.4 — 2026-04-24

Distribution release. The portable zip stays the primary artifact; a signed-ready Inno Setup installer ships alongside it so Images can land in Settings → Apps → Installed apps like any other Windows program, with proper uninstall semantics and optional non-destructive "Open with" registration.

### Installer

- **New**: `installer/Images.iss` — Inno Setup 6 script. Installs to `%ProgramFiles%\Images` (admin, default) or `%LOCALAPPDATA%\Programs\Images` (per-user via UAC override); `PrivilegesRequiredOverridesAllowed=dialog commandline` lets the user pick at the elevation prompt. Stable `AppId` GUID so future installers auto-upgrade rather than piling up side-by-side.
- **Prerequisite check** — `InitializeSetup` probes `{commonpf64}\dotnet\shared\Microsoft.WindowsDesktop.App\9.*` (per-machine) + `{localappdata}\Microsoft\dotnet\shared\Microsoft.WindowsDesktop.App\9.*` (per-user) and refuses to proceed without the .NET 9 Desktop Runtime, offering to open the Microsoft download page.
- **Non-destructive file associations** — the "Add to Open with" optional task registers a `Images.File` ProgID + `Applications\Images.exe` entry + `OpenWithProgids` values for 16 extensions (jpg, jpeg, jfif, png, gif, webp, heic, heif, avif, jxl, tif, tiff, bmp, ico, psd). Also writes `Software\RegisteredApplications` + `Software\Images\Capabilities\FileAssociations` so Images surfaces in Settings → Default Apps. Never overrides the user's current default for any extension — that stays their choice. `uninsdeletevalue` cleans each added value without touching siblings on uninstall.
- **Artifacts**: `Images-v0.1.4-setup-win-x64.exe` (LZMA2/ultra64; ~11 MB on v0.1.3 dry run). Start Menu shortcut always; Desktop shortcut optional (unchecked by default); post-install "Launch Images" checkbox.
- **Verified**: local compile against v0.1.3 succeeds in ~5 s, produces a runnable installer that decompresses into a working viewer. No compile warnings.

### Release workflow

- `.github/workflows/release.yml` now builds both artifacts and uploads them to the same GitHub Release. Inno Setup 6 is pre-installed on `windows-latest`; a `choco install innosetup -y` fallback step kicks in if the runner image ever stops bundling it. `iscc /DMyAppVersion=...` passes the release version through to the script.

### Docs

- README install section split into **Installer** and **Portable** paths, with clear guidance on what each gives you and a snippet for building the installer locally.

## v0.1.3 — 2026-04-24

Format-coverage + pixel-hygiene release. Animated GIFs actually animate, toolbar / nav-arrow icons render on enterprise Win11 images that previously showed tofu boxes, and files above 256 MB decode through a memory-mapped view instead of a managed byte[].

### Viewer

- **Animated GIF playback** — `ImageLoader.Load` now probes `.gif` / `.webp` / `.apng` / `.png` via `MagickImageCollection` before falling through to the single-frame WIC path. When a file decodes as a multi-frame sequence, `collection.Coalesce()` resolves each frame's disposal method to a full-canvas BGRA `WriteableBitmap`, and the full list is returned on a new `AnimationSequence` record (frames + per-frame delays + loop count). Fixes [V20-15]. Single-frame GIFs still fast-path through WIC — the animated decoder only pays its cost when there are ≥ 2 frames.
- **Frame-delay clamp** — 0- and sub-20-ms GIF frame delays are promoted to 100 ms the way every shipping browser does, so hostile / malformed GIFs can't pin a CPU core.
- **Loop-count honored** — `AnimationSequence.LoopCount` follows the GIF convention (0 = infinite, any other value = exact iteration count) and feeds `ObjectAnimationUsingKeyFrames.RepeatBehavior` directly, so bounded-loop GIFs stop on the right frame instead of cycling forever.
- **Animated chip** — a compact green `N frames` pill lights up in the bottom toolbar's file-info row whenever `MainViewModel.IsAnimated` is true. Reads at a glance without competing with the primary metadata.
- **V20-06 memory-mapped I/O** — files ≥ 256 MB skip the byte[] round-trip in `ImageLoader.Load` and decode directly from a `MemoryMappedFile` view (`MemoryMappedFileAccess.Read`, `FileShare.ReadWrite | Delete` to preserve the existing rename/delete story). Both the WIC primary and the Magick.NET fallback now take their own `CreateViewStream` per attempt, so a 500 MB RAW or multi-GB PSD no longer lands on the LOH — the OS pages the mapping in on demand. `DecoderUsed` reports `"WIC (memory-mapped)"` / `"Magick.NET (memory-mapped)"` so you can see which path was used.

### UI fix

- **Toolbar + nav-arrow glyphs now render everywhere** — `Themes/DarkTheme.xaml` promotes a shared `IconFontFamily` resource (`"Segoe Fluent Icons, Segoe MDL2 Assets, Symbol"`) and every icon `FontFamily` setter in `DarkTheme.xaml` + `MainWindow.xaml` (10 call sites) resolves through it. On Win11 IoT Enterprise LTSC and a handful of corporate WinPE-derived images, WPF's MDL2-only lookup landed on a text fallback and rendered every icon button as an empty white tofu rectangle; declaring Fluent Icons first + MDL2 second + `Symbol` as a last-ditch fallback collapses all three worlds without touching the glyph codepoints. Same fix applied to the six MDL2 glyph `TextBlock`s (error icon, drop-accept icon, gesture-hint icon, toast icon, extension-lock padlock + unlock pencil).

### Roadmap

- `[x]` **V20-06** — Memory-mapped I/O for files > 256 MB (avoids blowing the managed heap on 500 MP RAW).
- `[x]` **V20-15** — Animated GIF / APNG / animated AVIF playback. Transport controls (play/pause/frame-step/speed) deferred; core playback is live.

## v0.1.2 — 2026-04-24

Security + accessibility + CI hardening plus a three-wave premium-polish pass that elevates the product from functional to intentional.

### UI / UX — premium polish pass (wave 3)

- **Smooth rotate** — `ZoomPanImage.RotationProperty` now animates the `RotateTransform` via an eased (`CubicEase EaseInOut`) `DoubleAnimation` instead of snapping the angle. Duration scales with angular delta (180 ms base + up to 162 ms for a 180-degree flip) so a single rotate-left still feels quick while a 270-degree round trip stays controlled.
- **Extension chip state** — locked vs unlocked now reads at a glance. Unlocked: button border + fill inherit the `YellowBrush` / `WarningPanelBrush` pair used by the warning panel below, so the two surfaces read as a coordinated state. Glyph swaps padlock (`&#xE72E;`) → pencil-edit (`&#xE70F;`) tinted yellow.
- **Window title** — `MainWindow.Title` binds to `MainViewModel.WindowTitle`, which exposes `"{filename} — Images"` when a file is open and falls back to bare `"Images"` otherwise. Standard Windows convention; makes the taskbar label + Alt-Tab card useful.

### UI / UX — premium polish pass (wave 2)

- **Windows 11 dark caption** — new `Services/WindowChrome.cs` calls `DwmSetWindowAttribute(DWMWA_USE_IMMERSIVE_DARK_MODE, 1)` in `Window.SourceInitialized` so the native title bar stops clashing with the Mocha interior. Best-effort P/Invoke — pre-20H1 no-ops cleanly with no visual regression. `DWMWA_SYSTEMBACKDROP_TYPE` (Mica, Win11 22H2+) is documented as a future hook; wiring it wants an alpha-aware window background, deferred to a later pass.
- **Status-dot success pulse** — when `RenameStatus` transitions to `Saved`, the rename-status dot scales 1.0 → 1.5 → 1.0 via a `DataTrigger.EnterActions` storyboard walking the `(UIElement.RenderTransform).(ScaleTransform.ScaleX)` property path. Commit feedback now feels confirmed, not silent.
- **First-run gesture-hint pill** — `MainViewModel` exposes a one-shot `ShowGestureHint` + `_hintTimer` (2.4 s). First image to land in the viewport surfaces an `FloatingPill` reading "Scroll to zoom · drag to pan · double-click to fit", fades in on 280 ms `Motion.Slow`, auto-dismisses. Never shown again in the session.
- **Recent-rename hover affordance** — new `InteractiveCard` style (based on `Card`) animates `BorderBrush.Color` toward `BlueColor` on `IsMouseOver`, with matching exit transition on leave. Recent-rename entries now read as tappable rows rather than static blocks.
- **Decoder badge** — "Decoder" detail row switches from raw text to a compact `Badge` style (Surface0 fill, Hairline border, 4-px radius). WIC / Magick.NET / Unavailable now reads as a label, not a value.
- **Toolbar top highlight** — 1-px inner highlight (`#12CDD6F4` ≈ 7% white-on-Mantle) sits just above the toolbar divider line for a gently lit upper edge — the layered-chrome cue you see in polished macOS / Win11 apps.

### UI / UX — premium polish pass

- **Design token system** — `Themes/DarkTheme.xaml` now exposes explicit radius (`Sm` 6 · `Md` 10 · `Lg` 14 · `Xl` 18), elevation (`Low` / `Medium` / `High` / `Focus` as `DropShadowEffect` resources), and motion tokens (`Motion.Fast` 120 ms · `Motion.Base` 180 ms · `Motion.Slow` 280 ms + shared `CubicEase` easing). Styles now compose from tokens instead of ad-hoc per-element values.
- **Reusable surface styles** — `Card`, `ElevatedCard`, `FloatingPill`, `Toast`, `Divider` styles retire the copy-pasted Border-with-radius blocks scattered through `MainWindow.xaml`. Empty state, decode-error state, drop-confidence panel, rename status card, and recent-rename entries now all inherit a single visual language.
- **Typography scale** — new `Text.Display` / `Text.Title` / `Text.Subtitle` / `Text.Body` / `Text.Caption` / `Text.Hint` styles built on Windows 11's `Segoe UI Variable` (graceful fallback to `Segoe UI` on Win10). `SectionLabel` switches to OpenType small-caps (`Typography.Capitals="AllSmallCaps"`) for a refined tracked look without per-letter hackery.
- **Motion** — `ChromeButton` and `PrimaryButton` hover now cross-fades background color via a 120 ms eased `ColorAnimation` instead of a binary setter flip. `NavArrowButton` hover adds a 1.06× scale cue + border-tint transition + elevation shadow. Toast fades in via Opacity animation from its Style trigger. Nav-arrow viewport fade now uses `CubicEase EaseOut` instead of linear.
- **Floating chrome elevation** — position chip, toast, nav arrows, and the empty / error / drop-overlay cards gain layered `DropShadowEffect` so they read as lifted above the viewport instead of floating flat on the near-black background.
- **Hairline unification** — `HairlineBrush` tuned to `#4045475A` (lower opacity); all 1-px dividers now inherit the new `Divider` style so separators no longer compete with content. Toolbar top border switches from `Surface0Brush` to `HairlineBrush`.
- **Toolbar polish** — outer padding tightens rhythm (`14,9` → `20,12`), button cluster gaps go `6` → `4` px (denser), divider bar gets more vertical breathing room. `ToolbarButton` ships a transparent resting state so icons sit on the bar rather than on a box.
- **Empty-state invitational card** — larger logo (74 → 84 px), tighter copy, new inline hint line ("Tip — arrow keys browse the folder, Enter commits a rename."). Copy rewritten for warmer, shorter cadence.
- **Decode-error semantic surface** — low-opacity `DangerPanelBrush` background replaces full red fill so the panel reads as informative not alarming; icon sizes up to 38 px.
- **Drop-overlay hierarchy** — inner card now uses `ElevatedCard` with 2-px themed border, keeping the accept / reject color signal while cleaning up the doubled-border construction that previously sat inside another border.
- **Toolbar + right panel microcopy** — warning/hint copy tightened ("Changing the extension renames the file — it won't convert the image."), rename helper collapses three sentences into "Renames save on pause. Enter commits now · Esc reverts.", empty-undo copy trims to "Your undo list will appear here."
- **Escape discipline extended** — `Window_KeyDown` Escape now also dismisses an active toast via `MainViewModel.DismissToast()` (A-03 extension).
- **Right panel spacing** — column width 340 → 360, panel padding 18 → 22, header margin 0,0,0,18 → 0,0,0,22 — tighter rhythm without feeling airy.
- **Form polish** — `TextBox` focused state switches from 2-px ring color-on-color ambiguity to crisp 2-px `AccentBrush` border + hover hint on `Surface2Brush`; selection opacity drops to 35% so highlighted text stays readable.
- **ScrollBar retemplate** — compact pill thumb on transparent track replaces the default Aero chrome.
- **Accessibility extras** — position chip gets `AutomationProperties.LiveSetting="Polite"` so folder-position changes are announced; folder label inherits `ToolTip` so ellipsized paths are fully recoverable.

### Security

- **S-02** — Argv-open hardening. `App.xaml.cs` normalizes `argv[0]` through `Path.GetFullPath` + `File.Exists` and rejects device-namespace (`\\?\`, `\\.\`) shapes outright. `MainViewModel.RevealInExplorer` switches from `UseShellExecute=true` + embedded-quote `Arguments` string to `UseShellExecute=false` + `ArgumentList.Add("/select," + Path.GetFullPath(CurrentPath))`, so filenames with commas, quotes, or trailing spaces cannot compose an injection against `CommandLineToArgvW` quoting rules.

### Accessibility

- **A-03** — Keyboard focus + Escape discipline. New shared `FocusVisual` style in `Themes/DarkTheme.xaml` (2 px inset dashed `FocusRingBrush` rect, ~7:1 contrast on the Catppuccin base — WCAG-AA pass) is wired via `FocusVisualStyle` setters on `ChromeButton` / `PrimaryButton` / `NavArrowButton` / `ToolbarButton` / the ambient `TextBox` style. The `RecentRenames` ItemsControl gains `KeyboardNavigation.DirectionalNavigation="Cycle"` + `TabNavigation="Continue"` + `AutomationProperties.Name`. `Window_KeyDown` now handles `Escape` to dismiss an active drop overlay and return focus to the shell.

### CI

- Bumped release workflow actions off the deprecated Node 20 runner: `actions/checkout@v4` → `@v6`, `actions/setup-dotnet@v4` → `@v5`. GitHub removes Node 20 runners on 2026-06-02 — this clears that deprecation well ahead of the deadline.
- **S-03** — `.github/dependabot.yml` added for the two ecosystems in use (`nuget`, `github-actions`). Weekly sweep on Monday, grouped by package family (`Magick.NET*`, `Microsoft.*`, `actions/*`), commit prefixes `chore(deps)` / `chore(ci)`. Security-advisory PRs bypass the 5-PR throttle per Dependabot defaults.

### Dependencies

- `Magick.NET-Q16-AnyCPU` 14.12.0 → 14.13.0 and `Magick.NET.Core` 14.12.0 → 14.13.0 (minor bump; keeps the bundled native decoder stack current for ImageGlass-advisory CVE hygiene per ROADMAP S-03). Build clean, 0 warnings.

### Branding

- Added the project logo. `src/Images/Resources/logo.png` ships as a WPF `<Resource>` for in-app use; `src/Images/Resources/icon.ico` is a 7-frame multi-resolution Windows app icon (16/24/32/48/64/128/256, Catmull-Rom downscale from a square-padded 431×431 source) wired via `<ApplicationIcon>` in `Images.csproj` — the built `Images.exe` now shows the logo in Explorer, the taskbar, and Alt-Tab. `icon.svg` is a PNG-embedded SVG wrapper for web/README contexts.
- Added the project banner at `assets/banner.png` and embedded it at the top of the README.

### CI

- Bumped release workflow actions off the deprecated Node 20 runner: `actions/checkout@v4` → `@v6`, `actions/setup-dotnet@v4` → `@v5`. GitHub removes Node 20 runners on 2026-06-02 — this clears that deprecation well ahead of the deadline.

### Docs

- `ROADMAP.md` was refreshed to v2 on 2026-04-24. It added cross-cutting work for security, privacy, accessibility, localization, observability, testing, distribution, catalog migration, and migration from other tools. The companion research is under `docs/gap-research-report-1.md` and `docs/gap-research-report-2.md`.
- README architecture tree now shows `Resources/icon.ico`, `icon.svg`, `logo.png` instead of the "not yet added" placeholder.

## v0.1.1 — 2026-04-24

### Changed

- Folder watcher (`FileSystemWatcher`) now actually runs — external add/delete/rename from Explorer or another app refreshes the list without pressing F5. The position chip updates live, and if the currently displayed file vanishes, the viewer advances to the next slot the navigator lands on.
- `BoolToVis` converter is now declared in `Themes/DarkTheme.xaml` (single source of truth, available to any view) instead of being redeclared per-window.
- `ImageLoader.Load` narrows its WIC catch to decode/format exceptions — `OutOfMemoryException` and thread aborts now propagate instead of silently falling through to Magick.NET. The WIC-path `MemoryStream` is disposed deterministically.
- `DirectoryNavigator.Open` short-circuits when called with a path inside the already-watched folder — no more full rescans on repeat drops from the same directory.
- `DirectoryNavigator.Rescan` catches transient IO / ACL / disconnection errors and keeps the prior list instead of throwing to the UI thread.

### Docs

- README zoom row clarifies wheel-zoom anchors on the cursor; removed the stray `Ctrl+wheel` alias claim that the code never honored.
- README architecture tree no longer claims a shipped `Resources/icon.ico` (icon is a v0.1.2 follow-up).

## v0.1.0 — 2026-04-24

Initial release.

- WPF / .NET 9 image viewer with WIC + Magick.NET decode pipeline (~100 formats incl. BMP/JPG/PNG/GIF/TIFF/WEBP/HEIC/ICO/JXL/AVIF/PSD/TGA/RAW).
- Windows 7 Photo Viewer–inspired chrome in Catppuccin Mocha dark theme.
- Hover-reveal left/right navigation arrows; Left/Right/Home/End/Space/Backspace keyboard navigation with wrap-around.
- Natural-sort directory scan on open; auto-refresh when files are added/removed.
- Split stem/extension rename editor with 600 ms debounced auto-save, live conflict preview, commit-on-navigation.
- Recent Renames panel with one-click undo for the last 10 renames.
- Zoom (wheel / Ctrl+wheel), pan (drag), fit-to-window, 1:1, rotate, delete-to-recycle-bin.
- Command-line: `Images.exe "C:\path\to\image.jpg"` opens file and populates directory.

</details>

## Roadmap archive — 2026-08-10 — ROADMAP.md

<details>
<summary>Original roadmap snapshot</summary>

```markdown
# Images - Roadmap

Only incomplete, code-ready work is tracked here. Items blocked by credentials, paid-account setup, legal decisions, or required external human action stay in `Roadmap_Blocked.md`.

## v1.0 Milestone

Images ships unsigned on every platform by permanent owner policy; signing is not a release gate and is not backlog. The reachable `1.0` boundary is:

1. GitHub Releases remain the primary unsigned distribution channel (already shipping).
2. Every release generates checksum-pinned WinGet and Scoop manifests through `New-PackageManifests.ps1` and passes the package-manifest hash gate. Account-based submission is optional distribution follow-up, not a version gate.
3. The offscreen, non-activating WPF smoke lane stays green alongside the full unit/integration suite.

Promote to `1.0.0` when a release candidate satisfies those three unsigned checks; do not add certificate, SmartScreen-reputation, Store-account, or package-manager-account requirements to this milestone.

## Actionable Work


The remaining research item is decision-gated (Ghostscript-source AGPL mechanism) and lives in `Roadmap_Blocked.md`.

## Research-Driven Additions

Unblocked, net-new items only. HDR display (V100-06), full color management (V100-05), GPS map overlay (V20-23), and the Explorer thumbnail handler (V70-04) remain correctly parked in `Roadmap_Blocked.md` and are not duplicated here.

### 2026-07-16 research pass (V110 block)

The actionable V110 items shipped (see CHANGELOG and git history). The remaining V110 items (V110-09 MainViewModel extraction, V110-12 archive-to-archive rolling navigation, V110-13 hold-to-scrub fly-through, V110-16 gain-map grayscale overlay) require foreground GUI verification of interactive behavior and are parked in `Roadmap_Blocked.md` until a GUI-verifiable session is available.

### 2026-07-20 research pass (V120 block)

Net-new, code-ready items surfacing from the local-ML wave (v0.2.27 → v0.2.30) and the SharpCompress 0.50.0 bump. The prior catalog shared-cache lock, archive-gate dispose, and invert-colors toggle all shipped and are not re-listed. Inline video playback (largest community-validated gap) and gain-map *display* are decision-/renderer-gated and stay out of this actionable set — see `RESEARCH.md` "Under Consideration". SigLIP-2 semantic upgrade, WinGet/Store submission, and gain-map display remain in `Roadmap_Blocked.md`.

CBR/RAR detection shares the same `ArchiveFactory` path and CRC gate as CBZ/CB7, so the detection-type pin covers it; a committed RAR fixture (binary provenance) would be the only way to exercise it end-to-end and is deferred.

### 2026-07-21 research pass (V130 block)

Net-new items from auditing the just-shipped v0.2.31 V120 code. Theme: the V120 batch/cancellation/exit-code/ceiling work reached the CLI drivers but not the one in-app ML surface, two of the six CLIs, or a persisted settings surface — plus one unclaimed cold-start lever and a concrete accessibility pass. Gallery virtualization (`VirtualizationMode=Recycling`) and thumbnail decode-downscaling are already implemented and are NOT re-proposed. Inline video and gain-map *display* stay decision-/renderer-gated in `Roadmap_Blocked.md`.

- [ ] **V130-01** P2 — Make the in-app face-review workbench batch-reuse ONNX sessions and be cancellable.
  Why: `FaceReviewWindow` analyzes up to 100 images by calling per-image `FaceRecognitionService.Analyze` in a `.Select` loop (~200 ONNX session opens instead of 2) on a background task with no `CancellationToken` — the one interactive, repeated, long-running ML surface uses neither the V120 batched `AnalyzeMany` nor its cancellation.
  Evidence: `FaceReviewWindow.xaml.cs:150` (`Task.Run(() => _analyze(paths))`, no token, only a post-hoc `_closed` guard); `FaceReviewService.cs:51-61` (single-path `Func<string,FaceRecognitionResult>` blocks `AnalyzeMany`); `FaceRecognitionService.cs:65` (`AnalyzeMany` exists, unused in-app).
  Touches: `Services/FaceReviewService.cs` (delegate → `Func<IReadOnlyList<string>,IReadOnlyList<FaceRecognitionResult>>` + accept `CancellationToken`), `FaceReviewWindow.xaml(.cs)` (CTS cancelled on close; optional visible Cancel button).
  Acceptance: a folder analyze routes through `AnalyzeMany` (one detection + one recognition session per run, asserted by a session-reuse test) and a cancelled token stops it promptly with partial results discarded; cancel-on-close verified headlessly, a visible Cancel button verified in a GUI session.
  Complexity: M

- [ ] **V130-02** P2 — Bring `ObjectCli`/`OrientationCli` to full V120 CLI parity.
  Why: These two of six ML CLIs are still single-image with no Ctrl+C cancellation, no multi-path batch, and no distinct model-load exit code — even though `DetectMany`/`SuggestMany` already support batches; an incomplete rollout of the shipped pattern.
  Evidence: `ObjectCli.cs:21` / `OrientationCli.cs:19` (`args.Length != 2`); `SceneCli`/`AestheticCli`/`SafetyCli` show the target multi-path + `CliCancellation.OnCtrlC()` + exit-3 pattern; `ModelLoadFailed` exists only on Aesthetic/Scene/Safety status enums.
  Touches: `Services/ObjectCli.cs`, `Services/OrientationCli.cs`, `Services/ObjectDetectionService.cs`, `Services/OrientationSuggestionService.cs`, `Services/FaceDetectionService.cs` (add `ModelLoadFailed` status), plus `*Cli` tests.
  Acceptance: `--object-detect`/`--orientation-suggest` accept multiple paths, honor Ctrl+C (exit 130), and return exit 3 when an imported model can't load vs 2 (missing) vs 1 (image failure); tests assert all three codes for each.
  Complexity: M

- [ ] **V130-04** P3 — Bound `FaceClusterService.Cluster`'s O(n²) all-pairs loop and sort key.
  Why: The all-pairs cosine loop runs over every accepted face across the whole folder batch (images capped at 100, faces-per-image uncapped), so a crowd-photo folder is quadratic — the worst case the V120 face-NMS cap guarded one layer down but did not reach; the `Array.IndexOf` sort key adds O(n²) keying.
  Evidence: `FaceClusterService.cs:33-44` (all-pairs loop), `:49` (`Array.IndexOf(accepted, item.Face)` inside `OrderBy`).
  Touches: `Services/FaceClusterService.cs`.
  Acceptance: total faces considered are capped to a documented bound (with a logged notice when exceeded) and the sort key is O(1) via a precomputed index map; existing cluster results unchanged below the cap; a stress test with many faces stays within a bounded time budget.
  Complexity: S

- [ ] **V130-03** P3 — Persist and surface the semantic-search candidate ceiling.
  Why: `DefaultMaxSearchCandidates` shipped as a bare static that nothing sets and the GUI never passes through, so every in-app search uses the hardcoded 50k and the "Configurable at startup" comment is false; completes the unmet V120-05 "settings surface".
  Evidence: `SemanticSearchService.cs:63` (static, read only at `:224`), `SemanticSearchWindow.xaml.cs:290` (`Search(...)` without `maxCandidates`); no `SettingsService` key.
  Touches: `Services/SettingsService.cs` (+ schema key), `ViewModels/SettingsViewModel.cs`, `SettingsWindow.xaml`, `SemanticSearchWindow.xaml.cs` (pass the setting), `Services/SemanticSearchService.cs` (assign the static from settings at startup; fix comment).
  Acceptance: a persisted, user-editable ceiling drives every in-app semantic search; default preserves current behavior; a settings round-trip test asserts persistence and that the value reaches `Search`.
  Complexity: M

- [ ] **V130-05** P3 — Add service-level tests for the new ML batch surface.
  Why: No test asserts any `*Many` overload reuses one `InferenceSession`, and `ObjectDetection`/`Orientation` `*Many` have no empty-list/model-missing/cancellation coverage; the shipped batch logic is only exercised by CLI-injected fakes.
  Evidence: audit found no session-count spy and no `DetectMany`/`SuggestMany` service tests; `OnnxRuntimeService.CreateSession` is a static seam.
  Touches: `tests/Images.Tests/` (Object/Orientation batch tests; introduce an injectable session-factory seam on `OnnxRuntimeService` to assert single-session reuse across a batch).
  Acceptance: tests assert `DetectMany`/`SuggestMany`/`AnalyzeMany` open exactly one session per model per batch, return per-path failures when the model is missing, return `[]` for empty input, and throw on a pre-cancelled token.
  Complexity: M

- [ ] **V130-06** P3 — Enable ReadyToRun for cold-start; pin the viewer GC mode.
  Why: The release publish ships JIT-only (community-reported ~2–3 s self-contained WPF cold start is largely JIT); `PublishReadyToRun` is the one unclaimed first-paint lever (WPF isn't Native-AOT-compatible). Gallery virtualization and thumbnail decode-downscaling are already implemented, so no work there.
  Evidence: `Images.csproj`/`Directory.Build.props` have no `PublishReadyToRun`/`ServerGarbageCollection`; gallery already uses `VirtualizationMode=Recycling` (`MainWindow.xaml:507-517`), `ImageLoader.cs:992-994` already sets `DecodePixelWidth/Height`.
  Touches: `src/Images/Images.csproj` (`<PublishReadyToRun>true</PublishReadyToRun>` for the win-x64 release publish; keep Workstation-concurrent GC explicit), `README.md` publish command, `docs/release-checklist.md`.
  Acceptance: the release publish produces R2R images; `dotnet publish` succeeds and the app launches; runtimeconfig confirms Workstation+concurrent GC; a documented cold-start Stopwatch (App ctor → main-window `ContentRendered`) is captured as a baseline.
  Complexity: S

- [ ] **V130-07** P3 — WPF accessibility pass: live-region announcements + explicit tab order.
  Why: Status/toast/search-count text has no UIA live-region announcement (WCAG 2.2 SC 4.1.3), and there is zero explicit `KeyboardNavigation.TabIndex` anywhere, so tab order is implicit declaration order across the 408 KB `MainWindow.xaml` and 70 KB `SettingsWindow.xaml`.
  Evidence: audit found no `TabIndex`/`KeyboardNavigation.TabIndex` in any window; WPF live regions require `AutomationProperties.LiveSetting` **plus** `peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged)` after text mutation (MS Learn AutomationLiveSetting).
  Touches: toast/status/search-count controls + their code-behind (`LiveSetting` + `RaiseAutomationEvent`), `MainWindow.xaml`/`SettingsWindow.xaml` (explicit `TabIndex` on logical groups; `TabNavigation="Once"` on the thumbnail grid with arrow-key traversal).
  Acceptance: status/toast/search-count changes fire a UIA `LiveRegionChanged` event (assertable via an automation-peer test); logical tab order is set explicitly; reading-order correctness and focus-visibility verified in a GUI session.
  Complexity: M

- [ ] **V130-08** P3 — Gain-map WRITE (ISO 21496-1 / UltraHDR authoring) via a shell-out CLI.
  Why: `imazen/ultrahdr` (Apache-2.0, Windows x86_64/aarch64 CI) now reads **and writes** ISO 21496-1 gain-map metadata, giving Images a Windows-bindable path from gain-map *inspection* to *authoring* — export an UltraHDR JPEG that renders as HDR in Chrome/Photos/phones; no free Windows viewer offers this. (Gain-map *display* stays renderer-blocked.)
  Evidence: https://github.com/imazen/ultrahdr (v0.5.0, 2026-04-26), https://docs.rs/ultrahdr; existing bundled-binary provenance pattern (jpegtran/Ghostscript, `docs/integration-policy.md`).
  Touches: new shell-out tool staged like the ONNX-CLI pattern (SHA-pinned Rust-built `ultrahdr` binary + license/provenance per `docs/codec-support-policy.md`), export-workbench/`ImageExportService` handoff, `docs/integration-policy.md`.
  Acceptance: exporting an HDR/high-bit-depth source produces a valid ISO 21496-1 UltraHDR JPEG (base + gain map) that a gain-map-aware target renders as HDR; the binary is SHA-256-pinned with license/provenance; the feature no-ops with a clear message when the runtime is absent.
  Complexity: L
```

</details>
