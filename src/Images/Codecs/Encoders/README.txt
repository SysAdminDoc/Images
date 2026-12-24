Optional app-local export encoders
==================================

When these command-line encoders are staged here, Export copy writes PNG through
oxipng, WebP through cwebp, AVIF through avifenc and JPEG XL through cjxl, and
the export window shows each format's own controls. Images runs an encoder only
when its SHA-256 matches the pin in encoders.json; otherwise export uses
Magick.NET exactly as before. JPEG stays on Magick.NET.

The same libjxl release also gives ssimulacra2 and butteraugli_main. With both
staged, the export window scores each preview against the picture it came from
and shows the SSIMULACRA2 score and the Butteraugli distance under the quality
slider; changing the quality builds and scores a new preview once the slider
settles. Pictures over 4.2 MP are scored on the center 2048 x 2048 pixels at
full size. They are pinned under "metrics" in encoders.json, so export never
treats them as encoders.

Expected app-local layout:

  Codecs\Encoders\oxipng.exe
  Codecs\Encoders\cwebp.exe
  Codecs\Encoders\avifenc.exe
  Codecs\Encoders\cjxl.exe
  Codecs\Encoders\ssimulacra2.exe, butteraugli_main.exe
  Codecs\Encoders\LICENSE.*.txt, PATENTS.*.txt, README.*.txt
  Codecs\Encoders\PROVENANCE.md
  Codecs\Encoders\encoders.json

oxipng and avifenc need the Microsoft Visual C++ 2015-2022 runtime
(vcruntime140.dll); without it export says so and names the runtime.

Do not commit the binaries, licence copies or PROVENANCE.md; only this file and
encoders.json are tracked. encoders.json records each pinned release, artifact
URL and SHA-256, the extracted executable SHA-256 and the licence files to copy.
Stage the bundle with:

  powershell -NoProfile -ExecutionPolicy Bypass -File scripts\Prepare-EncoderBundle.ps1 -Force

Check a staged bundle (scripts\Test-ReleaseReadiness.ps1 does this too):

  powershell -NoProfile -ExecutionPolicy Bypass -File scripts\Prepare-EncoderBundle.ps1 -VerifyOnly
