Optional map shapes
===================

The photo map draws coastlines, country borders and state and province
borders from Natural Earth's 1:50m vectors when they are staged here. Without
them the map still shows every pin, on a plain background. Images reads these
files from this folder and makes no network request for the map.

Expected layout after staging:

  Images.exe
  Codecs\NaturalEarth\ne_50m_land.shp
  Codecs\NaturalEarth\ne_50m_admin_0_boundary_lines_land.shp
  Codecs\NaturalEarth\ne_50m_admin_1_states_provinces_lines.shp
  Codecs\NaturalEarth\*.VERSION.txt
  Codecs\NaturalEarth\PROVENANCE.txt

Stage them with:

  scripts\Prepare-NaturalEarthBundle.ps1

The script downloads the three archives from naciscdn.org once, checks each
archive and the shape file inside it against pinned SHA-256 values, and keeps
only the .shp geometry and each layer's VERSION.txt. PROVENANCE.txt records
the hashes and the date.

Natural Earth is in the public domain: "All versions of Natural Earth raster +
vector map data found on this website are in the public domain."
(https://www.naturalearthdata.com/about/terms-of-use/, read 2026-12-24).
Credit is optional: Made with Natural Earth.

Do not commit the staged files.
