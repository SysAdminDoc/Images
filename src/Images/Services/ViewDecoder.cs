using System.IO;
using ImageMagick;
using Images.Localization;

namespace Images.Services;

/// <summary>Which of the viewer's ImageMagick and Ghostscript reads a <see cref="ViewDecodeRequest"/> asks for.</summary>
internal enum ViewDecodeMode : byte
{
    /// <summary>A picture's first frame, tone mapped when it's HDR and colour managed when asked.</summary>
    Still = 0,

    /// <summary>Like <see cref="Still"/>, but no frame comes back unless the picture needed tone mapping.</summary>
    ToneMappedStill = 1,

    /// <summary>One page of a multi-page raster; no frame for a file with one page.</summary>
    Page = 2,

    /// <summary>One page of a PDF, PostScript or similar document, rendered by Ghostscript on white.</summary>
    Document = 3,

    /// <summary>Every frame of an animation, coalesced; no frame for a still picture.</summary>
    Animation = 4,

    /// <summary>Every frame of an animated PNG, laid on its canvas.</summary>
    Apng = 5,

    /// <summary>A picture shrunk to fit <see cref="ViewDecodeRequest.MaxEdge"/>.</summary>
    Preview = 6,

    /// <summary>The thumbnail a camera RAW file carries in its EXIF, upright.</summary>
    RawPreview = 7,

    /// <summary>An ImageMagick ping of the first frame: its stored size, orientation and format, no pixels.</summary>
    Header = 8,

    /// <summary>How many frames or pages the file holds, in <see cref="ViewDecodeResult.PageCount"/>.</summary>
    FrameCount = 9,
}

/// <summary>
/// The first frame's stored size, orientation, format and catalog EXIF. The upright dimensions
/// follow from the orientation, so the decoder doesn't have to send a second pair of sizes.
/// </summary>
internal sealed record PictureHeader(int Width, int Height, Orientation Orientation, MagickFormat Format)
{
    public CatalogExifFacts Exif { get; init; } = CatalogExifFacts.Empty;

    public bool IsTurned => Orientation is not (Orientation.Undefined or Orientation.TopLeft);

    public long LongEdge => Math.Max(Width, Height);

    /// <summary>The size people see: a quarter turn swaps the sides.</summary>
    public (int Width, int Height) UprightSize
        => Orientation is Orientation.LeftTop or Orientation.RightTop or Orientation.RightBottom or Orientation.LeftBottom
            ? (Height, Width)
            : (Width, Height);
}

// The expensive parts of a folder scan are opt-in. A date sort never decodes pixels.
internal enum BrowseRead : byte
{
    Header, Palette, Stack, Catalog, People, Duplicate, Hash, Grid, Details, Color, Embedded, HashSamples
}

internal sealed record BrowseFile(string Path, BrowseRead Read = BrowseRead.Header, long FileHandle = 0);

internal sealed record BrowseFacts(
    PictureHeader? Header = null,
    string? HeldType = null,
    string? Palette = null,
    ulong? PerceptualHash = null,
    double[]? Luminance = null,
    byte[]? Grid = null,
    IReadOnlyList<PeopleRegion>? People = null,
    DuplicateHeader? Duplicate = null,
    PictureDetails? Details = null,
    ImageColorAnalysis? Color = null,
    Dictionary<MetadataField, string>? Embedded = null)
{
    public static readonly BrowseFacts Unreadable = new();

    /// <summary>
    /// Stands for a file the batch never reached because the decoder couldn't start. It reads as
    /// <see cref="Unreadable"/>, but nothing should be stored as settled for it.
    /// </summary>
    public static readonly BrowseFacts NoReply = new();

    public bool IsNoReply => ReferenceEquals(this, NoReply);
}

/// <summary>
/// One read for the viewer: a file by path or its bytes, and what the decode needs to know that
/// only the viewer does (the tone map operator and view and, when colour managed, the display's target).
/// </summary>
internal sealed record ViewDecodeRequest(ViewDecodeMode Mode, string Extension)
{
    public string? Path { get; init; }

    public byte[]? Bytes { get; init; }

    public int PageIndex { get; init; }

    public int MaxEdge { get; init; } = MagickSecurityPolicy.RenderDimensionLimitPixels;

    public bool ColorManaged { get; init; }

    public ToneMapOperator ToneMapOperator { get; init; }

    /// <summary>The curve, or the OpenColorIO view the viewer's setting and monitor picked.</summary>
    public ToneMapView ToneMapView { get; init; }

    public ToneMapChoice ToneMap => new(ToneMapOperator, ToneMapView);

    /// <summary>The legacy monitor profile pictures are converted to, or null for sRGB.</summary>
    public byte[]? MonitorProfile { get; init; }

    public string DestinationLabel { get; init; } = "";

    /// <summary>The density a document page is drawn at; higher when the viewer draws it again at a zoom.</summary>
    public double DocumentDpi { get; init; } = ViewDecoder.DocumentPreviewDpi;
}

/// <summary>Straight 8-bit BGRA, top row first, and how long it shows in an animation.</summary>
internal sealed record ViewFrame(int Width, int Height, byte[] Bgra, int DelayMs = 0);

/// <summary>
/// What a view read produced. No frames means the read didn't apply (a still picture asked for as an
/// animation, a single page asked for as a page, a picture that needed no tone mapping), or with
/// <see cref="UnplayedFrameCount"/> set, an animation too big to hold in memory.
/// </summary>
internal sealed record ViewDecodeResult(IReadOnlyList<ViewFrame> Frames)
{
    public bool ToneMapped { get; init; }

    /// <summary>The colour management label the decoder status shows, or null when not colour managed.</summary>
    public string? ColorTarget { get; init; }

    public int PageIndex { get; init; }

    public int PageCount { get; init; } = 1;

    public int LoopCount { get; init; }

    public int UnplayedFrameCount { get; init; }

    /// <summary>
    /// A fax page's two resolutions, across and down, in pixels per inch; 0 when the pixels are
    /// square, which is every picture that isn't a fax page (see <see cref="ImageLoader.KeepsPixelShape"/>).
    /// </summary>
    public double DpiX { get; init; }

    public double DpiY { get; init; }

    /// <summary>What a <see cref="ViewDecodeMode.Header"/> read found.</summary>
    public PictureHeader? Header { get; init; }

    public static ViewDecodeResult None { get; } = new([]);
}

/// <summary>
/// The viewer sends ImageMagick and Ghostscript reads to the decode host, which runs <see cref="Decode"/>.
/// </summary>
internal static class ViewDecoder
{
    internal const int DocumentPreviewDpi = 144;

    /// <summary>The densest a page may be asked for; a letter page is 40,800 pixels tall there.</summary>
    internal const double MaxDocumentDpi = 4800;

    private static readonly AsyncLocal<PoolChoice?> ChosenPool = new();

    // Tests compare synchronous reads on this thread without counting work from a parallel test.
    [ThreadStatic]
    internal static int LocalDecodeCount;

    private sealed record PoolChoice(DecodeHostPool? Pool);

    public static ViewDecodeResult Run(ViewDecodeRequest request)
        => Run(request, DecodeHostPool.ViewDefault);

    /// <summary>
    /// V140-139: an ImageMagick ping, of the file at <paramref name="path"/> or of its
    /// <paramref name="bytes"/>, run in the decode host's ping children like every other read, so
    /// ImageMagick never parses an unknown file's header inside the viewer. Pings get children of
    /// their own, so they never wait behind a picture being decoded.
    /// </summary>
    public static PictureHeader Ping(string? path, byte[]? bytes, string extension)
        => Run(new ViewDecodeRequest(ViewDecodeMode.Header, extension) { Path = path, Bytes = path is null ? bytes : null }, DecodeHostPool.HeaderDefault).Header
            ?? throw new InvalidOperationException(Strings.ViewDecoderNoHeader);

    // Results stay in request order, including files the viewer couldn't open or the child refused.
    internal static BrowseFacts[] ReadBatch(BrowseFile[] files, CancellationToken cancellationToken = default)
    {
        if (files.Length > DecodeHostProtocol.MaxBatch)
            throw new ArgumentOutOfRangeException(nameof(files));

        var results = new BrowseFacts[files.Length];
        Array.Fill(results, BrowseFacts.NoReply);
        // Leave the fast header children free for opening pictures during a full folder scan.
        var needsPixels = files.Any(file => file.Read is BrowseRead.Palette or BrowseRead.Stack or
            BrowseRead.Catalog or BrowseRead.Hash or BrowseRead.HashSamples or BrowseRead.Grid or BrowseRead.Color);
        var next = 0;
        while (next < files.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var pool = SelectPool(needsPixels ? DecodeHostPool.Default : DecodeHostPool.HeaderDefault);
                if (pool is null) // Only tests can opt into a local decoder.
                {
                    if (!CloudFileState.IsOnlineOnly(files[next].Path))
                        results[next] = ReadBrowseFile(files[next]);
                    next++;
                    continue;
                }

                pool.ReadHeaders(next == 0 ? files : files[next..], facts => results[next++] = facts, cancellationToken);
            }
            catch (DecodeHostRefusedException)
            {
                break;
            }
            catch (DecodeHostException)
            {
                // A crash or timeout leaves the replies already received intact. Skip the file
                // that stopped the child and hand the remaining files to a fresh one.
                if (next < files.Length)
                    results[next] = BrowseFacts.Unreadable;
                next++;
            }
        }
        return results;
    }

    internal static BrowseFacts ReadBrowseFile(BrowseFile file)
    {
        var path = file.Path;
        try
        {
            // Details and color analysis describe the picture already opened by the user.
            if (file.Read is not (BrowseRead.Details or BrowseRead.Color) && BackgroundDecodePolicy.GetHeldType(path) is { } held)
                return new BrowseFacts(HeldType: held);

            if (file.Read == BrowseRead.Color)
                return new BrowseFacts(Color: ImageColorAnalysisService.Analyze(path));
            if (file.Read == BrowseRead.Grid)
                return new BrowseFacts(Grid: SketchSearchService.ComputeGrid(path));
            if (file.Read == BrowseRead.Hash)
                return new BrowseFacts(PerceptualHash: PerceptualHashService.ComputeHash(path));
            if (file.Read == BrowseRead.HashSamples)
            {
                var samples = new double[PerceptualHashService.SampleCount];
                var value = PerceptualHashService.ComputeHash(path, samples);
                return new BrowseFacts(PerceptualHash: value, Luminance: value.HasValue ? samples : null);
            }

            var settings = new MagickReadSettings { FrameIndex = 0, FrameCount = 1 };
            if (file.Read is BrowseRead.Palette or BrowseRead.Details)
                settings.BackgroundColor = MagickColors.White;
            using var image = MagickSafeReader.Ping(path, settings);
            if (file.Read == BrowseRead.Details)
                return new BrowseFacts(Details: ImageMetadataService.ExtractDetails(path, image));
            if (file.Read == BrowseRead.Embedded)
                return new BrowseFacts(Embedded: MetadataWriteService.ExtractEmbedded(image));
            if (file.Read == BrowseRead.Duplicate)
                return new BrowseFacts(Duplicate: DuplicateFileFactsReader.Extract(image));

            var header = HeaderOf(image);
            var palette = file.Read is BrowseRead.Palette or BrowseRead.Catalog
                ? TryReadPalette(path, file.Read == BrowseRead.Catalog) : null;
            var hash = file.Read == BrowseRead.Catalog || (file.Read == BrowseRead.Stack && header.Exif.CapturedUtc.HasValue)
                ? PerceptualHashService.ComputeHash(path) : null;
            return new BrowseFacts(header, Palette: palette, PerceptualHash: hash,
                People: file.Read is BrowseRead.Catalog or BrowseRead.People ? PeopleRegions.FromProfile(image) : null);
        }
        catch (Exception ex) when (ex is MagickException or IOException or UnauthorizedAccessException or
            System.Security.SecurityException or InvalidDataException or InvalidOperationException or ArgumentException or
            NotSupportedException or OverflowException or System.Xml.XmlException)
        {
            return BrowseFacts.Unreadable;
        }
    }

    private static string? TryReadPalette(string path, bool catalog)
    {
        try
        {
            var settings = new MagickReadSettings { Width = 64, Height = 64 };
            if (!catalog)
            {
                settings.FrameIndex = 0;
                settings.FrameCount = 1;
                settings.BackgroundColor = MagickColors.White;
            }
            using var image = MagickSafeReader.Read(path, settings);
            image.Resize(new MagickGeometry(1, 1) { IgnoreAspectRatio = true });
            var color = image.Histogram().Select(pair => pair.Key).FirstOrDefault();
            return color is null ? null : AssetSmartFilterService.ClassifyPalette(ToByte(color.R), ToByte(color.G), ToByte(color.B));
        }
        catch (Exception ex) when (ex is MagickException or IOException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException or NotSupportedException or InvalidDataException)
        {
            // A good header still counts even when the pixels are damaged.
            return null;
        }

        static byte ToByte(float value) => (byte)Math.Clamp((int)Math.Round(value / 257d), 0, 255);
    }

    // The catalog runs OCR automatically. Only a copy scaled to OCR's limit is needed here.
    internal static MagickImage ReadForOcr(string path, int maxEdge, CancellationToken cancellationToken)
    {
        if (SelectPool(DecodeHostPool.Default) is not { } host)
            return MagickSafeReader.Read(path); // Test opt-in only.

        var pixels = host.Decode(path, maxEdge, cancellationToken: cancellationToken, background: true);
        return new MagickImage(pixels.Bgra, new PixelReadSettings((uint)pixels.Width, (uint)pixels.Height, StorageType.Char, PixelMapping.BGRA));
    }

    /// <summary>How many frames or pages the file holds, counted where <see cref="Ping"/> runs.</summary>
    public static int CountFrames(string path)
        => Run(new ViewDecodeRequest(ViewDecodeMode.FrameCount, System.IO.Path.GetExtension(path)) { Path = path }, DecodeHostPool.HeaderDefault).PageCount;

    // A saved develop step opens the sensor data before the viewer's ordinary image load.
    internal static MagickImage ReadRawForDevelop(string path, RawWhiteBalance whiteBalance)
        => SelectPool(DecodeHostPool.SourceDefault) is { } host
            ? host.ReadRawForDevelop(path, whiteBalance)
            : MagickSafeReader.ReadRawForDevelop(path, whiteBalance);

    internal static DecodeHostPool? SelectPool(DecodeHostPool? defaultPool)
        => DecodeHostPool.RequireHost(ChosenPool.Value is { } choice ? choice.Pool : defaultPool);

    private static ViewDecodeResult Run(ViewDecodeRequest request, DecodeHostPool? defaultPool)
    {
        var pool = SelectPool(defaultPool);
        return pool is null ? Decode(request) : pool.DecodeView(request);
    }

    /// <summary>Overrides the pool for the current test, including a missing host with null.</summary>
    internal static IDisposable UsePool(DecodeHostPool? pool)
    {
        var previous = ChosenPool.Value;
        ChosenPool.Value = new PoolChoice(pool);
        return new Restore(() => ChosenPool.Value = previous);
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    /// <summary>The read itself, in whichever process runs it.</summary>
    public static ViewDecodeResult Decode(ViewDecodeRequest request)
    {
        LocalDecodeCount++;
        return request.Mode switch
        {
            ViewDecodeMode.Still or ViewDecodeMode.ToneMappedStill => DecodeStill(request),
            ViewDecodeMode.Page => DecodePage(request),
            ViewDecodeMode.Document => DecodeDocument(request),
            ViewDecodeMode.Animation => DecodeAnimation(request),
            ViewDecodeMode.Apng => DecodeApng(request),
            ViewDecodeMode.Preview => DecodePreview(request),
            ViewDecodeMode.RawPreview => DecodeRawPreview(request),
            ViewDecodeMode.Header => DecodeHeader(request),
            ViewDecodeMode.FrameCount => ViewDecodeResult.None with { PageCount = Math.Max(1, MagickSafeReader.CountFrames(RequirePath(request))) },
            _ => throw new InvalidDataException(Strings.Format(nameof(Strings.ViewDecoderUnknownReadFormat), request.Mode)),
        };
    }

    private static ViewDecodeResult DecodeStill(ViewDecodeRequest request)
    {
        using var image = request.Bytes is { } bytes
            ? MagickSafeReader.Read(bytes, request.Extension)
            : MagickSafeReader.Read(RequirePath(request));
        var toneMapped = ToneMapService.ApplyIfNeeded(image, request.Extension, request.ToneMap, pngColor: PngColorOf(request));
        if (request.Mode == ViewDecodeMode.ToneMappedStill && !toneMapped)
            return ViewDecodeResult.None;

        var target = ColorTarget(image, request);
        var (dpiX, dpiY) = FaxDensity(image, request.Extension);
        return new ViewDecodeResult([ToFrame(image)]) { ToneMapped = toneMapped, ColorTarget = target, DpiX = dpiX, DpiY = dpiY };
    }

    // V140-140: a fax page keeps its two resolutions so the viewer draws each pixel at its true shape.
    private static (double X, double Y) FaxDensity(IMagickImage image, string extension)
    {
        if (!ImageLoader.KeepsPixelShape(extension) || image.Density is not { X: > 0, Y: > 0 } density)
            return (0, 0);
        var inches = density.Units == DensityUnit.PixelsPerCentimeter ? density.ChangeUnits(DensityUnit.PixelsPerInch) : density;
        return Math.Abs(inches.X - inches.Y) >= 0.5 ? (inches.X, inches.Y) : (0, 0);
    }

    private static ViewDecodeResult DecodePage(ViewDecodeRequest request)
    {
        var path = RequirePath(request);
        var pageCount = CountFrames(path, null);
        if (pageCount <= 1)
            return ViewDecodeResult.None;

        var pageIndex = ClampPageIndex(request.PageIndex, pageCount);
        var settings = new MagickReadSettings
        {
            FrameIndex = (uint)pageIndex,
            FrameCount = 1,
            BackgroundColor = MagickColors.White
        };

        using var collection = MagickSafeReader.ReadCollection(path, settings);
        if (collection.Count == 0)
            return ViewDecodeResult.None;

        using var frame = collection[0].Clone();
        var toneMapped = ToneMapService.ApplyIfNeeded(frame, request.Extension, request.ToneMap);
        var target = ColorTarget(frame, request);
        var (dpiX, dpiY) = FaxDensity(frame, request.Extension);
        return new ViewDecodeResult([ToFrame(frame)])
        {
            ToneMapped = toneMapped,
            ColorTarget = target,
            PageIndex = pageIndex,
            PageCount = pageCount,
            DpiX = dpiX,
            DpiY = dpiY,
        };
    }

    private static ViewDecodeResult DecodeDocument(ViewDecodeRequest request)
    {
        var path = RequirePath(request);
        var pageCount = CountFrames(path, new MagickReadSettings { Density = new Density(72), BackgroundColor = MagickColors.White });
        var pageIndex = ClampPageIndex(request.PageIndex, pageCount);
        var settings = new MagickReadSettings
        {
            Density = new Density(request.DocumentDpi),
            FrameIndex = (uint)pageIndex,
            FrameCount = 1,
            BackgroundColor = MagickColors.White
        };

        using var collection = MagickSafeReader.ReadCollection(path, settings);
        if (collection.Count == 0)
            throw new InvalidOperationException(Strings.ViewDecoderNoPreviewPage);

        using var first = collection[0].Clone();
        first.BackgroundColor = MagickColors.White;
        first.Alpha(AlphaAction.Remove);
        return new ViewDecodeResult([ToFrame(first)]) { PageIndex = pageIndex, PageCount = pageCount };
    }

    private static ViewDecodeResult DecodeAnimation(ViewDecodeRequest request)
    {
        var bytes = RequireBytes(request);
        var frameCount = 0;
        try
        {
            using (var headers = MagickSafeReader.PingCollection(bytes))
            {
                if (headers.Count < 2)
                    return ViewDecodeResult.None;

                // Every frame is drawn on the full canvas, whatever its own size.
                frameCount = headers.Count;
                var canvas = headers.Max(frame => Math.Max((ulong)frame.Page.Width * frame.Page.Height, (ulong)frame.Width * frame.Height));
                if (canvas * 4 * (ulong)frameCount > MagickSecurityPolicy.MemoryLimitBytes)
                    return ViewDecodeResult.None with { UnplayedFrameCount = frameCount };
            }

            using var collection = MagickSafeReader.ReadCollection(bytes);
            if (collection.Count < 2)
                return ViewDecodeResult.None;

            // Coalesce rewrites every frame to full canvas size with disposal methods resolved.
            // Without this, partial "DoNotDispose" frames paint only their changed rectangle and
            // the animation glitches into a pile of fragments.
            MagickSafeReader.Coalesce(collection);

            var frames = new List<ViewFrame>(collection.Count);
            string? target = null;
            foreach (var frame in collection)
            {
                var frameTarget = ColorTarget(frame, request);
                target ??= frameTarget;

                // The tick length depends on the format: GIF counts in 1/100 s, WebP in 1/1000 s.
                // AnimationDelay is a uint, so this is computed in long and capped before the
                // viewer clamps it the way browsers do.
                var ticksPerSecond = Math.Max(1L, frame.AnimationTicksPerSecond);
                frames.Add(ToFrame(frame, DelayMs(frame.AnimationDelay * 1000L / ticksPerSecond)));
            }

            return new ViewDecodeResult(frames)
            {
                ColorTarget = target,
                LoopCount = (int)Math.Min(collection[0].AnimationIterations, int.MaxValue),
            };
        }
        catch (MagickResourceLimitErrorException)
        {
            return ViewDecodeResult.None with { UnplayedFrameCount = frameCount > 0 ? frameCount : MagickSecurityPolicy.ListLengthLimit };
        }
    }

    private static ViewDecodeResult DecodeApng(ViewDecodeRequest request)
    {
        var animation = ApngReader.Split(RequireBytes(request));
        if (animation is null)
            return ViewDecodeResult.None;

        var canvas = (ulong)animation.Width * (ulong)animation.Height * 4;
        if (canvas * (ulong)animation.Frames.Count > MagickSecurityPolicy.MemoryLimitBytes ||
            animation.Frames.Count > MagickSecurityPolicy.ListLengthLimit)
            return ViewDecodeResult.None with { UnplayedFrameCount = animation.Frames.Count };

        IColorProfile? profile = null;
        string? target = null;
        var frames = new List<ViewFrame>(animation.Frames.Count);
        var index = 0;
        foreach (var pixels in ApngReader.Compose(animation, png =>
        {
            using var decoded = MagickSafeReader.Read(png, ".png");
            profile ??= decoded.GetColorProfile();
            decoded.Alpha(AlphaAction.Set);
            return ((int)decoded.Width, (int)decoded.Height, decoded.GetPixels().ToByteArray(PixelMapping.BGRA)!);
        }))
        {
            var delay = DelayMs((long)animation.Frames[index++].Delay.TotalMilliseconds);
            if (!request.ColorManaged)
            {
                frames.Add(new ViewFrame(animation.Width, animation.Height, pixels, delay));
                continue;
            }

            using var frame = new MagickImage();
            frame.ReadPixels(pixels, new PixelReadSettings((uint)animation.Width, (uint)animation.Height, StorageType.Char, PixelMapping.BGRA));
            if (profile is not null)
                frame.SetProfile(profile);
            var frameTarget = ColorTarget(frame, request);
            target ??= frameTarget;
            frames.Add(ToFrame(frame, delay));
        }

        return new ViewDecodeResult(frames) { ColorTarget = target, LoopCount = animation.LoopCount };
    }

    private static ViewDecodeResult DecodePreview(ViewDecodeRequest request)
    {
        using var image = MagickSafeReader.Read(RequirePath(request));
        var edge = (uint)Math.Clamp(request.MaxEdge, 1, MagickSecurityPolicy.RenderDimensionLimitPixels);
        image.Resize(new MagickGeometry(edge, edge) { Greater = true });
        var toneMapped = ToneMapService.ApplyIfNeeded(image, request.Extension, request.ToneMap, pngColor: PngColorOf(request));
        return new ViewDecodeResult([ToFrame(image)]) { ToneMapped = toneMapped };
    }

    /// <summary>
    /// The long edge a camera's preview is read at for the viewer: enough for a 4K screen, and
    /// libjpeg can still skip most of a full-size preview's work.
    /// </summary>
    internal const int RawPreviewViewerEdge = 3840;

    private static ViewDecodeResult DecodeRawPreview(ViewDecodeRequest request)
    {
        // The largest preview the camera stored. CR3 files have no EXIF thumbnail for the ping
        // below, and other cameras keep only a small one there.
        using (var largest = RawEmbeddedPreview.TryRead(RequirePath(request), RawPreviewViewerEdge, orSmaller: true))
        {
            if (largest is not null)
                return new ViewDecodeResult([ToFrame(largest)]);
        }

        using var image = MagickSafeReader.Ping(RequirePath(request));
        var exifProfile = image.GetExifProfile();
        if (exifProfile is null || exifProfile.ThumbnailLength <= 0)
            return ViewDecodeResult.None;

        using var thumb = exifProfile.CreateThumbnail();
        if (thumb is null || thumb.Width == 0 || thumb.Height == 0)
            return ViewDecodeResult.None;

        // The preview is stored the same way as the photo it belongs to.
        thumb.Orientation = image.Orientation;
        thumb.AutoOrient();
        return new ViewDecodeResult([ToFrame(thumb)]);
    }

    private static ViewDecodeResult DecodeHeader(ViewDecodeRequest request)
    {
        using var image = request.Bytes is { } bytes
            ? MagickSafeReader.Ping(new MemoryStream(bytes, writable: false), request.Extension)
            : MagickSafeReader.Ping(RequirePath(request));
        return ViewDecodeResult.None with { Header = HeaderOf(image) };
    }

    private static PictureHeader HeaderOf(MagickImage image)
        => new(checked((int)image.Width), checked((int)image.Height), image.Orientation, image.Format)
        {
            Exif = CatalogExifExtractor.Extract(image),
        };

    // ImageMagick reads past a PNG's cICP label, so a PQ or HLG one is read here.
    private static PngColorChunks? PngColorOf(ViewDecodeRequest request)
        => !request.Extension.Equals(".png", StringComparison.OrdinalIgnoreCase) ? null
            : request.Bytes is { } bytes ? PngColorChunks.Read(bytes)
            : request.Path is { } path ? PngColorChunks.ReadFile(path)
            : null;

    private static string? ColorTarget(IMagickImage<float> image, ViewDecodeRequest request)
        => request.ColorManaged
            ? ImageLoader.TransformForDisplay(image, request.MonitorProfile, request.DestinationLabel)
            : null;

    /// <summary>The picture as straight BGRA, after the same checks the viewer has always made.</summary>
    internal static ViewFrame ToFrame(IMagickImage<float> image, int delayMs = 0)
    {
        image.Format = MagickFormat.Bgra;
        image.Alpha(AlphaAction.Set);

        if (!MagickSecurityPolicy.IsRenderableDimensions((long)image.Width, (long)image.Height))
            throw new InvalidOperationException(Strings.ViewDecoderUnsupportedDimensions);

        var width = (int)image.Width;
        var height = (int)image.Height;
        var expectedLength = (long)width * height * 4;
        if (width <= 0 || height <= 0 || expectedLength > int.MaxValue)
            throw new InvalidOperationException(Strings.ViewDecoderTooLarge);

        var pixels = image.GetPixelsUnsafe().ToByteArray(PixelMapping.BGRA)
                     ?? throw new InvalidOperationException(Strings.ViewDecoderNullBuffer);
        if (pixels.LongLength != expectedLength)
            throw new InvalidOperationException(Strings.ViewDecoderInvalidBufferSize);

        return new ViewFrame(width, height, pixels, delayMs);
    }

    internal static int ClampPageIndex(int requestedPageIndex, int pageCount)
        => Math.Clamp(requestedPageIndex, 0, Math.Max(1, pageCount) - 1);

    private static int CountFrames(string path, MagickReadSettings? settings)
    {
        try
        {
            return MagickSafeReader.CountFrames(path, settings);
        }
        catch
        {
            return 1;
        }
    }

    private static int DelayMs(long milliseconds) => (int)Math.Clamp(milliseconds, 0, 60_000);

    private static string RequirePath(ViewDecodeRequest request)
        => string.IsNullOrEmpty(request.Path)
            ? throw new InvalidDataException(Strings.Format(nameof(Strings.ViewDecoderMissingPathFormat), request.Mode))
            : request.Path;

    private static byte[] RequireBytes(ViewDecodeRequest request)
        => request.Bytes ?? throw new InvalidDataException(Strings.Format(nameof(Strings.ViewDecoderMissingBytesFormat), request.Mode));
}
