using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageMagick;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <summary>
/// Loads an image from disk. Tries WIC first for native Windows codecs, falls back to Magick.NET
/// for broad raster/RAW/vector coverage, and routes PostScript-family documents through the
/// configured Ghostscript runtime when available.
/// </summary>
public static class ImageLoader
{
    /// <summary>
    /// Single-image load result. <see cref="Animation"/> is non-null only when the file decoded
    /// as a multi-frame sequence (animated GIF today; animated WebP/APNG whenever the Magick
    /// build supports them). The <see cref="Image"/> always carries the first frame so static
    /// metadata/size readouts keep working.
    /// </summary>
    public sealed record FormatMismatchInfo(string DetectedFormat, string FileExtension, string SuggestedExtension);

    public sealed record LoadResult(
        ImageSource Image,
        int PixelWidth,
        int PixelHeight,
        string DecoderUsed,
        AnimationSequence? Animation = null,
        PageSequence? Pages = null,
        TilePyramidInfo? TilePyramid = null,
        FormatMismatchInfo? FormatMismatch = null,
        MotionPhotoInfo? MotionPhoto = null,
        bool IsPreview = false,
        bool WicJpegSecurityFallback = false)
    {
        /// <summary>What the file holds, for the formats that can be edited in place.</summary>
        public FrameLayout FrameLayout { get; init; } = FrameLayout.Single;

        /// <summary>Whether the picture was tone-mapped, and by the curve or the OpenColorIO view.</summary>
        public ToneMapping ToneMapping { get; init; }

        /// <summary>How many frames an animation has that's too large to play, or 0.</summary>
        public int UnplayedFrameCount { get; init; }

        /// <summary>A note to show once the picture is up, when it came back in a lesser form than asked for.</summary>
        public string? FallbackNote { get; init; }

        /// <summary>The drawing the picture was made from, or null when it's made of pixels.</summary>
        public ScalableDrawing? Drawing { get; init; }
    }

    // Extensions worth probing for animated content. Pure-photo formats (JPEG, RAW, etc.) skip the
    // MagickImageCollection path so we don't pay for a second decoder on every single-frame image.
    private static readonly HashSet<string> AnimatedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".gif", ".webp", ".apng", ".png", ".avif"
    };

    private static readonly HashSet<string> PagedRasterExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".tif", ".tiff", ".psd", ".psb", ".ico", ".cur", ".dcx", ".dcm", ".dicom",
        ".fits", ".fit", ".fts", ".jpm"
    };

    // Files at or above this size skip the managed byte[] path and decode directly from a
    // memory-mapped view. Keeps a 500 MB RAW or multi-GB PSD off the LOH entirely — the OS pages
    // the mapping in on demand and can evict clean pages without touching swap.
    private const long MemoryMapThreshold = 256L * 1024 * 1024;
    private const int DocumentPreviewDpi = 144;
    private const int StableReadRetryCount = 3;
    private const int StableReadRetryDelayMs = 80;
    private static readonly BitmapSource TilePlaceholder = CreateTilePlaceholder();

    private static volatile bool _colorManagedDisplay;
    private static volatile ToneMapOperator _toneMapOperator = ToneMapOperator.Reinhard;

    /// <summary>
    /// RD-02: when true, normal raster loads are decoded through Magick.NET and any embedded ICC
    /// profile is transformed to the active legacy monitor profile, or to sRGB when Windows
    /// Advanced Color is active/unavailable. Opt-in (default off) because it routes the fast WIC
    /// path through Magick; huge (memory-mapped) and tiled images are exempt.
    /// Volatile so background decode threads observe UI-thread toggles without a torn/stale read.
    /// </summary>
    public static bool ColorManagedDisplay
    {
        get => _colorManagedDisplay;
        set => _colorManagedDisplay = value;
    }

    public static ToneMapOperator HdrToneMapOperator
    {
        get => _toneMapOperator;
        set => _toneMapOperator = value;
    }

    /// <summary>The viewer's mapping for HDR pictures: its operator, and the view when that setting is on.</summary>
    internal static ToneMapChoice HdrToneMap => new(HdrToneMapOperator, ToneMapService.CurrentView);

    public static LoadResult Load(
        string path,
        int pageIndex = 0,
        bool archiveSpreadMode = false,
        bool archiveRightToLeft = false,
        string? archivePassword = null)
    {
        var result = LoadFile(path, pageIndex, archiveSpreadMode, archiveRightToLeft, archivePassword);
        if (OiioToolRuntime.ExrHoldNoteFor(path) is { } held)
            result = result with { DecoderUsed = $"{result.DecoderUsed} · {held}" };
        return SupportedImageFormats.IsCropWritableRaster(path)
            ? result with { FrameLayout = InPlaceImageFile.Inspect(path) }
            : result;
    }

    private static LoadResult LoadFile(
        string path,
        int pageIndex,
        bool archiveSpreadMode,
        bool archiveRightToLeft,
        string? archivePassword)
    {
        var fi = new FileInfo(path);
        if (!fi.Exists)
            throw new FileNotFoundException(Strings.Format(nameof(Strings.ImageLoaderFileMissingFormat), Path.GetFileName(path)), path);
        if (fi.Length == 0)
            throw new InvalidOperationException(Strings.Format(nameof(Strings.ImageLoaderFileEmptyFormat), Path.GetFileName(path)));

        if (BioFormatsBridge.IsBioFormatsExtension(fi.Extension))
        {
            // Opened from the OME-TIFF Bio-Formats writes; the microscope file itself is never edited.
            var converted = LoadFile(BioFormatsBridge.ConvertToOmeTiff(path), pageIndex, false, false, null);
            return converted with
            {
                DecoderUsed = Strings.Format(nameof(Strings.ImageLoaderBioFormatsFormat), converted.DecoderUsed),
                FrameLayout = FrameLayout.Single,
            };
        }

        if (OiioToolRuntime.IsActive && OiioToolRuntime.Handles(path))
        {
            // Opened from the TIFF oiiotool writes, one page per part; the source is never edited.
            var converted = LoadFile(OiioToolRuntime.ConvertForViewing(path), pageIndex, false, false, null);
            return converted with
            {
                DecoderUsed = Strings.Format(nameof(Strings.ImageLoaderOpenImageIoFormat), converted.DecoderUsed),
                FrameLayout = FrameLayout.Single,
            };
        }

        if (WasmDecodeSandbox.IsActive &&
            fi.Extension.Equals(".webp", StringComparison.OrdinalIgnoreCase) &&
            LoadWebpInSandbox(fi) is { } sandboxed)
        {
            return sandboxed;
        }

        var mismatch = DetectFormatMismatch(path);

        if (SupportedImageFormats.IsArchive(path))
            return WithMismatch(LoadArchivePreview(path, pageIndex, archiveSpreadMode, archiveRightToLeft, archivePassword), mismatch);

        if (SupportedImageFormats.RequiresGhostscript(path))
            return WithMismatch(LoadDocumentPreview(path, pageIndex), mismatch);

        if (WholeSlideService.Enabled && WholeSlideService.IsSlideExtension(Path.GetExtension(path)))
            return LoadWholeSlide(path) ?? throw new InvalidOperationException(
                Strings.Format(nameof(Strings.ImageLoaderWholeSlideFailedFormat), Path.GetFileName(path)));

        // Any one file of a DICOM whole-slide series opens the series. Other DICOM, and a series
        // OpenSlide turns away, stay with the picture decoder.
        if (WholeSlideService.IsDicomSlide(path) && LoadWholeSlide(path) is { } dicomSlide)
            return dicomSlide;

        ImagePreflightResult preflight;
        try
        {
            preflight = TileService.Preflight(path);
        }
        catch (DecodeHostRefusedException)
        {
            // Check the same bytes Windows will decode. Don't start the failed child again for
            // animation, color management or orientation, or let a failed WIC probe hide the refusal.
            if (WicJpegSecurityPolicy.ShouldBypassWic(path) || MagickSafeReader.IsSvg(fi.Extension))
                throw;

            var source = ReadStableFileBytes(path);
            if (ToneMapService.ShouldProbe(source, fi.Extension) ||
                ApngReader.IsAnimated(source) || ReadWebPLayout(source) == WebPLayout.Animated ||
                (fi.Extension.Equals(".avif", StringComparison.OrdinalIgnoreCase) && !IsAvifPicture(source)))
                throw;

            var prepared = PrepareForWindows(source, fi.Extension);
            using var stream = new MemoryStream(prepared, writable: false);
            if (TryReadWindowsHeader(stream) is not { } header)
                throw;

            ImageEventSource.Instance.RecordDecodeAttempt();
            if (TryLoadWindowsStill(prepared, fi.Name, fi.Extension, header) is not { } still)
            {
                ImageEventSource.Instance.RecordDecodeFailure();
                throw;
            }

            return WithMotionPhoto(WithMismatch(still, mismatch), path);
        }

        switch (preflight.Status)
        {
            case ImagePreflightStatus.Small:
                break;
            case ImagePreflightStatus.Large:
                return WithColorManagementNote(WithMismatch(LoadWholeSlide(path) ?? LoadTilePyramid(path, pageIndex), mismatch));
            // ImageMagick refuses edges past 32,768 pixels, which many slides have, so the Lab Pack
            // gets a TIFF the dimension check turned away for its size. One the decoder found damaged,
            // or that stopped it, never reaches the less isolated slide host (V140-354).
            case ImagePreflightStatus.Rejected when preflight.OverLimit && LoadWholeSlide(path) is { } slide:
                return WithMismatch(slide, mismatch);
            case ImagePreflightStatus.Rejected when preflight.DecoderStopped:
                throw new InvalidOperationException(Strings.Format(nameof(Strings.ImageLoaderDecodeFailedFormat), Path.GetFileName(path), preflight.Detail));
            case ImagePreflightStatus.Rejected:
                throw new InvalidOperationException(
                    Strings.Format(nameof(Strings.ImageLoaderDimensionsUnreadableFormat), Path.GetFileName(path)));
            case ImagePreflightStatus.Unknown:
                throw new IOException(
                    Strings.Format(nameof(Strings.ImageLoaderInspectionFailedFormat), Path.GetFileName(path)));
            default:
                throw new IOException(
                    Strings.Format(nameof(Strings.ImageLoaderClassificationFailedFormat), Path.GetFileName(path)));
        }

        if (PagedRasterExtensions.Contains(Path.GetExtension(path)))
        {
            var paged = TryLoadPagedRaster(path, pageIndex);
            if (paged is not null) return WithMismatch(paged, mismatch);
        }

        // V20-06: large files bypass the byte[] round-trip entirely. Animation probe is skipped
        // too — a 256 MB+ GIF is a pathological edge case and multi-frame decode needs random
        // access to frame offsets that MMF serves fine from a single view.
        if (fi.Length >= MemoryMapThreshold)
            return WithColorManagementNote(WithMotionPhoto(WithMismatch(LoadFromMemoryMapped(path), mismatch), path));

        // Load the file into memory first so we never hold a lock on the original (rename/delete must work).
        var bytes = ReadStableFileBytes(path);

        return WithMotionPhoto(WithMismatch(LoadRasterBytes(bytes, Path.GetFileName(path), Path.GetExtension(path)), mismatch), path);
    }

    private static FormatMismatchInfo? DetectFormatMismatch(string path)
    {
        var result = FormatSignatureDetector.DetectMismatch(path);
        if (result is null) return null;
        var (sig, ext) = result.Value;
        return new FormatMismatchInfo(sig.FormatName, ext, sig.SuggestedExtension);
    }

    private static LoadResult WithMismatch(LoadResult result, FormatMismatchInfo? mismatch)
        => mismatch is null ? result : result with { FormatMismatch = mismatch };

    // The tile and memory-mapped paths cannot run the embedded-ICC->sRGB transform; when color
    // management is on, note in the decoder string that it was not applied to this large image.
    // A whole slide is converted tile by tile in the decode host and says so itself.
    private static LoadResult WithColorManagementNote(LoadResult result)
        => ColorManagedDisplay && result.TilePyramid is not { IsWholeSlide: true }
            ? result with { DecoderUsed = Strings.Format(nameof(Strings.ImageLoaderColorManagementSkippedFormat), result.DecoderUsed) }
            : result;

    private static LoadResult WithMotionPhoto(LoadResult result, string path)
    {
        var info = MotionPhotoService.Detect(path);
        return info is null ? result : result with { MotionPhoto = info };
    }

    internal static LoadResult LoadRasterBytes(
        byte[] bytes,
        string displayName,
        string extension,
        WicJpegSecurityStatus? wicSecurityStatus = null)
    {
        bytes = PrepareForWindows(bytes, extension);

        // Animation probe first — only for formats that actually support it. If the file is a
        // multi-frame GIF / animated WebP / APNG / AVIF, return the full sequence so the canvas can play it.
        if (ShouldProbeForAnimation(bytes, extension))
        {
            // ImageMagick sees only the first frame of an APNG, so those are read here.
            if (ApngReader.IsAnimated(bytes))
            {
                var apng = TryLoadApng(bytes, out var unplayedApngFrames);
                if (apng is not null) return apng;
                if (unplayedApngFrames > 0)
                    return LoadStillRasterBytes(bytes, displayName, extension, wicSecurityStatus) with { UnplayedFrameCount = unplayedApngFrames };
            }

            var animated = TryLoadAnimated(bytes, out var unplayedFrameCount);
            if (animated is not null) return animated;
            if (unplayedFrameCount > 0)
                return LoadStillRasterBytes(bytes, displayName, extension, wicSecurityStatus) with { UnplayedFrameCount = unplayedFrameCount };
        }

        var still = LoadStillRasterBytes(bytes, displayName, extension, wicSecurityStatus);
        return still with { Drawing = ScalableDrawing.From(bytes, extension, still.PixelWidth) };
    }

    // Neither decoder reads a PNG's cICP label. Both read the equivalent ICC profile.
    private static byte[] PrepareForWindows(byte[] bytes, string extension)
        => extension.Equals(".png", StringComparison.OrdinalIgnoreCase)
            ? PngColorChunks.WithIccProfileForCicp(bytes)
            : bytes;

    internal static bool ShouldProbeForAnimation(ReadOnlySpan<byte> bytes, string extension)
        => AnimatedExtensions.Contains(extension) &&
           !IsAvifPicture(bytes) &&
           ReadWebPLayout(bytes) is not (WebPLayout.Still or WebPLayout.StillWithExif);

    private enum WebPLayout
    {
        NotWebP,
        Still,
        StillWithExif,
        Animated
    }

    // A WebP's first chunk says whether it's a still picture: VP8 (lossy) and VP8L (lossless) always
    // are, and VP8X carries an animation flag. A still one goes to the Windows decoder, which Windows
    // Update patches, before the libwebp inside ImageMagick parses it.
    private static WebPLayout ReadWebPLayout(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 16 || !bytes[..4].SequenceEqual("RIFF"u8) || !bytes[8..12].SequenceEqual("WEBP"u8))
            return WebPLayout.NotWebP;

        var chunk = bytes[12..16];
        if (chunk.SequenceEqual("VP8 "u8) || chunk.SequenceEqual("VP8L"u8))
            return WebPLayout.Still;
        if (!chunk.SequenceEqual("VP8X"u8) || bytes.Length < 21)
            return WebPLayout.NotWebP;

        const byte animationFlag = 0x02, exifFlag = 0x08;
        var flags = bytes[20];
        if ((flags & animationFlag) != 0)
            return WebPLayout.Animated;
        return (flags & exifFlag) != 0 ? WebPLayout.StillWithExif : WebPLayout.Still;
    }

    private static WebPLayout PeekWebPLayout(Stream stream)
    {
        if (!stream.CanSeek)
            return WebPLayout.NotWebP;

        Span<byte> head = stackalloc byte[21];
        var start = stream.Position;
        var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        stream.Position = start;
        return ReadWebPLayout(head[..read]);
    }

    // The first brand of an AVIF says whether it's a picture or a sequence, so a picture isn't
    // read twice. It can still bring a sequence along, but the picture is what it's meant to show.
    private static bool IsAvifPicture(ReadOnlySpan<byte> bytes)
        => bytes.Length >= 12 && bytes[4..12].SequenceEqual("ftypavif"u8);

    private static LoadResult LoadStillRasterBytes(
        byte[] bytes,
        string displayName,
        string extension,
        WicJpegSecurityStatus? wicSecurityStatus)
    {
        if (ToneMapService.ShouldProbe(bytes, extension))
        {
            var toneMapped = TryLoadToneMapped(bytes, displayName, extension);
            if (toneMapped is not null) return toneMapped;
        }

        // RD-02: color-managed decode (opt-in). Falls through to the normal WIC/Magick path if it
        // fails so a decode error never costs the image.
        if (ColorManagedDisplay)
        {
            var managed = TryLoadColorManaged(bytes, displayName, extension);
            if (managed is not null) return managed;
        }

        var evtSrc = ImageEventSource.Instance;
        evtSrc.RecordDecodeAttempt();
        var bypassWicJpeg = WicJpegSecurityPolicy.ShouldBypassWic(extension, wicSecurityStatus);
        if (!bypassWicJpeg && TryLoadWindowsStill(bytes, displayName, extension) is { } still)
            return still;

        var sw = Stopwatch.StartNew();
        evtSrc.DecodeStarted(
            displayName,
            bypassWicJpeg ? Strings.ImageLoaderWicSecurityFallback : "Magick.NET");
        try
        {
            var decoded = ViewDecoder.Run(ViewRequest(ViewDecodeMode.Still, extension) with { Bytes = bytes });
            var toneMapped = decoded.ToneMapped;
            var wb = ToBitmap(decoded.Frames[0], decoded);

            sw.Stop();
            evtSrc.RecordMagickFallbackDecode();
            evtSrc.RecordDecodeDuration(sw.Elapsed.TotalMilliseconds);
            var decoder = WithToneMapStatus("Magick.NET", toneMapped, extension);
            if (bypassWicJpeg)
                decoder += Strings.ImageLoaderWicDisabled;
            evtSrc.DecodeCompleted(displayName, decoder, (long)sw.Elapsed.TotalMilliseconds);
            return new LoadResult(
                wb,
                wb.PixelWidth,
                wb.PixelHeight,
                decoder,
                WicJpegSecurityFallback: bypassWicJpeg)
            { ToneMapping = ToneMappingOf(toneMapped, extension) };
        }
        catch (Exception ex)
        {
            sw.Stop();
            evtSrc.RecordDecodeFailure();
            evtSrc.DecodeFailed(displayName, ReasonOf(ex));
            throw new InvalidOperationException(Strings.Format(nameof(Strings.ImageLoaderDecodeFailedFormat), displayName, ReasonOf(ex)), ex);
        }
    }

    private static LoadResult? TryLoadWindowsStill(byte[] bytes, string displayName, string extension, PictureHeader? header = null)
    {
        var events = ImageEventSource.Instance;
        var sw = Stopwatch.StartNew();
        events.DecodeStarted(displayName, "WIC");
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            if (DecodeWithWic(stream, extension, bytes: bytes, windowsHeader: header) is not { } bmp)
                return null;

            sw.Stop();
            events.RecordWicDecode();
            events.RecordDecodeDuration(sw.Elapsed.TotalMilliseconds);
            events.DecodeCompleted(displayName, "WIC", (long)sw.Elapsed.TotalMilliseconds);
            return new LoadResult(bmp, bmp.PixelWidth, bmp.PixelHeight, "WIC");
        }
        catch (Exception ex) when (ex is NotSupportedException or COMException or FileFormatException or
                                   InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private static LoadResult? TryLoadToneMapped(byte[] bytes, string displayName, string extension)
    {
        var evtSrc = ImageEventSource.Instance;
        evtSrc.RecordDecodeAttempt();
        var sw = Stopwatch.StartNew();
        evtSrc.DecodeStarted(displayName, Strings.ImageLoaderMagickHdri);
        try
        {
            var decoded = ViewDecoder.Run(ViewRequest(ViewDecodeMode.ToneMappedStill, extension, ColorManagedDisplay) with { Bytes = bytes });
            if (decoded.Frames.Count == 0)
                return null;

            var colorTarget = decoded.ColorTarget;
            var wb = ToBitmap(decoded.Frames[0], decoded);
            sw.Stop();
            evtSrc.RecordMagickFallbackDecode();
            evtSrc.RecordDecodeDuration(sw.Elapsed.TotalMilliseconds);
            var decoder = WithToneMapStatus(WithColorManagementStatus("Magick.NET", colorTarget), true, extension);
            evtSrc.DecodeCompleted(displayName, decoder, (long)sw.Elapsed.TotalMilliseconds);
            return new LoadResult(wb, wb.PixelWidth, wb.PixelHeight, decoder) { ToneMapping = ToneMappingOf(true, extension) };
        }
        catch (Exception ex) when (ex is MagickException or DecodeHostException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private static string WithToneMapStatus(string decoder, bool toneMapped, string extension)
    {
        if (!toneMapped)
            return decoder;

        // Whether that made it color managed is a chip of its own, from ToneMappingOf.
        return ToneMappingOf(true, extension) == ToneMapping.View && ToneMapService.ViewTransform is { } view
            ? Strings.Format(nameof(Strings.MainToneMapViewStatusFormat), decoder, view.View)
            : Strings.Format(nameof(Strings.MainToneMapCurveStatusFormat), decoder, HdrToneMapOperator);
    }

    private static ToneMapping ToneMappingOf(bool toneMapped, string extension)
        => !toneMapped ? ToneMapping.None
            : ToneMapService.UsesViewTransform(extension) ? ToneMapping.View
            : ToneMapping.Curve;

    private static LoadResult LoadArchivePreview(
        string path,
        int requestedPageIndex,
        bool spreadMode,
        bool rightToLeft,
        string? password = null)
    {
        if (spreadMode)
            return LoadArchiveSpreadPreview(path, requestedPageIndex, rightToLeft, password);

        var page = ArchiveBookService.LoadPage(path, requestedPageIndex, password);
        var loaded = LoadArchivePage(page.Bytes, page.EntryName);
        var pageDescription = page.IsCover
            ? Strings.Format(nameof(Strings.ImageLoaderArchiveCoverFormat), page.PageIndex + 1, page.PageCount)
            : Strings.Format(nameof(Strings.ImageLoaderArchivePageFormat), page.PageIndex + 1, page.PageCount);
        return loaded with
        {
            DecoderUsed = $"{loaded.DecoderUsed} ({pageDescription})",
            Pages = new PageSequence(page.PageIndex, page.PageCount, Strings.MainPageLabel)
        };
    }

    /// <summary>
    /// Archives are preloaded while someone looks at the file next to them, and document entries
    /// aren't listed as pages, so a document posing as a page picture is refused.
    /// </summary>
    private static LoadResult LoadArchivePage(byte[] bytes, string entryName)
        => BackgroundDecodePolicy.GetDocumentType(bytes) is { } type
            ? throw new NotSupportedException(Strings.Format(nameof(Strings.ImageLoaderArchivePageNotPictureFormat), entryName, type))
            : LoadRasterBytes(bytes, entryName, Path.GetExtension(entryName));

    private static LoadResult LoadArchiveSpreadPreview(
        string path,
        int requestedPageIndex,
        bool rightToLeft,
        string? password = null)
    {
        var spread = ArchiveBookService.LoadSpread(path, requestedPageIndex, password);
        if (spread.Pages.Count == 0)
            throw new InvalidOperationException(Strings.ImageLoaderArchiveSpreadEmpty);

        var loadedPages = spread.Pages
            .Select(page => new
            {
                Page = page,
                Loaded = LoadArchivePage(page.Bytes, page.EntryName)
            })
            .ToList();

        if (loadedPages.Count == 1)
        {
            var page = loadedPages[0].Page;
            var loaded = loadedPages[0].Loaded;
            var pageDescription = page.IsCover
                ? Strings.Format(nameof(Strings.ImageLoaderArchiveCoverFormat), page.PageIndex + 1, page.PageCount)
                : Strings.Format(nameof(Strings.ImageLoaderArchivePageFormat), page.PageIndex + 1, page.PageCount);

            return loaded with
            {
                DecoderUsed = $"{loaded.DecoderUsed} ({pageDescription})",
                Pages = new PageSequence(page.PageIndex, page.PageCount, Strings.MainPageLabel)
            };
        }

        var bitmaps = loadedPages
            .Select(item => item.Loaded.Image as BitmapSource
                ?? throw new InvalidOperationException(Strings.Format(nameof(Strings.ImageLoaderArchiveBitmapFailedFormat), item.Page.EntryName)))
            .ToList();
        var spreadImage = ComposeArchiveSpread(bitmaps, rightToLeft);
        var start = spread.PageIndex + 1;
        var end = Math.Min(spread.PageIndex + spread.PageSpan, spread.PageCount);
        var decoder = loadedPages[0].Loaded.DecoderUsed;

        return new LoadResult(
            spreadImage,
            spreadImage.PixelWidth,
            spreadImage.PixelHeight,
            Strings.Format(nameof(Strings.ImageLoaderArchiveSpreadFormat), decoder, start, end, spread.PageCount),
            Pages: new PageSequence(spread.PageIndex, spread.PageCount, Strings.ImageLoaderPages, spread.PageSpan));
    }

    private static BitmapSource ComposeArchiveSpread(IReadOnlyList<BitmapSource> pages, bool rightToLeft)
    {
        var ordered = rightToLeft ? pages.Reverse().ToList() : pages.ToList();
        var height = ordered.Max(page => page.PixelHeight);
        var widths = ordered
            .Select(page => page.PixelHeight == height
                ? page.PixelWidth
                : (int)Math.Round(page.PixelWidth * (height / (double)Math.Max(1, page.PixelHeight))))
            .ToList();
        // Sum as long: a wide multi-page spread (high-DPI scans normalized to a tall page's height)
        // can exceed int.MaxValue, and an unchecked int Sum() wraps to a negative width that
        // RenderTargetBitmap rejects with an opaque error. Validate against the same dimension policy
        // every other decode path uses, and fail with the shared "too large" message.
        var widthLong = widths.Aggregate(0L, (acc, w) => acc + w);
        if (!MagickSecurityPolicy.IsRenderableDimensions(widthLong, height))
            throw new InvalidOperationException(Strings.ImageLoaderArchiveSpreadTooLarge);
        var width = (int)widthLong;

        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            var x = 0.0;
            for (var i = 0; i < ordered.Count; i++)
            {
                var page = ordered[i];
                var renderedWidth = widths[i];
                drawing.DrawImage(page, new Rect(x, 0, renderedWidth, height));
                x += renderedWidth;
            }
        }

        var spread = new RenderTargetBitmap(width, height, ordered[0].DpiX, ordered[0].DpiY, PixelFormats.Pbgra32);
        spread.Render(visual);
        spread.Freeze();
        return spread;
    }

    /// <summary>
    /// Renders the first page/artboard of a PostScript-family file through Magick.NET with the
    /// configured Ghostscript runtime. This path deliberately reads from the file instead of a
    /// byte[] so large PDFs/AI files do not hit the LOH before rasterization.
    /// </summary>
    private static LoadResult LoadDocumentPreview(string path, int requestedPageIndex)
    {
        var runtime = CodecRuntime.Status;
        var ext = Path.GetExtension(path).ToUpperInvariant();
        if (!runtime.GhostscriptAvailable || !MagickSecurityPolicy.DocumentDelegatesEnabled)
        {
            throw new GhostscriptRequiredException(ext);
        }

        try
        {
            var decoded = ViewDecoder.Run(ViewRequest(ViewDecodeMode.Document, Path.GetExtension(path)) with { Path = path, PageIndex = requestedPageIndex });
            var pageCount = decoded.PageCount;
            var pageIndex = decoded.PageIndex;
            var wb = ToBitmap(decoded.Frames[0]);
            var pageSuffix = pageCount > 1 ? Strings.Format(nameof(Strings.ImageLoaderPageSuffixFormat), pageIndex + 1, pageCount) : "";
            return new LoadResult(
                wb,
                wb.PixelWidth,
                wb.PixelHeight,
                Strings.Format(nameof(Strings.ImageLoaderDocumentPreviewFormat),
                    SupportedImageFormats.FormatFamily(path),
                    Strings.Format(nameof(Strings.ImageLoaderDocumentDpiFormat), DocumentPreviewDpi),
                    pageSuffix),
                Pages: pageCount > 1 ? new PageSequence(pageIndex, pageCount, Strings.MainPageLabel) : null)
            {
                Drawing = ScalableDrawing.FromDocumentPage(path, pageIndex, wb.PixelWidth, wb.PixelHeight),
            };
        }
        catch (Exception ex) when (ex is MagickException or DecodeHostException)
        {
            throw new InvalidOperationException(
                Strings.Format(nameof(Strings.ImageLoaderGhostscriptFailedFormat), Path.GetFileName(path), ReasonOf(ex)), ex);
        }
    }

    /// <summary>One page of a PDF, PostScript, EPS or AI file at <paramref name="dpi"/>, for a redraw at a zoom.</summary>
    internal static BitmapSource DrawDocumentPage(string path, int pageIndex, double dpi)
    {
        var decoded = ViewDecoder.Run(ViewRequest(ViewDecodeMode.Document, Path.GetExtension(path)) with
        {
            Path = path,
            PageIndex = pageIndex,
            DocumentDpi = Math.Clamp(dpi, 1, ViewDecoder.MaxDocumentDpi),
        });
        return ToBitmap(decoded.Frames[0]);
    }

    private static byte[] ReadStableFileBytes(string path)
    {
        var fileName = Path.GetFileName(path);
        Exception? lastError = null;

        for (var attempt = 1; attempt <= StableReadRetryCount; attempt++)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var length = fs.Length;

                if (length <= 0)
                    throw new InvalidOperationException(Strings.Format(nameof(Strings.ImageLoaderFileEmptyFormat), fileName));

                if (length >= MemoryMapThreshold || length > int.MaxValue)
                    throw new IOException(Strings.ImageLoaderFileSizeChanged);

                var bytes = new byte[(int)length];
                fs.ReadExactly(bytes);

                if (fs.Length == length)
                    return bytes;

                lastError = new IOException(Strings.ImageLoaderFileSizeChanged);
            }
            catch (IOException ex)
            {
                lastError = ex;
            }

            if (attempt < StableReadRetryCount)
                Thread.Sleep(StableReadRetryDelayMs);
        }

        throw new InvalidOperationException(Strings.Format(nameof(Strings.ImageLoaderFileChangingFormat), fileName), lastError);
    }

    private static LoadResult? TryLoadPagedRaster(string path, int requestedPageIndex)
    {
        try
        {
            var decoded = ViewDecoder.Run(ViewRequest(ViewDecodeMode.Page, Path.GetExtension(path), ColorManagedDisplay) with { Path = path, PageIndex = requestedPageIndex });
            if (decoded.Frames.Count == 0) return null;

            var pageCount = decoded.PageCount;
            var pageIndex = decoded.PageIndex;
            var toneMapped = decoded.ToneMapped;
            var colorTarget = decoded.ColorTarget;
            var wb = ToBitmap(decoded.Frames[0], decoded);
            var label = PageLabelFor(path);
            return new LoadResult(
                wb,
                wb.PixelWidth,
                wb.PixelHeight,
                WithToneMapStatus(
                    WithColorManagementStatus(
                        Strings.Format(nameof(Strings.ImageLoaderPagedRasterFormat),
                            SupportedImageFormats.FormatFamily(path),
                            label.ToLowerInvariant(),
                            pageIndex + 1,
                            pageCount),
                        colorTarget),
                    toneMapped,
                    Path.GetExtension(path)),
                Pages: new PageSequence(pageIndex, pageCount, label))
            { ToneMapping = ToneMappingOf(toneMapped, Path.GetExtension(path)) };
        }
        catch (Exception ex) when (ex is MagickException or DecodeHostException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // The OpenSlide Lab Pack: null unless the setting is on, the bundle is staged and OpenSlide
    // recognizes the file, so with the setting off a large picture opens exactly as before.
    /// <summary>A still WebP decoded by the WebAssembly libwebp; null for an animation, which takes the normal path.</summary>
    private static LoadResult? LoadWebpInSandbox(FileInfo file)
    {
        WasmDecodedImage? decoded;
        try
        {
            decoded = WasmDecodeSandbox.TryDecode(File.ReadAllBytes(file.FullName));
        }
        catch (Exception ex) when (ex is Wasmtime.WasmtimeException or InvalidDataException or OverflowException)
        {
            throw new InvalidOperationException(Localization.Strings.Format(nameof(Localization.Strings.WasmSandboxFailedFormat), file.Name, ex.Message), ex);
        }

        if (decoded is null)
            return null;

        var bitmap = BitmapSource.Create(decoded.Width, decoded.Height, 96, 96, PixelFormats.Bgra32, null, decoded.Bgra, decoded.Width * 4);
        bitmap.Freeze();
        return new LoadResult(bitmap, decoded.Width, decoded.Height, Strings.ImageLoaderWebpSandbox);
    }

    private static LoadResult? LoadWholeSlide(string path)
        => WholeSlideService.TryOpen(path) is { } slide
            ? new LoadResult(TilePlaceholder, slide.Pyramid.SourceWidth, slide.Pyramid.SourceHeight, slide.DecoderUsed, TilePyramid: slide.Pyramid)
            : null;

    internal static LoadResult LoadTilePyramid(string path, int requestedPageIndex)
    {
        var pageCount = PagedRasterExtensions.Contains(Path.GetExtension(path))
            ? CountImageFrames(path)
            : 1;
        var pageIndex = ClampPageIndex(requestedPageIndex, pageCount);
        TilePyramidInfo pyramid;
        try
        {
            pyramid = TileService.BuildPyramid(path, pageIndex: pageIndex);
        }
        catch (DecodeHostException ex)
        {
            // V140-139: the child cutting the tiles stopped (it crashed, or a bad file took it down).
            // The picture still shows at fit size, so the user isn't left with nothing.
            Log.For<DecodeHostPool>().LogWarning(ex, "tile-pyramid: the decoder stopped while cutting {Path}, so its preview is shown", path);
            var preview = (BitmapSource)LoadPreviewImage(path, FallbackPreviewEdge);
            return new LoadResult(
                preview,
                preview.PixelWidth,
                preview.PixelHeight,
                Strings.ImageLoaderTilePreview,
                IsPreview: true)
            { FallbackNote = Strings.Get(nameof(Strings.MainTilePyramidStopped)) };
        }

        var pageSuffix = pageCount > 1 ? Strings.Format(nameof(Strings.ImageLoaderPageSuffixFormat), pageIndex + 1, pageCount) : "";

        return new LoadResult(
            TilePlaceholder,
            pyramid.SourceWidth,
            pyramid.SourceHeight,
            WithToneMapStatus(
                Strings.Format(nameof(Strings.ImageLoaderTilePyramidFormat),
                    Strings.FormatPlural("ImageLoaderTileCountFormat", pyramid.TotalTiles), pageSuffix),
                pyramid.ToneMappedToSdr, Path.GetExtension(path)),
            Pages: pageCount > 1 ? new PageSequence(pageIndex, pageCount, PageLabelFor(path)) : null,
            TilePyramid: pyramid)
        { ToneMapping = ToneMappingOf(pyramid.ToneMappedToSdr, Path.GetExtension(path)) };
    }

    // The size a picture is shown at when its tile build stops part way.
    private const int FallbackPreviewEdge = 4096;

    private static int CountImageFrames(string path)
    {
        try
        {
            return ViewDecoder.CountFrames(path);
        }
        catch
        {
            return 1;
        }
    }

    private static int ClampPageIndex(int requestedPageIndex, int pageCount)
        => ViewDecoder.ClampPageIndex(requestedPageIndex, pageCount);

    private static string PageLabelFor(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Equals(".ico", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".cur", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".dcx", StringComparison.OrdinalIgnoreCase)
            ? Strings.ImageLoaderFrame
            : Strings.MainPageLabel;
    }

    /// <summary>
    /// Decode path for files above <see cref="MemoryMapThreshold"/>. Opens a read-only mapping
    /// and gives each decoder its own view stream — WIC first, Magick.NET on failure. We do not
    /// attempt animated decode here because the formats that actually use MMF in practice
    /// (huge PSDs, 400 MP RAWs, multi-page TIFFs) are always single-sequence.
    /// </summary>
    private static LoadResult LoadFromMemoryMapped(string path)
    {
        MemoryMappedFile mmf;
        try
        {
            // FileShare.Read mirrors the byte[] path's share mode so an Explorer-initiated rename
            // of the current file doesn't block because we happen to still have it mapped.
            var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            try
            {
                mmf = MemoryMappedFile.CreateFromFile(
                    fs,
                    mapName: null,
                    capacity: 0,
                    access: MemoryMappedFileAccess.Read,
                    inheritability: System.IO.HandleInheritability.None,
                    leaveOpen: false);
            }
            catch
            {
                fs.Dispose();
                throw;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new InvalidOperationException(Strings.Format(nameof(Strings.ImageLoaderMapFailedFormat), Path.GetFileName(path), ex.Message), ex);
        }

        var evtSrc = ImageEventSource.Instance;
        var displayName = Path.GetFileName(path);
        evtSrc.RecordDecodeAttempt();
        var sw = Stopwatch.StartNew();
        var bypassWicJpeg = WicJpegSecurityPolicy.ShouldBypassWic(path);
        if (!bypassWicJpeg)
            evtSrc.DecodeStarted(displayName, Strings.ImageLoaderWicMapped);

        try
        {
            // Primary: WIC via BitmapImage. HDR candidates skip WIC because its SDR surface can
            // quantize extended samples before the HDRI tonemap sees them, unless an HEIF or AVIF
            // declares 8 bits.
            if (!bypassWicJpeg && ToneMapService.AllowsWindowsCodecFirst(ReadMappedHeader(mmf), Path.GetExtension(path)))
            {
                try
                {
                    using var view = mmf.CreateViewStream(0, 0, MemoryMappedFileAccess.Read);
                    if (DecodeWithWic(view, Path.GetExtension(path), path: path) is { } bmp)
                    {
                        sw.Stop();
                        evtSrc.RecordWicDecode();
                        evtSrc.RecordDecodeDuration(sw.Elapsed.TotalMilliseconds);
                        evtSrc.DecodeCompleted(displayName, Strings.ImageLoaderWicMapped, (long)sw.Elapsed.TotalMilliseconds);
                        return new LoadResult(bmp, bmp.PixelWidth, bmp.PixelHeight, Strings.ImageLoaderWicMapped);
                    }
                }
                catch (Exception ex) when (
                    ex is NotSupportedException or
                          System.Runtime.InteropServices.COMException or
                          FileFormatException or
                          InvalidOperationException or
                          ArgumentException)
                {
                    // Fall through to Magick.NET.
                }
            }

            // Fallback: Magick.NET reads the mapping directly.
            sw.Restart();
            evtSrc.DecodeStarted(
                displayName,
                bypassWicJpeg
                    ? Strings.ImageLoaderMappedWicSecurityFallback
                    : Strings.ImageLoaderMagickMapped);
            try
            {
                // Too big to send, so the decoder reads the file itself.
                var decoded = ViewDecoder.Run(ViewRequest(ViewDecodeMode.Still, Path.GetExtension(path)) with { Path = path });
                var toneMapped = decoded.ToneMapped;
                var wb = ToBitmap(decoded.Frames[0], decoded);

                sw.Stop();
                evtSrc.RecordMagickFallbackDecode();
                evtSrc.RecordDecodeDuration(sw.Elapsed.TotalMilliseconds);
                var decoder = WithToneMapStatus(Strings.ImageLoaderMagickMapped, toneMapped, Path.GetExtension(path));
                if (bypassWicJpeg)
                    decoder += Strings.ImageLoaderWicDisabled;
                evtSrc.DecodeCompleted(displayName, decoder, (long)sw.Elapsed.TotalMilliseconds);
                return new LoadResult(
                    wb,
                    wb.PixelWidth,
                    wb.PixelHeight,
                    decoder,
                    WicJpegSecurityFallback: bypassWicJpeg)
                { ToneMapping = ToneMappingOf(toneMapped, Path.GetExtension(path)) };
            }
            catch (Exception ex)
            {
                sw.Stop();
                evtSrc.RecordDecodeFailure();
                evtSrc.DecodeFailed(displayName, ReasonOf(ex));
                throw new InvalidOperationException(Strings.Format(nameof(Strings.ImageLoaderDecodeFailedFormat), displayName, ReasonOf(ex)), ex);
            }
        }
        finally
        {
            mmf.Dispose();
        }
    }

    // HEIF and AVIF keep their configuration boxes near the start of the file.
    private static byte[] ReadMappedHeader(MemoryMappedFile mmf)
    {
        using var view = mmf.CreateViewStream(0, 0, MemoryMappedFileAccess.Read);
        var header = new byte[(int)Math.Min(view.Length, 1024 * 1024)];
        var read = view.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        return read == header.Length ? header : header[..read];
    }

    private static TimeSpan ClampFrameDelay(long milliseconds)
        => TimeSpan.FromMilliseconds(milliseconds < 20 ? 100 : Math.Min(milliseconds, 60_000));

    /// <summary>
    /// Plays an animated PNG. Each frame goes through the ordinary PNG decoder and
    /// <see cref="ApngReader"/> lays it on the canvas. Null when the file isn't a playable APNG;
    /// <paramref name="unplayedFrameCount"/> is set when its frames don't fit in memory.
    /// </summary>
    private static LoadResult? TryLoadApng(byte[] bytes, out int unplayedFrameCount)
    {
        unplayedFrameCount = 0;
        try
        {
            var decoded = ViewDecoder.Run(ViewRequest(ViewDecodeMode.Apng, ".png", ColorManagedDisplay) with { Bytes = bytes });
            unplayedFrameCount = decoded.UnplayedFrameCount;
            if (decoded.Frames.Count == 0)
                return null;

            var frames = decoded.Frames.Select(frame => (BitmapSource)ToBitmap(frame)).ToList();
            var delays = decoded.Frames.Select(frame => ClampFrameDelay(frame.DelayMs)).ToList();
            return new LoadResult(
                frames[0],
                frames[0].PixelWidth,
                frames[0].PixelHeight,
                WithColorManagementStatus(Strings.FormatPlural("ImageLoaderApngFormat", frames.Count), decoded.ColorTarget),
                new AnimationSequence(frames, delays, decoded.LoopCount));
        }
        catch (Exception ex) when (ex is MagickException or DecodeHostException or InvalidDataException or InvalidOperationException or ArgumentException or OverflowException)
        {
            return null;
        }
    }

    /// <summary>
    /// Attempts to decode a multi-frame animation from <paramref name="bytes"/> using
    /// <see cref="MagickImageCollection"/>. Returns null on any failure or when the collection
    /// has fewer than two frames (so plain single-frame GIFs/PNGs take the fast WIC path).
    /// <paramref name="unplayedFrameCount"/> is set when the frames are there but don't fit in memory.
    /// </summary>
    private static LoadResult? TryLoadAnimated(byte[] bytes, out int unplayedFrameCount)
    {
        unplayedFrameCount = 0;
        try
        {
            var decoded = ViewDecoder.Run(ViewRequest(ViewDecodeMode.Animation, "", ColorManagedDisplay) with { Bytes = bytes });
            unplayedFrameCount = decoded.UnplayedFrameCount;
            if (decoded.Frames.Count < 2) return null;

            // Browsers clamp anything under 20 ms up to 100 ms to stop "0-delay" GIFs from pinning
            // a CPU core; playback matches that rather than running faster than a browser.
            var frames = decoded.Frames.Select(frame => (BitmapSource)ToBitmap(frame)).ToList();
            var delays = decoded.Frames.Select(frame => ClampFrameDelay(frame.DelayMs)).ToList();
            return new LoadResult(
                frames[0],
                frames[0].PixelWidth,
                frames[0].PixelHeight,
                WithColorManagementStatus(Strings.FormatPlural("ImageLoaderAnimatedFormat", frames.Count), decoded.ColorTarget),
                new AnimationSequence(frames, delays, decoded.LoopCount));
        }
        // Missing codec / unknown format / corrupt header — fall back to the regular single-image path.
        catch (Exception ex) when (ex is MagickException or DecodeHostException or InvalidOperationException or IOException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Copies a Magick.NET <see cref="IMagickImage{QuantumType}"/> into a frozen
    /// <see cref="WriteableBitmap"/> in BGRA32. Shared by the static fallback path and the
    /// animated-frame decoder.
    /// </summary>
    private static LoadResult? TryLoadColorManaged(byte[] bytes, string displayName, string extension)
    {
        var evtSrc = ImageEventSource.Instance;
        evtSrc.RecordDecodeAttempt();
        var sw = Stopwatch.StartNew();
        evtSrc.DecodeStarted(displayName, Strings.ImageLoaderMagickColorManaged);
        try
        {
            var decoded = ViewDecoder.Run(ViewRequest(ViewDecodeMode.Still, extension, colorManaged: true) with { Bytes = bytes });
            var toneMapped = decoded.ToneMapped;
            var colorTarget = decoded.ColorTarget;
            var wb = ToBitmap(decoded.Frames[0], decoded);

            sw.Stop();
            evtSrc.RecordMagickFallbackDecode();
            evtSrc.RecordDecodeDuration(sw.Elapsed.TotalMilliseconds);
            var decoder = WithToneMapStatus(WithColorManagementStatus("Magick.NET", colorTarget), toneMapped, extension);
            evtSrc.DecodeCompleted(displayName, decoder, (long)sw.Elapsed.TotalMilliseconds);
            return new LoadResult(wb, wb.PixelWidth, wb.PixelHeight, decoder) { ToneMapping = ToneMappingOf(toneMapped, extension) };
        }
        catch (Exception ex) when (
            ex is MagickException or
                  DecodeHostException or
                  NotSupportedException or
                  InvalidOperationException or
                  ArgumentException)
        {
            // Non-fatal: fall back to the normal decode path.
            return null;
        }
    }

    /// <summary>
    /// Transforms the image's embedded ICC profile to sRGB in place. Returns true if the image
    /// carried an embedded profile (was honored); false for untagged images (already assumed sRGB).
    /// </summary>
    internal static bool TransformToSrgbIfProfiled(IMagickImage<float> image)
    {
        if (image.GetColorProfile() is null)
            return false;

        // The first argument is only used when no profile is embedded (not our case here); the
        // embedded profile is the real source, sRGB the target. Identity for sRGB-tagged images.
        image.TransformColorSpace(ColorProfiles.SRGB, ColorProfiles.SRGB);
        return true;
    }

    /// <summary>
    /// Transforms the image to the effective display destination. Legacy SDR monitors use their
    /// validated ICC profile; Advanced Color and uncertain display states use sRGB so Windows can
    /// perform (or safely assume) the desktop conversion. An untagged image is read as sRGB, the
    /// web convention, so on a profiled monitor it still gets the sRGB-to-monitor step. Returns the
    /// label the decoder status shows, which says when the image was untagged and when a
    /// wide-gamut source had to be clipped to sRGB.
    /// </summary>
    internal static string TransformForDisplayIfProfiled(
        IMagickImage<float> image,
        DisplayColorState? display = null)
    {
        display ??= DisplayColorService.Current;
        return TransformForDisplay(image, MonitorProfileOf(display), display.DestinationLabel);
    }

    /// <summary>
    /// <see cref="TransformForDisplayIfProfiled"/> with the display already worked out, which is how
    /// the decode host gets it: the legacy monitor profile, or null for sRGB, and its label.
    /// </summary>
    internal static string TransformForDisplay(IMagickImage<float> image, byte[]? monitorProfile, string destinationLabel)
    {
        var embedded = image.GetColorProfile();
        if (embedded is null)
        {
            if (HasCameraAdobeRgbHint(image))
            {
                // A camera in its Adobe RGB mode often leaves the profile out and says so in
                // EXIF instead. Read as sRGB, those photos look pale.
                image.TransformColorSpace(ColorProfiles.AdobeRGB1998, monitorProfile is null ? ColorProfiles.SRGB : new ColorProfile(monitorProfile));
                return monitorProfile is null
                    ? Strings.ImageLoaderSrgbCameraAdobe
                    : Strings.Format(nameof(Strings.ImageLoaderDisplayCameraAdobeFormat), destinationLabel);
            }

            if (monitorProfile is null)
                return Strings.ImageLoaderUntaggedSrgb;

            // The first profile stands in for the missing embedded one.
            image.TransformColorSpace(ColorProfiles.SRGB, new ColorProfile(monitorProfile));
            return Strings.Format(nameof(Strings.ImageLoaderUntaggedDisplayFormat), destinationLabel);
        }

        if (monitorProfile is not null)
        {
            image.TransformColorSpace(ColorProfiles.SRGB, new ColorProfile(monitorProfile));
            return destinationLabel;
        }

        image.TransformColorSpace(ColorProfiles.SRGB, ColorProfiles.SRGB);
        return IsWideGamut(embedded) ? Strings.ImageLoaderWideColorsClipped : "sRGB";
    }

    /// <summary>
    /// For a thumbnail: converts an untagged photo the camera marked as Adobe RGB to sRGB, the way
    /// the viewer shows it. Anything else is left as it is.
    /// </summary>
    internal static void ConvertCameraAdobeRgbToSrgb(IMagickImage<float> image)
    {
        if (image.GetColorProfile() is null && HasCameraAdobeRgbHint(image))
            image.TransformColorSpace(ColorProfiles.AdobeRGB1998, ColorProfiles.SRGB);
    }

    // The raw profile bytes, so the hint is read before anything parses (and rewrites) them.
    private static bool HasCameraAdobeRgbHint(IMagickImage<float> image)
        => EditedMetadata.HasAdobeRgbHint(image.GetProfile("exif")?.ToByteArray());

    /// <summary>
    /// True for the common profiles whose gamut reaches past sRGB (Display P3, Adobe RGB, ProPhoto,
    /// BT.2020 and the like), judged from the profile's description.
    /// </summary>
    internal static bool IsWideGamut(IColorProfile profile)
        => !string.IsNullOrWhiteSpace(profile.Description) &&
           WideGamutDescription.IsMatch(profile.Description);

    private static readonly System.Text.RegularExpressions.Regex WideGamutDescription = new(
        @"\bP3\b|adobe\s*rgb|prophoto|romm|2020|2100|wide\s*gamut|eci\s*rgb",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static string WithColorManagementStatus(string decoder, string? target)
        => target is null ? decoder : Strings.Format(nameof(Strings.ImageLoaderColorManagedFormat), decoder, target);

    private static byte[]? MonitorProfileOf(DisplayColorState display)
        => display.UseLegacyMonitorProfile && display.ProfileData is { Length: > 0 } ? display.ProfileData : null;

    /// <summary>V140-131: the profile shown pixels are in, for a soft proof: the monitor's when color management targets it, else null for sRGB.</summary>
    internal static byte[]? DisplayProfileForProof()
        => ColorManagedDisplay ? MonitorProfileOf(DisplayColorService.Current) : null;

    /// <summary>A view read with the viewer's tone map operator and, when colour managed, its display.</summary>
    private static ViewDecodeRequest ViewRequest(ViewDecodeMode mode, string extension, bool colorManaged = false)
    {
        var request = new ViewDecodeRequest(mode, extension)
        {
            ColorManaged = colorManaged,
            ToneMapOperator = HdrToneMapOperator,
            ToneMapView = ToneMapService.CurrentView,
        };
        if (!colorManaged)
            return request;

        var display = DisplayColorService.Current;
        return request with { MonitorProfile = MonitorProfileOf(display), DestinationLabel = display.DestinationLabel };
    }

    // The decoder's own words; a read in the decode host carries the exception type in front of them.
    private static string ReasonOf(Exception ex) => ex is DecodeHostException host ? host.Reason : ex.Message;

    internal static WriteableBitmap MagickToBitmap(IMagickImage<float> image)
        => ToBitmap(ViewDecoder.ToFrame(image));

    /// <summary>A frozen BGRA32 bitmap of a decoded frame, keeping a fax page's two resolutions.</summary>
    private static WriteableBitmap ToBitmap(ViewFrame frame, ViewDecodeResult decoded)
        => decoded is { DpiX: > 0, DpiY: > 0 } ? ToBitmap(frame, decoded.DpiX, decoded.DpiY) : ToBitmap(frame);

    /// <summary>A frozen BGRA32 bitmap of a decoded frame.</summary>
    private static WriteableBitmap ToBitmap(ViewFrame frame, double dpiX = 96, double dpiY = 96)
    {
        if (frame.Bgra.LongLength != (long)frame.Width * frame.Height * 4)
            throw new InvalidOperationException(Strings.ImageLoaderInvalidFrameBuffer);

        var wb = new WriteableBitmap(frame.Width, frame.Height, dpiX, dpiY, PixelFormats.Bgra32, null);
        wb.Lock();
        try
        {
            Marshal.Copy(frame.Bgra, 0, wb.BackBuffer, frame.Bgra.Length);
            wb.AddDirtyRect(new Int32Rect(0, 0, frame.Width, frame.Height));
        }
        finally
        {
            wb.Unlock();
        }
        wb.Freeze();
        return wb;
    }

    private static BitmapSource CreateTilePlaceholder()
    {
        var wb = new WriteableBitmap(1, 1, 96, 96, PixelFormats.Bgra32, null);
        wb.Lock();
        try
        {
            wb.AddDirtyRect(new Int32Rect(0, 0, 1, 1));
        }
        finally
        {
            wb.Unlock();
        }

        wb.Freeze();
        return wb;
    }

    /// <summary>
    /// Decodes with WIC and turns the picture upright, which WIC leaves to its caller. Returns null
    /// for a turned picture that isn't a JPEG: some of those codecs turn it themselves and some
    /// don't. The whole stream is read, so it can be closed right after.
    /// </summary>
    private static BitmapSource? DecodeWithWic(Stream stream, string extension, int decodeWidth = 0, int decodeHeight = 0, string? path = null, byte[]? bytes = null, PictureHeader? windowsHeader = null)
    {
        var turn = Matrix.Identity;
        var headerLongEdge = 0L;
        // Only EXIF can turn a WebP, and a still one without EXIF has none, so ImageMagick doesn't
        // have to read its header first.
        if (PeekWebPLayout(stream) != WebPLayout.Still &&
            (windowsHeader ?? ReadHeader(stream, extension, path, bytes)) is { } header)
        {
            if (header.IsTurned && header.Format != MagickFormat.Jpeg)
                return null;
            turn = GetTurn(header.Orientation);
            headerLongEdge = header.LongEdge;
        }

        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
        bmp.StreamSource = stream;
        bmp.DecodePixelWidth = decodeWidth;
        bmp.DecodePixelHeight = decodeHeight;
        bmp.EndInit();
        bmp.Freeze();
        // Windows hands back a 1x1 picture for a RAW whose sensor data it can't read, which isn't
        // the photo; ImageMagick gets the next try.
        if (decodeWidth == 0 && decodeHeight == 0 &&
            SupportedImageFormats.RawExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase) &&
            Math.Max(bmp.PixelWidth, bmp.PixelHeight) * 8L < headerLongEdge)
            return null;
        if (turn.IsIdentity)
            return WithSquarePixels(bmp, extension);

        // Copied, because the transform would otherwise run again on every draw.
        var turned = new CachedBitmap(
            new TransformedBitmap(bmp, new MatrixTransform(turn)),
            BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.OnLoad);
        turned.Freeze();
        return WithSquarePixels(turned, extension);
    }

    /// <summary>
    /// V140-140: the formats a fax page comes in. A standard-resolution fax is 204 x 98 DPI, so its
    /// pixels are about twice as tall as wide, and these keep both resolutions so the canvas draws the
    /// page at the paper's proportions. Any other picture that claims two resolutions is drawn with
    /// square pixels, as cameras and editors that write a stray pair mean it to be.
    /// </summary>
    internal static bool KeepsPixelShape(string extension)
        => extension.ToLowerInvariant() is ".tif" or ".tiff" or ".dcx" or ".fax" or ".g3";

    /// <summary>
    /// A picture with one resolution across and another down comes back with the same resolution
    /// both ways and the same pixels, unless it's a fax page (<see cref="KeepsPixelShape"/>).
    /// </summary>
    internal static BitmapSource WithSquarePixels(BitmapSource bitmap, string extension)
    {
        if (bitmap.DpiX <= 0 || bitmap.DpiY <= 0 || Math.Abs(bitmap.DpiX - bitmap.DpiY) < 0.5 || KeepsPixelShape(extension))
            return bitmap;

        var stride = checked((bitmap.PixelWidth * bitmap.Format.BitsPerPixel + 7) / 8);
        var pixels = new byte[checked(stride * bitmap.PixelHeight)];
        bitmap.CopyPixels(pixels, stride, 0);
        var square = BitmapSource.Create(
            bitmap.PixelWidth, bitmap.PixelHeight, bitmap.DpiX, bitmap.DpiX, bitmap.Format, bitmap.Palette, pixels, stride);
        square.Freeze();
        return square;
    }

    /// <summary>Counts header reads by ImageMagick on this thread, so tests can see which decoder looked first.</summary>
    [ThreadStatic]
    internal static int MagickHeaderReads;

    /// <summary>
    /// V140-139: ImageMagick reads the header in the decode host (<see cref="ViewDecoder.Ping"/>),
    /// from the file at <paramref name="path"/> when there is one, else from the stream's bytes.
    /// </summary>
    private static PictureHeader? ReadHeader(Stream stream, string extension, string? path = null, byte[]? bytes = null)
    {
        if (MagickSafeReader.IsSvg(extension))
            return null;

        MagickHeaderReads++;

        try
        {
            if (path is null && bytes is null)
            {
                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                bytes = copy.ToArray();
            }

            return ViewDecoder.Ping(path, bytes, extension);
        }
        catch (DecodeHostRefusedException)
        {
            if (TryReadWindowsHeader(stream) is { } header)
                return header;
            throw;
        }
        catch (Exception ex) when (ex is MagickException or DecodeHostException or InvalidOperationException or InvalidDataException)
        {
            return null;
        }
        finally
        {
            stream.Position = 0;
        }
    }

    private static PictureHeader? TryReadWindowsHeader(Stream stream)
    {
        try
        {
            stream.Position = 0;
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            if (decoder.Frames.Count != 1)
                return null;

            var frame = decoder.Frames[0];
            var width = frame.PixelWidth;
            var height = frame.PixelHeight;
            if (!MagickSecurityPolicy.IsRenderableDimensions(width, height) ||
                TileService.Preflight(stream.Length, () => ((uint)width, (uint)height)).Status != ImagePreflightStatus.Small)
                return null;

            var jpeg = decoder is JpegBitmapDecoder;
            var orientation = WindowsOrientation(frame, jpeg);
            return new PictureHeader(width, height, orientation, jpeg ? MagickFormat.Jpeg : MagickFormat.Unknown);
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or COMException or
                                   FileFormatException or InvalidOperationException or ArgumentException or OverflowException)
        {
            return null;
        }
        finally
        {
            stream.Position = 0;
        }
    }

    private static Orientation WindowsOrientation(BitmapFrame frame, bool jpeg)
    {
        try
        {
            if (frame.Metadata is BitmapMetadata metadata &&
                metadata.GetQuery(jpeg ? "/app1/ifd/{ushort=274}" : "/ifd/{ushort=274}") is ushort value &&
                value is >= 1 and <= 8)
                return (Orientation)value;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or ArgumentException or COMException)
        {
            // Some Windows codecs expose dimensions but no EXIF query reader.
        }

        return Orientation.Undefined;
    }

    // How each EXIF orientation is brought upright, as listed in the EXIF specification.
    private static Matrix GetTurn(Orientation orientation) => orientation switch
    {
        Orientation.TopRight => new Matrix(-1, 0, 0, 1, 0, 0),
        Orientation.BottomRight => new Matrix(-1, 0, 0, -1, 0, 0),
        Orientation.BottomLeft => new Matrix(1, 0, 0, -1, 0, 0),
        Orientation.LeftTop => new Matrix(0, 1, 1, 0, 0, 0),
        Orientation.RightTop => new Matrix(0, 1, -1, 0, 0, 0),
        Orientation.RightBottom => new Matrix(0, -1, -1, 0, 0, 0),
        Orientation.LeftBottom => new Matrix(0, -1, 1, 0, 0, 0),
        _ => Matrix.Identity
    };

    /// <summary>The size a picture is shown at, or zeros when it can't be read.</summary>
    public static (int width, int height) QuickDimensions(string path)
    {
        try
        {
            if (WicJpegSecurityPolicy.ShouldBypassWic(path))
                return ViewDecoder.Ping(path, null, Path.GetExtension(path)).UprightSize;

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var frame = BitmapFrame.Create(fs, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnLoad);
            var (width, height) = (frame.PixelWidth, frame.PixelHeight);

            // Read second: a document that WIC refuses never gets as far as the renderer.
            fs.Position = 0;
            var header = ReadHeader(fs, Path.GetExtension(path), path);
            return header is { IsTurned: true } ? header.UprightSize : (width, height);
        }
        catch
        {
            return (0, 0);
        }
    }

    /// <summary>
    /// Preview for the selected row of a scan list. A list selects its first row by itself, so this
    /// follows the same rule as thumbnails and leaves documents out.
    /// </summary>
    public static ImageSource LoadListPreview(string path)
        => BackgroundDecodePolicy.GetHeldType(path) is { } type
            ? throw new NotSupportedException(Strings.Format(nameof(Strings.ImageLoaderNoListPreviewFormat), type))
            : LoadPreviewImage(path);

    public static ImageSource LoadPreviewImage(string path, int maxPixelDimension = 1024)
    {
        if (maxPixelDimension <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxPixelDimension), Strings.ImageLoaderInvalidPreviewCap);

        if (!ToneMapService.IsCandidateExtension(Path.GetExtension(path)) &&
            TryLoadWicPreview(path, maxPixelDimension) is { } preview)
            return preview;

        var decoded = ViewDecoder.Run(ViewRequest(ViewDecodeMode.Preview, Path.GetExtension(path)) with
        {
            Path = path,
            MaxEdge = Math.Min(maxPixelDimension, MagickSecurityPolicy.RenderDimensionLimitPixels),
        });
        return ToBitmap(decoded.Frames[0]);
    }

    internal static BitmapSource? TryLoadWicPreview(string path, int maxPixelDimension)
    {
        if (WicJpegSecurityPolicy.ShouldBypassWic(path))
            return null;

        try
        {
            int width;
            int height;
            using (var metadata = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var frame = BitmapFrame.Create(metadata, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                width = frame.PixelWidth;
                height = frame.PixelHeight;
            }

            if (width <= 0 || height <= 0)
                return null;

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return width >= height
                ? DecodeWithWic(stream, Path.GetExtension(path), decodeWidth: Math.Min(width, maxPixelDimension), path: path)
                : DecodeWithWic(stream, Path.GetExtension(path), decodeHeight: Math.Min(height, maxPixelDimension), path: path);
        }
        catch (Exception ex) when (
            ex is IOException or
                  UnauthorizedAccessException or
                  NotSupportedException or
                  System.Runtime.InteropServices.COMException or
                  FileFormatException or
                  InvalidOperationException or
                  ArgumentException)
        {
            return null;
        }
    }

    public static bool IsRawExtension(string path)
        => SupportedImageFormats.RawExtensions.Contains(
            Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    public static LoadResult? TryLoadRawPreview(string path)
    {
        if (!IsRawExtension(path))
            return null;

        try
        {
            var decoded = ViewDecoder.Run(ViewRequest(ViewDecodeMode.RawPreview, Path.GetExtension(path)) with { Path = path });
            if (decoded.Frames.Count == 0)
                return null;

            var bmp = ToBitmap(decoded.Frames[0]);

            return new LoadResult(
                bmp,
                bmp.PixelWidth,
                bmp.PixelHeight,
                Strings.ImageLoaderRawPreview,
                IsPreview: true);
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// A decoded multi-frame animation — the caller plays it by cycling <see cref="Frames"/> with
/// the matching <see cref="Delays"/>. <see cref="LoopCount"/> follows the GIF convention:
/// zero means infinite, any other value is the exact iteration count.
/// </summary>
public sealed class AnimationSequence
{
    public IReadOnlyList<BitmapSource> Frames { get; }
    public IReadOnlyList<TimeSpan> Delays { get; }
    public int LoopCount { get; }

    public AnimationSequence(IReadOnlyList<BitmapSource> frames, IReadOnlyList<TimeSpan> delays, int loopCount)
    {
        if (frames.Count == 0) throw new ArgumentException(Strings.ImageLoaderMissingFrames, nameof(frames));
        if (frames.Count != delays.Count) throw new ArgumentException(Strings.ImageLoaderFrameDelayMismatch, nameof(delays));
        Frames = frames;
        Delays = delays;
        LoopCount = loopCount;
    }

    public TimeSpan TotalDuration
    {
        get
        {
            var total = TimeSpan.Zero;
            foreach (var d in Delays) total += d;
            return total;
        }
    }
}

public sealed record PageSequence(int PageIndex, int PageCount, string Label, int PageSpan = 1)
{
    public bool HasMultiplePages => PageCount > 1;
}
