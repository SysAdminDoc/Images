Optional OpenSlide Lab Pack
===========================

With Settings > Advanced > "Open whole-slide images (Lab Pack)" turned on,
Images opens whole-slide images (Aperio SVS, Hamamatsu NDPI and VMS, Leica SCN,
MIRAX, Philips TIFF, Sakura SVSLIDE, Ventana BIF) and large tiled TIFFs through
OpenSlide. Only Images.DecodeHost.exe loads the library; it reads one tile at a
time in a job object at low integrity, so a crash shows an error tile and the
viewer keeps running.

Expected layout after staging:

  Images.exe
  Images.DecodeHost.exe
  Codecs\OpenSlide\libopenslide-1.dll
  Codecs\OpenSlide\versions.json
  Codecs\OpenSlide\licenses\...

Stage it with:

  scripts\Prepare-OpenSlideBundle.ps1

That stages it here, and builds copy it beside Images.exe. Releases never
carry it: OpenSlide 4.0.1 has an open heap over-read in its MIRAX reader
(CVE-2026-111130), so the ZIP and the installer leave it out and the release
gate fails a package that holds it. To add it to an installed or portable
copy, stage it there:

  scripts\Prepare-OpenSlideBundle.ps1 -Destination "<Images folder>\Codecs\OpenSlide"

The script downloads openslide-bin 4.0.1.2 for Windows x64, checks the zip and
the DLL against pinned SHA-256 values, and copies the DLL, versions.json and the
licence texts (OpenSlide is LGPL-2.1; the bundled libraries' licences are under
licenses\).

Sakura .svslide files stay closed with this pack: OpenSlide reads them
through SQLite, and openslide-bin 4.0.1.2 bundles SQLite 3.53.2, older than
the 3.54.0 that fixed flaws a crafted slide could reach. They open once a
pack whose versions.json lists SQLite 3.54.0 or later is staged.

Do not commit the staged binaries.
