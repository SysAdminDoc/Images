Optional OpenColorIO view
=========================

With Settings > General > "OpenColorIO view for EXR, HDR and PFM" turned on,
Images shows scene-linear pictures through the ACES 2.0 SDR 100 nits (Rec.709)
view of the OpenColorIO studio config instead of the tone-map curve, and the
status bar says "color managed". Settings > General > "OpenColorIO display"
picks the sRGB view or the Display P3 one; Automatic takes Display P3 on a
monitor whose color profile has P3 primaries. Without the files below the
setting changes nothing but the status text, which then says "not color
managed".

Expected layout after staging:

  Images.exe
  Codecs\Ocio\aces2-sdr-srgb.lut3d
  Codecs\Ocio\aces2-sdr-p3.lut3d
  Codecs\Ocio\ocio-view.json
  Codecs\Ocio\LICENSE-OpenColorIO.txt

Stage it with:

  scripts\Prepare-OcioLuts.ps1

The script takes ociobakelut.exe and OpenColorIO_2_6.dll out of the
opencolorio 2.6.0 wheel from PyPI (checked by SHA-256, never pip-installed) and
bakes from the config built into that release,
ocio://studio-config-v4.0.0_aces-v2.0_ocio-v2.5. OpenColorIO and the config are
BSD-3-Clause. Each view is staged as a packed table of 16-bit floats (12.9 MB),
not the 60 MB text cube it is baked as.

Do not commit the staged files.
