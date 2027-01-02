Optional OpenImageIO tools
==========================

With Settings > Advanced > "Open DPX, Cineon and multi-part EXR with OpenImageIO" turned on, Images converts DPX and Cineon files through oiiotool, shows oiiotool's header listing for them, and adds "Measure pixel difference with..." (idiff) to the Compare menu.

Each tool runs as a child process in a job object with a 2 GB memory cap and a time limit. It runs offline, in a Windows AppContainer with no network access. Images hands it a copy of the picture in a run folder of its own, and that folder is the only place the tool can write.

EXR files with several parts or deep samples also go through oiiotool, one page per part, once the bundle's OpenEXR is 3.5.5 or newer. Older versions have known flaws in their EXR reader. The pinned wheel carries OpenEXR 3.5.5, so those files go to oiiotool. With an older bundle they stay with the built-in decoder, which shows only the first part and can't read a deep file, and Images says why.

Expected layout after staging:

  Images.exe
  Codecs\OpenImageIO\oiiotool.exe
  Codecs\OpenImageIO\idiff.exe
  Codecs\OpenImageIO\*.dll
  Codecs\OpenImageIO\PROVENANCE.txt
  Codecs\OpenImageIO\licenses\...

Stage it in a checkout with:

  scripts\Prepare-OiioBundle.ps1

Builds copy it beside Images.exe, but the published app and the installer never carry it. For an installed or portable copy, stage it straight into that folder:

  scripts\Prepare-OiioBundle.ps1 -Destination "<Images folder>\Codecs\OpenImageIO"

The script downloads the official OpenImageIO 3.2.4.0 wheel from PyPI, checks it against a pinned SHA-256, removes the files an earlier run staged, copies the two tools and the DLLs they load plus the Visual C++ runtime, checks that oiiotool reports 3.2.4.0, and writes PROVENANCE.txt with every file's hash. It also prints the OpenEXR version it staged. OpenImageIO is Apache-2.0, and the bundled libraries are listed in licenses\THIRD-PARTY.md.

Do not commit the staged binaries.
