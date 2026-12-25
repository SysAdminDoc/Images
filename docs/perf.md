# Decode Pipeline Observability

Images ships an ETW / EventPipe event source (`Images-Decode`) that exposes
real-time counters and structured events from the decode pipeline.

## Live counters with dotnet-counters

```
dotnet-counters monitor --process-id <PID> --counters Images-Decode
```

Available counters:

| Counter                   | Type         | Description                        |
|---------------------------|--------------|------------------------------------|
| `images-decoded`          | Incrementing | Total decode attempts              |
| `decode-duration-ms`      | Mean/Min/Max | Time per decode in milliseconds    |
| `wic-decodes`             | Incrementing | Decodes handled by WIC             |
| `magick-fallback-decodes` | Incrementing | Decodes that fell back to Magick.NET |
| `thumbnail-writes`        | Incrementing | Thumbnail cache write operations   |
| `decode-failures`         | Incrementing | Decode attempts that failed        |

## Structured events with dotnet-trace

```
dotnet-trace collect --process-id <PID> --providers Images-Decode
```

Events:

| ID | Name             | Level         | Fields                          |
|----|------------------|---------------|---------------------------------|
| 1  | DecodeStarted    | Informational | path, decoder                   |
| 2  | DecodeCompleted  | Informational | path, decoder, durationMs       |
| 3  | DecodeFailed     | Warning       | path, error                     |

## Finding the process ID

```powershell
Get-Process Images | Select-Object Id
```

Or pass the process name directly:

```
dotnet-counters monitor --name Images --counters Images-Decode
```

# Batch Engine Benchmark: Magick.NET and NetVips

`tests/Images.Benchmarks` times the app's own Magick.NET code against NetVips
(libvips) on four jobs. Each timed run is a fresh child process that reports
its wall time, its CPU time and its peak private memory, so neither engine
warms a cache or a heap for the other. Every figure is the fastest of 3 runs;
on even runs the engines go in reverse order. The project is not part of the
release: nothing in `src` references it, it sets `IsPublishable` to false, and
`ReproducibleBuildConfigurationTests` fails if NetVips reaches the viewer or
the decode host.

```
dotnet build tests/Images.Benchmarks -c Release
$exe = "tests/Images.Benchmarks/bin/Release/net10.0-windows10.0.22621.0/Images.Benchmarks.exe"
& $exe prepare <inputDir> 200 1000 5000   # thumbnail files, batch files, TIFF edge
& $exe suite <inputDir> <workDir> 3 4     # runs, files processed at a time in the batch job
& $exe formats <workDir>
```

## Scale and load (2026-12-24)

The roadmap sizes (a 30,000 x 30,000 TIFF, 1,000 thumbnails, a 10,000-file
batch) need at least 8 GB free. Free physical memory was 0.1-1.2 GB whenever
it was checked, with other sessions building on the same PC, so this run is
scaled: a 5,000 x 5,000 TIFF (1/36 of the pixels), 200 thumbnails (1/5) and
1,000 batch files (1/10).

- Inputs, made by `prepare`: 200 synthetic 3,000 x 2,000 JPEGs at quality 90
  (gradients, a slow wave and grain; 350 MB), a batch set of 1,000 copies of
  them (1,753 MB), and one 5,000 x 5,000 RGB stripped Deflate TIFF (38 MB).
- Machine: Intel Core Ultra 5 235, 14 logical processors; inputs and outputs
  on the D: hard disk.
- Load in the second before each run: available memory 143-4,377 MB, commit
  headroom 4.6-12.9 GB, processors 22-89% busy with other work.
- Engines: Magick.NET-Q16-HDRI-AnyCPU 15.1.2 (features: Channel-masks(64-bit)
  Cipher HDRI OpenCL; no OpenMP, so each operation runs on one thread) and
  libvips 8.18.8 through NetVips 3.2.0 with 14 threads and untrusted loaders
  blocked.

## Results

| Job | Engine and call | Wall | CPU | Peak private memory |
|---|---|---:|---:|---:|
| 200 JPEGs to 256 px WebP thumbnails, quality 80, one at a time | Magick.NET, `ThumbnailCache.GenerateAndCache` (in process) | 47.8 s | 18.2 s | 108 MB |
| | Magick.NET with a `jpeg:size=512x512` read hint | 15.6 s | 7.7 s | 39 MB |
| | NetVips, `Image.Thumbnail` + `webpsave` | 29.5 s | 5.8 s | 27 MB |
| 5,000 px TIFF to a 2,400 px JPEG, quality 88 | Magick.NET, `BatchProcessorService` "JPEG web copy" preset | 1.97 s | 1.02 s | 512 MB |
| | NetVips, `Image.Thumbnail` + `jpegsave` | 0.72 s | 0.31 s | 73 MB |
| Same TIFF to a pyramid of 256 px WebP tiles, 1 px overlap (547 tiles) | Magick.NET, `TileService.BuildPyramid` | 7.78 s | 6.80 s | 556 MB |
| | NetVips, `dzsave` | 1.08 s | 3.53 s | 65 MB |
| 1,000 JPEGs to "JPEG web copy" (2,400 px, quality 88), 4 files at a time | Magick.NET, `BatchProcessorService.RunAsync` | 105.4 s | 304.8 s | 711 MB |
| | NetVips, `Parallel.ForEach` over `Image.Thumbnail` + `jpegsave` | 37.3 s | 84.0 s | 175 MB |

- NetVips was 2.8 times faster on the single resize and the batch and 7.2
  times faster on the pyramid, where it uses every core and Magick.NET uses
  one. It needed 4 to 9 times less memory. Batch output was 713 MB against
  753 MB for Magick.NET at the same quality setting. The pixels are compared
  under "Output quality" below.
- Thumbnail wall times are mostly disk reads: with so little free memory the
  350 MB of photos did not stay in the file cache, and the wall time of the
  same job ranged from 29.5 to 64.9 s between runs. CPU time is the fair
  measure there. Most of NetVips' lead is its JPEG shrink-on-load: the same
  hint in Magick.NET cut CPU time from 18.2 s to 7.7 s, within 1.3 times of
  NetVips, without a new engine.
- Magick.NET's peak here was about 20 bytes per pixel, so a 30,000 px TIFF
  (900 million pixels) would need about 18 GB and spill past the app's 2 GiB
  Magick limit into its disk pixel cache; libvips reads strips as it goes and
  should stay far smaller. "Full size" below has the measurement.

## Full size (2026-12-24 to 12-25)

The same suite at the roadmap sizes, once the PC had the memory free: `prepare <inputDir> 1000 10000 30000`, then `suite <inputDir> <workDir> 3 4`.

- Inputs: 1,000 of the synthetic 3,000 x 2,000 JPEGs (1,757 MB), a batch set of 10,000 copies of them (17,565 MB), and one 30,000 x 30,000 RGB stripped Deflate TIFF (1,369 MB).
- Machine: the same Intel Core Ultra 5 235, with the whole suite held to 4 logical processors at below-normal priority. Inputs and outputs on the C: SATA SSD.
- Load in the second before each run: available memory 9.0 to 13.8 GB, commit headroom 19.6 to 26.1 GB, processors 7 to 33% busy. Other work (builds, test runs) shared those 4 processors for parts of all three passes, so wall times swing widely: the Magick.NET batch took 1,457 s, 1,846 s and 982 s. CPU time moved by under 2% for Magick.NET and about 10% for NetVips, and is the figure to compare.
- Engines: Magick.NET-Q16-HDRI-AnyCPU 15.1.2 and libvips 8.18.8 through NetVips with 4 threads. Magick.NET runs under the app's own limits (2 GiB of memory, 4 GiB of disk pixel cache).

| Job | Engine and call | Wall (fastest of 3) | CPU (that run) | Peak private memory |
|---|---|---:|---:|---:|
| 1,000 JPEGs to 256 px WebP thumbnails, quality 80, one at a time | Magick.NET, `ThumbnailCache.GenerateAndCache` | 31.7 s | 28.5 s | 59 MB |
| | Magick.NET with the read hint set by the benchmark | 30.1 s | 29.9 s | 42 MB |
| | NetVips, `Image.Thumbnail` + `webpsave` | 21.3 s | 22.4 s | 29 MB |
| 30,000 px TIFF to a 2,400 px JPEG, quality 88 | Magick.NET, `BatchProcessorService` "JPEG web copy" preset | failed, 3 of 3 | | |
| | NetVips, `Image.Thumbnail` + `jpegsave` | 6.8 s | 6.7 s | 277 MB |
| Same TIFF to a pyramid of 256 px WebP tiles, 1 px overlap (18,623 tiles, 141 MB) | Magick.NET, `TileService.BuildPyramid` | failed, 3 of 3 | | |
| | NetVips, `dzsave` | 36.5 s | 106.2 s | 155 MB |
| 10,000 JPEGs to "JPEG web copy" (2,400 px, quality 88), 4 files at a time | Magick.NET, `BatchProcessorService.RunAsync` | 982.4 s | 2,733.5 s | 729 MB |
| | NetVips, `Parallel.ForEach` over `Image.Thumbnail` + `jpegsave` | 239.3 s | 655.2 s | 149 MB |

- Magick.NET can't do either 30,000 px job under the app's limits. Both stop with "cache resources exhausted" while reading the TIFF, the resize as a failed batch item and the pyramid as a `MagickCacheErrorException` out of `TileService.BuildPyramid`. That's the prediction from the scaled run: 900 million pixels at about 20 bytes each is 18 GB, three times the 6 GiB of memory and disk cache the app allows. libvips read the same file in 277 MB. In the app, a TIFF this size opens through the Windows decoder, and the band-at-a-time pyramid (see Decision) is the path that builds its tiles.
- The 10,000-file batch took 4.2 times less CPU time in NetVips and 4.9 times less memory. The fastest walls are 4.1 times apart. Output was 7,139 MB against 7,536 MB at the same quality setting. The scaled run's ratio was 2.8 on wall and 3.6 on CPU.
- Thumbnails are now close. `ThumbnailCache` has used the JPEG size hint since the scaled run, so the first two rows are the same code path and both land within 1.3 times of NetVips on CPU, as that run predicted.
- With the photos on an SSD and enough memory to keep them in the file cache, thumbnail wall and CPU times agree. The gap between them in the scaled run was the hard disk.

The full-size run doesn't change the decision below. It does show that the 30,000 px case is out of Magick.NET's reach inside the app's limits, which is what the band-at-a-time pyramid is for.

## Output quality (2026-12-24)

Speed aside, do the two engines write the same picture? `Images.Benchmarks quality <inputDir> <workDir> <samples>` runs each job once per engine, decodes what came out and scores it with SSIM (1.0 is identical) against a reference made from the source with no lossy step. For a resize the reference is the source shrunk to the output's exact size, and it's made twice: with Magick.NET's Lanczos filter and with libvips' Lanczos3 kernel, so neither engine is scored only against its own resampler. For a full-size pyramid tile the reference is the same pixels cut straight from the TIFF. The inputs were 24 of the synthetic 3,000 x 2,000 JPEGs and the 5,000 px TIFF, a size both engines can read.

| Job | Samples | Engine | SSIM against the Magick.NET Lanczos reference, mean (lowest) | SSIM against the libvips Lanczos3 reference, mean (lowest) | Mean file size |
|---|---:|---|---:|---:|---:|
| 256 px WebP thumbnails, quality 80 | 24 | Magick.NET | 0.9844 (0.9836) | 0.9838 (0.9830) | 3.0 KB |
| | | NetVips | 0.9844 (0.9837) | 0.9838 (0.9831) | 3.0 KB |
| 5,000 px TIFF to a 2,400 px JPEG, quality 88 | 1 | Magick.NET | 0.9673 | 0.9667 | 644.7 KB |
| | | NetVips | 0.9678 | 0.9674 | 737.0 KB |
| JPEGs to "JPEG web copy" (2,400 px, quality 88) | 24 | Magick.NET | 0.9456 (0.9455) | 0.9451 (0.9450) | 771.9 KB |
| | | NetVips | 0.9458 (0.9458) | 0.9458 (0.9457) | 731.1 KB |
| Full-size 256 px WebP pyramid tiles, quality 80 | 5 | Magick.NET | 0.9326 (0.9270) | the same reference | 5.9 KB |
| | | NetVips | 0.9326 (0.9270) | the same reference | 5.9 KB |

- The engines are level on quality. The largest gap between them on any job is 0.0007, far below anything you could see, and neither one scores better only against its own resampler.
- Full-size tiles decode to the same pixels from both engines (SSIM 1.0000 between the two). Each cuts the same region and hands it to libwebp at quality 80.
- Where a resize is involved the two outputs aren't the same pixels. Scored against each other they reach 0.9866 for thumbnails, 0.9900 for the TIFF resize and 0.9819 for the batch, because each engine has its own resampler and encoder settings. They land equally close to the references.
- At the same quality number NetVips wrote the TIFF resize 14% larger (737 KB against 645 KB) and the batch JPEGs 5% smaller (731 KB against 772 KB). Thumbnails and tiles came out the same size.
- The absolute scores say more about the inputs than the engines. The synthetic photos carry fine grain, and a quality 88 JPEG or a quality 80 WebP doesn't keep grain, which is why even an unscaled tile scores 0.93.

Quality gives no reason to change the decision below.

## What NetVips cannot read

`formats` has Magick.NET write a small sample of each format and asks libvips
to decode it. The NetVips.Native build decodes PNG, JPEG, TIFF, WebP, GIF and
AVIF. SVG decodes only with untrusted loaders allowed, so an app that blocks
them, as it should, loses SVG. It cannot decode JPEG XL, JPEG 2000, OpenEXR,
Radiance HDR, PSD, BMP, TGA, ICO, DDS, QOI, PPM, PFM, FITS or PDF. HEIC was not
tested (Magick.NET has no HEVC encoder to make a sample), but the build's
libheif has only the AV1 decoder, so HEIC would fail too. There is no loader
for camera raw files or DICOM.

## Packages

| Package | Licence | nupkg SHA-256 | Size |
|---|---|---|---:|
| NetVips 3.2.0 | MIT | `d7bd061e1d8f4bbad8bb891d7ec7631b841d3e2b5f3b2e0985aa887c1a6c7866` | 268,969 bytes |
| NetVips.Native.win-x64 8.18.8 | LGPL-3.0-or-later (libvips); its libraries are LGPL-3.0, MIT, BSD, zlib and MPL-1.1, and aom adds the AOMedia patent licence | `850b10e8a4d7873c285046cf8c1b4cffcfe1d9c5454a58034db562fabb8eb574` | 8,146,873 bytes |

The restored packages are byte-identical to these downloads. They add nothing
to the release publish folder. Shipping them would add `libvips-42.dll`
(19,243,008 bytes) and `NetVips.dll` (212,992 bytes), 19.5 MB or about 14% of
the 141 MB publish, plus a second set of image decoders (mozjpeg, libtiff
4.7.2, libpng 1.6.59, libwebp 1.6.0, libheif 1.23.7, librsvg 2.63.4) to keep
patched.

## Decision

Magick.NET stays the only engine the app ships. NetVips is much faster and
lighter on the jobs it can do, but it reads 6 of the 21 formats tested, so it
could only ever be a second engine for some sources, with Magick.NET still
needed for the rest and a second decoder stack to keep patched. Two changes
take most of the gain without it: a JPEG size hint when making thumbnails,
and, for very large TIFFs, a pyramid built a strip at a time in the decode
host instead of from one decoded copy per level. Thumbnails now use the size hint, reading a JPEG at no less than twice the thumbnail size, the setting measured above.

The band-at-a-time pyramid is in too, behind Settings > Advanced > "Build huge TIFF tiles a band at a time", which is off by default. It runs in the viewer rather than the decode host, because the host runs at low integrity and can't write the user's tile cache, and it reads the TIFF with the Windows decoder, which the viewer already tries first. Each level keeps only the rows its next tiles need and averages every 2 x 2 block into the level below, so the smaller levels are box filtered and look a little softer than the Magick.NET build. A 30,000 x 1,200 TIFF built 865 tiles with the process growing 72 MB, and a 30,000 x 30,000 TIFF (2 GB uncompressed) built 18,623 tiles with it growing 105 MB, where one decoded copy of that picture alone would need about 7 GB. TIFFs Windows can't read, floating point ones and turned ones still take the Magick.NET path.

# RAW Develop Preview Timing

The adjustments window re-renders a RAW from a cached working copy, and every slider move has to come back in under a second. `RawDevelopTimingTests` holds that limit on two 24 MP files: a synthetic DNG it builds itself, and a camera's own file, a Canon EOS M50 C-RAW (6000 x 4000, 14 MB, CC0, from raw.pixls.us). The camera test is skipped unless `canon-eos-m50-craw.cr3` is in `tests\Images.Tests\Fixtures\raw-samples\` or in the folder `IMAGES_RAW_SAMPLES` names. Set `IMAGES_RAW_DEVELOP_TIMINGS` to a file path and each test appends its timings there, with how busy the PC was just before.

Measured 2026-12-24 on this PC, the test process held to 4 cores, five different develop settings after the first render:

| File | First render | Re-render, fastest | Re-render, slowest | PC busy before the run |
| --- | --- | --- | --- | --- |
| Synthetic DNG, 24 MP | 1,845 ms | 7.6 ms | 57.2 ms | 14% |
| Canon EOS M50 C-RAW, 24 MP | 2,030 ms | 4.3 ms | 35.2 ms | 9% |

The first render demosaics the file and is the only slow step. The camera file behaves like the synthetic one, so the 1 s limit has a wide margin on real sensor data.
